using System.Text.Json;
using Azure;
using Azure.Core;
using Azure.Identity;
using Azure.Search.Documents;
using Azure.Search.Documents.Indexes;
using Azure.Search.Documents.KnowledgeBases;
using Azure.Search.Documents.KnowledgeBases.Models;
using dotenv.net;
using SharePointPush;

if (args.Length == 0 || args[0] is not ("setup" or "query" or "cleanup") ||
    (args[0] == "cleanup" ? args.Length != 2 || args[1] != "--yes" : args.Length != 1))
{
    Console.Error.WriteLine("Usage: dotnet run --project Cli -- setup | query | cleanup --yes");
    return 2;
}
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
try
{
    DotEnv.Load(options: new DotEnvOptions(overwriteExistingVars: false));
    var settings = Settings.FromEnvironment();
    string? subscription = Environment.GetEnvironmentVariable("AZURE_SUBSCRIPTION_ID")?.Trim();
    var credential = new AzureCliCredential(string.IsNullOrEmpty(subscription)
        ? new AzureCliCredentialOptions { TenantId = settings.TenantId.ToString() }
        : new AzureCliCredentialOptions { Subscription = Settings.GuidSetting("AZURE_SUBSCRIPTION_ID").ToString() });
    var options = new SearchClientOptions(SearchClientOptions.ServiceVersion.V2026_10_01);
    var indexes = new SearchIndexClient(settings.SearchEndpoint, credential, options);
    string ks = $"{settings.Prefix}-ks", kb = $"{settings.Prefix}-kb";
    if (args[0] == "setup")
    {
        var index = Definitions.Index(settings);
        var source = Definitions.Source(settings);
        var knowledgeBase = Definitions.Base(settings);
        var created = new Stack<(string Name, Func<CancellationToken, Task<Response>> Delete)>();
        try
        {
            await indexes.CreateIndexAsync(index, stop.Token);
            created.Push((index.Name, ct => indexes.DeleteIndexAsync(index.Name, cancellationToken: ct)));
            await indexes.CreateKnowledgeSourceAsync(source, stop.Token);
            created.Push((ks, ct => indexes.DeleteKnowledgeSourceAsync(ks, cancellationToken: ct)));
            await indexes.CreateKnowledgeBaseAsync(knowledgeBase, stop.Token);
            created.Push((kb, ct => indexes.DeleteKnowledgeBaseAsync(kb, cancellationToken: ct)));
            Console.WriteLine("Created the dedicated index, knowledge source, and knowledge base. Deploy the timer Function to ingest.");
        }
        catch
        {
            foreach (var (name, delete) in created)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                try { await delete(timeout.Token); Console.WriteLine($"Rolled back {name}."); }
                catch (Exception e) when (e is RequestFailedException or AuthenticationFailedException or OperationCanceledException)
                {
                    Console.Error.WriteLine($"Rollback failed for {name} ({e.GetType().Name}); delete it manually.");
                }
            }
            throw;
        }
    }
    else if (args[0] == "cleanup")
    {
        int failures = 0;
        foreach (var (name, delete) in new (string, Func<CancellationToken, Task<Response>>)[]
        {
            (kb, ct => indexes.DeleteKnowledgeBaseAsync(kb, cancellationToken: ct)),
            (ks, ct => indexes.DeleteKnowledgeSourceAsync(ks, cancellationToken: ct)),
            (settings.IndexName, ct => indexes.DeleteIndexAsync(settings.IndexName, cancellationToken: ct))
        })
        {
            try { await delete(stop.Token); Console.WriteLine($"Deleted {name}."); }
            catch (RequestFailedException e) when (e.Status == 404) { Console.WriteLine($"{name} is already absent."); }
            catch (RequestFailedException e) { failures++; Console.Error.WriteLine($"Could not delete {name}: HTTP {e.Status}."); }
        }
        Console.WriteLine("Function hosting, timer settings, identities, role grants, and checkpoint storage are not deleted.");
        return failures == 0 ? 0 : 1;
    }
    else
    {
        string token = (await credential.GetTokenAsync(new TokenRequestContext(["https://search.azure.com/.default"]), stop.Token)).Token;
        string payload = token.Split('.')[1].Replace('-', '+').Replace('_', '/');
        using var claims = JsonDocument.Parse(Convert.FromBase64String(payload.PadRight((payload.Length + 3) / 4 * 4, '=')));
        if (!claims.RootElement.TryGetProperty("scp", out var scope) || string.IsNullOrWhiteSpace(scope.GetString()) ||
            claims.RootElement.GetProperty("tid").GetString() != settings.TenantId.ToString())
            throw new InvalidOperationException("Sign in as a delegated user in the configured tenant for the retrieval test.");
        var request = new KnowledgeBaseRetrievalRequest
        {
            IncludeActivity = true,
            Messages = { new KnowledgeBaseMessage([new KnowledgeBaseMessageTextContent(Settings.Required("QUERY"))]) { Role = "user" } },
            KnowledgeSourceParams =
            {
                new SearchIndexKnowledgeSourceParams(ks)
                {
                    IncludeReferences = true, IncludeReferenceSourceData = true, AlwaysQuerySource = true, FailOnError = true
                }
            }
        };
        var client = new KnowledgeBaseRetrievalClient(settings.SearchEndpoint, kb, credential, options);
        var result = (await client.RetrieveAsync(request, token, stop.Token)).Value;
        if (result.Activity.Any(activity => activity.Error is not null))
            throw new InvalidOperationException("Retrieval reported an activity error.");
        foreach (var _ in result.Activity.Where(activity => activity.Warning is not null))
            Console.WriteLine("Retrieval reported a warning; review Search diagnostics.");
        string answer = string.Join(Environment.NewLine, result.Response.SelectMany(message => message.Content)
            .OfType<KnowledgeBaseMessageTextContent>().Select(part => part.Text));
        if (string.IsNullOrWhiteSpace(answer) || !result.References.Any(reference =>
            answer.Contains($"[ref_id:{reference.Id}]", StringComparison.Ordinal)))
            throw new InvalidOperationException("No cited answer. Check ingestion, permissions, policy access, and QUERY.");
        Console.WriteLine(answer);
        foreach (var reference in result.References)
        {
            var sourceData = new[] { "title", "document_url" }.Where(reference.SourceData.ContainsKey)
                .ToDictionary(field => field, field => reference.SourceData[field].ToObjectFromJson<JsonElement>());
            Console.WriteLine(JsonSerializer.Serialize(new { reference.Id, SourceData = sourceData }));
        }
    }
    return 0;
}
catch (Exception e) when (e is RequestFailedException or AuthenticationFailedException or ArgumentException or
    InvalidOperationException or OperationCanceledException or JsonException or FormatException or IOException)
{
    Console.Error.WriteLine(e is RequestFailedException request ? $"Search request failed: HTTP {request.Status} ({request.ErrorCode})." :
        e is ArgumentException or InvalidOperationException ? e.Message : $"Command failed ({e.GetType().Name}).");
    return 1;
}
