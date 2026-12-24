using System.Text.Json;
using OpenCodeNet.Core.Chat;
using OpenCodeNet.Core.Media;
using OpenCodeNet.Core.Tools;

namespace OpenCodeNet.Tests;

public class RemainingParityToolsTests
{
    private static JsonElement Args(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static ToolContext Context(TempDir dir, ParityToolServices services, string sessionId = "parent-1") =>
        new()
        {
            WorkspaceRoot = dir.Root,
            SessionId = sessionId,
            Services = new ServiceMap(services),
        };

    private sealed class ServiceMap(ParityToolServices services) : IServiceProvider
    {
        public object? GetService(Type type) => type == typeof(ParityToolServices) ? services : null;
    }

    private sealed class StubMcpHost : IMcpResourceHost
    {
        public IReadOnlyList<string> Servers() => ["docs", "empty"];
        public (IReadOnlyList<McpResourceInfo> Resources, IReadOnlyList<McpResourceTemplateInfo> Templates) Catalog(string? server)
        {
            if (server == "empty") return ([], []);
            return (
                [
                    new("docs", "file:///a.md", "a.md", "A", "text/markdown"),
                    new("docs", "ui://view/panel", "panel"),
                ],
                [
                    new("docs", "db://users/{id}", "user"),
                    new("docs", "ui://view/{id}", "view"),
                ]);
        }
        public IReadOnlyList<McpResourceContent>? ReadResource(string server, string uri) =>
            server == "docs" && uri == "file:///a.md"
                ? [new McpResourceContent(uri, "text/markdown", Text: "# Hello")]
                : null;
        public IReadOnlyList<McpEventInfo>? Events(string server) =>
            server == "docs"
                ? [
                    new("docs", "created", "On create", Push: true),
                    new("docs", "polled", "On poll", Push: false),
                ]
                : null;
    }

    private sealed class StubMachineHost : IMachineHost
    {
        public bool Enabled => true;
        public List<(string From, string To, bool Move)> Transfers { get; } = [];
        public List<MachineForward> Forwards { get; } = [];
        public IReadOnlyList<MachineInfo> List() => [new("gpu", "online", "Linux", "arm64", "1.0")];
        public Task<(bool Ok, string? Error)> CopyAsync(string from, string to, bool move, CancellationToken ct = default)
        {
            if (from.Contains("bad")) return Task.FromResult<(bool, string?)>((false, "source missing"));
            Transfers.Add((from, to, move));
            return Task.FromResult<(bool, string?)>((true, null));
        }
        public Task<MachineForward> ForwardAsync(MachinePort from, MachinePort to, CancellationToken ct = default)
        {
            var f = new MachineForward("fwd-1", $"{from.Machine}:{from.Port}", $"{to.Machine}:{to.Port}");
            Forwards.Add(f);
            return Task.FromResult(f);
        }
        public bool Unforward(string id) => Forwards.RemoveAll(f => f.Id == id) > 0;
    }

    private sealed class StubAdminHost : ISessionAdminHost
    {
        public bool Local => true;
        public string? OwnProviderId => "openai";
        public IReadOnlyDictionary<string, string> ProviderNames => new Dictionary<string, string> { ["openai"] = "OpenAI" };
        public IReadOnlyList<OpenCodeModelEntry> Models(string type = "chat") =>
        [
            new("openai", "gpt-5", "GPT-5", 200, ["low"], "gpt-5"),
            new("openai", "gpt-4o", "GPT-4o", 100, [], "gpt-5"),
            new("google", "gemini-3", "Gemini 3", 300, [], "gemini", Status: JsonDocument.Parse("\"stable\"").RootElement),
        ];
        public bool Rename(string sessionId, string title, out string error) { error = ""; return true; }
        public bool Move(string sessionId, string directory, out string error) { error = ""; return true; }
        public (bool Ok, string? Directory, string? Error) WorktreeCreate(string name) => (true, "/wt/" + name, null);
        public (bool Ok, IReadOnlyList<string> Worktrees, string? Error) WorktreeList() => (true, ["/wt/a"], null);
        public (bool Ok, string? Error) WorktreeRemove(string directory, bool force) => (true, null);
    }

    // ---------- Subagent ----------

    [Fact]
    public async Task Subagent_BackgroundFollowUpDepthAndValidation()
    {
        using var dir = new TempDir();
        var jobs = new MediaJobRegistry();
        var host = new LocalSubagentHost(dir.Root)
        {
            MaxDepth = 2,
            Agents =
            [
                new("build", "build", Primary: true),
                new("explore", "explore", "Explore"),
            ],
        };
        var ctx = Context(dir, new ParityToolServices(Subagents: host), "root");
        var tool = new SubagentTool(jobs);

        // primary agent 拒绝
        var primary = await tool.ExecuteAsync(Args("""{"agent":"build","description":"x","prompt":"y"}"""), ctx, default);
        Assert.True(primary.IsError);
        Assert.Contains("cannot run as a subagent", primary.Output);

        // 非法 model
        var badModel = await tool.ExecuteAsync(Args("""{"agent":"explore","description":"x","prompt":"y","model":"nope"}"""), ctx, default);
        Assert.True(badModel.IsError);
        Assert.Contains("Invalid model", badModel.Output);

        var first = await tool.ExecuteAsync(Args("""{"agent":"explore","description":"scan","prompt":"list files"}"""), ctx, default);
        Assert.False(first.IsError);
        Assert.Contains("sessionID:", first.Output);
        var childId = jobs.List().Single().Id;
        var done = await jobs.WaitAsync(childId, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("completed", done.State);
        Assert.Contains("<background-result kind=\"subagent\"", done.Notice!);

        // follow-up 到同一子代理
        var follow = await tool.ExecuteAsync(Args($$"""{"agent":"explore","description":"scan","prompt":"more","sessionID":"{{childId}}"}"""), ctx, default);
        Assert.False(follow.IsError);

        // 非当前父会话的 follow-up 拒绝
        var otherCtx = Context(dir, new ParityToolServices(Subagents: host), "other-parent");
        var foreign = await tool.ExecuteAsync(Args($$"""{"agent":"explore","description":"scan","prompt":"more","sessionID":"{{childId}}"}"""), otherCtx, default);
        Assert.True(foreign.IsError);
        Assert.Contains("not a child", foreign.Output);

        // 关闭的 Code Mode 子代理拒绝
        await host.SwitchAsync(childId, null, null);
        var closedHost = new LocalSubagentHost(dir.Root) { MaxDepth = 5 };
        var closedSession = await closedHost.CreateAsync(new SubagentLaunch("root", "explore", "x", "y"));
        var closedFile = Path.Combine(dir.Root, ".opencode-net", "subagent-sessions", closedSession.Id + ".json");
        File.WriteAllText(closedFile, JsonSerializer.Serialize(new
        {
            closedSession.Id, parentId = "root", closedSession.Agent, closed = true, closedSession.Description,
        }));
        var closedCtx = Context(dir, new ParityToolServices(Subagents: new LocalSubagentHost(dir.Root)), "root");
        var closed = await tool.ExecuteAsync(Args($$"""{"agent":"explore","description":"x","prompt":"y","sessionID":"{{closedSession.Id}}"}"""), closedCtx, default);
        Assert.True(closed.IsError);
        Assert.Contains("closed Code Mode agent() child", closed.Output);
    }

    [Fact]
    public async Task Subagent_DepthLimit()
    {
        using var dir = new TempDir();
        var host = new LocalSubagentHost(dir.Root) { MaxDepth = 1 };
        var rootSession = await host.CreateAsync(new SubagentLaunch("none", "explore", "root", "root"));
        var child = await host.CreateAsync(new SubagentLaunch(rootSession.Id, "explore", "child", "child"));
        var ctx = Context(dir, new ParityToolServices(Subagents: host), child.Id);
        var result = await new SubagentTool().ExecuteAsync(Args("""{"agent":"explore","description":"x","prompt":"y"}"""), ctx, default);
        Assert.True(result.IsError);
        Assert.Contains("Subagent depth limit reached", result.Output);
    }

    // ---------- MCP resources / events ----------

    [Fact]
    public async Task McpResourceTools_ListReadFilterUiAndSkill()
    {
        using var dir = new TempDir();
        var ctx = Context(dir, new ParityToolServices(McpResources: new StubMcpHost()));
        var list = await new ListMcpResourcesTool().ExecuteAsync(Args("{}"), ctx, default);
        Assert.False(list.IsError);
        using (var doc = JsonDocument.Parse(list.Output))
        {
            Assert.Single(doc.RootElement.GetProperty("resources").EnumerateArray());
            Assert.Single(doc.RootElement.GetProperty("templates").EnumerateArray());
        }

        var read = await new ReadMcpResourceTool().ExecuteAsync(Args("""{"server":"docs","uri":"file:///a.md"}"""), ctx, default);
        Assert.False(read.IsError);
        using (var doc = JsonDocument.Parse(read.Output))
        {
            var part = doc.RootElement.GetProperty("contents")[0];
            Assert.Equal("file:///a.md", part.GetProperty("uri").GetString());
            Assert.Equal("# Hello", part.GetProperty("text").GetString());
        }

        var skill = await new ReadMcpResourceTool().ExecuteAsync(Args("""{"server":"docs","uri":"skill://my-skill/a.md"}"""), ctx, default);
        Assert.True(skill.IsError);
        Assert.Contains("not an MCP resource", skill.Output);

        var missing = await new ReadMcpResourceTool().ExecuteAsync(Args("""{"server":"docs","uri":"file:///nope"}"""), ctx, default);
        Assert.True(missing.IsError);
    }

    [Fact]
    public async Task McpEventTools_PushOnly()
    {
        using var dir = new TempDir();
        var ctx = Context(dir, new ParityToolServices(McpResources: new StubMcpHost()));
        var ok = await new ListMcpEventsTool().ExecuteAsync(Args("""{"server":"docs"}"""), ctx, default);
        Assert.False(ok.IsError);
        using (var doc = JsonDocument.Parse(ok.Output))
        {
            var events = doc.RootElement.GetProperty("events").EnumerateArray().ToList();
            Assert.Single(events);
            Assert.Equal("created", events[0].GetProperty("event").GetString());
        }
        var bad = await new ListMcpEventsTool().ExecuteAsync(Args("""{"server":"empty"}"""), ctx, default);
        Assert.True(bad.IsError);
    }

    // ---------- opencode management tools ----------

    [Fact]
    public async Task OpenCodeModels_SearchPagingOwnProviderAndFamilyDedup()
    {
        using var dir = new TempDir();
        var ctx = Context(dir, new ParityToolServices(SessionAdmin: new StubAdminHost()));
        var tool = new OpenCodeModelsTool();

        // 浏览默认过滤同 family 旧版本：gpt-4o 被隐藏
        var browse = await tool.ExecuteAsync(Args("{}"), ctx, default);
        Assert.False(browse.IsError);
        using (var doc = JsonDocument.Parse(browse.Output))
        {
            Assert.Equal(2, doc.RootElement.GetProperty("total").GetInt32());
            var firstProvider = doc.RootElement.GetProperty("providers")[0].GetProperty("id").GetString();
            Assert.Equal("openai", firstProvider); // own provider 优先
        }

        // 搜索列出全部匹配（含旧版本）
        var search = await tool.ExecuteAsync(Args("""{"query":"gpt"}"""), ctx, default);
        using (var doc = JsonDocument.Parse(search.Output))
            Assert.Equal(2, doc.RootElement.GetProperty("total").GetInt32());

        // 分页
        var page = await tool.ExecuteAsync(Args("""{"all":true,"limit":1,"offset":0}"""), ctx, default);
        using (var doc = JsonDocument.Parse(page.Output))
        {
            Assert.Equal(3, doc.RootElement.GetProperty("total").GetInt32());
            Assert.Equal(1, doc.RootElement.GetProperty("next").GetInt32());
        }
        var last = await tool.ExecuteAsync(Args("""{"all":true,"limit":1,"offset":2}"""), ctx, default);
        using (var doc = JsonDocument.Parse(last.Output))
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("next").ValueKind);
    }

    [Fact]
    public async Task OpenCodeSessionAndWorktreeTools()
    {
        using var dir = new TempDir();
        var ctx = Context(dir, new ParityToolServices(SessionAdmin: new StubAdminHost()), "s1");

        var rename = await new OpenCodeRenameTool().ExecuteAsync(Args("""{"title":"新标题"}"""), ctx, default);
        Assert.False(rename.IsError);
        Assert.Contains("新标题", rename.Output);
        var emptyTitle = await new OpenCodeRenameTool().ExecuteAsync(Args("""{"title":"   "}"""), ctx, default);
        Assert.True(emptyTitle.IsError);

        var move = await new OpenCodeMoveTool().ExecuteAsync(Args("""{"directory":"."}"""), ctx, default);
        Assert.False(move.IsError);

        var create = await new OpenCodeWorktreeTools.Create().ExecuteAsync(Args("""{"name":"feat"}"""), ctx, default);
        Assert.False(create.IsError);
        Assert.Contains("/wt/feat", create.Output);

        var list = await new OpenCodeWorktreeTools.List().ExecuteAsync(Args("{}"), ctx, default);
        Assert.False(list.IsError);
        Assert.Contains("/wt/a", list.Output);

        var remove = await new OpenCodeWorktreeTools.Remove().ExecuteAsync(Args("""{"directory":"/wt/a","force":true}"""), ctx, default);
        Assert.False(remove.IsError);
    }

    // ---------- cross-session ----------

    [Fact]
    public async Task CrossSessionTools_CreateAndPrompt()
    {
        using var dir = new TempDir();
        var host = new LocalCrossSessionHost(dir.Root) { MaxDepth = 3 };
        var ctx = Context(dir, new ParityToolServices(CrossSessions: host), "parent-1");

        var dirJson = JsonSerializer.Serialize(dir.Root);
        var create = await new CrossSessionCreateTool().ExecuteAsync(Args($$"""{"directory":{{dirJson}},"prompt":"hello"}"""), ctx, default);
        Assert.False(create.IsError);
        Assert.Contains("Created session", create.Output);
        Assert.Contains("Initial prompt delivered.", create.Output);

        var missingDir = await new CrossSessionCreateTool().ExecuteAsync(Args("""{"directory":"/definitely/missing/dir"}"""), ctx, default);
        Assert.True(missingDir.IsError);
        Assert.Contains("Directory does not exist", missingDir.Output);

        var target = (await host.GetAsync("parent-1", default)) ?? await host.CreateAsync(
            new CrossSessionCreate("parent-1", "t", dir.Root, null, null, null), default);
        var prompt = await new CrossSessionPromptTool().ExecuteAsync(
            Args($$"""{"sessionID":"{{target.Id}}","text":"follow up","queue":true}"""), ctx, default);
        Assert.False(prompt.IsError);
        Assert.Contains("Prompt delivered", prompt.Output);
    }

    // ---------- machine ----------

    [Fact]
    public async Task MachineTools_ListCopyMoveForwardUnforward()
    {
        using var dir = new TempDir();
        var host = new StubMachineHost();
        var ctx = Context(dir, new ParityToolServices(Machines: host));

        var list = await new MachineTools.List().ExecuteAsync(Args("{}"), ctx, default);
        Assert.False(list.IsError);
        Assert.Contains("gpu", list.Output);

        var copy = await new MachineTools.Copy().ExecuteAsync(Args("""{"from":"gpu:~/a.bin","to":"/tmp/a.bin"}"""), ctx, default);
        Assert.False(copy.IsError);
        Assert.Contains("Copied", copy.Output);
        var move = await new MachineTools.Move().ExecuteAsync(Args("""{"from":"gpu:~/a.bin","to":"pro:/srv/a.bin"}"""), ctx, default);
        Assert.False(move.IsError);
        Assert.Contains("Moved", move.Output);
        Assert.Equal(2, host.Transfers.Count);
        Assert.True(host.Transfers[1].Move);

        var fail = await new MachineTools.Copy().ExecuteAsync(Args("""{"from":"bad","to":"/tmp/x"}"""), ctx, default);
        Assert.True(fail.IsError);

        var fwd = await new MachineTools.Forward().ExecuteAsync(
            Args("""{"from":{"machine":"gpu","port":8080},"to":{"machine":"local","port":9090}}"""), ctx, default);
        Assert.False(fwd.IsError);
        Assert.Contains("fwd-1", fwd.Output);
        var un = await new MachineTools.Unforward().ExecuteAsync(Args("""{"id":"fwd-1"}"""), ctx, default);
        Assert.Contains("\"removed\":true", un.Output);
    }

    [Fact]
    public async Task BuiltInTools_IncludesAllRemainingParityTools()
    {
        var tools = BuiltInTools.CreateAll();
        var names = tools.Select(t => t.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var expected in new[]
        {
            "subagent", "list_mcp_resources", "read_mcp_resource", "list_mcp_events",
            "opencode.rename", "opencode.session.move", "opencode.worktree_create", "opencode.worktree_list",
            "opencode.worktree_remove", "opencode.models", "opencode.session.create", "opencode.session.prompt",
            "machine.list", "machine.copy", "machine.move", "machine.forward", "machine.unforward",
            "structured_output",
        })
            Assert.Contains(expected, names);
        Assert.Equal(41, tools.Count);
    }
}
