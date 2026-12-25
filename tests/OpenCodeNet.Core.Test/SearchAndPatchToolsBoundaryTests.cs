using System.Text.Json;
using OpenCodeNet.Core.Tools;

namespace OpenCodeNet.Tests;

/// <summary>对齐上游 tool-search / tool-search-target-environment / tool-patch / tool-file-diff / tool-glob 边界场景。</summary>
public sealed class SearchAndPatchToolsBoundaryTests : IDisposable
{
    private readonly TempDir _ws = new();
    private readonly ToolContext _ctx;

    public SearchAndPatchToolsBoundaryTests() => _ctx = new ToolContext { WorkspaceRoot = _ws.Root };
    public void Dispose() => _ws.Dispose();

    private static JsonElement Args(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    [Fact]
    public async Task Glob_RespectsDoubleStar_AndSkipsIgnoredDirs()
    {
        _ws.Write("src/a.cs", "a");
        _ws.Write("src/deep/b.cs", "b");
        _ws.Write("node_modules/pkg/c.cs", "c");
        _ws.Write(".git/hooks/d.cs", "d");
        var tool = new GlobTool();

        var res = await tool.ExecuteAsync(Args("""{"pattern":"**/*.cs"}"""), _ctx, default);
        Assert.False(res.IsError);
        Assert.Contains("src/a.cs", res.Output);
        Assert.Contains("src/deep/b.cs", res.Output);
        Assert.DoesNotContain("node_modules", res.Output);
        Assert.DoesNotContain(".git", res.Output);
    }

    [Fact]
    public async Task Glob_PathScope_AndLimit()
    {
        _ws.Write("src/1.cs", "1");
        _ws.Write("src/2.cs", "2");
        _ws.Write("lib/3.cs", "3");
        var tool = new GlobTool();

        // pattern 始终相对工作区根匹配，path 限定枚举范围
        var scoped = await tool.ExecuteAsync(Args("""{"pattern":"src/*.cs","path":"src"}"""), _ctx, default);
        Assert.Contains("src/1.cs", scoped.Output);
        Assert.Contains("src/2.cs", scoped.Output);
        Assert.DoesNotContain("lib/3.cs", scoped.Output);

        var limited = await tool.ExecuteAsync(Args("""{"pattern":"**/*.cs","limit":1}"""), _ctx, default);
        Assert.Contains("仅显示前 1 个", limited.Output);
    }

    [Fact]
    public async Task Glob_MissingDirectory_ReturnsError_AndNoMatchReturnsMessage()
    {
        var tool = new GlobTool();
        var missing = await tool.ExecuteAsync(Args("""{"pattern":"*","path":"nope"}"""), _ctx, default);
        Assert.True(missing.IsError);
        var none = await tool.ExecuteAsync(Args("""{"pattern":"**/*.zzz"}"""), _ctx, default);
        Assert.False(none.IsError);
        Assert.Contains("没有匹配", none.Output);
    }

    [Fact]
    public async Task Grep_IncludeFilter_LineNumbers_AndLimit()
    {
        _ws.Write("a.cs", "hello world\nfoo bar\nhello again\n");
        _ws.Write("b.txt", "hello txt\n");
        var tool = new GrepTool();

        var cs = await tool.ExecuteAsync(Args("""{"pattern":"hello","include":"*.cs"}"""), _ctx, default);
        Assert.False(cs.IsError);
        Assert.Contains("a.cs:1: hello world", cs.Output);
        Assert.Contains("a.cs:3: hello again", cs.Output);
        Assert.DoesNotContain("b.txt", cs.Output);

        var limited = await tool.ExecuteAsync(Args("""{"pattern":"hello","limit":1}"""), _ctx, default);
        Assert.Contains("已截断到前 1 条", limited.Output);
    }

    [Fact]
    public async Task Grep_InvalidRegex_ReturnsError_AndBinaryFileSkipped()
    {
        _ws.Write("x.cs", "abc\n");
        var tool = new GrepTool();
        var bad = await tool.ExecuteAsync(Args("""{"pattern":"[unclosed"}"""), _ctx, default);
        Assert.True(bad.IsError);
        Assert.Contains("非法正则", bad.Output);

        var binary = Path.Combine(_ws.Root, "bin.dat");
        File.WriteAllBytes(binary, new byte[] { 1, 0, 2, (byte)'a' });
        var res = await tool.ExecuteAsync(Args("""{"pattern":"a"}"""), _ctx, default);
        Assert.False(res.IsError);
        Assert.DoesNotContain("bin.dat", res.Output);
    }

    [Fact]
    public async Task Patch_AddUpdateDeleteMove_AndAnchor()
    {
        var tool = new PatchTool();
        var add = await tool.ExecuteAsync(Args("""
        {"patch":"*** Begin Patch\n*** Add File: notes.txt\n+alpha\n+beta\n*** End Patch"}
        """), _ctx, default);
        Assert.False(add.IsError);
        Assert.Equal("alpha\nbeta\n", File.ReadAllText(Path.Combine(_ws.Root, "notes.txt")).Replace("\r\n", "\n"));

        var upd = await tool.ExecuteAsync(Args("""
        {"patch":"*** Begin Patch\n*** Update File: notes.txt\n@@ alpha\n-alpha\n+ALPHA\n*** End Patch"}
        """), _ctx, default);
        Assert.False(upd.IsError);
        Assert.Equal("ALPHA\nbeta\n", File.ReadAllText(Path.Combine(_ws.Root, "notes.txt")));

        var mov = await tool.ExecuteAsync(Args("""
        {"patch":"*** Begin Patch\n*** Update File: notes.txt\n*** Move to: moved.txt\n@@ ALPHA\n-ALPHA\n+HEAD\n*** End Patch"}
        """), _ctx, default);
        Assert.False(mov.IsError);
        Assert.False(File.Exists(Path.Combine(_ws.Root, "notes.txt")));
        Assert.Equal("HEAD\nbeta\n", File.ReadAllText(Path.Combine(_ws.Root, "moved.txt")));

        var del = await tool.ExecuteAsync(Args("""
        {"patch":"*** Begin Patch\n*** Delete File: moved.txt\n*** End Patch"}
        """), _ctx, default);
        Assert.False(del.IsError);
        Assert.False(File.Exists(Path.Combine(_ws.Root, "moved.txt")));
    }

    [Fact]
    public async Task Patch_InvalidHeader_AnchorMissing_AndAddLinePrefix_ReturnErrors()
    {
        var tool = new PatchTool();
        var noHeader = await tool.ExecuteAsync(Args("""{"patch":"*** Update File: a.txt"}"""), _ctx, default);
        Assert.True(noHeader.IsError);
        Assert.Contains("Begin Patch", noHeader.Output);

        _ws.Write("a.txt", "one\ntwo\n");
        var badAnchor = await tool.ExecuteAsync(Args("""
        {"patch":"*** Begin Patch\n*** Update File: a.txt\n@@ missing-anchor\n-one\n+X\n*** End Patch"}
        """), _ctx, default);
        Assert.True(badAnchor.IsError);
        Assert.Contains("找不到锚点", badAnchor.Output);

        var badAdd = await tool.ExecuteAsync(Args("""
        {"patch":"*** Begin Patch\n*** Add File: b.txt\nno-plus\n*** End Patch"}
        """), _ctx, default);
        Assert.True(badAdd.IsError);
        Assert.Contains("必须以 + 开头", badAdd.Output);
    }

    [Fact]
    public async Task FileDiff_TextMode_ShowsAddedDeletedLines_AndNoDiffMessage()
    {
        var tool = new FileDiffTool();
        var diff = await tool.ExecuteAsync(Args("""{"oldText":"a\nb\nc\n","newText":"a\nB\nc\nd\n"}"""), _ctx, default);
        Assert.False(diff.IsError);
        Assert.Contains("-", diff.Output);
        Assert.Contains("+", diff.Output);
        Assert.Contains("b", diff.Output);
        Assert.Contains("B", diff.Output);

        var same = await tool.ExecuteAsync(Args("""{"oldText":"same","newText":"same"}"""), _ctx, default);
        Assert.Contains("无差异", same.Output);
    }

    [Fact]
    public async Task FileDiff_PathMode_MissingFileReturnsError()
    {
        _ws.Write("old.txt", "x\n");
        var tool = new FileDiffTool();
        var missing = await tool.ExecuteAsync(Args("""{"path1":"old.txt","path2":"nope.txt"}"""), _ctx, default);
        Assert.True(missing.IsError);
        _ws.Write("new.txt", "y\n");
        var ok = await tool.ExecuteAsync(Args("""{"path1":"old.txt","path2":"new.txt"}"""), _ctx, default);
        Assert.False(ok.IsError);
        Assert.Contains("-", ok.Output);
        Assert.Contains("+", ok.Output);
    }
}
