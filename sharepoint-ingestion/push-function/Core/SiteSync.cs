using System.Text.Json;
using Azure;
using Azure.Search.Documents;
using Azure.Search.Documents.Models;
using Azure.Storage.Blobs;
using Microsoft.Extensions.Logging;

namespace SharePointPush;

public sealed record CheckpointScope(
    [property: System.Text.Json.Serialization.JsonRequired] string Tenant,
    [property: System.Text.Json.Serialization.JsonRequired] string Site,
    [property: System.Text.Json.Serialization.JsonRequired] string Search,
    [property: System.Text.Json.Serialization.JsonRequired] string Index);
public sealed record Checkpoint(
    [property: System.Text.Json.Serialization.JsonRequired] CheckpointScope Scope,
    [property: System.Text.Json.Serialization.JsonRequired] Dictionary<string, string> DeltaLinks,
    [property: System.Text.Json.Serialization.JsonRequired] long LastFullRefresh);

public sealed class SiteSync(Settings settings, SourceApi api, SearchClient search, ILogger logger, TimeProvider? clock = null)
{
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private const long PermissionsRefreshSeconds = 12 * 60 * 60;

    public async Task<Checkpoint> CheckAsync(Checkpoint? checkpoint, CancellationToken ct)
    {
        var scope = new CheckpointScope(settings.TenantId.ToString(), settings.Site.AbsoluteUri.TrimEnd('/'),
            settings.SearchEndpoint.AbsoluteUri.TrimEnd('/'), settings.IndexName);
        if (checkpoint is not null && (checkpoint.Scope != scope || checkpoint.DeltaLinks is null ||
            checkpoint.LastFullRefresh < 0 || checkpoint.LastFullRefresh > time.GetUtcNow().ToUnixTimeSeconds() ||
            checkpoint.DeltaLinks.Any(pair => string.IsNullOrEmpty(pair.Key) || string.IsNullOrEmpty(pair.Value))))
            throw new InvalidOperationException("Checkpoint is invalid or belongs to a different site/index. Review it before resetting.");
        if (checkpoint is not null)
            foreach (string cursor in checkpoint.DeltaLinks.Values) SourceApi.GraphUrl(cursor);

        var previous = checkpoint?.DeltaLinks ?? [];
        var links = new Dictionary<string, string>(StringComparer.Ordinal);
        bool changed = false;
        foreach (var drive in await api.DrivesAsync(ct))
        {
            string id = drive["id"]!.GetValue<string>();
            var delta = await api.DeltaAsync(id, previous.GetValueOrDefault(id), ct);
            links.Add(id, delta.Cursor);
            changed |= delta.Changed;
        }
        changed |= !links.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(previous.Keys);
        long lastRefresh = checkpoint?.LastFullRefresh ?? 0;
        if (changed || checkpoint is null || time.GetUtcNow().ToUnixTimeSeconds() - lastRefresh >= PermissionsRefreshSeconds)
        {
            await RefreshAsync(ct);
            lastRefresh = time.GetUtcNow().ToUnixTimeSeconds();
        }
        else logger.LogInformation("No content changes detected; the periodic permissions refresh isn't due.");
        // Capture delta cursors before ingestion so concurrent source changes are checked next time.
        return new(scope, links, lastRefresh);
    }

    public async Task RefreshAsync(CancellationToken ct)
    {
        var options = new SearchOptions { Select = { "id" } };
        var old = await search.SearchAsync<SearchDocument>("*", querySourceAuthorization: null,
            enableElevatedRead: true, options: options, cancellationToken: ct);
        var keys = new List<SearchDocument>();
        await foreach (var document in old.Value.GetResultsAsync().WithCancellation(ct))
            keys.Add(new() { ["id"] = document.Document["id"] });
        await WriteAsync(keys, delete: true, ct);

        int files = 0, chunks = 0, failures = 0;
        var skipped = new SortedDictionary<string, int>(StringComparer.Ordinal);
        await foreach (var file in api.FilesAsync(ct))
        {
            if (file.ETag.Length == 0) { Skip("remote item, package, or non-file", file.Key); continue; }
            if (!DocumentRules.Extensions.Contains(Path.GetExtension(file.Path))) { Skip("unsupported file type", file.Key); continue; }
            try
            {
                chunks += await PublishAsync(file, ct);
                files++;
            }
            catch (SkippedFileException e) { Skip(e.Message, file.Key); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                failures++;
                logger.LogError("Document {DocumentKey} timed out.", file.Key);
            }
            catch (Exception e) when (e is InvalidOperationException or ArgumentException or JsonException or RequestFailedException
                or HttpRequestException or IOException or TimeoutException or Azure.Identity.AuthenticationFailedException)
            {
                failures++;
                // SDK and HTTP exception messages can contain source URLs; log only their types.
                logger.LogError("Document {DocumentKey} failed ({FailureType}, HTTP {StatusCode}).", file.Key, e.GetType().Name,
                    e is SourceRequestException source ? source.StatusCode : e is RequestFailedException azure ? azure.Status : null);
            }
        }
        logger.LogInformation("Site refresh: {Files} files, {Chunks} chunks, {Skipped} skipped files, {Failed} failed files.",
            files, chunks, skipped.Values.Sum(), failures);
        foreach (var (reason, count) in skipped) logger.LogInformation("Skipped {Count} files: {Reason}.", count, reason);
        if (failures > 0) throw new InvalidOperationException($"Site refresh incomplete: {failures} files failed; checkpoint was not saved.");

        void Skip(string reason, string key)
        {
            skipped[reason] = skipped.GetValueOrDefault(reason) + 1;
            logger.LogWarning("Skipped document {DocumentKey}: {Reason}.", key, reason);
        }
    }

    private async Task<int> PublishAsync(SourceFile file, CancellationToken ct)
    {
        var (item, grants) = await api.FileInfoAsync(file, ct);
        byte[] content = await api.DownloadAsync(file, ct);
        var chunks = DocumentRules.Chunks(await api.ExtractAsync(content, ct));
        float[][] vectors = await api.EmbedAsync(chunks, ct);
        var latest = await api.FileInfoAsync(file, ct);
        if (!grants.Users.SequenceEqual(latest.Grants.Users) || !grants.Groups.SequenceEqual(latest.Grants.Groups))
            throw new InvalidOperationException("A file's grants changed during processing; retry after changes settle.");
        var documents = chunks.Select((chunk, i) => new SearchDocument
        {
            ["id"] = $"{file.Key}-{i}",
            ["title"] = item["name"]!.GetValue<string>(),
            ["content"] = chunk,
            ["content_vector"] = vectors[i],
            ["document_url"] = item["webUrl"]!.GetValue<string>(),
            ["metadata_spo_item_path"] = file.Path,
            ["sharepoint_site_url"] = settings.Site.AbsoluteUri.TrimEnd('/'),
            ["user_ids"] = grants.Users,
            ["group_ids"] = grants.Groups
        }).ToArray();
        bool published = false;
        try
        {
            await WriteAsync(documents, delete: false, ct);
            published = true;
        }
        finally
        {
            if (!published)
            {
                // Partial uploads must not leave a file published after a failed batch.
                using var rollback = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                try { await WriteAsync(documents.Select(document => new SearchDocument { ["id"] = document["id"] }), delete: true, rollback.Token); }
                catch (Exception cleanupError) when (cleanupError is RequestFailedException or HttpRequestException or InvalidOperationException
                    or OperationCanceledException or JsonException or IOException or Azure.Identity.AuthenticationFailedException)
                {
                    logger.LogError("Rollback failed for document {DocumentKey} ({FailureType}); inspect the dedicated index.", file.Key, cleanupError.GetType().Name);
                    throw new InvalidOperationException("Upload and rollback failed; checkpoint was not saved.");
                }
            }
        }
        logger.LogInformation("Document {DocumentKey} uploaded {Count} chunks.", file.Key, documents.Length);
        return documents.Length;
    }

    private async Task WriteAsync(IEnumerable<SearchDocument> documents, bool delete, CancellationToken ct)
    {
        foreach (var batch in documents.Chunk(Settings.BatchSize))
        {
            var result = delete
                ? await search.DeleteDocumentsAsync(batch, cancellationToken: ct)
                : await search.UploadDocumentsAsync(batch, cancellationToken: ct);
            if (result.Value.Results.Count != batch.Length || result.Value.Results.Any(item => !item.Succeeded))
                throw new InvalidOperationException("A Search write failed. The batch was not treated as successful.");
        }
    }
}

public static class CheckpointStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
    };

    public static async Task RunAsync(SiteSync sync, BlobClient blob, ILogger logger, CancellationToken ct)
    {
        Checkpoint? previous;
        try
        {
            var download = await blob.DownloadContentAsync(ct);
            previous = download.Value.Content.ToObjectFromJson<Checkpoint>(JsonOptions)
                ?? throw new InvalidOperationException("Checkpoint must be a JSON object.");
        }
        catch (RequestFailedException e) when (e.Status == 404 && e.ErrorCode == "BlobNotFound")
        {
            previous = null;
            logger.LogInformation("No checkpoint found; the first check will refresh the site.");
        }
        var next = await sync.CheckAsync(previous, ct);
        await blob.UploadAsync(BinaryData.FromObjectAsJson(next, JsonOptions), overwrite: true, cancellationToken: ct);
        logger.LogInformation("Site check completed; checkpoint saved.");
    }
}
