using System.Text.Json;
using OpenCodeNet.Core.Tools;

namespace OpenCodeNet.Tests;

public sealed class ToolsTests : IDisposable
{
    private readonly TempDir _ws = new();
    private readonly ToolContext _ctx;

    public ToolsTests() => _ctx = new ToolContext { WorkspaceRoot = _ws.Root };

    public void Dispose() => _ws.Dispose();

    private static JsonElement Args(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    [Fact]
    public async Task Read_ReturnsNumberedLines_AndSupportsOffsetLimit()
    {
        _ws.Write("a.txt", "alpha\nbeta\ngamma\n");
        var tool = new ReadTool();

        var all = await tool.ExecuteAsync(Args("""{"path":"a.txt"}"""), _ctx, default);
        Assert.False(all.IsError);
        Assert.Contains("    1| alpha", all.Output);
        Assert.Contains("    3| gamma", all.Output);

        var slice = await tool.ExecuteAsync(Args("""{"path":"a.txt","offset":2,"limit":1}"""), _ctx, default);
        Assert.Contains("   2| beta", slice.Output);
        Assert.DoesNotContain("alpha", slice.Output);
        Assert.DoesNotContain("gamma", slice.Output);
    }

    [Fact]
    public async Task Read_RejectsPathOutsideWorkspace_AndMissingFile()
    {
        var tool = new ReadTool();
        await Assert.ThrowsAsync<ArgumentException>(() =>
            tool.ExecuteAsync(Args("""{"path":"../outside.txt"}"""), _ctx, default));

        var missing = await tool.ExecuteAsync(Args("""{"path":"nope.txt"}"""), _ctx, default);
        Assert.True(missing.IsError);
    }

    [Fact]
    public async Task Write_CreatesDirectories_AndEdit_ReplacesUniquely()
    {
        var write = new WriteTool();
        var created = await write.ExecuteAsync(Args("""{"path":"src/deep/hello.txt","content":"hello world\nhello again\n"}"""), _ctx, default);
        Assert.False(created.IsError);
        Assert.True(File.Exists(Path.Combine(_ws.Root, "src/deep/hello.txt")));

        var edit = new EditTool();
        // 多处匹配且未设置 replace_all -> 报错
        var ambiguous = await edit.ExecuteAsync(Args("""{"path":"src/deep/hello.txt","old_string":"hello","new_string":"hi"}"""), _ctx, default);
        Assert.True(ambiguous.IsError);
        Assert.Contains("出现了 2 次", ambiguous.Output);

        // 提供更多上下文 -> 唯一匹配
        var replaced = await edit.ExecuteAsync(Args("""{"path":"src/deep/hello.txt","old_string":"hello world","new_string":"hi world"}"""), _ctx, default);
        Assert.False(replaced.IsError);
        Assert.Contains("hi world", File.ReadAllText(Path.Combine(_ws.Root, "src/deep/hello.txt")));

        // replace_all 替换剩余匹配
        var all = await edit.ExecuteAsync(Args("""{"path":"src/deep/hello.txt","old_string":"hello","new_string":"hi","replace_all":true}"""), _ctx, default);
        Assert.False(all.IsError);
        Assert.DoesNotContain("hello", File.ReadAllText(Path.Combine(_ws.Root, "src/deep/hello.txt")));

        // 找不到原文
        var notFound = await edit.ExecuteAsync(Args("""{"path":"src/deep/hello.txt","old_string":"zzz","new_string":"y"}"""), _ctx, default);
        Assert.True(notFound.IsError);
    }

    [Fact]
    public async Task Glob_MatchesRecursively_AndRespectsSingleStar()
    {
        _ws.Write("root.cs", "class Root {}");
        _ws.Write("src/a.cs", "class A {}");
        _ws.Write("src/sub/b.cs", "class B {}");
        _ws.Write("src/c.ts", "export const c = 1;");
        var tool = new GlobTool();

        var recursive = await tool.ExecuteAsync(Args("""{"pattern":"**/*.cs"}"""), _ctx, default);
        Assert.False(recursive.IsError);
        Assert.Contains("root.cs", recursive.Output);
        Assert.Contains("src/a.cs", recursive.Output);
        Assert.Contains("src/sub/b.cs", recursive.Output);
        Assert.DoesNotContain("src/c.ts", recursive.Output);

        var shallow = await tool.ExecuteAsync(Args("""{"pattern":"src/*.cs"}"""), _ctx, default);
        Assert.Contains("src/a.cs", shallow.Output);
        Assert.DoesNotContain("src/sub/b.cs", shallow.Output);
    }

    [Fact]
    public async Task Grep_FindsMatches_AndFiltersByInclude()
    {
        _ws.Write("a.cs", "// TODO one\nclass A {}\n");
        _ws.Write("sub/b.cs", "// TODO two\n");
        _ws.Write("notes.txt", "TODO in text\n");
        var tool = new GrepTool();

        var csOnly = await tool.ExecuteAsync(Args("""{"pattern":"TODO","include":"*.cs"}"""), _ctx, default);
        Assert.False(csOnly.IsError);
        Assert.Contains("a.cs:1:", csOnly.Output);
        Assert.Contains("sub/b.cs:1:", csOnly.Output);
        Assert.DoesNotContain("notes.txt", csOnly.Output);

        var badRegex = await tool.ExecuteAsync(Args("""{"pattern":"("}"""), _ctx, default);
        Assert.True(badRegex.IsError);
    }

    [Fact]
    public async Task Bash_RunsCommand_AndReportsExitCode()
    {
        var tool = new BashTool();

        var ok = await tool.ExecuteAsync(Args("""{"command":"echo hello_ocnet"}"""), _ctx, default);
        Assert.False(ok.IsError);
        Assert.Contains("hello_ocnet", ok.Output);
        Assert.Contains("exit code: 0", ok.Output);

        var fail = await tool.ExecuteAsync(Args("""{"command":"exit 3"}"""), _ctx, default);
        Assert.True(fail.IsError);
        Assert.Contains("exit code: 3", fail.Output);
    }
}
