using Xunit;

namespace OpenCodeNet.PluginBrowser.Test;

public class BrowserRuntimeBoundaryTests
{
    private static Dictionary<string, object?> Action(string type, params (string Key, object? Value)[] fields)
    {
        var map = new Dictionary<string, object?> { ["type"] = type };
        foreach (var (key, value) in fields) map[key] = value;
        return map;
    }

    [Theory]
    [InlineData("https://example.com", true)]
    [InlineData("skill://browser/SKILL.md", true)]
    [InlineData("file:///tmp/a", true)]
    [InlineData("C:\\tmp\\a", false)]
    [InlineData("report.html", false)]
    public void AddressRecognizesSchemesButNotDriveLetters(string value, bool expected)
    {
        Assert.Equal(expected, BrowserFiles.Address(value));
    }

    [Fact]
    public void ContainsChecksLexicalContainment()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ws");
        Assert.True(BrowserFiles.Contains(dir, Path.Combine(dir, "a", "b.txt")));
        Assert.True(BrowserFiles.Contains(dir, dir));
        Assert.False(BrowserFiles.Contains(dir, Path.Combine(Path.GetTempPath(), "ws2", "b.txt")));
    }

    [Fact]
    public void EntryResolvesWorkspaceRelativePathAndLineSuffix()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ws");
        var result = BrowserFiles.Entry("  src/app.ts:12:3  ", dir);
        Assert.NotNull(result);
        Assert.Equal("src/app.ts", result.Entry);
        Assert.False(result.Outside);
        Assert.False(result.Invalid);
    }

    [Fact]
    public void EntryRejectsOutsideAndNonFileAddresses()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ws");
        Assert.Null(BrowserFiles.Entry("https://example.com/a", dir));
        Assert.True(BrowserFiles.Entry("../secret.txt", dir)!.Outside);
        Assert.True(BrowserFiles.Entry("file://other/tmp/a", dir)!.Outside);
        Assert.True(BrowserFiles.Entry("file://[invalid", dir)!.Unresolved);
    }

    [Fact]
    public void UploadPathExpandsHome()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ws");
        Assert.Equal(Path.GetFullPath("/home/me/a.txt"), BrowserFiles.UploadPath(dir, "~/a.txt", "/home/me"));
        Assert.Equal(Path.GetFullPath("/home/me"), BrowserFiles.UploadPath(dir, "~", "/home/me"));
        Assert.Equal(Path.GetFullPath(Path.Combine(dir, "a.txt")), BrowserFiles.UploadPath(dir, "a.txt", "/home/me"));
    }

    [Fact]
    public void ExportRootHashesSessionID()
    {
        var a = BrowserFiles.ExportRoot("ses_abc", "/cache");
        var b = BrowserFiles.ExportRoot("ses_abc", "/cache");
        var c = BrowserFiles.ExportRoot("ses_def", "/cache");
        Assert.Equal(a, b);
        Assert.NotEqual(a, c);
        Assert.DoesNotContain("ses_abc", a);
        Assert.Contains("browser-exports", a);
    }

    [Fact]
    public void ExportPathsUseSanitizedCaptureNames()
    {
        var files = new[]
        {
            new BrowserFiles.BrowserFile("file_1", "a:b.png", "image/png", [1, 2]),
            new BrowserFiles.BrowserFile("file_2", "../../secret", "application/octet-stream", [3]),
        };
        var (dir, paths) = BrowserFiles.ExportPaths(files, "/cache/root");
        Assert.Equal(2, paths.Count);
        Assert.EndsWith("0/a_b.png", paths[0].Replace('\\', '/'));
        Assert.EndsWith("1/.._.._secret", paths[1].Replace('\\', '/'));
        Assert.StartsWith(dir, paths[0]);
    }

    [Theory]
    [InlineData("CON.txt", "capture")]
    [InlineData("..", "capture")]
    [InlineData(".", "capture")]
    [InlineData("a*b?c", "a_b_c")]
    public void CaptureNameSanitizes(string input, string expected)
    {
        Assert.Equal(expected, BrowserFiles.CaptureName(input));
    }

    [Fact]
    public void CaptureNameTruncatesTo160Chars()
    {
        Assert.Equal(160, BrowserFiles.CaptureName(new string('x', 300)).Length);
    }

    [Fact]
    public void MimeTypeMapsKnownExtensions()
    {
        Assert.Equal("image/png", BrowserFiles.MimeType("shot.PNG"));
        Assert.Equal("application/json", BrowserFiles.MimeType("data.json"));
        Assert.Equal("application/octet-stream", BrowserFiles.MimeType("blob.bin"));
    }

    [Fact]
    public void FailureMessageIncludesRecovery()
    {
        var read = BrowserFiles.FailureMessage("read", new IOException("missing file"));
        Assert.Contains("Cannot read browser files on the server", read);
        Assert.Contains("Upload paths are on the server", read);
        Assert.Contains("missing file", read);
        var save = BrowserFiles.FailureMessage("save", new IOException("disk full"));
        Assert.Contains("browser.files.list", save);
    }

    [Fact]
    public void SkillContentListsAllOperations()
    {
        var content = BrowserSkill.Content();
        Assert.StartsWith("# In-app browser\n", content);
        Assert.Contains("## Operations\n", content);
        foreach (var operation in BrowserRpc.Operations)
            Assert.Contains($"- `tools.browser.{operation.Name}`: {operation.Description}", content);
    }

    [Fact]
    public void GlobalLimitsEnforceCapsAndRelease()
    {
        var limits = BrowserTunnelHost.CreateGlobalLimits(maxStreams: 2, maxPendingConnects: 1, maxBufferedBytes: 100);
        Assert.True(limits.TryAcquireStream());
        Assert.True(limits.TryAcquireStream());
        Assert.False(limits.TryAcquireStream());
        limits.ReleaseStream();
        Assert.Equal(1, limits.Streams);
        Assert.True(limits.TryAcquirePendingConnect());
        Assert.False(limits.TryAcquirePendingConnect());
        Assert.True(limits.TryReserveBytes(80));
        Assert.False(limits.TryReserveBytes(30));
        Assert.True(limits.TryReserveBytes(20));
        limits.ReleaseBytes(50);
        Assert.Equal(50, limits.BufferedBytes);
        Assert.Equal("tunnel.ws.v1", BrowserTunnelHost.StreamCapability);
        Assert.Equal("/api/experimental/browser/tunnel", BrowserTunnelHost.BrowserTunnelPath);
        Assert.Equal(4001, BrowserTunnelHost.CloseAttachmentClosed);
        Assert.Equal(4002, BrowserTunnelHost.CloseAttachmentReplaced);
    }

    [Fact]
    public void ReconcileBrowserPermissionsIsIdempotent()
    {
        var grant = new BrowserMachine.PermissionRule("browser", "*", "allow");
        Assert.Null(BrowserMachine.ReconcileBrowserPermissions(null, false));
        var allowed = BrowserMachine.ReconcileBrowserPermissions(null, true)!;
        Assert.Equal(2, allowed.Count);
        Assert.Contains(grant, allowed);
        Assert.Contains(new BrowserMachine.PermissionRule("skill", "browser", "allow"), allowed);
        Assert.Null(BrowserMachine.ReconcileBrowserPermissions(allowed, true));
        var revoked = BrowserMachine.ReconcileBrowserPermissions(allowed, false)!;
        Assert.Empty(revoked);
        Assert.Null(BrowserMachine.ReconcileBrowserPermissions(revoked, false));
    }

    [Fact]
    public void IsGrantAndSelectBrowserRuleFollowLastMatch()
    {
        var grant = new BrowserMachine.PermissionRule("browser", "*", "allow");
        var deny = new BrowserMachine.PermissionRule("browser", "snapshot", "deny");
        var skill = new BrowserMachine.PermissionRule("skill", "browser", "allow");
        Assert.True(BrowserMachine.IsGrant(grant));
        Assert.True(BrowserMachine.IsGrant(skill));
        Assert.False(BrowserMachine.IsGrant(deny));
        Assert.Equal(deny, BrowserMachine.SelectBrowserRule([grant, deny], "snapshot"));
        Assert.Equal(grant, BrowserMachine.SelectBrowserRule([grant, deny], "click"));
        Assert.Null(BrowserMachine.SelectBrowserRule([deny], "click"));
    }

    [Fact]
    public void ParameterRejectsConflictsAndMissing()
    {
        Assert.Equal("a", BrowserTools.Parameter("a", null, "text", "query"));
        Assert.Equal("a", BrowserTools.Parameter(null, "a", "text", "query"));
        Assert.Throws<BrowserToolException>(() => BrowserTools.Parameter("a", "b", "text", "query"));
        Assert.Throws<BrowserToolException>(() => BrowserTools.Parameter(null, null, "text", "query"));
    }

    [Fact]
    public void NormalizeActionResolvesAliases()
    {
        Assert.Equal("hello", BrowserTools.NormalizeAction(Action("find", ("query", "hello")))["text"]);
        Assert.Equal("hello", BrowserTools.NormalizeAction(Action("fill", ("value", "hello")))["text"]);
        Assert.Equal("file_1", BrowserTools.NormalizeAction(Action("files.get", ("id", "file_1")))["fileID"]);
        Assert.Equal("req_1", BrowserTools.NormalizeAction(Action("network.get", ("requestID", "req_1")))["id"]);
    }

    [Fact]
    public void NormalizeNavigationRejectsBothUrlAndPath()
    {
        var ex = Assert.Throws<BrowserToolException>(() =>
            BrowserTools.NormalizeAction(Action("tabs.open", ("url", "https://a.com"), ("path", "a.html"))));
        Assert.Contains("not both", ex.Message);
    }

    [Fact]
    public void NormalizeNavigationRoutesWorkspacePaths()
    {
        Assert.Equal("preview", BrowserTools.NormalizeAction(Action("tabs.open", ("path", "report.html")))["type"]);
        var nav = BrowserTools.NormalizeAction(Action("navigate", ("tabID", "tab_1"), ("path", "report.html")));
        Assert.Equal("navigate.path", nav["type"]);
        Assert.Equal("report.html", nav["path"]);
    }

    [Fact]
    public void NormalizeNavigationRejectsInternalAndLocalAddresses()
    {
        Assert.Equal("preview_unavailable", Assert.Throws<BrowserToolException>(() =>
            BrowserTools.NormalizeAction(Action("tabs.open", ("path", "oc-preview://x")))).Code);
        Assert.Equal("invalid_path", Assert.Throws<BrowserToolException>(() =>
            BrowserTools.NormalizeAction(Action("tabs.open", ("path", "https://example.com")))).Code);
        var local = Assert.Throws<BrowserToolException>(() =>
            BrowserTools.NormalizeAction(Action("tabs.open", ("url", "/tmp/x"))));
        Assert.Contains("is a local file", local.Message);
    }

    [Fact]
    public void NormalizeNavigationCompletesWebUrls()
    {
        var result = BrowserTools.NormalizeAction(Action("tabs.open", ("url", "example.com")));
        Assert.Equal("https://example.com/", result["url"]);
        var loopback = BrowserTools.NormalizeAction(Action("tabs.open", ("url", "localhost:3000")));
        Assert.Equal("http://localhost:3000/", loopback["url"]);
        Assert.Equal("about:blank", BrowserTools.NormalizeAction(Action("tabs.open", ("url", "about:blank")))["url"]);
        Assert.False(BrowserTools.NormalizeAction(Action("tabs.open")).ContainsKey("url"));
    }

    [Fact]
    public void NormalizeNavigationRejectsExtensionPages()
    {
        var ex = Assert.Throws<BrowserToolException>(() =>
            BrowserTools.NormalizeAction(Action("tabs.open", ("url", "chrome-extension://abc/popup.html"))));
        Assert.Contains("extension pages", ex.Message);
    }

    [Fact]
    public void WaitPlanParsesDelayTextElementAndUrl()
    {
        Assert.Equal("delay", BrowserTools.WaitPlan(Action("wait", ("delayMs", 500))).Kind);
        Assert.Equal(30_000, BrowserTools.WaitPlan(Action("wait", ("timeoutMs", 999_999))).TimeoutMs);
        Assert.Equal("text", BrowserTools.WaitPlan(Action("wait", ("text", "Saved"))).Waited);
        Assert.Equal("textGone", BrowserTools.WaitPlan(Action("wait", ("text", "Saved"), ("state", "hidden"))).Waited);
        Assert.True(BrowserTools.WaitPlan(Action("wait", ("selector", "#a"), ("state", "detached"))).Gone);
        Assert.Equal("/dashboard", BrowserTools.WaitPlan(Action("wait", ("url", "/dashboard"))).Url);
        Assert.Equal("load", BrowserTools.WaitPlan(Action("wait", ("tabID", "tab_1"))).Waited);
    }

    [Fact]
    public void WaitPlanRejectsMultipleConditions()
    {
        var ex = Assert.Throws<BrowserToolException>(() =>
            BrowserTools.WaitPlan(Action("wait", ("text", "a"), ("url", "/b"))));
        Assert.Contains("one condition", ex.Message);
        Assert.Contains("text and url", ex.Message);
    }

    [Fact]
    public void AsyncBodyWrapsAwaitScriptsOnly()
    {
        Assert.Equal("document.title", BrowserTools.AsyncBody("document.title"));
        var expression = BrowserTools.AsyncBody("await fetch(x)");
        Assert.StartsWith("(async () => (", expression);
        var body = BrowserTools.AsyncBody("const r = await fetch('/api'); return r.status");
        Assert.StartsWith("(async () => {\n", body);
    }

    [Fact]
    public void CompilesDetectsSyntax()
    {
        Assert.True(BrowserTools.Compiles("const x = 1; x + 2"));
        Assert.False(BrowserTools.Compiles("return 1"));
    }

    [Fact]
    public void UnmetDescribesLoadAndTextConditions()
    {
        Assert.Contains("still loading", BrowserTools.Unmet(Action("wait", ("condition", "load"))));
        Assert.Contains("did not appear", BrowserTools.Unmet(Action("wait", ("condition", "text"), ("text", "Saved"))));
        Assert.Contains("still on the page", BrowserTools.Unmet(Action("wait", ("condition", "textGone"), ("text", "Saved"))));
    }
}
