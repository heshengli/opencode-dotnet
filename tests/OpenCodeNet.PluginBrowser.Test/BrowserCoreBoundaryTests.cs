using OpenCodeNet.PluginBrowser;

namespace OpenCodeNet.PluginBrowser.Test;

public class BrowserCoreBoundaryTests
{
    [Theory]
    [InlineData("tabs.list", "*", false, true)]
    [InlineData("", "*", false, true)]
    [InlineData("tabs.list", "tabs.*", false, true)]
    [InlineData("tabs.", "tabs.*", false, true)]
    [InlineData("files.upload", "tabs.*", false, false)]
    [InlineData("a/b/c.env", "*.env", false, true)]
    [InlineData("first\nsecond", "first*", false, true)]
    [InlineData("tabs.open", "tabs.ope?", false, true)]
    [InlineData("tabs.ope", "tabs.ope?", false, false)]
    [InlineData("tabs.opens", "tabs.ope?", false, false)]
    [InlineData("git push", "git push *", false, true)]
    [InlineData("git push origin dev", "git push *", false, true)]
    [InlineData("git pushx", "git push *", false, false)]
    [InlineData("git push", "git push*", false, true)]
    [InlineData("git pushx", "git push*", false, true)]
    [InlineData(@"C:\Users\x\project\a.ts", "C:/Users/x/project/*", false, true)]
    [InlineData("C:/Users/x/project/a.ts", @"C:\Users\x\*", false, true)]
    [InlineData(@"C:\Users\y\a.ts", "C:/Users/x/*", false, false)]
    [InlineData("browser", "b.owser", false, false)]
    [InlineData("b.owser", "b.owser", false, true)]
    [InlineData("a+b(c)[d]{e}|f^g$h", "a+b(c)[d]{e}|f^g$h", false, true)]
    [InlineData("browsers", "browser", false, false)]
    [InlineData("a browser", "browser", false, false)]
    [InlineData(".OPENCODE/x", ".opencode/*", false, false)]
    [InlineData(".OPENCODE/x", ".opencode/*", true, true)]
    [InlineData("Tabs.List", "tabs.list", false, false)]
    [InlineData("Tabs.List", "tabs.list", true, true)]
    public void WildcardMatchesCorePermissionRules(string input, string pattern, bool ignoreCase, bool expected)
    {
        Assert.Equal(expected, Wildcard.Match(input, pattern, ignoreCase));
    }

    [Fact]
    public void RemotePathNamesSessionInAnyCaseAndPreservesPathCase()
    {
        var prefix = PreviewPath.WorkspacePrefix("ses_AbC123");
        Assert.Equal("workspace://ses_abc123/", prefix);
        foreach (var address in new[]
                 {
                     "workspace://ses_abc123/site/page.html",
                     "workspace://ses_AbC123/site/page.html",
                     "WORKSPACE://SES_ABC123/site/page.html",
                 })
            Assert.Equal("site/page.html", PreviewPath.RemotePath(address, prefix));
        Assert.Null(PreviewPath.RemotePath("workspace://ses_other/site/page.html", prefix));
        Assert.Equal("Site/Page.html", PreviewPath.RemotePath("workspace://ses_abc123/Site/Page.html", prefix));
        Assert.Null(PreviewPath.RemotePath("workspace://ses_abc123/%2fetc/passwd", prefix));
        Assert.Null(PreviewPath.RemotePath("workspace://ses_abc123/a/../x", prefix));
    }

    [Theory]
    [InlineData("src/aux.html", false, true)]
    [InlineData("icons/CON.svg", false, true)]
    [InlineData("12:00.png", false, true)]
    [InlineData("trailing.", false, true)]
    [InlineData("src/aux.html", true, false)]
    [InlineData("icons/CON.svg", true, false)]
    [InlineData("12:00.png", true, false)]
    [InlineData("trailing.", true, false)]
    [InlineData("a/../x", false, false)]
    [InlineData("C:/foo", false, false)]
    [InlineData("/a", false, false)]
    [InlineData("a//b", false, false)]
    [InlineData(@"a\b", false, false)]
    [InlineData("a\0b", false, false)]
    public void PreviewPathValidatesDiskOwnerRules(string path, bool windows, bool expected)
    {
        Assert.Equal(expected, PreviewPath.IsValid(path, windows));
    }

    [Fact]
    public void WorkspaceTargetRequiresLexicalAndPhysicalContainment()
    {
        var root = Path.Combine(Path.GetTempPath(), "ocn-ws", Guid.NewGuid().ToString("N"));
        var sub = Path.Combine(root, "site");
        Directory.CreateDirectory(sub);
        var file = Path.Combine(sub, "index.html");
        File.WriteAllText(file, "<html/>");
        try
        {
            Assert.Equal(Path.GetFullPath(file), Workspace.Target(file, [root]));
            Assert.Null(Workspace.Target(file, [Path.Combine(root, "site", "nested")]));
            Assert.Null(Workspace.Target(Path.Combine(root, "..", "outside.html"), [root]));
            Assert.Equal(Path.GetFullPath(file), Workspace.Target(file, [Path.Combine(root, "other"), root]));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void BrowserOperationsExposesAll44UpstreamOperations()
    {
        Assert.Equal(44, BrowserRpc.Operations.Count);
        Assert.Equal(44, BrowserRpc.ByName.Count);
        Assert.Equal("tabs.list", BrowserRpc.Operations[0].Name);
        Assert.Equal("lighthouse", BrowserRpc.Operations[^1].Name);
        foreach (var name in new[]
                 {
                     "tabs.open", "navigate", "snapshot", "evaluate", "click", "fill_form",
                     "files.upload", "network.list", "trace.start", "cpu.analyze", "heap.query", "lighthouse",
                 })
        {
            Assert.True(BrowserRpc.Exists(name), name);
            Assert.False(string.IsNullOrEmpty(BrowserRpc.ByName[name].Description), name);
        }
        Assert.False(BrowserRpc.Exists("not.an.operation"));
    }

    [Fact]
    public void TypedIdentifiersValidatePatterns()
    {
        Assert.True(BrowserRpc.IsTabID("tab_123e4567-e89b-12d3-a456-426614174000"));
        Assert.False(BrowserRpc.IsTabID("tab_ABC"));
        Assert.True(BrowserRpc.IsRef("e1"));
        Assert.True(BrowserRpc.IsRef("@e42"));
        Assert.False(BrowserRpc.IsRef("e0"));
        Assert.True(BrowserRpc.IsFileID("file_123e4567-e89b-12d3-a456-426614174000"));
        Assert.False(BrowserRpc.IsFileID("file_1"));
    }

    [Fact]
    public void ExtensionOriginAndRefusalGuardExtensionPages()
    {
        Assert.True(BrowserRpc.ExtensionOrigin("chrome-extension://abcd/page.html"));
        Assert.True(BrowserRpc.ExtensionOrigin("moz-extension://abcd/page.html"));
        Assert.True(BrowserRpc.ExtensionOrigin("blob:chrome-extension://abcd/page.html"));
        Assert.False(BrowserRpc.ExtensionOrigin("https://example.com"));
        Assert.False(BrowserRpc.ExtensionOrigin("not a url"));
        Assert.Contains("extensions menu", BrowserRpc.ExtensionPageRefusal("chrome-extension://abcd/page.html"));
    }

    [Theory]
    [InlineData("localhost:5173", true)]
    [InlineData("127.0.0.1:3000", true)]
    [InlineData("app.localhost/path", true)]
    [InlineData("[::1]/", true)]
    [InlineData("example.com:5173", false)]
    public void LoopbackAddressDetectsLocalAddresses(string value, bool expected)
    {
        Assert.Equal(expected, BrowserRpc.LoopbackAddress(value));
    }

    [Theory]
    [InlineData("https://example.com/dashboard", "dashboard", true)]
    [InlineData("https://example.com/dashboard", "**/dashboard", true)]
    [InlineData("https://example.com/a/b/c", "https://*/b/*", true)]
    [InlineData("https://example.com/a/b/c", "https://*/z/*", false)]
    [InlineData("https://example.com/dashboard", "login", false)]
    public void MatchesURLSupportsGlobAndPlainText(string url, string pattern, bool expected)
    {
        Assert.Equal(expected, BrowserRpc.MatchesURL(url, pattern));
    }

    [Fact]
    public void FailureCodesMatchUpstream()
    {
        Assert.Equal("condition_unmet", BrowserFailureCode.Unmet);
        Assert.Equal("document_changed", BrowserFailureCode.DocumentChanged);
        Assert.Equal("stale_ref", BrowserFailureCode.StaleRef);
        Assert.Equal("preview_unavailable", BrowserFailureCode.PreviewUnavailable);
        Assert.Equal("sign_in_required", BrowserFailureCode.SignInRequired);
    }
}
