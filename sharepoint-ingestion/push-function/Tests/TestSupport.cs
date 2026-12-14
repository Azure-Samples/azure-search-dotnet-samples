using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Search.Documents;
using Azure.Storage.Blobs;
using Microsoft.Extensions.Logging.Abstractions;
using SharePointPush;

internal static class Assert
{
    internal static void True(bool value, string message = "Assertion failed.")
    {
        if (!value) throw new Exception(message);
    }

    internal static void Equal<T>(T expected, T actual) =>
        True(EqualityComparer<T>.Default.Equals(expected, actual), $"Expected {expected}; received {actual}.");

    internal static void Throws<T>(Action action) where T : Exception
    {
        try { action(); } catch (T) { return; }
        throw new Exception($"Expected {typeof(T).Name}.");
    }

    internal static async Task ThrowsAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); } catch (T) { return; }
        throw new Exception($"Expected {typeof(T).Name}.");
    }
}

internal sealed class Credential(string token) : TokenCredential
{
    public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
        new(token, DateTimeOffset.UtcNow.AddHours(1));
    public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
        ValueTask.FromResult(GetToken(requestContext, cancellationToken));
}

internal sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request);
    internal static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
}

// A response body that sends headers and then never produces bytes until canceled.
internal sealed class StalledStream : Stream
{
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await Task.Delay(Timeout.Infinite, cancellationToken);
        return 0;
    }
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

internal sealed class Clock : TimeProvider
{
    internal DateTimeOffset Now { get; set; } = DateTimeOffset.FromUnixTimeSeconds(100000);
    public override DateTimeOffset GetUtcNow() => Now;
}

internal sealed class World : IDisposable
{
    internal const string Graph = "https://graph.microsoft.com/v1.0";
    internal const string Site = "https://tenant.sharepoint.com/sites/demo";
    internal const string User = "11111111-1111-1111-1111-111111111111";
    internal const string Group = "22222222-2222-2222-2222-222222222222";
    internal static readonly Settings Settings = new(Guid.Parse(User), Guid.Parse(Group), new(Site),
        new("https://unit.search.windows.net"), "unit-push", new("https://cu.services.ai.azure.com"),
        new("https://model.services.ai.azure.com"), "embedding");
    internal Clock Clock { get; } = new();
    internal List<JsonObject[]> Writes { get; } = [];
    internal List<JsonObject> Searches { get; } = [];
    internal List<string> Calls { get; } = [];
    internal JsonObject[] Libraries { get; set; } = [Drive("d1")];
    internal List<JsonObject> Files { get; } = [];
    internal JsonObject[] Permissions { get; set; } = [Permission("user", User)];
    internal string Markdown { get; set; } = "# Heading\n\nA complete test document.";
    internal List<JsonObject> Existing { get; } = [];
    internal int Enrichments { get; private set; }
    internal int Saves { get; private set; }
    internal int InfoCalls { get; private set; }
    internal JsonNode? Saved { get; set; }
    internal HttpStatusCode MissingBlobStatus { get; set; } = HttpStatusCode.NotFound;
    internal bool FailBlobWrite { get; set; }
    internal bool FailUpload { get; set; }
    internal bool FailEmbedding { get; set; }
    internal bool ChangeETag { get; set; }
    internal bool ChangePermissions { get; set; }
    internal Func<HttpRequestMessage, Task<HttpResponseMessage?>>? Override { get; set; }
    internal HttpClient Http { get; }
    internal SourceApi Api { get; }
    internal SiteSync Sync { get; }
    internal BlobClient Blob { get; }

    internal World()
    {
        Http = new HttpClient(new Handler(SendAsync));
        Api = new(Http, Settings, new Credential("direct"), new Credential("reader"));
        var options = new SearchClientOptions(SearchClientOptions.ServiceVersion.V2026_10_01)
        {
            Transport = new HttpClientTransport(Http),
            Retry = { MaxRetries = 0 }
        };
        Sync = new(Settings, Api, new SearchClient(Settings.SearchEndpoint, Settings.IndexName, new Credential("direct"), options),
            NullLogger.Instance, Clock);
        Blob = new(new Uri("https://host.blob.core.windows.net/unit-push-state/checkpoint.json"),
            new Credential("direct"), new BlobClientOptions { Transport = new HttpClientTransport(Http), Retry = { MaxRetries = 0 } });
    }

    internal Checkpoint Checkpoint(long? last = null, params string[] driveIds) =>
        new(new(Settings.TenantId.ToString(), Site, Settings.SearchEndpoint.AbsoluteUri.TrimEnd('/'), Settings.IndexName),
            (driveIds.Length == 0 ? ["d1"] : driveIds).ToDictionary(id => id, id => $"{Graph}/drives/{id}/root/delta?old=1"),
            last ?? Clock.Now.ToUnixTimeSeconds());

    internal Task RunAsync() => CheckpointStore.RunAsync(Sync, Blob, NullLogger.Instance, CancellationToken.None);
    internal void Save(Checkpoint checkpoint) => Saved = JsonSerializer.SerializeToNode(checkpoint,
        new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower });

    internal static JsonObject Drive(string id) => new() { ["id"] = id, ["webUrl"] = $"{Site}/{id}", ["driveType"] = "documentLibrary" };
    internal static JsonObject File(string id = "f1", long size = 10) => new()
    {
        ["id"] = id, ["name"] = $"{id}.pdf", ["eTag"] = "v1", ["size"] = size, ["file"] = new JsonObject(),
        ["webUrl"] = $"{Site}/d1/{id}.pdf"
    };
    internal static JsonObject Permission(string type, string id) => new()
    {
        ["roles"] = new JsonArray("read"),
        ["grantedToV2"] = new JsonObject { [type] = new JsonObject { [type == "sharePointGroup" ? "principalId" : "id"] = id } }
    };
    internal static JsonObject Delta(string drive = "d1") => new()
    {
        ["value"] = new JsonArray(), ["@odata.deltaLink"] = $"{Graph}/drives/{drive}/root/delta?new=1"
    };
    internal static HttpResponseMessage Collection(IEnumerable<JsonObject> values, string? next = null) =>
        Handler.Json(new Dictionary<string, object?> { ["value"] = values, ["@odata.nextLink"] = next });

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request)
    {
        Calls.Add(request.RequestUri!.AbsoluteUri);
        if (Override is not null && await Override(request) is { } response) return response;
        var uri = request.RequestUri;
        string path = uri.AbsolutePath;
        if (uri.Host == "host.blob.core.windows.net")
        {
            if (request.Method == HttpMethod.Get)
            {
                if (Saved is null)
                {
                    string code = MissingBlobStatus == HttpStatusCode.NotFound ? "BlobNotFound" : "AuthorizationPermissionMismatch";
                    var missing = Handler.Json(new { error = new { code, message = "Fixture error." } }, MissingBlobStatus);
                    missing.Headers.Add("x-ms-error-code", code);
                    return missing;
                }
                return BlobResponse(Saved.ToJsonString(), HttpStatusCode.OK);
            }
            if (FailBlobWrite) return new(HttpStatusCode.Forbidden);
            Saved = JsonNode.Parse(await request.Content!.ReadAsStringAsync());
            Saves++;
            return BlobResponse("", HttpStatusCode.Created);
        }
        if (uri.Host == "unit.search.windows.net")
        {
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync())!.AsObject();
            if (path.EndsWith("/docs/search.post.search"))
            {
                Assert.True(request.Headers.TryGetValues("x-ms-enable-elevated-read", out var elevated) &&
                    elevated.Single() == "true", "The old-key scan must use elevated read.");
                Assert.Equal("id", body["select"]!.GetValue<string>());
                Searches.Add(body);
                return Handler.Json(new { value = Existing.Select(item => new Dictionary<string, object?> { ["@search.score"] = 1.0, ["id"] = item["id"]!.GetValue<string>() }) });
            }
            if (path.EndsWith("/docs/search.index"))
            {
                var batch = body["value"]!.AsArray().Select(node => node!.AsObject()).ToArray();
                Writes.Add(batch);
                int uploadBatch = Writes.Count(write => write[0]["@search.action"]!.GetValue<string>() == "upload");
                return Handler.Json(new { value = batch.Select((item, i) => new
                {
                    key = item["id"]!.GetValue<string>(),
                    status = !(FailUpload && uploadBatch == 2 && i % 2 == 1 && item["@search.action"]!.GetValue<string>() == "upload"),
                    statusCode = FailUpload && uploadBatch == 2 && i % 2 == 1 && item["@search.action"]!.GetValue<string>() == "upload" ? 503 : 200
                }) });
            }
        }
        if (uri.Host == "graph.microsoft.com")
        {
            Assert.Equal("reader", request.Headers.Authorization?.Parameter);
            if (path.StartsWith("/v1.0/sites/tenant.sharepoint.com:")) return Handler.Json(new { id = "site" });
            if (path == "/v1.0/sites/site/drives") return Collection(Libraries);
            if (path.EndsWith("/root/delta")) return Handler.Json(Delta(path.Split('/')[3]));
            if (path.EndsWith("/root/children")) return Collection(Files);
            if (path.EndsWith("/permissions"))
                return Collection(ChangePermissions && InfoCalls > 1 ? [Permission("group", Group)] : Permissions);
            if (path.EndsWith("/content")) return new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
            string id = path.Split('/').Last();
            if (Files.FirstOrDefault(file => file["id"]!.GetValue<string>() == id) is { } found)
            {
                InfoCalls++;
                var info = found.DeepClone().AsObject();
                if (ChangeETag && InfoCalls > 1) info["eTag"] = "v2";
                return Handler.Json(info);
            }
        }
        if (uri.Host == "cu.services.ai.azure.com")
        {
            Assert.Equal("direct", request.Headers.Authorization?.Parameter);
            if (request.Method == HttpMethod.Post)
            {
                Enrichments++;
                var accepted = Handler.Json(new { }, HttpStatusCode.Accepted);
                accepted.Headers.Add("Operation-Location", "https://cu.services.ai.azure.com/operations/1");
                return accepted;
            }
            return Handler.Json(new { status = "succeeded", result = new { contents = new[] { new { markdown = Markdown } } } });
        }
        if (uri.Host == "model.services.ai.azure.com")
        {
            if (FailEmbedding) return new(HttpStatusCode.ServiceUnavailable);
            var input = JsonNode.Parse(await request.Content!.ReadAsStringAsync())!["input"]!.AsArray();
            return Handler.Json(new { data = input.Select((_, i) => new { index = i, embedding = new float[1536] }) });
        }
        throw new Exception($"Unexpected fixture request: {request.Method} {uri}");
    }

    private static HttpResponseMessage BlobResponse(string body, HttpStatusCode status)
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent(body) };
        response.Headers.Add("ETag", "\"fixture\"");
        response.Headers.Add("x-ms-blob-type", "BlockBlob");
        response.Content.Headers.LastModified = DateTimeOffset.UtcNow;
        return response;
    }

    public void Dispose() => Http.Dispose();
}
