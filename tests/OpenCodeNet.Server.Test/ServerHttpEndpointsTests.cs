using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using OpenCodeNet.Server;

namespace OpenCodeNet.Tests;

/// <summary>对齐上游 server 端点面：真实 Kestrel 端到端验证核心 /api 契约与错误边界。</summary>
public sealed class ServerHttpEndpointsTests
{
    private sealed class ServerHarness : IAsyncDisposable
    {
        public TempDir Ws { get; } = new();
        public WebApplication App { get; private set; } = null!;
        public HttpClient Client { get; private set; } = null!;
        public string BaseUrl { get; private set; } = "";

        public async Task StartAsync()
        {
            App = ServerApp.BuildApp(url: "http://127.0.0.1:0", workspace: Ws.Root);
            await App.StartAsync();
            BaseUrl = App.Urls.First();
            Client = new HttpClient { BaseAddress = new Uri(BaseUrl) };
        }

        public async ValueTask<JsonDocument> GetJsonAsync(string url)
        {
            var text = await Client.GetStringAsync(url);
            return JsonDocument.Parse(text);
        }

        public async ValueTask<(HttpStatusCode Status, JsonDocument? Body)> PostJsonAsync(string url, object body)
        {
            using var content = new StringContent(JsonSerializer.Serialize(body, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                Encoding.UTF8, "application/json");
            using var resp = await Client.PostAsync(url, content);
            var text = await resp.Content.ReadAsStringAsync();
            return (resp.StatusCode, string.IsNullOrWhiteSpace(text) ? null : JsonDocument.Parse(text));
        }

        public async ValueTask DisposeAsync()
        {
            Client?.Dispose();
            if (App is not null) { await App.StopAsync(); await App.DisposeAsync(); }
            Ws.Dispose();
        }
    }

    private static async Task WithServerAsync(Func<ServerHarness, Task> body)
    {
        await using var h = new ServerHarness();
        await h.StartAsync();
        await body(h);
    }

    [Fact]
    public async Task Info_Agent_And_Model_Endpoints()
    {
        await WithServerAsync(async h =>
        {
            using var info = await h.GetJsonAsync("/api/info");
            Assert.Equal("OpenCodeNet.Server", info.RootElement.GetProperty("name").GetString());
            Assert.Equal(1, info.RootElement.GetProperty("protocolVersion").GetInt32());
            Assert.Equal(h.Ws.Root, info.RootElement.GetProperty("workspace").GetString());

            using var agents = await h.GetJsonAsync("/api/agent");
            Assert.True(agents.RootElement.GetArrayLength() >= 2);
            using var build = await h.GetJsonAsync("/api/agent/build");
            Assert.Contains("build", build.RootElement.GetRawText(), StringComparison.OrdinalIgnoreCase);
            Assert.Equal(HttpStatusCode.NotFound, (await h.Client.GetAsync("/api/agent/nonexistent")).StatusCode);

            using var models = await h.GetJsonAsync("/api/model");
            Assert.True(models.RootElement.GetArrayLength() > 0);
            Assert.Equal(HttpStatusCode.NotFound, (await h.Client.GetAsync("/api/model/nonexistent")).StatusCode);
        });
    }

    [Fact]
    public async Task Session_CreateGetListStatsExportImportPatchDelete()
    {
        await WithServerAsync(async h =>
        {
            var (status, created) = await h.PostJsonAsync("/api/session", new { agent = "build", model = "m" });
            Assert.Equal(HttpStatusCode.Created, status);
            Assert.NotNull(created);
            var id = created!.RootElement.GetProperty("id").GetString()!;
            Assert.False(string.IsNullOrWhiteSpace(id));

            using var got = await h.GetJsonAsync("/api/session/" + id);
            Assert.Equal(id, got.RootElement.GetProperty("id").GetString());
            using var list = await h.GetJsonAsync("/api/session");
            Assert.Contains(list.RootElement.EnumerateArray(), e => e.GetProperty("id").GetString() == id);
            using var stats = await h.GetJsonAsync("/api/session/stats");
            Assert.Equal(1, stats.RootElement.GetProperty("sessions").GetInt32());

            var exported = await h.Client.GetStringAsync("/api/session/" + id + "/export");
            Assert.Contains(id, exported);

            var (importStatus, imported) = await h.PostJsonAsync("/api/session/import", new { json = exported });
            Assert.Equal(HttpStatusCode.OK, importStatus);
            Assert.Equal(id, imported!.RootElement.GetProperty("id").GetString());

            using var patchContent = new StringContent("""{"title":"renamed"}""", Encoding.UTF8, "application/json");
            var patchResp = await h.Client.PatchAsync("/api/session/" + id, patchContent);
            Assert.Equal(HttpStatusCode.OK, patchResp.StatusCode);
            using var renamed = await h.GetJsonAsync("/api/session/" + id);
            Assert.Equal("renamed", renamed.RootElement.GetProperty("title").GetString());

            Assert.Equal(HttpStatusCode.NotFound, (await h.Client.PatchAsync("/api/session/missing",
                new StringContent("""{"title":"x"}""", Encoding.UTF8, "application/json"))).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await h.Client.PatchAsync("/api/session/" + id,
                new StringContent("""{}""", Encoding.UTF8, "application/json"))).StatusCode);

            Assert.Equal(HttpStatusCode.NotFound, (await h.Client.GetAsync("/api/session/missing/export")).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await h.PostJsonAsync("/api/session/import", new { json = "" })).Status);

            var del = await h.Client.DeleteAsync("/api/session/" + id);
            Assert.Equal(HttpStatusCode.OK, del.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await h.Client.GetAsync("/api/session/" + id)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await h.Client.DeleteAsync("/api/session/" + id)).StatusCode);
        });
    }

    [Fact]
    public async Task Session_SearchForkRevert_AndPromptValidation()
    {
        await WithServerAsync(async h =>
        {
            var (_, created) = await h.PostJsonAsync("/api/session", new { agent = "build" });
            var id = created!.RootElement.GetProperty("id").GetString()!;
            using var body = new StringContent("""{"title":"alpha topic"}""", Encoding.UTF8, "application/json");
            await h.Client.PatchAsync("/api/session/" + id, body);

            var (badStatus, badBody) = await h.PostJsonAsync($"/api/session/{id}/prompt", new { text = "" });
            Assert.Equal(HttpStatusCode.BadRequest, badStatus);
            Assert.Contains("text is required", badBody!.RootElement.GetProperty("error").GetString());
            Assert.Equal(HttpStatusCode.NotFound,
                (await h.PostJsonAsync("/api/session/missing/prompt", new { text = "hi" })).Status);

            using var search = await h.GetJsonAsync("/api/session/search?q=alpha");
            Assert.Contains(search.RootElement.EnumerateArray(), e => e.GetProperty("id").GetString() == id);
            using var emptySearch = await h.GetJsonAsync("/api/session/search?q=");
            Assert.True(emptySearch.RootElement.GetArrayLength() >= 1);

            var (forkStatus, fork) = await h.PostJsonAsync($"/api/session/{id}/fork?upTo=0", new { });
            Assert.Equal(HttpStatusCode.OK, forkStatus);
            Assert.Contains("(fork)", fork!.RootElement.GetProperty("title").GetString());
            Assert.Equal(HttpStatusCode.NotFound, (await h.PostJsonAsync("/api/session/missing/fork", new { })).Status);

            var (revStatus, reverted) = await h.PostJsonAsync($"/api/session/{id}/revert?to=0", new { });
            Assert.Equal(HttpStatusCode.OK, revStatus);
            Assert.Equal(id, reverted!.RootElement.GetProperty("id").GetString());
            Assert.Equal(HttpStatusCode.NotFound, (await h.PostJsonAsync("/api/session/missing/revert?to=0", new { })).Status);
        });
    }

    [Fact]
    public async Task Config_Debug_Mcp_Instructions_Policy_Automation_Worktree()
    {
        await WithServerAsync(async h =>
        {
            h.Ws.Write("opencode-net.json", """{"model":"demo-model"}""");
            h.Ws.Write("AGENTS.md", "# Rules\nBe concise.");

            using var config = await h.GetJsonAsync("/api/config");
            Assert.Equal("demo-model", config.RootElement.GetProperty("model").GetString());
            using var paths = await h.GetJsonAsync("/api/debug/paths");
            Assert.Equal(h.Ws.Root, paths.RootElement.GetProperty("workspace").GetString());
            using var db = await h.GetJsonAsync("/api/debug/db");
            Assert.True(db.RootElement.GetProperty("tables").GetInt32() >= 33);
            var schema = await h.Client.GetStringAsync("/api/debug/db/schema");
            Assert.Contains("CREATE TABLE", schema, StringComparison.OrdinalIgnoreCase);
            var (importStatus, imported) = await h.PostJsonAsync("/api/debug/db/import", new { });
            Assert.Equal(HttpStatusCode.OK, importStatus);
            Assert.True(imported!.RootElement.TryGetProperty("imported", out _));

            using var mcp = await h.GetJsonAsync("/api/mcp");
            Assert.Equal(JsonValueKind.Array, mcp.RootElement.ValueKind);
            using var instructions = await h.GetJsonAsync("/api/instructions");
            Assert.Equal(JsonValueKind.Array, instructions.RootElement.ValueKind);
            using var policy = await h.GetJsonAsync("/api/policy");
            Assert.True(policy.RootElement.GetProperty("providerOpenai").GetBoolean());

            var (addStatus, added) = await h.PostJsonAsync("/api/automation",
                new { name = "nightly", prompt = "run tests", trigger = "manual" });
            Assert.Equal(HttpStatusCode.Created, addStatus);
            Assert.Equal("nightly", added!.RootElement.GetProperty("name").GetString());
            using var autos = await h.GetJsonAsync("/api/automation");
            Assert.True(autos.RootElement.GetArrayLength() >= 1);

            using var worktrees = await h.GetJsonAsync("/api/worktree");
            Assert.Equal(JsonValueKind.Array, worktrees.RootElement.ValueKind);
        });
    }

    [Fact]
    public async Task CodeMode_Catalog_Instructions_AndExecute()
    {
        await WithServerAsync(async h =>
        {
            using var catalog = await h.GetJsonAsync("/api/codemode/catalog");
            Assert.Equal(JsonValueKind.Object, catalog.RootElement.ValueKind);
            Assert.True(catalog.RootElement.TryGetProperty("blocks", out var blocks));
            Assert.Equal(JsonValueKind.Array, blocks.ValueKind);
            using var instructions = await h.GetJsonAsync("/api/codemode/instructions");
            Assert.True(instructions.RootElement.TryGetProperty("instructions", out _));

            var (badStatus, bad) = await h.PostJsonAsync("/api/codemode/execute", new { });
            Assert.Equal(HttpStatusCode.BadRequest, badStatus);
            Assert.Contains("missing code", bad!.RootElement.GetProperty("error").GetString());

            var (okStatus, ok) = await h.PostJsonAsync("/api/codemode/execute", new { code = "return 42;" });
            Assert.Equal(HttpStatusCode.OK, okStatus);
            Assert.True(ok!.RootElement.GetProperty("ok").GetBoolean());
            Assert.Contains("42", ok.RootElement.GetRawText());
        });
    }

    [Fact]
    public async Task Generate_And_ExperimentalJob_Endpoints()
    {
        await WithServerAsync(async h =>
        {
            using var models = await h.GetJsonAsync("/api/generate/models?kind=image");
            Assert.Equal(JsonValueKind.Array, models.RootElement.ValueKind);
            using var jobs = await h.GetJsonAsync("/api/generate/jobs");
            Assert.Equal(JsonValueKind.Array, jobs.RootElement.ValueKind);
            Assert.Equal(HttpStatusCode.NotFound, (await h.Client.GetAsync("/api/generate/jobs/missing")).StatusCode);

            using var expJobs = await h.GetJsonAsync("/api/experimental/job");
            Assert.Equal(JsonValueKind.Array, expJobs.RootElement.GetProperty("data").ValueKind);
            Assert.Equal(HttpStatusCode.NoContent,
                (await h.Client.PostAsync("/api/experimental/job/missing/cancel", null)).StatusCode);
        });
    }

    [Fact]
    public async Task Space_WriteSyncSubscribeReset_Endpoints()
    {
        await WithServerAsync(async h =>
        {
            var (badStatus, _) = await h.PostJsonAsync("/api/experimental/space/write",
                new { changes = new[] { new { space = "bad space", key = "k", value = "v" } } });
            Assert.Equal(HttpStatusCode.BadRequest, badStatus);

            var (writeStatus, written) = await h.PostJsonAsync("/api/experimental/space/write",
                new { changes = new[] { new { space = "s", key = "k1", value = "v1" } } });
            Assert.Equal(HttpStatusCode.OK, writeStatus);
            var head = written!.RootElement.GetProperty("spaces")[0];
            Assert.Equal("s", head.GetProperty("space").GetString());
            Assert.Equal(1, head.GetProperty("revision").GetInt64());
            var cursor = head.GetProperty("cursor").GetString()!;

            var (syncStatus, synced) = await h.PostJsonAsync("/api/experimental/space/sync",
                new { spaces = new[] { new { space = "s", cursor = (string?)null } } });
            Assert.Equal(HttpStatusCode.OK, syncStatus);
            var page = synced!.RootElement.GetProperty("pages")[0];
            Assert.Equal("snapshot", page.GetProperty("type").GetString());
            Assert.Contains(page.GetProperty("entries").EnumerateArray(),
                e => e.GetProperty("key").GetString() == "k1" && e.GetProperty("value").GetString() == "v1");

            // 仅说明 cursor 有效（合法前缀），后续 reset 会失效
            Assert.Contains(".", cursor);
            var (subStatus, subBody) = await h.PostJsonAsync("/api/experimental/space/subscribe",
                new { stream = "no-such-stream", spaces = new[] { new { space = "s", cursor = (string?)null } } });
            Assert.Equal(HttpStatusCode.BadRequest, subStatus);
            Assert.Equal("stream_not_found", subBody!.RootElement.GetProperty("kind").GetString());

            Assert.Equal(HttpStatusCode.NoContent,
                (await h.Client.PostAsync("/api/experimental/space/reset", null)).StatusCode);
            var (resetSync, _) = await h.PostJsonAsync("/api/experimental/space/sync",
                new { spaces = new[] { new { space = "s", cursor } } });
            Assert.Equal(HttpStatusCode.OK, resetSync);
        });
    }

    [Fact]
    public async Task Event_SseStream_DeliversConnectedAndSpaceEvents()
    {
        await WithServerAsync(async h =>
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var req = new HttpRequestMessage(HttpMethod.Get, "/api/event?stream=sse-1");
            using var resp = await h.Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            Assert.Contains("text/event-stream", resp.Content.Headers.ContentType?.MediaType);

            await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token);
            using var reader = new StreamReader(stream, Encoding.UTF8);

            async Task<string> ReadEventAsync()
            {
                while (true)
                {
                    var line = await reader.ReadLineAsync(cts.Token);
                    if (line is null) throw new EndOfStreamException("SSE stream ended");
                    if (line.StartsWith("data: ", StringComparison.Ordinal)) return line[6..];
                }
            }

            using var connected = JsonDocument.Parse(await ReadEventAsync());
            Assert.Equal("server.connected", connected.RootElement.GetProperty("type").GetString());
            Assert.Contains("sse-1", connected.RootElement.GetRawText());

            var (subStatus, _) = await h.PostJsonAsync("/api/experimental/space/subscribe",
                new { stream = "sse-1", spaces = new[] { new { space = "s", cursor = (string?)null } } });
            Assert.Equal(HttpStatusCode.NoContent, subStatus);
            using var resync = JsonDocument.Parse(await ReadEventAsync());
            Assert.Equal("experimental.space.resync", resync.RootElement.GetProperty("type").GetString());

            var (_, _) = await h.PostJsonAsync("/api/experimental/space/write",
                new { changes = new[] { new { space = "s", key = "k", value = "v" } } });

            using var spaceEv = JsonDocument.Parse(await ReadEventAsync());
            Assert.Equal("experimental.space.updated", spaceEv.RootElement.GetProperty("type").GetString());
            Assert.Contains("\"k\"", spaceEv.RootElement.GetRawText());
        });
    }

    [Fact]
    public async Task Project_And_Vcs_Endpoints()
    {
        await WithServerAsync(async h =>
        {
            using var projects = await h.GetJsonAsync("/api/project");
            Assert.Equal(JsonValueKind.Array, projects.RootElement.ValueKind);
            Assert.Equal(HttpStatusCode.BadRequest, (await h.PostJsonAsync("/api/project/resolve", new { })).Status);
            var (status, resolved) = await h.PostJsonAsync("/api/project/resolve", new { directory = h.Ws.Root });
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.False(string.IsNullOrWhiteSpace(resolved!.RootElement.GetProperty("id").GetString()));

            using var info = await h.GetJsonAsync("/api/vcs");
            Assert.True(info.RootElement.ValueKind is JsonValueKind.Object or JsonValueKind.Null);
            using var statusVcs = await h.GetJsonAsync("/api/vcs/status");
            Assert.Equal(JsonValueKind.Array, statusVcs.RootElement.ValueKind);
            using var branches = await h.GetJsonAsync("/api/vcs/branch");
            Assert.Equal(JsonValueKind.Array, branches.RootElement.ValueKind);
            using var diff = await h.GetJsonAsync("/api/vcs/diff");
            Assert.True(diff.RootElement.ValueKind is JsonValueKind.Object or JsonValueKind.Array);
        });
    }
}
