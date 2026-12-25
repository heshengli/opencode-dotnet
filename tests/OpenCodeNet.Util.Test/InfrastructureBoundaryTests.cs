using OpenCodeNet.Util;
using Xunit;

namespace OpenCodeNet.Util.Test;

public class InfrastructureBoundaryTests
{
    private static string TempDir(string tag) =>
        Path.Combine(Path.GetTempPath(), $"ocn-util-{tag}-{Guid.NewGuid():N}");

    [Fact]
    public void FileSystemUtil_JsonAndUpAndGlobUp()
    {
        var root = TempDir("fs");
        try
        {
            var nested = Path.Combine(root, "a", "b");
            FileSystemUtil.WriteWithDirs(Path.Combine(nested, "config.json"), "{\"k\":1}");
            FileSystemUtil.WriteJson(Path.Combine(nested, "data.json"), new { V = 2 });
            Assert.True(FileSystemUtil.IsFile(Path.Combine(nested, "config.json")));
            Assert.True(FileSystemUtil.ExistsSafe(nested));
            Assert.Equal("{\"k\":1}", FileSystemUtil.ReadFileStringSafe(Path.Combine(nested, "config.json")));
            Assert.Null(FileSystemUtil.ReadFileStringSafe(Path.Combine(nested, "missing.json")));

            var found = FileSystemUtil.FindUp("config.json", nested, root);
            Assert.Equal(Path.Combine(nested, "config.json"), Assert.Single(found));
            // Glob/scan results are POSIX-normalized ('/') like upstream minimatch, on every platform.
            var dataPosix = Path.Combine(nested, "data.json").Replace('\\', '/');
            var configRelative = Path.GetRelativePath(root, Path.Combine(nested, "config.json")).Replace('\\', '/');
            Assert.Contains(dataPosix, FileSystemUtil.GlobUp("*.json", nested, root));
            Assert.Contains(configRelative, FileSystemUtil.Scan("**/*.json",
                new GlobUtil.Options { Cwd = root }));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void FileSystemUtil_ContainsAndMimeType()
    {
        Assert.True(PathUtil.Contains("/a/b", "/a/b/c"));
        Assert.False(PathUtil.Contains("/a/b", "/a/bc"));
        Assert.True(PathUtil.Overlaps("/a/b", "/a/b/c"));
        Assert.Equal("image/png", FileSystemUtil.MimeType("a.png"));
        Assert.Equal("application/octet-stream", FileSystemUtil.MimeType("a.zzunknown"));
    }

    [Fact]
    public async Task FileLock_ExcludesConcurrentOwnersAndReleases()
    {
        var dir = TempDir("lock");
        try
        {
            var opts = new FileLock.Options { Dir = dir, TimeoutMs = 100, BaseDelayMs = 10, MaxDelayMs = 20 };
            await using var lease = await FileLock.AcquireAsync("shared-key", opts);
            await Assert.ThrowsAsync<TimeoutException>(() => FileLock.AcquireAsync("shared-key",
                opts with { TimeoutMs = 60 }));
            var waited = 0;
            var inner = await FileLock.WithLockAsync("other-key", () =>
            {
                waited++;
                return Task.FromResult(42);
            }, opts);
            Assert.Equal(42, inner);
            Assert.Equal(1, waited);
            await lease.ReleaseAsync();
            await using var reacquired = await FileLock.AcquireAsync("shared-key", opts);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void FileLock_Options_HaveUpstreamDefaults()
    {
        var opts = new FileLock.Options();
        Assert.Equal(60_000, opts.StaleMs);
        Assert.Equal(5 * 60_000, opts.TimeoutMs);
        Assert.Equal(100, opts.BaseDelayMs);
        Assert.Equal(2_000, opts.MaxDelayMs);
    }

    [Fact]
    public async Task AppProcess_CapturesOutputAndExitCode()
    {
        var result = OperatingSystem.IsWindows()
            ? await AppProcess.RunAsync("cmd", ["/c", "echo hello & echo err 1>&2"])
            : await AppProcess.RunAsync("sh", ["-c", "echo hello; echo err >&2"]);
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("hello", result.StdoutText);
        Assert.Contains("err", result.StderrText);
    }

    [Fact]
    public async Task AppProcess_RequireSuccessThrowsWithStderr()
    {
        var result = OperatingSystem.IsWindows()
            ? await AppProcess.RunAsync("cmd", ["/c", "echo boom 1>&2 & exit 3"])
            : await AppProcess.RunAsync("sh", ["-c", "echo boom >&2; exit 3"]);
        Assert.Equal(3, result.ExitCode);
        var ex = Assert.Throws<AppProcess.AppProcessException>(() => AppProcess.RequireSuccess(result));
        Assert.Contains("boom", ex.Message);
        Assert.Contains("exit 3", ex.Message);
        Assert.Equal(3, AppProcess.RequireExitIn([3])(result).ExitCode);
    }

    [Fact]
    public async Task AppProcess_CapsOutputBytes()
    {
        var result = await AppProcess.RunAsync(
            OperatingSystem.IsWindows() ? "cmd" : "sh",
            OperatingSystem.IsWindows() ? ["/c", "echo 0123456789"] : ["-c", "printf 0123456789"],
            new AppProcess.RunOptions { MaxOutputBytes = 4 });
        Assert.True(result.StdoutTruncated);
        Assert.Equal("0123", result.StdoutText);
    }

    [Fact]
    public async Task AppProcess_TimeoutKillsProcess()
    {
        await Assert.ThrowsAsync<AppProcess.AppProcessException>(() =>
            AppProcess.RunAsync(
                OperatingSystem.IsWindows() ? "cmd" : "sh",
                OperatingSystem.IsWindows() ? ["/c", "ping -n 10 127.0.0.1 >nul"] : ["-c", "sleep 10"],
                new AppProcess.RunOptions { Timeout = TimeSpan.FromMilliseconds(200) }));
    }

    [Fact]
    public void GlobalPaths_DefaultAndAcquire()
    {
        var defaults = GlobalPaths.Default();
        Assert.EndsWith("opencode", defaults.Data);
        Assert.EndsWith("bin", defaults.Bin);
        Assert.EndsWith("log", defaults.Log);
        var custom = new GlobalPathSet(GlobalPaths.Home, TempDir("gdata"), TempDir("gcache"),
            TempDir("gconfig"), TempDir("gstate"), TempDir("gtmp"), TempDir("gbin"), TempDir("glog"),
            TempDir("grepos"));
        try
        {
            var acquired = GlobalPaths.Acquire(custom);
            // Upstream acquire() creates data, config, state, log, bin, repos and tmp (no "locks" dir).
            Assert.All(new[] { acquired.Data, acquired.Config, acquired.State, acquired.Log,
                         acquired.Bin, acquired.Repos, acquired.Tmp },
                d => Assert.True(Directory.Exists(d), $"missing global dir: {d}"));
        }
        finally
        {
            foreach (var d in new[] { custom.Data, custom.Cache, custom.Config, custom.State, custom.Tmp,
                         custom.Bin, custom.Log, custom.Repos })
                if (Directory.Exists(d)) Directory.Delete(d, true);
        }
    }

    [Fact]
    public void Observability_HeadersAndResource()
    {
        var headers = Observability.ParseHeaders("Authorization=Bearer abc,X-Key=a=b");
        Assert.Equal("Bearer abc", headers["Authorization"]);
        Assert.Equal("a=b", headers["X-Key"]);
        Assert.Equal("https://otel/v1/logs", Observability.LogsUrl("https://otel/"));
        Assert.Equal("https://otel/v1/traces", Observability.TracesUrl("https://otel"));
        Assert.Null(Observability.LogsUrl(null));
        var resource = Observability.Resource(new Observability.Options { Version = "1.2.3", Channel = "dev" });
        Assert.Equal("opencode", resource.ServiceName);
        Assert.Equal("1.2.3", resource.ServiceVersion);
        Assert.Equal("dev", resource.Attributes["deployment.environment.name"]);
        Assert.Equal(8, Observability.RunId().Length);
        Assert.Equal(Observability.RunId(), Observability.RunId());
    }

    [Fact]
    public void Observability_FormatLineAndTrim()
    {
        var line = Observability.FormatLine("Info", 123, "hello", new Dictionary<string, object?>
        {
            ["a"] = new Dictionary<string, object?> { ["b"] = "c d" },
        });
        Assert.Contains("level=Info", line);
        Assert.Contains("message=hello", line);
        Assert.Contains("a.b=\"c d\"", line);

        var root = TempDir("log");
        try
        {
            Directory.CreateDirectory(root);
            var target = Path.Combine(root, "opencode.log");
            var longLine = new string('x', 200) + "\n";
            File.WriteAllText(target, string.Concat(Enumerable.Repeat(longLine, 50)));
            Assert.True(Observability.Trim(target, max: 100, keep: 400));
            Assert.True(new FileInfo(target).Length <= 201);
            Assert.False(Directory.Exists(target + ".trim"));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("left-pad", true)]
    [InlineData("@scope/pkg@1.2.3", true)]
    [InlineData("@scope/pkg@^1.0.0", true)]
    [InlineData("pkg@latest", true)]
    [InlineData("github:acme/plugin", false)]
    [InlineData("git+https://github.com/acme/plugin.git#semver:^1.0.0", false)]
    [InlineData("", false)]
    public void NpmUtil_IsRegistryPackage(string pkg, bool expected) =>
        Assert.Equal(expected, NpmUtil.IsRegistryPackage(pkg));

    [Fact]
    public void NpmUtil_CacheKeyAndFollowsAndGitSlug()
    {
        Assert.Equal("left-pad@latest", NpmUtil.CacheKey("left-pad"));
        Assert.Equal("@scope/pkg@1.2.3", NpmUtil.CacheKey("@scope/pkg@1.2.3"));
        Assert.StartsWith("git-plugin-", NpmUtil.CacheKey("github:acme/plugin.git"));
        Assert.Equal("plugin", NpmUtil.GitSlug("https://github.com/acme/plugin.git#main"));
        Assert.True(NpmUtil.Follows("pkg@latest"));
        Assert.True(NpmUtil.Follows("pkg@^1.0.0"));
        Assert.False(NpmUtil.Follows("pkg"));
        Assert.False(NpmUtil.Follows("pkg@1.2.3"));
        Assert.Equal("left-pad", NpmUtil.Installs("left-pad@1.3.0"));
        Assert.Equal(Environment.GetEnvironmentVariable("NPM_CONFIG_REGISTRY")?.TrimEnd('/') ??
                     "https://registry.npmjs.org", NpmUtil.Registry());
    }

    [Fact]
    public void LayerNode_CompilesTopologicallyWithReplacements()
    {
        var built = new List<string>();
        var graph = LayerNode.Compile(
        [
            LayerNode.MakeGlobal("a", [], _ => { built.Add("a"); return "A"; }),
            LayerNode.MakeGlobal("b", ["a"], s => { built.Add("b"); return (string)s["a"]! + "B"; }),
        ]);
        Assert.Equal(["a", "b"], graph.Order);
        Assert.Equal("AB", graph.Get<string>("b"));
        Assert.False(graph.TryGet<string>("missing", out _));

        var replaced = LayerNode.Compile(
        [
            LayerNode.MakeGlobal("a", [], _ => "A"),
            LayerNode.MakeGlobal("b", ["a"], s => (string)s["a"]! + "B"),
        ], [new LayerNode.Replacement("a", "X")]);
        Assert.Equal("XB", replaced.Get<string>("b"));
    }

    [Fact]
    public void LayerNode_DetectsCycles()
    {
        Assert.Contains("Cyclic", Assert.Throws<InvalidOperationException>(() => LayerNode.Compile(
        [
            LayerNode.MakeGlobal("a", ["b"], _ => 1),
            LayerNode.MakeGlobal("b", ["a"], _ => 2),
        ])).Message);
    }

    [Fact]
    public async Task AsyncFlock_SerializesAccess()
    {
        var flock = AsyncFlockRegistry.For("test-" + Guid.NewGuid());
        var active = 0;
        var max = 0;
        var tasks = Enumerable.Range(0, 8).Select(_ => flock.WithLockAsync(async () =>
        {
            var now = Interlocked.Increment(ref active);
            max = Math.Max(max, now);
            await Task.Delay(5);
            Interlocked.Decrement(ref active);
        }));
        await Task.WhenAll(tasks);
        Assert.Equal(1, max);
    }

    [Fact]
    public void Teardown_TracksPendingWork()
    {
        var done = Teardown.Track("unit-test-work");
        Assert.Contains(Teardown.Pending(), p => p.Label == "unit-test-work");
        done();
        Assert.DoesNotContain(Teardown.Pending(), p => p.Label == "unit-test-work");
    }

    [Fact]
    public async Task ProcessDiagnostics_WritesOwnerOnlyMarker()
    {
        var dir = TempDir("diag");
        try
        {
            var result = await ProcessDiagnostics.WriteMemorySnapshotAsync(dir);
            Assert.True(File.Exists(result.Path));
            Assert.Equal(Environment.ProcessId, result.Pid);
            Assert.Contains("pid=" + Environment.ProcessId, await File.ReadAllTextAsync(result.Path));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task OpenUrl_RejectsNonHttpSchemes()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => OpenUtil.OpenUrlAsync("file:///etc/passwd"));
        await Assert.ThrowsAsync<ArgumentException>(() => OpenUtil.OpenUrlAsync("javascript:alert(1)"));
        Assert.Equal("node", OpenUtil.RuntimeFlavor);
    }
}
