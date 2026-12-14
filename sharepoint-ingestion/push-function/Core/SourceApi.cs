using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Azure.Core;

namespace SharePointPush;

public sealed record SourceFile(string ItemUrl, string Path, string ETag)
{
    public string Key => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ItemUrl))).ToLowerInvariant();
}

public sealed class SourceApi(HttpClient http, Settings settings, TokenCredential identity, TokenCredential reader)
{
    private const string Graph = "https://graph.microsoft.com/v1.0";
    private const string GraphScope = "https://graph.microsoft.com/.default";
    private const string AiScope = "https://cognitiveservices.azure.com/.default";

    // HttpClient.Timeout stops at response headers for streamed bodies, so downloads get their own end-to-end deadline.
    public TimeSpan DownloadTimeout { get; init; } = TimeSpan.FromMinutes(10);

    public async Task<JsonObject[]> DrivesAsync(CancellationToken ct)
    {
        string address = settings.Site.Host + (settings.Site.AbsolutePath == "/" ? "" : ":" + settings.Site.AbsolutePath.TrimEnd('/'));
        var site = await GetAsync($"{Graph}/sites/{address}?$select=id", reader, GraphScope, ct);
        var drives = await CollectionAsync($"{Graph}/sites/{Escape(Text(site, "id"))}/drives?$select=id,webUrl,driveType,system", ct);
        foreach (var drive in drives)
        {
            var url = new Uri(Text(drive, "webUrl"));
            if (Text(drive, "driveType") != "documentLibrary" || url.Scheme != "https" ||
                url.Host != settings.Site.Host || !Uri.UnescapeDataString(url.AbsolutePath).StartsWith(
                    Uri.UnescapeDataString(settings.Site.AbsolutePath).TrimEnd('/') + "/", StringComparison.Ordinal))
                throw new InvalidOperationException("A document library is outside the configured SharePoint site.");
        }
        return drives;
    }

    public async Task<(string Cursor, bool Changed)> DeltaAsync(string drive, string? previous, CancellationToken ct)
    {
        string first = $"{Graph}/drives/{Escape(drive)}/root/delta";
        string url = previous ?? first;
        bool changed = previous is null;
        bool restarted = false;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            GraphUrl(url);
            if (!visited.Add(url)) throw new InvalidOperationException("Graph returned a repeated delta page.");
            using var response = await SendAsync(HttpMethod.Get, new(url), reader, GraphScope, ct, allowGone: true);
            if (response.StatusCode == HttpStatusCode.Gone)
            {
                if (previous is null || restarted) throw new InvalidOperationException("Graph couldn't establish a fresh delta cursor.");
                url = first;
                restarted = changed = true;
                visited.Clear();
                continue;
            }
            var page = await ObjectAsync(response, ct);
            var values = Array(page, "value");
            changed |= values.Count > 0;
            string? next = page["@odata.nextLink"]?.GetValue<string>();
            string? cursor = page["@odata.deltaLink"]?.GetValue<string>();
            if (!string.IsNullOrEmpty(next) && cursor is null) url = next;
            else if (!string.IsNullOrEmpty(cursor) && next is null)
            {
                GraphUrl(cursor);
                return (cursor, changed);
            }
            else throw new InvalidOperationException("A delta page must have either a continuation or a final cursor.");
        }
    }

    public async IAsyncEnumerable<SourceFile> FilesAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var drive in await DrivesAsync(ct))
        {
            string driveUrl = $"{Graph}/drives/{Escape(Text(drive, "id"))}";
            var folders = new Stack<(string Url, string Path)>();
            folders.Push(($"{driveUrl}/root/children", Uri.UnescapeDataString(new Uri(Text(drive, "webUrl")).AbsolutePath).TrimEnd('/')));
            while (folders.TryPop(out var folder))
            {
                foreach (var item in await CollectionAsync($"{folder.Url}?$select=id,name,eTag,file,folder,remoteItem,package", ct))
                {
                    string url = $"{driveUrl}/items/{Escape(Text(item, "id"))}";
                    string path = $"{folder.Path}/{Text(item, "name")}";
                    if (item["remoteItem"] is not null || item["package"] is not null)
                        yield return new(url, path, "");
                    else if (item["folder"] is not null) folders.Push(($"{url}/children", path));
                    else if (item["file"] is not null) yield return new(url, path, Text(item, "eTag"));
                    else yield return new(url, path, "");
                }
            }
        }
    }

    public async Task<(JsonObject Item, DocumentRules.Grants Grants)> FileInfoAsync(SourceFile file, CancellationToken ct)
    {
        var item = await GetAsync($"{file.ItemUrl}?$select=id,name,size,webUrl,eTag,file", reader, GraphScope, ct);
        long size = item["size"]?.GetValue<long>() ?? -1;
        if (item["file"] is null || size <= 0 || size > Settings.MaxFileBytes)
            throw new SkippedFileException("empty or larger than 200 MiB");
        if (Text(item, "eTag") != file.ETag) throw new InvalidOperationException("A file changed after enumeration; retry after changes settle.");
        var grants = DocumentRules.PermissionIds(await CollectionAsync($"{file.ItemUrl}/permissions", ct),
            settings.Site.AbsoluteUri.TrimEnd('/'));
        return (item, grants);
    }

    public async Task<byte[]> DownloadAsync(SourceFile file, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(DownloadTimeout);
        var ct = deadline.Token;
        using var response = await SendAsync(HttpMethod.Get, new($"{file.ItemUrl}/content"), reader, GraphScope, ct,
            allowRedirect: true, stream: true);
        if (response.StatusCode != HttpStatusCode.Found) return await ReadLimitedAsync(response, ct);
        var target = response.Headers.Location;
        if (target is null || !target.IsAbsoluteUri || target.Scheme != "https" || !target.IsDefaultPort ||
            target.UserInfo.Length != 0 || !target.Host.EndsWith(".sharepoint.com", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The file download redirected outside the supported SharePoint host.");
        // The URL is preauthenticated. Never forward the Graph bearer token.
        using var download = await http.GetAsync(target, HttpCompletionOption.ResponseHeadersRead, ct);
        if (download.StatusCode != HttpStatusCode.OK) throw HttpFailure(download.StatusCode);
        return await ReadLimitedAsync(download, ct);
    }

    private static async Task<byte[]> ReadLimitedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength > Settings.MaxFileBytes)
            throw new InvalidOperationException("Downloaded file exceeds 200 MiB.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var output = new MemoryStream();
        byte[] buffer = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) > 0)
        {
            if (output.Length + read > Settings.MaxFileBytes) throw new InvalidOperationException("Downloaded file exceeds 200 MiB.");
            output.Write(buffer, 0, read);
        }
        if (output.Length == 0) throw new InvalidOperationException("Downloaded file is empty.");
        return output.ToArray();
    }

    public async Task<string> ExtractAsync(byte[] bytes, CancellationToken ct)
    {
        using var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new("application/octet-stream");
        using var response = await SendAsync(HttpMethod.Post,
            new(settings.ExtractionEndpoint, "/contentunderstanding/analyzers/prebuilt-layout:analyzeBinary?api-version=2025-11-01"),
            identity, AiScope, ct, content);
        if (!response.Headers.TryGetValues("Operation-Location", out var locations) ||
            !Uri.TryCreate(locations.Single(), UriKind.Absolute, out var operation) || operation.Scheme != "https" ||
            operation.Authority != settings.ExtractionEndpoint.Authority || operation.UserInfo.Length != 0)
            throw new InvalidOperationException("Content Understanding returned an unexpected polling origin.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(30));
        while (true)
        {
            var result = await GetAsync(operation.AbsoluteUri, identity, AiScope, deadline.Token);
            string status = Text(result, "status").ToLowerInvariant();
            if (status == "succeeded")
            {
                var data = result["result"] as JsonObject ?? throw new InvalidOperationException("Missing extraction result.");
                if (data["warnings"] is JsonArray warnings && warnings.Count > 0)
                    throw new SkippedFileException("Content Understanding reported warnings");
                string text = string.Join("\n\n", Array(data, "contents").Select(part => Text((JsonObject)part!, "markdown")));
                if (string.IsNullOrWhiteSpace(text)) throw new SkippedFileException("no extractable text");
                return text;
            }
            if (status is "failed" or "canceled") throw new InvalidOperationException("Content Understanding analysis did not succeed.");
            await Task.Delay(TimeSpan.FromSeconds(3), deadline.Token);
        }
    }

    public async Task<float[][]> EmbedAsync(IReadOnlyList<string> chunks, CancellationToken ct)
    {
        var vectors = new List<float[]>();
        foreach (var batch in chunks.Chunk(Settings.BatchSize))
        {
            using var content = JsonContent.Create(new { input = batch, dimensions = 1536 });
            using var response = await SendAsync(HttpMethod.Post,
                new(settings.ModelEndpoint, $"/openai/deployments/{Escape(settings.EmbeddingDeployment)}/embeddings?api-version=2024-10-21"),
                identity, AiScope, ct, content);
            var data = Array(await ObjectAsync(response, ct), "data").Select(item => (JsonObject)item!)
                .OrderBy(item => item["index"]!.GetValue<int>()).ToArray();
            if (data.Length != batch.Length || data.Where((item, i) => item["index"]?.GetValue<int>() != i ||
                (item["embedding"] as JsonArray)?.Count != 1536).Any())
                throw new InvalidOperationException("Embedding response does not match the chunk count or dimensions.");
            vectors.AddRange(data.Select(item => Array(item, "embedding").Select(value => value!.GetValue<float>()).ToArray()));
        }
        return vectors.ToArray();
    }

    private async Task<JsonObject[]> CollectionAsync(string url, CancellationToken ct)
    {
        var values = new List<JsonObject>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        while (!string.IsNullOrEmpty(url))
        {
            GraphUrl(url);
            if (!visited.Add(url)) throw new InvalidOperationException("Graph returned a repeated collection page.");
            var page = await GetAsync(url, reader, GraphScope, ct);
            values.AddRange(Array(page, "value").Select(value => value as JsonObject ??
                throw new InvalidOperationException("Expected a complete API collection.")));
            url = page["@odata.nextLink"]?.GetValue<string>() ?? "";
        }
        return values.ToArray();
    }

    private async Task<JsonObject> GetAsync(string url, TokenCredential credential, string scope, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, new(url), credential, scope, ct);
        return await ObjectAsync(response, ct);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, Uri url, TokenCredential credential,
        string scope, CancellationToken ct, HttpContent? content = null, bool allowRedirect = false, bool allowGone = false,
        bool stream = false)
    {
        using var request = new HttpRequestMessage(method, url) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",
            (await credential.GetTokenAsync(new TokenRequestContext([scope]), ct)).Token);
        // JSON bodies are buffered inside the send so HttpClient.Timeout covers the whole response.
        var response = await http.SendAsync(request,
            stream ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead, ct);
        if (!response.IsSuccessStatusCode && !(allowRedirect && response.StatusCode == HttpStatusCode.Found) &&
            !(allowGone && response.StatusCode == HttpStatusCode.Gone))
        {
            var status = response.StatusCode;
            response.Dispose();
            throw HttpFailure(status);
        }
        return response;
    }

    public static void GraphUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https" || !uri.IsDefaultPort ||
            uri.UserInfo.Length > 0 || uri.Host != "graph.microsoft.com")
            throw new InvalidOperationException("Graph returned an unexpected continuation origin.");
    }

    private static SourceRequestException HttpFailure(HttpStatusCode status) => new((int)status);
    private static async Task<JsonObject> ObjectAsync(HttpResponseMessage response, CancellationToken ct) =>
        await response.Content.ReadFromJsonAsync<JsonObject>(ct) ?? throw new InvalidOperationException("Expected a JSON object.");
    private static JsonArray Array(JsonObject obj, string name) =>
        obj[name] as JsonArray ?? throw new InvalidOperationException($"Expected an array for {name}.");
    private static string Text(JsonObject obj, string name) =>
        obj[name]?.GetValue<string>() ?? throw new InvalidOperationException($"Missing {name}.");
    private static string Escape(string value) => Uri.EscapeDataString(value);
}
