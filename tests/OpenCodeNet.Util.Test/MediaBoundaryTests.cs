using OpenCodeNet.Util;
using Xunit;

namespace OpenCodeNet.Util.Test;

public class MediaBoundaryTests
{
    [Theory]
    [InlineData("/a/b.png", "image/png", "image")]
    [InlineData("/a/b.svg", "image/svg+xml", "svg")]
    [InlineData("/a/b.pdf", "application/pdf", "pdf")]
    [InlineData("/a/b.md", "text/markdown", "markdown")]
    [InlineData("/a/b.csv", "text/csv", "table")]
    [InlineData("/a/b.docx", "application/vnd.openxmlformats-officedocument.wordprocessingml.document", "document")]
    [InlineData("/a/b.ttf", "font/ttf", "font")]
    [InlineData("/a/b.mp4", "video/mp4", "video")]
    [InlineData("/a/b.unknown", null, "text")]
    public void Artifact_MimeAndKind(string path, string? mime, string kind)
    {
        Assert.Equal(mime, Artifact.Mime(path));
        Assert.Equal(kind, Artifact.Kind(path));
    }

    [Theory]
    [InlineData("image/png", "image")]
    [InlineData("audio/ogg; codecs=opus", "audio")]
    [InlineData("video/mp4", "video")]
    [InlineData("application/zip", "document")]
    [InlineData("application/octet-stream", null)]
    [InlineData("text/plain", null)]
    public void Media_AssetType_FromMime(string mime, string? expected) =>
        Assert.Equal(expected, Media.AssetType(mime));

    [Fact]
    public void Media_AssetType_SniffsGenericMimeFromName()
    {
        Assert.Equal("image", Media.AssetType("application/octet-stream", "shot.PNG"));
        Assert.Null(Media.AssetType("application/octet-stream", "notes.txt"));
    }

    [Fact]
    public void Media_MentionedAssets_ExtractsUniqueMentionsAndCandidates()
    {
        var result = Media.MentionedAssets(
            ["saved `out/pic.png` and out/pic.png, see [report](docs/report.pdf)", "```\nexample.png\n```"],
            "/workspace/project");
        Assert.Equal(2, result.Count);
        Assert.Equal(2, result[0].Count); // unique media mentions: out/pic.png and docs/report.pdf
        Assert.Equal("image/png", result[0][0].Mime);
        Assert.Equal("out/pic.png", result[0][0].Text);
        Assert.Contains("/workspace/project/out/pic.png", result[0][0].Candidates);
        Assert.Equal("application/pdf", result[0][1].Mime);
        Assert.Empty(result[1]); // fenced code ignored
    }

    [Fact]
    public void Media_NetworkPathAndFileUrlPath()
    {
        Assert.True(Media.NetworkPath(@"\\server\share\a.png"));
        Assert.True(Media.NetworkPath("//host/a.png"));
        Assert.False(Media.NetworkPath("/local/a.png"));
        Assert.Equal("C:/a.png", Media.FileUrlPath("file:///C:/a.png"));
        Assert.Null(Media.FileUrlPath("file://host/a.png"));
        Assert.Null(Media.FileUrlPath("file:///a.png#frag"));
        Assert.Null(Media.FileUrlPath("https://example.com/a.png"));
    }

    [Fact]
    public void SessionUtil_SessionMentions_ParsesCompleteIds()
    {
        var id = "ses_" + new string('A', 26);
        var matches = SessionUtil.SessionMentions($"see @session:{id} and {id}");
        Assert.Equal(2, matches.Count);
        Assert.Equal(id, matches[0].Id);
        Assert.Equal(id, SessionUtil.ParseSessionMention($"@session:{id}"));
        Assert.Null(SessionUtil.ParseSessionMention($"prefix {id}"));
        Assert.Equal(id, SessionUtil.ParseSessionId($"  {id}  "));
        Assert.Equal($"@session:{id}", SessionUtil.SerializeSessionMention(id));
        Assert.Null(SessionUtil.ParseSessionId("short"));
    }

    [Fact]
    public void SessionUtil_FallbackTitles()
    {
        var created = new DateTimeOffset(2025, 3, 1, 10, 20, 30, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var fallback = SessionUtil.WithTimestampedFallback(null, null, created);
        Assert.Equal("New session - 2025-03-01T10:20:30.000Z", fallback);
        Assert.Equal("New session", SessionUtil.DisplayLabel(fallback, null));
        Assert.True(SessionUtil.IsFallbackTitle(fallback));
        Assert.True(SessionUtil.IsExactRootFallback(null, created));
        Assert.True(SessionUtil.IsExactRootFallback(fallback, created));
        Assert.Equal("Child session", SessionUtil.DisplayLabel(null, "ses_parent"));
    }

    [Fact]
    public void SessionUtil_TurnDurationAndCacheHitPercent()
    {
        var prompt = new SessionUtil.TurnMessage("u1", "user", 1000);
        var assistant = new SessionUtil.TurnMessage("a1", "assistant", 1500, Completed: 4500,
            OutputTokens: 100, ReasoningTokens: 20, CacheRead: 90, CacheWrite: 10, InputTokens: 100);
        var messages = new[] { prompt, assistant };
        Assert.Equal(3500, SessionUtil.Duration(messages, assistant));
        // cache.read / (input + cache.read + cache.write) * 100 = 90 / 200 * 100 = 45
        Assert.Equal(45.0, SessionUtil.CacheHitPercent(100, 90, 10));
        Assert.Null(SessionUtil.CacheHitPercent(0, 0, 0));
    }

    [Fact]
    public void SessionUtil_TokensPerSecond_UsesDecodeWindow()
    {
        var prompt = new SessionUtil.TurnMessage("u1", "user", 0);
        var assistant = new SessionUtil.TurnMessage("a1", "assistant", 100,
            FirstToken: 1000, Streamed: 2000, Completed: 2000,
            OutputTokens: 100, ReasoningTokens: 0);
        var rate = SessionUtil.TokensPerSecond([prompt, assistant], assistant);
        Assert.NotNull(rate);
        Assert.Equal(100.0, rate!.Value, 3);
    }

    [Fact]
    public void SessionUtil_FirstAllowedGoModel_GatesGlobalRegionModels()
    {
        var models = new[]
        {
            ("deepseek-v4-pro", "active"),
            ("deepseek-v4-flash", "active"),
            ("go-local", "deprecated"),
            ("go-ok", "active"),
        };
        var chosen = SessionUtil.FirstAllowedGoModel(models,
            m => ("opencode-go", m.Item1, m.Item2));
        Assert.Equal(("go-ok", "active"), chosen);
    }
}
