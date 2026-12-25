using OpenCodeNet.Util;
using Xunit;

namespace OpenCodeNet.Util.Test;

public class PathBoundaryTests
{
    [Theory]
    [InlineData("/a/b/c.txt", "c.txt")]
    [InlineData("C:\\a\\b\\", "b")]
    [InlineData("", "")]
    [InlineData(null, "")]
    [InlineData("///", "")]
    public void GetFilename_HandlesSeparators(string? path, string expected) =>
        Assert.Equal(expected, PathUtil.GetFilename(path));

    [Theory]
    [InlineData("/a/b/c.txt", "/a/b/")]
    [InlineData("C:\\a\\b", "C:/a/")]
    [InlineData("file.txt", "/")]
    [InlineData("", "")]
    public void GetDirectory_HandlesSeparators(string path, string expected) =>
        Assert.Equal(expected, PathUtil.GetDirectory(path));

    [Fact]
    public void GetFilenameTruncated_PreservesExtension()
    {
        Assert.Equal("very-long-….txt", PathUtil.GetFilenameTruncated("/a/very-long-filename.txt", 15));
        Assert.Equal("file.txt", PathUtil.GetFilenameTruncated("/a/file.txt"));
        Assert.Equal("abc…", PathUtil.GetFilenameTruncated("abcdefgh", 4));
    }

    [Fact]
    public void TruncateMiddle_KeepsHeadAndTail()
    {
        Assert.Equal("abcdefghij", PathUtil.TruncateMiddle("abcdefghij", 20));
        Assert.Equal("abc…ijk", PathUtil.TruncateMiddle("abcdefghijk", 7));
        Assert.Equal("", PathUtil.TruncateMiddle("abc", 0));
    }

    [Theory]
    [InlineData(@"C:\A\B\", "C:/A/B")]
    [InlineData("/a/b///", "/a/b")]
    [InlineData("/", "/")]
    public void ComparablePath_NormalizesSeparators(string input, string expected) =>
        Assert.Equal(expected, PathUtil.ComparablePath(input));

    [Fact]
    public void ContainsDirectory_WindowsCaseInsensitive()
    {
        Assert.True(PathUtil.ContainsDirectory(@"C:\Work", @"c:\work\sub\file.txt"));
        Assert.True(PathUtil.SameDirectory(@"C:\Work\", @"c:/WORK"));
        Assert.False(PathUtil.ContainsDirectory(@"C:\Work", @"C:\Work2\file.txt"));
        Assert.True(PathUtil.ContainsDirectory("/a", "/a"));
    }

    [Theory]
    [InlineData("gpu:/work/a.png", "gpu", "/work/a.png")]
    [InlineData("gpu:~/a.png", "gpu", "~/a.png")]
    [InlineData("win:C:\\a.png", "win", "C:\\a.png")]
    [InlineData("wrk_abc123:/a.png", "wrk_abc123", "/a.png")]
    [InlineData("local:/a.png", null, null)]
    [InlineData("C:\\a.png", null, null)]
    [InlineData("https://example.com/a.png", null, null)]
    [InlineData("gpu://server/share", null, null)]
    [InlineData("gpu:relative", null, null)]
    public void ParseMachinePath_ValidatesMachineAndPath(string text, string? machine, string? path)
    {
        var parsed = PathUtil.ParseMachinePath(text);
        Assert.Equal(machine, parsed?.Machine);
        Assert.Equal(path, parsed?.Path);
        Assert.Equal(machine is not null, PathUtil.IsMachinePath(text));
    }

    [Fact]
    public void MachineFileUrl_ConvertsWindowsSeparators()
    {
        Assert.Equal("https://srv/api/experimental/machine/file/read?path=win%3AC%3A%2Fwork%2Fa.png",
            PathUtil.MachineFileUrl("https://srv/", "win:C:\\work\\a.png"));
        Assert.Null(PathUtil.MachineFileUrl("https://srv", "C:\\a.png"));
    }

    [Fact]
    public void EncodeFilePath_PreservesDriveColon()
    {
        Assert.Equal("/C:/my%20dir/a.txt", PathUtil.EncodeFilePath("C:\\my dir\\a.txt"));
        Assert.Equal("/a/b%20c.txt", PathUtil.EncodeFilePath("/a/b c.txt"));
    }

    [Theory]
    [InlineData("file.ts#L10-L20", "file.ts", 10, 20)]
    [InlineData("file.ts:15:3-25:4", "file.ts", 15, 25)]
    [InlineData("file.ts#L5C3", "file.ts", 5, 5)]
    [InlineData("C:\\a.ts:12", "C:\\a.ts", 12, 12)]
    public void ParsePathLineSuffix_ExtractsRange(string input, string path, int start, int end)
    {
        var result = PathUtil.ParsePathLineSuffix(input);
        Assert.Equal(path, result.Path);
        Assert.Equal(new LineRange(start, end), result.Selection);
    }

    [Fact]
    public void ParsePathLineSuffix_RejectsOutOfRange()
    {
        Assert.Null(PathUtil.ParsePathLineSuffix("file.ts#L0").Selection);
        Assert.Null(PathUtil.ParsePathLineSuffix("file.ts#L2000000").Selection);
        Assert.True(PathUtil.IsLineRangeHash("#L10-L20"));
        Assert.False(PathUtil.IsLineRangeHash("L10"));
    }

    [Theory]
    [InlineData("**/*.ts", "src/a/b.ts", true)]
    [InlineData("**/*.ts", "src/a/b.txt", false)]
    [InlineData("src/*.{ts,cs}", "src/a.cs", true)]
    [InlineData("src/*.{ts,cs}", "src/a.js", false)]
    [InlineData("a?c.txt", "abc.txt", true)]
    [InlineData("a?c.txt", "ac.txt", false)]
    [InlineData("*", ".hidden", true)]
    public void GlobMatch_CompilesPatterns(string pattern, string path, bool expected) =>
        Assert.Equal(expected, GlobUtil.Match(pattern, path));

    [Fact]
    public void GlobMatch_DotFalseExcludesHidden()
    {
        Assert.False(GlobUtil.Match("*", ".hidden", dot: false));
        Assert.True(GlobUtil.Match(".*", ".hidden", dot: false));
    }

    [Fact]
    public void GlobUtil_Matcher_ReusesCompiledPattern()
    {
        var matcher = GlobUtil.Matcher("**/*.json");
        Assert.True(matcher("a/b/c.json"));
        Assert.False(matcher("a/b/c.yaml"));
    }

    [Fact]
    public void GlobUtil_Scan_FindsNestedFiles()
    {
        var root = Path.Combine(Path.GetTempPath(), "ocn-glob-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "sub"));
            File.WriteAllText(Path.Combine(root, "a.cs"), "");
            File.WriteAllText(Path.Combine(root, "sub", "b.cs"), "");
            File.WriteAllText(Path.Combine(root, "sub", "c.txt"), "");
            var found = GlobUtil.Scan("**/*.cs", new GlobUtil.Options { Cwd = root });
            Assert.Equal(2, found.Count);
            Assert.Contains("a.cs", found);
            Assert.Contains("sub/b.cs", found);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void BinaryUtil_SearchAndInsert_KeepSortedOrder()
    {
        var items = new List<(string Id, int Value)> { ("a", 1), ("c", 3) };
        var miss = BinaryUtil.Search(items, "b", x => x.Id);
        Assert.False(miss.Found);
        Assert.Equal(1, miss.Index);
        BinaryUtil.Insert(items, (Id: "b", Value: 2), x => x.Id);
        Assert.Equal(["a", "b", "c"], items.Select(x => x.Id));
        Assert.True(BinaryUtil.Search(items, "c", x => x.Id).Found);
    }

    [Fact]
    public void Bom_SplitJoinAndSyncBytes()
    {
        var split = Bom.Split("\uFEFF\uFEFFhello");
        Assert.True(split.Bom);
        Assert.Equal("hello", split.Text);
        Assert.Equal("\uFEFFhello", Bom.Join("hello", true));
        Assert.Equal("hello", Bom.Join("\uFEFFhello", false));
        Assert.True(Bom.Has([0xEF, 0xBB, 0xBF, 0x61]));
        Assert.False(Bom.Has([0x61]));
        var synced = Bom.SyncBytes(Bom.Encode("\uFEFFhello"), false);
        Assert.Equal("hello", synced.Text);
        Assert.NotNull(synced.Bytes);
        Assert.Equal("hello", Bom.DecodeBytes(synced.Bytes!).Text);
    }
}
