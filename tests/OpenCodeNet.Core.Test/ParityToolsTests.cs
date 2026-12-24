using System.Text.Json;
using OpenCodeNet.Core.Tools;

namespace OpenCodeNet.Tests;

public sealed class ParityToolsTests : IDisposable
{
    private readonly TempDir _ws = new();
    private readonly ToolContext _ctx;

    public ParityToolsTests() => _ctx = new ToolContext { WorkspaceRoot = _ws.Root };
    public void Dispose() => _ws.Dispose();

    private static JsonElement Args(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    [Fact]
    public async Task SessionSearch_And_Interrupt()
    {
        var store = new OpenCodeNet.Core.Sessions.SessionStore(_ws.Root);
        var s = OpenCodeNet.Core.Sessions.Session.New(OpenCodeNet.Core.Agents.AgentKind.Build, "m");
        s.Title = "修复登录崩溃";
        await store.SaveAsync(s);

        var search = new SessionSearchTool();
        var r = await search.ExecuteAsync(Args("""{"query":"登录"}"""), _ctx, default);
        Assert.False(r.IsError);
        Assert.Contains("修复登录崩溃", r.Output);

        var interrupt = new SessionInterruptTool();
        var ok = await interrupt.ExecuteAsync(Args(JsonSerializer.Serialize(new { sessionID = s.Id })), _ctx, default);
        Assert.False(ok.IsError);
        var bad = await interrupt.ExecuteAsync(Args("""{"sessionID":"missing"}"""), _ctx, default);
        Assert.True(bad.IsError);
    }

    [Fact]
    public async Task Subagent_PersistsTask()
    {
        var jobs = new OpenCodeNet.Core.Media.MediaJobRegistry();
        var tool = new SubagentTool(jobs);
        var r = await tool.ExecuteAsync(Args("""
            {"agent":"explore","description":"扫描代码","prompt":"列出所有 .cs 文件"}
            """), _ctx, default);
        Assert.False(r.IsError);
        Assert.Contains("sessionID:", r.Output);
        Assert.Contains("<background-result kind=\"subagent\">", r.Output);
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(_ws.Root, ".opencode-net", "subagent-sessions"), "*.json"));
        var job = Assert.Single(jobs.List());
        var done = await jobs.WaitAsync(job.Id, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("completed", done.State);
        Assert.Contains("kind=\"subagent\"", done.Notice!);
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(_ws.Root, ".opencode-net", "subagents"), "*.json"));
    }

    [Fact]
    public async Task Cancel_CancelsRegisteredWork()
    {
        var reg = new BackgroundWorkRegistry();
        using var cts = new CancellationTokenSource();
        reg.Register("job-1", cts);
        var tool = new CancelTool(reg);
        var r = await tool.ExecuteAsync(Args("""{"ids":["job-1","unknown"]}"""), _ctx, default);
        Assert.False(r.IsError);
        Assert.Contains("Cancelled job-1", r.Output);
        Assert.True(cts.IsCancellationRequested);
    }

    [Fact]
    public async Task Cd_And_Classify()
    {
        _ws.Write("sub/a.txt", "x");
        var cd = new CdTool();
        var r = await cd.ExecuteAsync(Args("""{"path":"sub"}"""), _ctx, default);
        Assert.False(r.IsError);
        Assert.Contains(Path.Combine(_ws.Root, "sub"), r.Output);
        var reset = await cd.ExecuteAsync(Args("""{"path":null}"""), _ctx, default);
        Assert.Contains(_ws.Root, reset.Output);

        var cls = new ClassifyTool();
        var c = await cls.ExecuteAsync(Args("""{"input":"fix the bug in login","labels":["bugfix","docs","feature"]}"""), _ctx, default);
        Assert.False(c.IsError);
        Assert.Contains("bugfix", c.Output);
    }

    [Fact]
    public async Task Artifact_And_Automation()
    {
        var art = new ArtifactTool();
        var a = await art.ExecuteAsync(Args("""{"title":"设计文档","type":"text/markdown","content":"# 标题"}"""), _ctx, default);
        Assert.False(a.IsError);
        Assert.Contains("Artifact", a.Output);
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(_ws.Root, ".opencode-net", "artifacts"), "*.json"));

        var auto = new AutomationTool();
        var created = await auto.ExecuteAsync(Args("""
            {"action":"add","name":"构建","prompt":"dotnet build","trigger":"cron","schedule":"0 9 * * *"}
            """), _ctx, default);
        Assert.False(created.IsError);
        var list = await auto.ExecuteAsync(Args("""{"action":"list"}"""), _ctx, default);
        Assert.Contains("构建", list.Output);
    }
}
