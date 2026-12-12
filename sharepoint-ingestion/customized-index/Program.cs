using System.Text.Json;
using System.Text.RegularExpressions;
using Azure;
using Azure.Core;
using Azure.Identity;
using Azure.Search.Documents;
using Azure.Search.Documents.Indexes;
using Azure.Search.Documents.Indexes.Models;
using Azure.Search.Documents.KnowledgeBases;
using Azure.Search.Documents.KnowledgeBases.Models;
using Azure.Search.Documents.Models;
using dotenv.net;

if (args.Any(arg => arg is not ("--cleanup" or "--show-content")) || args.Distinct().Count() != args.Length)
{
    Console.Error.WriteLine("Usage: dotnet run -- [--cleanup] [--show-content]");
    return 2;
}

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
var created = new Stack<(string Name, Func<CancellationToken, Task<Response>> Delete)>();
int exitCode = 0;
try
{
    DotEnv.Load(options: new DotEnvOptions(overwriteExistingVars: false));
    await RunAsync(created, args.Contains("--show-content"), stop.Token);
}
catch (RequestFailedException e)
{
    Console.Error.WriteLine($"Search request failed: HTTP {e.Status} ({e.ErrorCode}). Use an unused RESOURCE_PREFIX for a new run.");
    exitCode = 1;
}
catch (AuthenticationFailedException)
{
    Console.Error.WriteLine("Azure CLI authentication failed. Sign in as a user in the configured tenant.");
    exitCode = 1;
}
catch (Exception e) when (e is ArgumentException or InvalidOperationException or TimeoutException or OperationCanceledException)
{
    Console.Error.WriteLine(e.Message);
    exitCode = 1;
}
finally
{
    if (args.Contains("--cleanup"))
    {
        // Reverse creation order; don't let a failed delete hide the original error or skip other deletes.
        foreach (var (name, delete) in created)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try
            {
                await delete(timeout.Token);
                Console.WriteLine($"Deleted {name}.");
            }
            catch (Exception e) when (e is RequestFailedException or AuthenticationFailedException or OperationCanceledException)
            {
                string detail = e is RequestFailedException error ? $"HTTP {error.Status} ({error.ErrorCode})" : e.GetType().Name;
                Console.Error.WriteLine($"Could not delete {name}: {detail}. Delete it manually.");
                exitCode = 1;
            }
        }
    }
    else if (created.Count > 0)
    {
        Console.WriteLine($"Cleanup not requested. Delete these Search objects when finished: {string.Join(", ", created.Select(item => item.Name))}.");
    }
}
return exitCode;

static async Task RunAsync(Stack<(string Name, Func<CancellationToken, Task<Response>> Delete)> created,
    bool showContent, CancellationToken cancellationToken)
{
    Guid tenant = GuidSetting("AZURE_TENANT_ID");
    Guid app = GuidSetting("SHAREPOINT_APPLICATION_ID");
    Guid federation = GuidSetting("SHAREPOINT_FEDERATED_CREDENTIAL_APPLICATION_ID");
    if (app == federation)
        throw new ArgumentException("The ingestion application and Search managed identity must have different client IDs.");

    Uri endpoint = HttpsSetting("AZURE_SEARCH_ENDPOINT", [".search.windows.net"]);
    Uri site = HttpsSetting("SHAREPOINT_SITE_URL", [".sharepoint.com"], allowPath: true);
    Uri models = HttpsSetting("AZURE_FOUNDRY_ENDPOINT", [".services.ai.azure.com"]);
    Uri extraction = HttpsSetting("AZURE_FOUNDRY_EXTRACTION_ENDPOINT", [".cognitiveservices.azure.com", ".services.ai.azure.com"]);
    string embedding = Required("AZURE_FOUNDRY_EMBEDDING_DEPLOYMENT");
    string chat = Required("AZURE_FOUNDRY_CHAT_DEPLOYMENT");
    string query = Required("QUERY");
    string prefix = Required("RESOURCE_PREFIX");
    if (prefix.Length > 40 || !Regex.IsMatch(prefix, @"\A[a-z0-9]+(?:-[a-z0-9]+)*\z"))
        throw new ArgumentException("RESOURCE_PREFIX must contain up to 40 lowercase letters, digits, and single hyphens between words.");

    string index = $"{prefix}-index";
    string source = $"{prefix}-source";
    string skillset = $"{prefix}-skills";
    string indexer = $"{prefix}-indexer";
    string knowledgeSource = $"{prefix}-ks";
    string knowledgeBase = $"{prefix}-kb";

    string? subscription = Environment.GetEnvironmentVariable("AZURE_SUBSCRIPTION_ID")?.Trim();
    var credential = new AzureCliCredential(string.IsNullOrEmpty(subscription)
        ? new AzureCliCredentialOptions { TenantId = tenant.ToString() }
        : new AzureCliCredentialOptions { Subscription = GuidSetting("AZURE_SUBSCRIPTION_ID").ToString() });
    var options = new SearchClientOptions(SearchClientOptions.ServiceVersion.V2026_10_01);
    var indexes = new SearchIndexClient(endpoint, credential, options);
    var indexers = new SearchIndexerClient(endpoint, credential, options);
    var search = new SearchClient(endpoint, index, credential, options);

    await GetUserTokenAsync(credential, tenant, cancellationToken);
    Console.WriteLine("Signed in with a delegated user token.");

    // Create-only operations reject collisions and never overwrite existing resources.
    await indexes.CreateIndexAsync(SharePointPipeline.BuildIndex(index, tenant, app, federation, models, embedding), cancellationToken);
    Track(index, ct => indexes.DeleteIndexAsync(index, cancellationToken: ct));
    await indexers.CreateDataSourceConnectionAsync(SharePointPipeline.BuildDataSource(source, site, tenant, app, federation), cancellationToken);
    Track(source, ct => indexers.DeleteDataSourceConnectionAsync(source, cancellationToken: ct));
    await indexers.CreateSkillsetAsync(SharePointPipeline.BuildSkillset(skillset, index, extraction, models, embedding), cancellationToken);
    Track(skillset, ct => indexers.DeleteSkillsetAsync(skillset, cancellationToken: ct));
    await indexers.CreateIndexerAsync(SharePointPipeline.BuildIndexer(indexer, source, index, skillset), cancellationToken);
    Track(indexer, ct => indexers.DeleteIndexerAsync(indexer, cancellationToken: ct));

    await WaitForIngestionAsync(indexers, indexer, cancellationToken);
    long chunks = await WaitForDocumentsAsync(indexes, index, cancellationToken);
    Console.WriteLine($"Indexed {chunks} chunks with zero failed items.");

    var searchOptions = new SearchOptions
    {
        Size = 5,
        Select = { "chunk_id" },
        VectorSearch = new()
        {
            Queries =
            {
                new VectorizableTextQuery(query) { KNearestNeighborsCount = 5, Fields = { SharePointPipeline.VectorField } }
            }
        }
    };
    foreach (string field in SharePointPipeline.CustomFieldNames)
        searchOptions.Select.Add(field);
    var results = (await search.SearchAsync<SearchDocument>(searchText: null,
        querySourceAuthorization: await GetUserTokenAsync(credential, tenant, cancellationToken),
        options: searchOptions, cancellationToken: cancellationToken)).Value;
    int matches = 0;
    await foreach (var _ in results.GetResultsAsync().WithCancellation(cancellationToken))
        matches++;
    if (matches == 0)
        throw new InvalidOperationException("Vector search found no accessible chunks. Check the user's SharePoint access and the indexed permissions.");
    Console.WriteLine($"ACL-filtered vector search returned {matches} accessible chunks.");

    await indexes.CreateKnowledgeSourceAsync(SharePointPipeline.BuildKnowledgeSource(knowledgeSource, index), cancellationToken);
    Track(knowledgeSource, ct => indexes.DeleteKnowledgeSourceAsync(knowledgeSource, cancellationToken: ct));
    await indexes.CreateKnowledgeBaseAsync(SharePointPipeline.BuildKnowledgeBase(knowledgeBase, knowledgeSource, models, chat), cancellationToken);
    Track(knowledgeBase, ct => indexes.DeleteKnowledgeBaseAsync(knowledgeBase, cancellationToken: ct));

    await RetrieveAsync(endpoint, credential, options, tenant, knowledgeBase, knowledgeSource, query, showContent, cancellationToken);

    void Track(string name, Func<CancellationToken, Task<Response>> delete)
    {
        created.Push((name, delete));
        Console.WriteLine($"Created {name}.");
    }
}

static async Task WaitForIngestionAsync(SearchIndexerClient client, string indexer, CancellationToken cancellationToken)
{
    var elapsed = System.Diagnostics.Stopwatch.StartNew();
    while (elapsed.Elapsed < TimeSpan.FromMinutes(30))
    {
        var run = (await client.GetIndexerStatusAsync(indexer, cancellationToken)).Value.LastResult;
        if (run?.EndTime is not null)
        {
            if (run.Status != IndexerExecutionStatus.Success || run.FailedItemCount != 0)
            {
                foreach (var error in run.Errors.Select(error => (error.Name, error.StatusCode)).Distinct())
                    Console.Error.WriteLine($"Indexer error: {error.Name} (status {error.StatusCode}).");
                throw new InvalidOperationException($"Indexer '{indexer}' reported {run.Status} with {run.FailedItemCount} failed items. Inspect indexer history.");
            }
            if (run.Warnings.Count > 0)
                Console.WriteLine($"Indexer reported {run.Warnings.Count} warning(s). Inspect indexer history for details.");
            return;
        }
        await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
    }
    throw new TimeoutException($"Indexer '{indexer}' did not finish within 30 minutes.");
}

static async Task<long> WaitForDocumentsAsync(SearchIndexClient client, string index, CancellationToken cancellationToken)
{
    var elapsed = System.Diagnostics.Stopwatch.StartNew();
    while (elapsed.Elapsed < TimeSpan.FromMinutes(2))
    {
        long count = (await client.GetIndexStatisticsAsync(index, cancellationToken)).Value.DocumentCount;
        if (count > 0)
            return count;
        await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
    }
    throw new InvalidOperationException("The index is empty. Check that the default library has supported DOCX or PDF files.");
}

static async Task RetrieveAsync(Uri endpoint, TokenCredential credential, SearchClientOptions options, Guid tenant,
    string knowledgeBase, string knowledgeSource, string query, bool showContent, CancellationToken cancellationToken)
{
    var client = new KnowledgeBaseRetrievalClient(endpoint, knowledgeBase, credential, options);
    var request = new KnowledgeBaseRetrievalRequest
    {
        IncludeActivity = true,
        Messages = { new KnowledgeBaseMessage([new KnowledgeBaseMessageTextContent(query)]) { Role = "user" } },
        KnowledgeSourceParams =
        {
            new SearchIndexKnowledgeSourceParams(knowledgeSource)
            {
                IncludeReferences = true,
                IncludeReferenceSourceData = true,
                AlwaysQuerySource = true,
                FailOnError = true
            }
        }
    };
    var result = (await client.RetrieveAsync(request,
        await GetUserTokenAsync(credential, tenant, cancellationToken), cancellationToken)).Value;
    if (result.Activity.Any(activity => activity.Error is not null))
        throw new InvalidOperationException("Retrieve reported an activity error.");
    string[] answer = result.Response.SelectMany(message => message.Content).OfType<KnowledgeBaseMessageTextContent>()
        .Select(content => content.Text).Where(text => !string.IsNullOrWhiteSpace(text)).ToArray();
    if (answer.Length == 0 || result.References.Count == 0)
        throw new InvalidOperationException("Retrieve returned no answer with references. Check QUERY, the user's permissions, and ingestion.");

    if (!result.References.Any(reference => SharePointPipeline.CustomFieldNames.All(field => HasValue(reference, field))))
        throw new InvalidOperationException("No reference contained all three custom metadata fields. Check the source fields and chunk projections.");
    Console.WriteLine($"Retrieve returned an answer with {result.References.Count} reference(s). A reference included file_extension, last_modified, and file_size_bytes.");

    if (showContent)
    {
        Console.WriteLine(string.Join(Environment.NewLine, answer));
        foreach (var reference in result.References)
        {
            var metadata = SharePointPipeline.ReferenceFields.Where(field => HasValue(reference, field))
                .ToDictionary(field => field, field => reference.SourceData[field].ToObjectFromJson<JsonElement>());
            Console.WriteLine($"Reference {reference.Id}: {JsonSerializer.Serialize(metadata)}");
        }
    }

    static bool HasValue(KnowledgeBaseReference reference, string field) =>
        reference.SourceData.TryGetValue(field, out BinaryData? value) && value is not null &&
        value.ToObjectFromJson<JsonElement>().ValueKind != JsonValueKind.Null;
}

static async Task<string> GetUserTokenAsync(TokenCredential credential, Guid tenant, CancellationToken cancellationToken)
{
    var scope = new TokenRequestContext(["https://search.azure.com/.default"]);
    string token = (await credential.GetTokenAsync(scope, cancellationToken)).Token;
    // Only a local preflight: Search validates the token and enforces the ACLs.
    string payload = token.Split('.')[1].Replace('-', '+').Replace('_', '/');
    using var claims = JsonDocument.Parse(Convert.FromBase64String(payload.PadRight((payload.Length + 3) / 4 * 4, '=')));
    var root = claims.RootElement;
    if (!root.TryGetProperty("scp", out var scopes) || string.IsNullOrWhiteSpace(scopes.GetString()) ||
        !root.TryGetProperty("oid", out var oid) || !Guid.TryParse(oid.GetString(), out _) ||
        !root.TryGetProperty("tid", out var tid) || !Guid.TryParse(tid.GetString(), out var actualTenant) || actualTenant != tenant)
        throw new InvalidOperationException("Sign in with az login as a user in AZURE_TENANT_ID. Permission filtering requires a delegated user token.");
    return token;
}

static string Required(string name)
{
    string? value = Environment.GetEnvironmentVariable(name)?.Trim();
    return string.IsNullOrWhiteSpace(value) || (name != "QUERY" && (value.Contains('<') || value.Contains('>'))) || value == "REPLACE_WITH_YOUR_QUERY"
        ? throw new ArgumentException($"Set {name} before running the sample.") : value;
}

static Guid GuidSetting(string name) => Guid.TryParse(Required(name), out Guid id) && id != Guid.Empty
    ? id : throw new ArgumentException($"{name} must be a nonempty GUID.");

static Uri HttpsSetting(string name, string[] suffixes, bool allowPath = false)
{
    if (!Uri.TryCreate(Required(name), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
        !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
        (!allowPath && uri.AbsolutePath != "/") || uri.AbsoluteUri.Contains(';') ||
        !suffixes.Any(suffix => uri.Host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)))
        throw new ArgumentException($"{name} must be a valid HTTPS URL for the configured service.");
    return uri;
}
