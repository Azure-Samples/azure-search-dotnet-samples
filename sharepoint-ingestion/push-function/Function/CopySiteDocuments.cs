using System.Text.RegularExpressions;
using Azure.Identity;
using Azure.Search.Documents;
using Azure.Storage.Blobs;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;

namespace SharePointPush;

public sealed class CopySiteDocuments(ILogger<CopySiteDocuments> logger)
{
    [Function("copy_site_documents")]
    public async Task RunAsync(
        [TimerTrigger("%SHAREPOINT_INGESTION_SCHEDULE%", RunOnStartup = false, UseMonitor = true)] TimerInfo timer,
        CancellationToken cancellationToken)
    {
        try
        {
            var settings = Settings.FromEnvironment();
            string account = Settings.Required("AzureWebJobsStorage__accountName");
            if (!Regex.IsMatch(account, @"\A[a-z0-9]{3,24}\z"))
                throw new ArgumentException("Configure the identity-based host-storage account name.");
            var identity = new ManagedIdentityCredential(
                ManagedIdentityId.FromUserAssignedClientId(Settings.GuidSetting("FUNCTION_MANAGED_IDENTITY_CLIENT_ID").ToString()));
            var reader = new ClientAssertionCredential(settings.TenantId.ToString(), settings.ApplicationId.ToString(),
                async ct => (await identity.GetTokenAsync(new(["api://AzureADTokenExchange/.default"]), ct)).Token);
            using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(60) };
            var api = new SourceApi(http, settings, identity, reader);
            var search = new SearchClient(settings.SearchEndpoint, settings.IndexName, identity,
                new SearchClientOptions(SearchClientOptions.ServiceVersion.V2026_10_01));
            var storage = new BlobServiceClient(new Uri($"https://{account}.blob.core.windows.net"), identity);
            var container = storage.GetBlobContainerClient($"{settings.Prefix}-state");
            await container.CreateIfNotExistsAsync(cancellationToken: cancellationToken);
            await CheckpointStore.RunAsync(new SiteSync(settings, api, search, logger),
                container.GetBlobClient("checkpoint.json"), logger, cancellationToken);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogError("Site check failed ({FailureType}); checkpoint completion wasn't confirmed. Review identity, source, and enrichment configuration.", e.GetType().Name);
            // Don't let the host log exception details containing preauthenticated URLs or opaque cursors.
            throw new InvalidOperationException($"SharePoint site check failed ({e.GetType().Name}).");
        }
    }
}
