using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Azure;
using SharePointPush;

var tests = new (string Name, Func<Task> Run)[]
{
    ("Exact ACL mapping and fail-closed principals", Permissions),
    ("Token limit, headings, and Unicode text preservation", Chunking),
    ("All library, folder, and permission pages", Pagination),
    ("Delta traverses empty pages and rejects malformed/foreign cursors", Delta),
    ("Expired delta cursor forces a fresh refresh", ExpiredCursor),
    ("Unchanged site skips enrichment and Search writes", Unchanged),
    ("Permission refresh starts at exactly twelve hours", PermissionRefresh),
    ("Added and removed libraries rebuild the index", LibraryChanges),
    ("Delta changes rebuild the index", ContentChange),
    ("Initial refresh deletes stale keys and batches 130 chunks", FullRefresh),
    ("Partial upload rolls back every prepared chunk", Rollback),
    ("Failed files retain checkpoint and don't stop remaining enumeration", FailedRefresh),
    ("ETag and permission changes prevent publishing", SourceChanges),
    ("Permanent skips permit checkpoint advancement", PermanentSkip),
    ("200 MiB metadata boundary is inclusive", SizeLimit),
    ("Preauthenticated redirects never carry Graph credentials", Download),
    ("Stalled JSON and download bodies hit a finite deadline", StalledBodies),
    ("Embedding response indices and dimensions are validated", Embeddings),
    ("Content Understanding warnings and polling origin are checked", Extraction),
    ("Malformed and cross-scope checkpoints fail before writes", InvalidCheckpoint),
    ("Blob read and write errors are not treated as missing state", BlobFailures),
    ("Caller cancellation preserves the checkpoint", Cancellation)
};
int failed = 0;
foreach (var (name, run) in tests)
{
    try { await run(); Console.WriteLine($"PASS {name}"); }
    catch (Exception e) { failed++; Console.Error.WriteLine($"FAIL {name}: {e}"); }
}
Console.WriteLine($"{tests.Length - failed}/{tests.Length} offline tests passed.");
return failed == 0 ? 0 : 1;

static Task Permissions()
{
    var inherited = World.Permission("group", World.Group);
    inherited["inheritedFrom"] = new JsonObject { ["id"] = "parent" };
    var grants = DocumentRules.PermissionIds(
        [World.Permission("user", World.User), inherited, World.Permission("sharePointGroup", "9"),
         World.Permission("siteGroup", "10"), World.Permission("user", World.User)], World.Site);
    Assert.True(grants.Users.SequenceEqual([World.User]));
    Assert.True(grants.Groups.ToHashSet().SetEquals([World.Group, $"spg:{World.Site}:9", $"spg:{World.Site}:10"]));
    var valid = World.Permission("user", World.User);
    valid["expirationDateTime"] = "0001-01-01T00:00:00Z";
    DocumentRules.PermissionIds([valid], World.Site);
    var invalid = new List<JsonObject>
    {
        World.Permission("siteUser", "23"), World.Permission("user", "someone@example.com"),
        World.Permission("application", World.User), World.Permission("device", World.User),
        World.Permission("sharePointGroup", "0"), World.Permission("siteGroup", "-1")
    };
    foreach (string field in new[] { "link", "invitation" })
    {
        var permission = valid.DeepClone().AsObject();
        permission[field] = new JsonObject();
        invalid.Add(permission);
    }
    var expiry = valid.DeepClone().AsObject(); expiry["expirationDateTime"] = "2099-01-01T00:00:00Z"; invalid.Add(expiry);
    var role = valid.DeepClone().AsObject(); role["roles"] = new JsonArray("manage"); invalid.Add(role);
    var absent = valid.DeepClone().AsObject(); absent.Remove("grantedToV2"); invalid.Add(absent);
    var numeric = World.Permission("user", World.User); numeric["grantedToV2"]!["user"]!["id"] = 9; invalid.Add(numeric);
    foreach (var permission in invalid)
        Assert.Throws<SkippedFileException>(() => DocumentRules.PermissionIds([valid, permission], World.Site));
    Assert.Throws<SkippedFileException>(() => DocumentRules.PermissionIds([], World.Site));
    Assert.Throws<SkippedFileException>(() => DocumentRules.PermissionIds(
        Enumerable.Range(1, 1001).Select(i => World.Permission("user", $"00000000-0000-0000-0000-{i:000000000000}")), World.Site));
    return Task.CompletedTask;
}

static Task Chunking()
{
    string paragraph = string.Concat(Enumerable.Repeat("Unicode \U0001f600 \u65e5\u672c\u8a9e x=y; ", 700)).Trim();
    var chunks = DocumentRules.Chunks(paragraph);
    Assert.True(chunks.Count > 1);
    Assert.Equal(paragraph, string.Concat(chunks));
    Assert.True(chunks.All(chunk => DocumentRules.TokenCount(chunk) <= 500 && chunk.Length > 0));
    Assert.True(chunks.All(chunk => !char.IsLowSurrogate(chunk[0]) && !char.IsHighSurrogate(chunk[^1])));
    Assert.True(DocumentRules.Chunks("# First\n\nParagraph\n\n# Second\n\nNext").SequenceEqual(["# First\n\nParagraph", "# Second\n\nNext"]));
    Assert.Throws<SkippedFileException>(() => DocumentRules.Chunks(" \n "));
    return Task.CompletedTask;
}

static async Task Pagination()
{
    using var world = new World();
    world.Override = request =>
    {
        string path = request.RequestUri!.AbsolutePath, query = request.RequestUri.Query;
        HttpResponseMessage? response = null;
        if (path == "/v1.0/sites/site/drives")
            response = query.Contains("page=2") ? World.Collection([World.Drive("d2")]) :
                World.Collection([World.Drive("d1")], $"{World.Graph}/sites/site/drives?page=2");
        else if (path.EndsWith("/root/children"))
        {
            if (query.Contains("page=2")) response = World.Collection([World.File("nested")]);
            else response = World.Collection([new JsonObject { ["id"] = "folder", ["name"] = "Folder", ["folder"] = new JsonObject() }],
                request.RequestUri.GetLeftPart(UriPartial.Path) + "?page=2");
        }
        else if (path.EndsWith("/items/folder/children")) response = World.Collection([World.File("child")]);
        else if (path.EndsWith("/permissions"))
            response = query.Contains("page=2") ? World.Collection([World.Permission("group", World.Group)]) :
                World.Collection([World.Permission("user", World.User)], request.RequestUri.GetLeftPart(UriPartial.Path) + "?page=2");
        return Task.FromResult(response);
    };
    var files = new List<SourceFile>();
    await foreach (var file in world.Api.FilesAsync(default)) files.Add(file);
    Assert.Equal(4, files.Count);
    Assert.Equal(2, files.Count(file => file.Path.EndsWith("/Folder/child.pdf")));
    world.Files.Add(World.File());
    var info = await world.Api.FileInfoAsync(new($"{World.Graph}/drives/d1/items/f1", "/f1.pdf", "v1"), default);
    Assert.True(info.Grants.Users.SequenceEqual([World.User]));
    Assert.True(info.Grants.Groups.SequenceEqual([World.Group]));
    // A bad grant on a later page invalidates the entire file.
    world.Override = request => Task.FromResult<HttpResponseMessage?>(request.RequestUri!.AbsolutePath.EndsWith("/permissions")
        ? request.RequestUri.Query.Contains("page=2")
            ? World.Collection([new JsonObject { ["link"] = new JsonObject() }])
            : World.Collection([World.Permission("user", World.User)], $"{World.Graph}/drives/d1/items/f1/permissions?page=2")
        : null);
    await Assert.ThrowsAsync<SkippedFileException>(() => world.Api.FileInfoAsync(new($"{World.Graph}/drives/d1/items/f1", "/f1.pdf", "v1"), default));
}

static async Task Delta()
{
    using var world = new World();
    world.Override = request =>
    {
        var page = World.Delta();
        if (!request.RequestUri!.Query.Contains("page=2"))
        {
            page.Remove("@odata.deltaLink");
            page["@odata.nextLink"] = $"{World.Graph}/drives/d1/root/delta?page=2";
        }
        else page["value"] = new JsonArray(new JsonObject { ["deleted"] = new JsonObject() });
        return Task.FromResult<HttpResponseMessage?>(Handler.Json(page));
    };
    var delta = await world.Api.DeltaAsync("d1", $"{World.Graph}/drives/d1/root/delta?old=1", default);
    Assert.True(delta.Changed);
    Assert.True(delta.Cursor.Contains("new=1"));
    Assert.Equal(2, world.Calls.Count);
    foreach (var page in new[]
    {
        new JsonObject { ["value"] = new JsonArray() },
        new JsonObject { ["value"] = new JsonArray(), ["@odata.nextLink"] = "https://evil.example/next" },
        new JsonObject { ["value"] = new JsonArray(), ["@odata.deltaLink"] = "http://graph.microsoft.com/cursor" },
        new JsonObject { ["value"] = new JsonArray(), ["@odata.nextLink"] = $"{World.Graph}/next", ["@odata.deltaLink"] = $"{World.Graph}/cursor" }
    })
    {
        world.Override = _ => Task.FromResult<HttpResponseMessage?>(Handler.Json(page));
        await Assert.ThrowsAsync<InvalidOperationException>(() => world.Api.DeltaAsync("d1", null, default));
    }
}

static async Task ExpiredCursor()
{
    using var world = new World();
    world.Save(world.Checkpoint());
    world.Override = request => Task.FromResult<HttpResponseMessage?>(request.RequestUri!.Query.Contains("old=1")
        ? new(HttpStatusCode.Gone) : null);
    await world.RunAsync();
    Assert.Equal(1, world.Searches.Count);
    Assert.Equal(1, world.Saves);
    Assert.True(world.Calls.Any(url => url.EndsWith("/root/delta")));
}

static async Task Unchanged()
{
    using var world = new World();
    world.Save(world.Checkpoint());
    await world.RunAsync();
    Assert.Equal(0, world.Enrichments);
    Assert.Equal(0, world.Writes.Count);
    Assert.Equal(0, world.Searches.Count);
    Assert.Equal(1, world.Saves);
    Assert.True(world.Saved!["delta_links"]!["d1"]!.GetValue<string>().Contains("new=1"));
}

static async Task PermissionRefresh()
{
    using var world = new World();
    world.Save(world.Checkpoint(world.Clock.Now.ToUnixTimeSeconds() - 43199));
    await world.RunAsync();
    Assert.Equal(0, world.Searches.Count);
    world.Clock.Now = world.Clock.Now.AddSeconds(1);
    await world.RunAsync();
    Assert.Equal(1, world.Searches.Count);
    Assert.Equal(world.Clock.Now.ToUnixTimeSeconds(), world.Saved!["last_full_refresh"]!.GetValue<long>());
}

static async Task LibraryChanges()
{
    using var world = new World();
    world.Save(world.Checkpoint(driveIds: ["d1", "removed"]));
    world.Libraries = [World.Drive("d1"), World.Drive("added")];
    await world.RunAsync();
    Assert.Equal(1, world.Searches.Count);
    Assert.True(world.Saved!["delta_links"]!.AsObject().Select(pair => pair.Key).ToHashSet().SetEquals(["d1", "added"]));
    using var empty = new World();
    empty.Save(empty.Checkpoint());
    empty.Libraries = [];
    empty.Existing.Add(new() { ["id"] = "stale" });
    await empty.RunAsync();
    Assert.Equal("delete", empty.Writes.Single().Single()["@search.action"]!.GetValue<string>());
}

static async Task ContentChange()
{
    using var world = new World();
    world.Save(world.Checkpoint());
    world.Override = request =>
    {
        if (!request.RequestUri!.AbsolutePath.EndsWith("/root/delta")) return Task.FromResult<HttpResponseMessage?>(null);
        var delta = World.Delta(); delta["value"] = new JsonArray(new JsonObject { ["id"] = "changed" });
        return Task.FromResult<HttpResponseMessage?>(Handler.Json(delta));
    };
    await world.RunAsync();
    Assert.Equal(1, world.Searches.Count);
}

static async Task FullRefresh()
{
    using var world = new World();
    world.Files.Add(World.File());
    world.Existing.AddRange(Enumerable.Range(0, 130).Select(i => new JsonObject { ["id"] = $"old-{i}" }));
    world.Markdown = string.Join("\n\n", Enumerable.Range(0, 130).Select(i => $"# Section {i}\nContents."));
    await world.RunAsync();
    Assert.Equal(6, world.Writes.Count);
    Assert.True(world.Writes.Select(batch => batch.Length).SequenceEqual([64, 64, 2, 64, 64, 2]));
    Assert.True(world.Writes.Take(3).SelectMany(batch => batch).All(item => item["@search.action"]!.GetValue<string>() == "delete"));
    var documents = world.Writes.Skip(3).SelectMany(batch => batch).ToArray();
    Assert.True(documents.All(item => item["user_ids"]!.AsArray().Single()!.GetValue<string>() == World.User &&
        item["content_vector"]!.AsArray().Count == 1536 && item["sharepoint_site_url"]!.GetValue<string>() == World.Site));
    Assert.Equal(130, documents.Select(item => item["id"]!.GetValue<string>()).Distinct().Count());
    Assert.Equal(1, world.Saves);
    int delta = world.Calls.FindIndex(url => url.Contains("/root/delta"));
    int enrichment = world.Calls.FindIndex(url => url.Contains("analyzeBinary"));
    Assert.True(delta >= 0 && delta < enrichment);
}

static async Task Rollback()
{
    using var world = new World();
    world.Save(world.Checkpoint(world.Clock.Now.ToUnixTimeSeconds() - 43200));
    string before = world.Saved!.ToJsonString();
    world.Files.Add(World.File());
    world.Markdown = string.Join("\n\n", Enumerable.Range(0, 130).Select(i => $"# Section {i}\nContents."));
    world.FailUpload = true;
    await Assert.ThrowsAsync<InvalidOperationException>(world.RunAsync);
    Assert.Equal(0, world.Saves);
    Assert.Equal(before, world.Saved.ToJsonString());
    var deletes = world.Writes.SelectMany(batch => batch).Where(item => item["@search.action"]!.GetValue<string>() == "delete").ToArray();
    Assert.Equal(130, deletes.Length);
    Assert.True(deletes.All(item => item.Count == 2));
}

static async Task FailedRefresh()
{
    using var world = new World();
    world.Save(world.Checkpoint(world.Clock.Now.ToUnixTimeSeconds() - 43200));
    world.Files.AddRange([World.File("f1"), World.File("f2")]);
    world.FailEmbedding = true;
    string before = world.Saved!.ToJsonString();
    await Assert.ThrowsAsync<InvalidOperationException>(world.RunAsync);
    Assert.Equal(2, world.Enrichments);
    Assert.Equal(0, world.Saves);
    Assert.Equal(before, world.Saved.ToJsonString());

    using var interruptedDownload = new World();
    interruptedDownload.Files.AddRange([World.File("f1"), World.File("f2")]);
    interruptedDownload.Override = request =>
    {
        if (request.RequestUri!.AbsolutePath.EndsWith("/items/f1/content")) throw new IOException("Fixture stream interruption.");
        return Task.FromResult<HttpResponseMessage?>(null);
    };
    await Assert.ThrowsAsync<InvalidOperationException>(interruptedDownload.RunAsync);
    Assert.Equal(1, interruptedDownload.Enrichments);
    Assert.Equal(1, interruptedDownload.Writes.Count);
    Assert.Equal(0, interruptedDownload.Saves);
}

static async Task SourceChanges()
{
    foreach (bool etag in new[] { true, false })
    {
        using var world = new World { ChangeETag = etag, ChangePermissions = !etag };
        world.Files.Add(World.File());
        await Assert.ThrowsAsync<InvalidOperationException>(world.RunAsync);
        Assert.Equal(0, world.Writes.Count);
        Assert.Equal(0, world.Saves);
    }
}

static async Task PermanentSkip()
{
    using var world = new World();
    world.Files.AddRange([World.File("empty", 0), World.File("large", Settings.MaxFileBytes + 1), World.File("unsafe")]);
    var unsupported = World.File("unsupported"); unsupported["name"] = "script.exe"; world.Files.Add(unsupported);
    var remote = World.File("remote"); remote["remoteItem"] = new JsonObject(); world.Files.Add(remote);
    world.Permissions = [new JsonObject { ["link"] = new JsonObject() }];
    await world.RunAsync();
    Assert.Equal(0, world.Enrichments);
    Assert.Equal(0, world.Writes.Count);
    Assert.Equal(1, world.Saves);
}

static async Task SizeLimit()
{
    using var world = new World();
    world.Files.Add(World.File(size: Settings.MaxFileBytes));
    var file = new SourceFile($"{World.Graph}/drives/d1/items/f1", "/f1.pdf", "v1");
    await world.Api.FileInfoAsync(file, default);
    world.Files[0]["size"] = Settings.MaxFileBytes + 1;
    await Assert.ThrowsAsync<SkippedFileException>(() => world.Api.FileInfoAsync(file, default));
}

static async Task Download()
{
    using var world = new World();
    bool redirected = false;
    world.Override = request =>
    {
        if (request.RequestUri!.Host == "tenant.sharepoint.com")
        {
            Assert.True(request.Headers.Authorization is null);
            redirected = true;
            return Task.FromResult<HttpResponseMessage?>(new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2]) });
        }
        Assert.Equal("reader", request.Headers.Authorization?.Parameter);
        return Task.FromResult<HttpResponseMessage?>(new(HttpStatusCode.Found) { Headers = { Location = new("https://tenant.sharepoint.com/download?opaque=value") } });
    };
    var file = new SourceFile($"{World.Graph}/drives/d1/items/f1", "/f1.pdf", "v1");
    Assert.Equal(2, (await world.Api.DownloadAsync(file, default)).Length);
    Assert.True(redirected);
    world.Override = _ => Task.FromResult<HttpResponseMessage?>(new(HttpStatusCode.Found) { Headers = { Location = new("https://evil.example/download") } });
    await Assert.ThrowsAsync<InvalidOperationException>(() => world.Api.DownloadAsync(file, default));
    world.Override = _ =>
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1]) };
        response.Content.Headers.ContentLength = Settings.MaxFileBytes + 1;
        return Task.FromResult<HttpResponseMessage?>(response);
    };
    await Assert.ThrowsAsync<InvalidOperationException>(() => world.Api.DownloadAsync(file, default));
}

static async Task StalledBodies()
{
    var stalled = new Handler(request => Task.FromResult(request.RequestUri!.Host == "tenant.sharepoint.com"
        ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StalledStream()) }
        : request.RequestUri.AbsolutePath.EndsWith("/content", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new("https://tenant.sharepoint.com/download") } }
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StalledStream()) }));
    using var http = new HttpClient(stalled) { Timeout = TimeSpan.FromMilliseconds(200) };
    var api = new SourceApi(http, World.Settings, new Credential("direct"), new Credential("reader"));
    var guard = TimeSpan.FromSeconds(10);
    // OperationCanceledException without caller cancellation is recorded as a per-file timeout.
    await Assert.ThrowsAsync<OperationCanceledException>(() => api.EmbedAsync(["text"], default).WaitAsync(guard));
    await Assert.ThrowsAsync<OperationCanceledException>(() => api.DrivesAsync(default).WaitAsync(guard));
    var file = new SourceFile($"{World.Graph}/drives/d1/items/f1", "/f1.pdf", "v1");
    // Without HttpClient.Timeout, only the download deadline can end a stalled streamed body.
    using var unbounded = new HttpClient(stalled) { Timeout = Timeout.InfiniteTimeSpan };
    var downloads = new SourceApi(unbounded, World.Settings, new Credential("direct"), new Credential("reader"))
    {
        DownloadTimeout = TimeSpan.FromMilliseconds(200)
    };
    await Assert.ThrowsAsync<OperationCanceledException>(() => downloads.DownloadAsync(file, default).WaitAsync(guard));
}

static async Task Embeddings()
{
    using var world = new World();
    Assert.Equal(65, (await world.Api.EmbedAsync(Enumerable.Repeat("text", 65).ToArray(), default)).Length);
    Assert.Equal(2, world.Calls.Count);
    foreach (var data in new object[]
    {
        new[] { new { index = 0, embedding = new float[1535] } },
        new[] { new { index = 1, embedding = new float[1536] } },
        new[] { new { index = 0, embedding = new float[1536] }, new { index = 0, embedding = new float[1536] } }
    })
    {
        world.Override = _ => Task.FromResult<HttpResponseMessage?>(Handler.Json(new { data }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => world.Api.EmbedAsync(["text"], default));
    }
}

static async Task Extraction()
{
    using var world = new World();
    world.Override = request => Task.FromResult<HttpResponseMessage?>(request.Method == HttpMethod.Get
        ? Handler.Json(new { status = "succeeded", result = new { warnings = new[] { "warning" }, contents = new[] { new { markdown = "text" } } } }) : null);
    await Assert.ThrowsAsync<SkippedFileException>(() => world.Api.ExtractAsync([1], default));
    world.Override = _ =>
    {
        var response = Handler.Json(new { }, HttpStatusCode.Accepted);
        response.Headers.Add("Operation-Location", "https://evil.example/operation/1");
        return Task.FromResult<HttpResponseMessage?>(response);
    };
    await Assert.ThrowsAsync<InvalidOperationException>(() => world.Api.ExtractAsync([1], default));
}

static async Task InvalidCheckpoint()
{
    using var world = new World();
    world.Saved = new JsonObject { ["scope"] = new JsonObject() };
    await Assert.ThrowsAsync<JsonException>(world.RunAsync);
    var valid = world.Checkpoint();
    foreach (var invalid in new[]
    {
        valid with { Scope = valid.Scope with { Site = "https://tenant.sharepoint.com/sites/other" } },
        valid with { LastFullRefresh = world.Clock.Now.ToUnixTimeSeconds() + 1 },
        valid with { DeltaLinks = new() { ["d1"] = "https://evil.example/cursor" } }
    })
    {
        world.Save(invalid);
        await Assert.ThrowsAsync<InvalidOperationException>(world.RunAsync);
    }
    Assert.Equal(0, world.Searches.Count);
    Assert.Equal(0, world.Saves);
}

static async Task BlobFailures()
{
    using var world = new World { MissingBlobStatus = HttpStatusCode.Forbidden };
    await Assert.ThrowsAsync<RequestFailedException>(world.RunAsync);
    Assert.Equal(0, world.Searches.Count);
    Assert.Equal(0, world.Saves);
    world.Save(world.Checkpoint());
    world.FailBlobWrite = true;
    await Assert.ThrowsAsync<RequestFailedException>(world.RunAsync);
    Assert.Equal(0, world.Saves);
}

static async Task Cancellation()
{
    using var world = new World();
    world.Files.Add(World.File());
    using var cancellation = new CancellationTokenSource();
    world.Override = request =>
    {
        if (request.RequestUri!.Host == "model.services.ai.azure.com")
        {
            cancellation.Cancel();
            throw new OperationCanceledException(cancellation.Token);
        }
        return Task.FromResult<HttpResponseMessage?>(null);
    };
    await Assert.ThrowsAsync<OperationCanceledException>(() => world.Sync.CheckAsync(null, cancellation.Token));
    Assert.Equal(0, world.Saves);
    Assert.Equal(0, world.Writes.Count);
}
