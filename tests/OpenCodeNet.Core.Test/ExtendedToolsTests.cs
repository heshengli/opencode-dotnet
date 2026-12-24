using System.Text.Json;
using OpenCodeNet.Core.Tools;

namespace OpenCodeNet.Tests;

public sealed class ExtendedToolsTests : IDisposable
{
    private readonly TempDir _ws = new();
    private readonly ToolContext _ctx;

    public ExtendedToolsTests() => _ctx = new ToolContext { WorkspaceRoot = _ws.Root };

    public void Dispose() => _ws.Dispose();

    private static JsonElement Args(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    [Fact]
    public void BuiltInTools_ContainsAllOriginDevTools()
    {
        var names = BuiltInTools.CreateAll().Select(t => t.Name).ToHashSet();
        foreach (var expected in new[] { "read", "write", "edit", "bash", "glob", "grep",
                                         "patch", "todowrite", "webfetch", "websearch", "filediff", "question", "skill",
                                         "session_search", "session_interrupt", "subagent", "cancel", "cd", "classify",
                                         "artifact", "automation" })
            Assert.Contains(expected, names);
    }

    [Fact]
    public async Task TodoWrite_UpdatesAndPersists()
    {
        var tool = new TodoWriteTool();
        var r = await tool.ExecuteAsync(Args("""
            {"todos":[{"content":"设计","status":"completed"},{"content":"实现","status":"in_progress"}]}
            """), _ctx, default);
        Assert.False(r.IsError);
        Assert.Contains("1/2 completed", r.Output);
        Assert.Contains("In progress: \"实现\"", r.Output);
        Assert.True(File.Exists(Path.Combine(_ws.Root, ".opencode-net", "todos.json")));
    }

    [Fact]
    public async Task Patch_AddUpdateMoveDelete()
    {
        var tool = new PatchTool();
        var patch = """
            *** Begin Patch
            *** Add File: src/a.txt
            +hello
            +world
            *** Update File: src/a.txt
            @@ hello
            -world
            +OpenCode
            *** Move to: src/b.txt
            *** Delete File: src/old.txt
            *** End Patch
            """;
        _ws.Write("src/old.txt", "bye");
        var r = await tool.ExecuteAsync(Args(JsonSerializer.Serialize(new { patch })), _ctx, default);
        Assert.False(r.IsError);
        Assert.Contains("Moved src/a.txt -> src/b.txt", r.Output);
        Assert.Equal("hello\nOpenCode\n", File.ReadAllText(Path.Combine(_ws.Root, "src/b.txt")));
        Assert.False(File.Exists(Path.Combine(_ws.Root, "src/old.txt")));
    }

    [Fact]
    public async Task FileDiff_ShowsInsertionsAndDeletions()
    {
        var tool = new FileDiffTool();
        var r = await tool.ExecuteAsync(Args("""
            {"oldText":"a\nb\nc","newText":"a\nB\nc\nd"}
            """), _ctx, default);
        Assert.False(r.IsError);
        Assert.Contains("-", r.Output);
        Assert.Contains("+", r.Output);
        Assert.Contains("B", r.Output);
    }

    [Fact]
    public async Task Question_FormatsOptions()
    {
        var tool = new QuestionTool();
        var r = await tool.ExecuteAsync(Args("""
            {"questions":[{"question":"用哪种方案？","options":[{"label":"A 方案"},{"label":"B 方案"}]}]}
            """), _ctx, default);
        Assert.False(r.IsError);
        Assert.Contains("用哪种方案？", r.Output);
        Assert.Contains("A. A 方案", r.Output);
        Assert.Contains("B. B 方案", r.Output);
    }

    [Fact]
    public async Task Skill_LoadsSkillMdAndRejectsBadId()
    {
        var tool = new SkillTool();
        _ws.Write(".opencode-net/skills/review/SKILL.md", "# Review\n检查代码质量");
        var ok = await tool.ExecuteAsync(Args("""{"id":"review"}"""), _ctx, default);
        Assert.False(ok.IsError);
        Assert.Contains("检查代码质量", ok.Output);
        var bad = await tool.ExecuteAsync(Args("""{"id":"../escape"}"""), _ctx, default);
        Assert.True(bad.IsError);
    }

    [Fact]
    public async Task WebFetch_RejectsInvalidUrl()
    {
        var tool = new WebFetchTool();
        var r = await tool.ExecuteAsync(Args("""{"url":"file:///etc/passwd"}"""), _ctx, default);
        Assert.True(r.IsError);
    }

    [Fact]
    public void ToolInputs_FingerprintCoversExtendedTools()
    {
        Assert.Contains("Begin Patch", ToolInputs.Fingerprint("patch", Args("""{"patch":"*** Begin Patch"}""")));
        Assert.Contains("review", ToolInputs.Fingerprint("skill", Args("""{"id":"review"}""")));
        Assert.Contains("dotnet", ToolInputs.Fingerprint("websearch", Args("""{"query":"dotnet 10"}""")));
    }
}
