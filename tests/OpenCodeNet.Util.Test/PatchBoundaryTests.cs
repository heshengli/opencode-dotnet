using OpenCodeNet.Util;
using Xunit;

namespace OpenCodeNet.Util.Test;

public class PatchBoundaryTests
{
    private const string AddPatch = """
        *** Begin Patch
        *** Add File: hello.txt
        +line one
        +line two
        *** End Patch
        """;

    [Fact]
    public void Parse_AddFile()
    {
        var hunks = PatchUtil.Parse(AddPatch);
        var add = Assert.IsType<PatchUtil.AddHunk>(Assert.Single(hunks));
        Assert.Equal("hello.txt", add.Path);
        Assert.Equal("line one\nline two\n", add.Contents);
    }

    [Fact]
    public void Parse_DeleteFile_RejectsBodyLines()
    {
        var hunks = PatchUtil.Parse("*** Begin Patch\n*** Delete File: old.txt\n*** End Patch");
        Assert.Equal("old.txt", Assert.IsType<PatchUtil.DeleteHunk>(Assert.Single(hunks)).Path);
        var ex = Assert.Throws<PatchUtil.PatchException>(() =>
            PatchUtil.Parse("*** Begin Patch\n*** Delete File: old.txt\n+unexpected\n*** End Patch"));
        Assert.Contains("Delete hunks do not contain body lines", ex.Message);
    }

    [Fact]
    public void Parse_UpdateFile_WithMoveAndEndOfFile()
    {
        var patch = """
            *** Begin Patch
            *** Update File: a.txt
            *** Move to: b.txt
            @@
             hello
            -world
            +there
            *** End of File
            *** End Patch
            """;
        var update = Assert.IsType<PatchUtil.UpdateHunk>(Assert.Single(PatchUtil.Parse(patch)));
        Assert.Equal("a.txt", update.Path);
        Assert.Equal("b.txt", update.MovePath);
        var chunk = Assert.Single(update.Chunks);
        Assert.True(chunk.EndOfFile);
        Assert.Equal(["hello", "world"], chunk.OldLines);
        Assert.Equal(["hello", "there"], chunk.NewLines);
    }

    [Fact]
    public void Parse_RejectsInvalidBoundaries()
    {
        Assert.Contains("first line", Assert.Throws<PatchUtil.PatchException>(() =>
            PatchUtil.Parse("*** Add File: a.txt\n*** End Patch")).Message);
        Assert.Contains("last line", Assert.Throws<PatchUtil.PatchException>(() =>
            PatchUtil.Parse("*** Begin Patch\n*** Add File: a.txt\n+hi")).Message);
    }

    [Fact]
    public void Parse_StripsHeredoc()
    {
        var heredoc = "cat <<'EOF'\n" + AddPatch + "\nEOF\n";
        var add = Assert.IsType<PatchUtil.AddHunk>(Assert.Single(PatchUtil.Parse(heredoc)));
        Assert.Equal("hello.txt", add.Path);
    }

    [Fact]
    public void Derive_AppliesChunksAndPreservesBom()
    {
        var original = "\uFEFFone\ntwo\nthree\n";
        var chunks = new[]
        {
            new PatchUtil.UpdateFileChunk(["two"], ["TWO", "inserted"]),
        };
        var result = PatchUtil.Derive("a.txt", chunks, original);
        Assert.True(result.Bom);
        // Derive returns BOM-stripped content; callers re-attach BOM via JoinBom when result.Bom is true.
        Assert.Equal("one\nTWO\ninserted\nthree\n", result.Content);
        Assert.Equal("\uFEFFone\nTWO\ninserted\nthree\n", PatchUtil.JoinBom(result.Content, result.Bom));
    }

    [Fact]
    public void Derive_UsesProgressiveWhitespaceMatching()
    {
        var original = "function foo() {\n  return 1;\n}\n";
        var chunks = new[]
        {
            new PatchUtil.UpdateFileChunk(["  return 1;"], ["  return 2;"]),
        };
        Assert.Equal("function foo() {\n  return 2;\n}\n",
            PatchUtil.Derive("a.js", chunks, original).Content);
    }

    [Fact]
    public void Derive_AppendsWhenOldLinesEmpty()
    {
        var result = PatchUtil.Derive("a.txt", [new PatchUtil.UpdateFileChunk([], ["tail"])], "head\n");
        Assert.Equal("head\ntail\n", result.Content);
    }

    [Fact]
    public void Derive_ThrowsWhenContextMissing()
    {
        Assert.Throws<PatchUtil.PatchException>(() =>
            PatchUtil.Derive("a.txt", [new PatchUtil.UpdateFileChunk(["missing"], ["x"])], "head\n"));
    }

    [Fact]
    public void JoinBom_PreservesSingleBom()
    {
        Assert.Equal("\uFEFFhello", PatchUtil.JoinBom("\uFEFF\uFEFFhello", true));
        Assert.Equal("hello", PatchUtil.JoinBom("\uFEFFhello", false));
    }
}
