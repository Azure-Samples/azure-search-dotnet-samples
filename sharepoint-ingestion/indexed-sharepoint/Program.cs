using System.Text.Json;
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
using ModelContextProtocol.Client;

if (args.Any(arg => arg is not ("--cleanup" or "--show-content")) || args.Distinct().Count() != args.Length)
{
    Console.Error.WriteLine("Usage: dotnet run -- [--cleanup] [--show-content]");
    return 2;
}

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
try
{
    DotEnv.Load(options: new DotEnvOptions(overwriteExistingVars: false));
    await RunAsync(args.Contains("--cleanup"), args.Contains("--show-content"), stop.Token);
    return 0;
}
catch (Exception e) when (e is RequestFailedException or AuthenticationFailedException
    or InvalidOperationException or ArgumentException or TimeoutException or OperationCanceledException
    or ModelContextProtocol.McpException or HttpRequestException)
{
    Console.Error.WriteLine(e is RequestFailedException searchError
        ? $"Search request failed: HTTP {searchError.Status} ({searchError.ErrorCode})."
        : e is AuthenticationFailedException ? "Azure CLI authentication failed. Run az login as a user in the configured tenant."
        : e is ModelContextProtocol.McpException or HttpRequestException ? "The MCP request failed. Check connectivity and authorization."
        : e.Message);
    return 1;
}

static async Task RunAsync(bool cleanup, bool showContent, CancellationToken cancellationToken)
{
    var tenant = Guid.Parse(Required("AZURE_TENANT_ID"));
    var app = Guid.Parse(Required("SHAREPOINT_APPLICATION_ID"));
    var federation = Guid.Parse(Required("SHAREPOINT_FEDERATED_CREDENTIAL_APPLICATION_ID"));
    if (app == federation)
        throw new ArgumentException("The ingestion application and Search managed identity must have different client IDs.");

    var endpoint = HttpsSetting("AZURE_SEARCH_ENDPOINT", ".search.windows.net", allowPath: false);
    var site = HttpsSetting("SHAREPOINT_SITE_URL", ".sharepoint.com", allowPath: true);
    var models = HttpsSetting("AZURE_FOUNDRY_ENDPOINT");
    var extraction = HttpsSetting("AZURE_FOUNDRY_EXTRACTION_ENDPOINT");
    var embedding = ModelParameters(models, "EMBEDDING");
    var chat = ModelParameters(models, "CHAT");
    string sourceName = Required("KNOWLEDGE_SOURCE_NAME");
    string baseName = Required("KNOWLEDGE_BASE_NAME");
    string query = Required("QUERY");
    string? subscription = Environment.GetEnvironmentVariable("AZURE_SUBSCRIPTION_ID")?.Trim();
    var credential = new AzureCliCredential(string.IsNullOrEmpty(subscription)
        ? new AzureCliCredentialOptions { TenantId = tenant.ToString() }
        : new AzureCliCredentialOptions { Subscription = Guid.Parse(subscription).ToString() });
    var scope = new TokenRequestContext(["https://search.azure.com/.default"]);

    const string apiVersion = "2026-10-01";
    var options = new SearchClientOptions(SearchClientOptions.ServiceVersion.V2026_10_01);
    var indexes = new SearchIndexClient(endpoint, credential, options);
    var indexers = new SearchIndexerClient(endpoint, credential, options);

    await GetUserTokenAsync(credential, scope, tenant, cancellationToken);
    await foreach (var existing in indexes.GetKnowledgeBasesAsync(cancellationToken: cancellationToken))
        if (existing.Name == baseName)
            throw new InvalidOperationException("The knowledge base already exists. Choose an unused KNOWLEDGE_BASE_NAME.");

    var source = new IndexedSharePointKnowledgeSource(sourceName, new(
        $"SharePointOnlineEndpoint={site.AbsoluteUri.TrimEnd('/')};ApplicationId={app};" +
        $"FederatedCredentialApplicationId={federation};TenantId={tenant}",
        IndexedSharePointContainerName.DefaultSiteLibrary)
    {
        IngestionParameters = new KnowledgeSourceIngestionParameters
        {
            ContentExtractionMode = KnowledgeSourceContentExtractionMode.Standard,
            AiServices = new AIServices(extraction),
            DisableImageVerbalization = true,
            IngestionPermissionOptions =
                [KnowledgeSourceIngestionPermissionOption.UserIds, KnowledgeSourceIngestionPermissionOption.GroupIds],
            EmbeddingModel = new KnowledgeSourceAzureOpenAIVectorizer { AzureOpenAIParameters = embedding }
        }
    });
    var knowledgeBase = new KnowledgeBase(baseName, [new KnowledgeSourceReference(sourceName)])
    {
        Models = { new KnowledgeBaseAzureOpenAIModel(chat) },
        RetrievalReasoningEffort = new KnowledgeRetrievalLowReasoningEffort(),
        OutputMode = KnowledgeRetrievalOutputMode.AnswerSynthesis,
        AnswerInstructions = "Answer only from the retrieved SharePoint content. Cite sources. If evidence is insufficient, say so."
    };

    bool sourceCreated = false;
    bool baseCreated = false;
    try
    {
        Console.WriteLine("Creating the indexed SharePoint knowledge source.");
        await indexes.CreateKnowledgeSourceAsync(source, cancellationToken);
        sourceCreated = true;
        bool synchronizationFailed = await WaitForIngestionAsync(indexes, sourceName, cancellationToken);
        var stored = (await indexes.GetKnowledgeSourceAsync(sourceName, cancellationToken)).Value as IndexedSharePointKnowledgeSource
            ?? throw new InvalidOperationException("The stored knowledge source is not an indexed SharePoint source.");
        var resources = stored.IndexedSharePointParameters.CreatedResources?.AdditionalProperties
            ?? throw new InvalidOperationException("The knowledge source did not return generated resource names.");
        string indexerName = GeneratedResource(resources, "indexer");
        string indexName = GeneratedResource(resources, "index");
        var run = (await indexers.GetIndexerStatusAsync(indexerName, cancellationToken)).Value.LastResult
            ?? throw new InvalidOperationException($"Indexer '{indexerName}' did not report an execution.");
        if (synchronizationFailed || run.Status != IndexerExecutionStatus.Success || run.FailedItemCount != 0)
        {
            foreach (var error in run.Errors.Select(error => (error.Name, error.StatusCode)).Distinct())
                Console.Error.WriteLine($"Indexer error: {error.Name} (status {error.StatusCode}).");
            if (showContent)
                foreach (string message in run.Errors.Select(error => error.ErrorMessage).Distinct())
                    Console.Error.WriteLine($"Indexer detail: {message}");
            throw new InvalidOperationException($"Indexer '{indexerName}' reported {run.Status}, with {run.FailedItemCount} failed items. Inspect indexer history.");
        }
        if (run.Warnings.Count > 0)
            Console.WriteLine($"Indexer reported {run.Warnings.Count} warning(s). Inspect indexer history for details.");

        var index = (await indexes.GetIndexAsync(indexName, cancellationToken)).Value;
        await VerifyAclConfigurationAsync(index, indexers, resources, app, federation, cancellationToken);
        Console.WriteLine("Ingestion completed with no failed items. Verified user/group ACLs and SharePoint source context in the generated configuration.");

        var search = new SearchClient(endpoint, indexName, credential, options);
        string keyField = index.Fields.Single(field => field.IsKey == true).Name;
        string querySourceToken = await GetUserTokenAsync(credential, scope, tenant, cancellationToken);
        await WaitForSearchableChunkAsync(search, keyField, querySourceToken, cancellationToken);
        Console.WriteLine("Verified that the signed-in user can query at least one indexed chunk.");

        await indexes.CreateKnowledgeBaseAsync(knowledgeBase, cancellationToken);
        baseCreated = true;
        var retrieval = new KnowledgeBaseRetrievalClient(endpoint, baseName, credential, options);
        var request = new KnowledgeBaseRetrievalRequest
        {
            IncludeActivity = true,
            Messages = { new KnowledgeBaseMessage([new KnowledgeBaseMessageTextContent(query)]) { Role = "user" } },
            KnowledgeSourceParams =
            {
                new IndexedSharePointKnowledgeSourceParams(sourceName)
                {
                    IncludeReferences = true,
                    IncludeReferenceSourceData = true,
                    AlwaysQuerySource = true,
                    FailOnError = true
                }
            }
        };
        var result = (await retrieval.RetrieveAsync(request,
            await GetUserTokenAsync(credential, scope, tenant, cancellationToken), cancellationToken)).Value;
        if (result.Activity.Any(activity => activity.Error is not null))
            throw new InvalidOperationException("Retrieve reported an activity error.");
        var answer = result.Response.SelectMany(message => message.Content)
            .OfType<KnowledgeBaseMessageTextContent>().Select(content => content.Text)
            .Where(text => !string.IsNullOrWhiteSpace(text)).ToArray();
        if (answer.Length == 0 || result.References.Count == 0)
            throw new InvalidOperationException("Retrieve returned no grounded answer with references. Check QUERY and the user's access to the matching documents.");
        Console.WriteLine($"Retrieve returned an answer with {result.References.Count} reference(s).");
        if (showContent)
            Console.WriteLine(string.Join(Environment.NewLine, answer));

        await RetrieveViaMcpAsync(new Uri(endpoint, $"knowledgebases/{Uri.EscapeDataString(baseName)}/mcp?api-version={apiVersion}"),
            await GetUserTokenAsync(credential, scope, tenant, cancellationToken), query, showContent, cancellationToken);
    }
    finally
    {
        if (cleanup && (sourceCreated || baseCreated))
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            if (baseCreated)
                await indexes.DeleteKnowledgeBaseAsync(baseName, cancellationToken: timeout.Token);
            if (sourceCreated)
                await indexes.DeleteKnowledgeSourceAsync(sourceName, cancellationToken: timeout.Token);
            Console.WriteLine("Deleted the resources created by this run.");
        }
        else if (sourceCreated || baseCreated)
        {
            Console.WriteLine($"Resources remain deployed: source '{sourceName}', knowledge base '{baseName}' if created. Delete them when finished.");
        }
    }
}

static async Task<bool> WaitForIngestionAsync(SearchIndexClient indexes, string name, CancellationToken cancellationToken)
{
    var elapsed = System.Diagnostics.Stopwatch.StartNew();
    while (elapsed.Elapsed < TimeSpan.FromMinutes(30))
    {
        var status = (await indexes.GetKnowledgeSourceStatusAsync(name, cancellationToken)).Value;
        var current = status.CurrentSynchronizationState;
        var completed = status.LastSynchronizationState;
        if (current is not null && current.Errors.Count > 0)
        {
            foreach (var error in current.Errors)
                Console.Error.WriteLine($"Synchronization error: {error.Name ?? "unnamed"} (status {error.StatusCode?.ToString() ?? "unknown"}).");
            return true;
        }
        if (current is null && completed is not null && completed.EndTime != default)
            return completed.ItemsUpdatesFailed > 0;
        Console.WriteLine($"Ingestion: {status.SynchronizationStatus}.");
        await Task.Delay(TimeSpan.FromSeconds(15), cancellationToken);
    }
    throw new TimeoutException($"Ingestion for '{name}' did not finish within 30 minutes.");
}

static async Task WaitForSearchableChunkAsync(SearchClient search, string keyField, string querySourceToken,
    CancellationToken cancellationToken)
{
    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    timeout.CancelAfter(TimeSpan.FromMinutes(2));
    var options = new SearchOptions { Size = 1, Select = { keyField } };
    try
    {
        // Statistics can lag ingestion; check query visibility with the same permissions as retrieval.
        while (true)
        {
            var result = await search.SearchAsync<SearchDocument>("*", querySourceToken, options: options,
                cancellationToken: timeout.Token);
            await foreach (var _ in result.Value.GetResultsAsync().WithCancellation(timeout.Token))
                return;
            await Task.Delay(TimeSpan.FromSeconds(5), timeout.Token);
        }
    }
    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeout.IsCancellationRequested)
    {
        throw new TimeoutException("No indexed chunk became searchable for the signed-in user within two minutes. " +
            "Check the indexer history, supported files, and the user's SharePoint access.");
    }
}

static async Task VerifyAclConfigurationAsync(SearchIndex index, SearchIndexerClient indexers,
    IReadOnlyDictionary<string, string> resources, Guid app, Guid federation, CancellationToken cancellationToken)
{
    var dataSource = (await indexers.GetDataSourceConnectionAsync(GeneratedResource(resources, "datasource"), cancellationToken)).Value;
    if (!dataSource.IndexerPermissionOptions.Select(value => value.ToString()).ToHashSet().SetEquals(["userIds", "groupIds"]))
        throw new InvalidOperationException("The generated data source is missing the requested user/group permissions.");

    var userField = index.Fields.SingleOrDefault(field => field.PermissionFilter == PermissionFilter.UserIds);
    var groupField = index.Fields.SingleOrDefault(field => field.PermissionFilter == PermissionFilter.GroupIds);
    var sites = index.Fields.Where(field => field.SharepointSiteUrl == true).ToArray();
    if (index.PermissionFilterOption != SearchIndexPermissionFilterOption.Enabled || userField is null ||
        groupField is null || sites.Length == 0 || !index.Fields.Any(field => field.Name == "metadata_spo_item_path"))
        throw new InvalidOperationException("The generated index is missing permission filters or SharePoint source context.");

    var connector = index.SharePointConnectorAppRegistration;
    if (connector is null || connector.ApplicationId != app || connector.FederatedCredentialId != federation)
        throw new InvalidOperationException("The generated connector identity does not match the configured applications.");

    var indexer = (await indexers.GetIndexerAsync(GeneratedResource(resources, "indexer"), cancellationToken)).Value;
    var skillset = (await indexers.GetSkillsetAsync(GeneratedResource(resources, "skillset"), cancellationToken)).Value;
    var paths = indexer.FieldMappings.Where(mapping => mapping.SourceFieldName == "metadata_spo_item_path").ToArray();
    var selectors = skillset.IndexProjection?.Selectors.Where(selector => selector.TargetIndexName == index.Name).ToArray() ?? [];
    var expected = new Dictionary<string, string>
    {
        [userField.Name] = "/document/metadata_user_ids",
        [groupField.Name] = "/document/metadata_group_ids"
    };
    foreach (var site in sites)
        expected[site.Name] = "/document/metadata_spo_site_url";
    foreach (var path in paths)
        expected[path.TargetFieldName] = $"/document/{path.TargetFieldName}";
    if (paths.Length == 0 || selectors.Length == 0 ||
        selectors.Any(selector => expected.Any(pair => !selector.Mappings.Any(mapping => mapping.Name == pair.Key && mapping.Source == pair.Value))))
        throw new InvalidOperationException("Generated chunk projections are missing ACL or SharePoint context mappings.");
}

static async Task RetrieveViaMcpAsync(Uri endpoint, string userToken, string query, bool showContent, CancellationToken cancellationToken)
{
    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    timeout.CancelAfter(TimeSpan.FromMinutes(5));
    var transport = new HttpClientTransport(new HttpClientTransportOptions
    {
        Endpoint = endpoint,
        TransportMode = HttpTransportMode.StreamableHttp,
        AdditionalHeaders = new Dictionary<string, string>
        {
            ["Authorization"] = $"Bearer {userToken}",
            ["x-ms-query-source-authorization"] = userToken
        }
    }, new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }), ownsHttpClient: true);
    await using var client = await McpClient.CreateAsync(transport, cancellationToken: timeout.Token);
    var tools = await client.ListToolsAsync(cancellationToken: timeout.Token);
    var tool = tools.SingleOrDefault(candidate => candidate.Name == "knowledge_base_retrieve");
    if (tool is null || !tool.JsonSchema.TryGetProperty("properties", out var properties) ||
        !properties.TryGetProperty("queries", out _))
        throw new InvalidOperationException("The MCP endpoint did not expose a knowledge_base_retrieve tool with a queries parameter.");
    var result = await client.CallToolAsync(tool.Name, new Dictionary<string, object?> { ["queries"] = new[] { query } },
        cancellationToken: timeout.Token);
    if (result.IsError == true || result.Content.Count == 0 && result.StructuredContent is null)
        throw new InvalidOperationException("MCP retrieval failed or returned no content.");
    Console.WriteLine("MCP retrieval returned content.");
    if (showContent)
        Console.WriteLine(JsonSerializer.Serialize(result));
}

static async Task<string> GetUserTokenAsync(TokenCredential credential, TokenRequestContext scope, Guid tenant,
    CancellationToken cancellationToken)
{
    string token = (await credential.GetTokenAsync(scope, cancellationToken)).Token;
    // This is a sample preflight, not token validation. Search validates the token on each request.
    string payload = token.Split('.')[1].Replace('-', '+').Replace('_', '/');
    using var claims = JsonDocument.Parse(Convert.FromBase64String(payload.PadRight((payload.Length + 3) / 4 * 4, '=')));
    var root = claims.RootElement;
    if (!root.TryGetProperty("scp", out var scopes) || string.IsNullOrWhiteSpace(scopes.GetString()) ||
        !root.TryGetProperty("oid", out var oid) || !Guid.TryParse(oid.GetString(), out _) ||
        (root.TryGetProperty("idtyp", out var type) && type.GetString() == "app") ||
        !root.TryGetProperty("tid", out var tid) || !Guid.TryParse(tid.GetString(), out var actualTenant) || actualTenant != tenant)
        throw new InvalidOperationException("Sign in with az login as a user in AZURE_TENANT_ID. SharePoint ACL retrieval requires a delegated user token.");
    return token;
}

static string GeneratedResource(IReadOnlyDictionary<string, string> resources, string kind) =>
    resources.TryGetValue(kind, out string? name) && !string.IsNullOrEmpty(name)
        ? name : throw new InvalidOperationException($"The knowledge source did not return its generated {kind} name.");

static AzureOpenAIVectorizerParameters ModelParameters(Uri endpoint, string purpose) => new()
{
    ResourceUri = endpoint,
    DeploymentName = Required($"AZURE_FOUNDRY_{purpose}_DEPLOYMENT"),
    ModelName = new AzureOpenAIModelName(Required($"AZURE_FOUNDRY_{purpose}_MODEL"))
};

static string Required(string name)
{
    string? value = Environment.GetEnvironmentVariable(name)?.Trim();
    return string.IsNullOrWhiteSpace(value) || value.Contains('<') || value.Contains('>') || value == "REPLACE_WITH_YOUR_QUERY"
        ? throw new ArgumentException($"Set {name} before running the sample.") : value;
}

static Uri HttpsSetting(string name, string? suffix = null, bool allowPath = false)
{
    if (!Uri.TryCreate(Required(name), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
        !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
        (!allowPath && uri.AbsolutePath != "/") || uri.AbsoluteUri.Contains(';') ||
        (suffix is not null && !uri.Host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)))
        throw new ArgumentException($"{name} must be a valid HTTPS URL for the configured service.");
    return uri;
}
