using OpenCodeNet.Plugin;

namespace OpenCodeNet.Plugin.Test;

public class PluginRuntimeBoundaryTests
{
    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ocn-plugin-runtime", $"case-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Theory]
    [InlineData(@"C:\app\node_modules\effect\dist\index.js", "effect/dist/index.js")]
    [InlineData(@"C:\app\node_modules\@opencode\plugin\dist\host.js", "@opencode/plugin/dist/host.js")]
    [InlineData(@"C:\app\node_modules\effect@1.0.0@@@12345\dist\index.js", "effect/dist/index.js")]
    public void ForeignPkgPatternMatchesForeignRuntimeCopies(string path, string target)
    {
        Assert.Matches(PluginRuntime.ForeignPkgPattern, path);
        Assert.Equal(target, PluginRuntime.ForeignTarget(path));
    }

    [Fact]
    public void ForeignTargetReturnsNullForNonForeignPaths()
    {
        Assert.Null(PluginRuntime.ForeignTarget(@"C:\host\my-app\src\index.js"));
        Assert.Equal("effect/dist/index.js",
            PluginRuntime.ForeignTarget(@"C:\host\node_modules\effect\dist\index.js"));
    }

    [Fact]
    public void CreateForeignPackageFilterAllowsHostRootsAndBlocksForeignCopies()
    {
        var filter = PluginRuntime.CreateForeignPackageFilter([
            @"C:\host\node_modules\effect",
            @"C:\host\node_modules\@opencode\plugin",
        ]);
        Assert.DoesNotMatch(filter, @"C:\host\node_modules\effect\dist\index.js");
        Assert.DoesNotMatch(filter, @"C:\host\node_modules\@opencode\plugin\dist\host.js");
        Assert.Matches(filter, @"C:\other\app\node_modules\effect\dist\index.js");
        Assert.Matches(filter, @"C:\other\app\node_modules\@opencode\plugin\index.js");
    }

    [Fact]
    public void DiscoverPluginRuntimeSpecifiersExcludesInternalAndGuiAndAddsParentForIndex()
    {
        var root = TempDir();
        try
        {
            foreach (var file in new[]
                     {
                         "index.js", "effect.js", "sub/mod.js", "sub/index.js",
                         "internal/secret.js", "source.node.js", "runtime.ts",
                         "gui/legacy.js", "gui-experimental/plugin.toml",
                     })
            {
                var full = Path.Combine(root, file.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllText(full, "export {}");
            }
            var entries = PluginRuntime.DiscoverPluginRuntimeSpecifiers(root, "effect", ".js");
            Assert.Equal(root, entries["effect"]);
            Assert.Equal(Path.Combine(root, "sub", "mod.js"), entries["effect/sub/mod"]);
            Assert.Equal(Path.Combine(root, "sub", "index.js"), entries["effect/sub"]);
            Assert.True(entries.ContainsKey("effect/sub/index"));
            Assert.False(entries.ContainsKey("effect/internal/secret"));
            Assert.False(entries.ContainsKey("effect/gui/legacy"));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void PluginRuntimeLoaderCodeUsesParentMemberForEffectSubpath()
    {
        var entries = new Dictionary<string, string>
        {
            ["effect"] = "/host/effect/index.js",
            ["effect/sub"] = "/host/effect/sub/index.js",
            ["effect/sub/mod"] = "/host/effect/sub/mod.js",
        };
        Assert.Equal("() => require(\"effect/sub\")[\"mod\"]",
            PluginRuntime.PluginRuntimeLoaderCode("effect/sub/mod", entries));
        Assert.Equal("() => require(\"effect\")",
            PluginRuntime.PluginRuntimeLoaderCode("effect", entries));
        Assert.Equal("() => require(\"@opencode/plugin\")",
            PluginRuntime.PluginRuntimeLoaderCode("@opencode/plugin", entries));
    }

    [Fact]
    public void ProvidesAndEnsurePluginRuntimeReflectRegistry()
    {
        Assert.False(PluginRuntime.Provides("effect"));
        PluginRuntime.Provide("effect", () => new { ok = true });
        Assert.True(PluginRuntime.Provides("effect"));
        Assert.True(PluginRuntime.EnsurePluginRuntime().ContainsKey("effect"));
        Assert.Equal(new { ok = true }, PluginRuntime.EnsurePluginRuntime()["effect"]());
    }

    [Fact]
    public void LocalSourceResolvesFileUrlRelativeAndAbsolute()
    {
        var dir = TempDir();
        try
        {
            Assert.Equal("file:///spec.js", PluginSourceLocator.LocalSource("file:///spec.js", dir));
            Assert.Equal(PluginHost.PathToFileUrl(Path.Combine(dir, "a.js")),
                PluginSourceLocator.LocalSource("./a.js", dir));
            Assert.Equal(PluginHost.PathToFileUrl(Path.Combine(dir, "b.js")),
                PluginSourceLocator.LocalSource(Path.Combine(dir, "b.js"), dir));
            Assert.Null(PluginSourceLocator.LocalSource("effect", dir));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void DigestComputesFileDirectoryAndMissing()
    {
        var dir = TempDir();
        try
        {
            var file = Path.Combine(dir, "a.js");
            File.WriteAllText(file, "one");
            var first = PluginSources.Digest(file, false);
            Assert.Equal(64, first.Length);
            Assert.Equal(first, PluginSources.Digest(file, false));
            var dirDigest = PluginSources.Digest(dir, true);
            File.WriteAllText(Path.Combine(dir, "b.js"), "two");
            Assert.NotEqual(dirDigest, PluginSources.Digest(dir, true));
            Assert.Equal("missing", PluginSources.Digest(Path.Combine(dir, "none.js"), false));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task PluginSourcesCachesUnchangedGraphAndInvalidatesOnChange()
    {
        var dir = TempDir();
        try
        {
            var entry = Path.Combine(dir, "entry.js");
            File.WriteAllText(entry, "version-1");
            var watched = new List<string>();
            var prepares = 0;
            using var sources = new PluginSources(
                (file, _) => { watched.Add(file); return Task.CompletedTask; },
                (_, _, _) => { prepares++; return Task.FromResult<object?>("module"); });
            var url = PluginHost.PathToFileUrl(entry);

            var first = await sources.Read(url);
            Assert.Equal("module", first.Module);
            var second = await sources.Read(url);
            Assert.Equal(first.Version, second.Version);
            Assert.Equal(1, prepares);
            Assert.Contains(entry, watched);

            File.WriteAllText(entry, "version-2");
            var third = await sources.Read(url);
            Assert.NotEqual(first.Version, third.Version);
            Assert.Equal(2, prepares);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void PluginScopeDisposesHooksCleanupsAndStorageInReverseOrder()
    {
        var scope = new PluginScope();
        var log = new List<int>();
        using var hook = scope.Register(new HookKey("event"), _ => { log.Add(1); return null; });
        scope.Track(() => log.Add(2));
        scope.Track(() => log.Add(3));
        scope.Dispose();
        Assert.Equal([3, 2], log);
        // Unregistering a hook removes it from dispatch without disturbing other cleanups.
        Assert.Empty(scope.Run("event"));
    }

    [Fact]
    public void PluginScopeRunsHooksInRegistrationOrderAndSupportsUnregistration()
    {
        using var scope = new PluginScope();
        var seen = new List<string>();
        var first = scope.Register("tool.execute.before", input => { seen.Add("first:" + input); return "a"; });
        scope.Register("tool.execute.before", input => { seen.Add("second:" + input); return "b"; });
        var results = scope.Run("tool.execute.before", "ls");
        Assert.Equal(["a", "b"], results);
        Assert.Equal(["first:ls", "second:ls"], seen);
        first.Dispose();
        Assert.Equal(["b"], scope.Run("tool.execute.before", "ls"));
    }

    [Fact]
    public void PluginHostRuntimeLoadUsesContextScopeAndTracksCleanup()
    {
        using var scope = new PluginScope();
        var log = new List<string>();
        var context = new PluginContext(new PluginOptions("dir"), scope);
        var definition = PluginDefinition.Define("test", ctx =>
        {
            ctx.Scope.Track(() => log.Add("cleanup"));
            ctx.ToolExecuteBefore.Register(_ => { log.Add("hook"); return null; });
            return () => log.Add("returned");
        });
        PluginHostRuntime.Load(definition, () => context);
        Assert.Empty(log);
        Assert.Single(scope.Run("tool.execute.before"));
        scope.Dispose();
        Assert.Equal(["hook", "returned", "cleanup"], log);
    }

    [Fact]
    public void InMemoryStorageDomainReadWriteRemoveAndScan()
    {
        var storage = new InMemoryStorageDomain();
        Assert.Null(storage.Read("k"));
        storage.Write("k", "v1");
        storage.Write("a", "v2");
        storage.Write("b", "v3");
        Assert.Equal("v1", storage.Read("k")?.Value);
        var page = storage.Scan(new StorageScanOptions(Prefix: "k"));
        Assert.Single(page.Entries);
        Assert.Equal("k", page.Entries[0].Key);
        storage.Remove("k");
        Assert.Null(storage.Read("k"));
        var all = storage.Scan(new StorageScanOptions(Limit: 1));
        Assert.Single(all.Entries);
        Assert.Equal("a", all.Entries[0].Key);
        Assert.Equal("a", all.NextCursor);
        var next = storage.Scan(new StorageScanOptions(Limit: 1, Cursor: all.NextCursor));
        Assert.Single(next.Entries);
        Assert.Equal("b", next.Entries[0].Key);
    }

    [Fact]
    public void PermissionDomainDeniesUnallowedEvaluation()
    {
        var domain = new PermissionDomain(_ => new PermissionEvaluation(false, "blocked"));
        Assert.False(domain.Evaluate(new PermissionAssertInput("read", "*")).Allowed);
        var ex = Assert.Throws<PluginPermissionDeniedException>(
            () => domain.Assert(new PermissionAssertInput("read", "*")));
        Assert.Contains("blocked", ex.Message);
    }

    [Fact]
    public void WorktreeDomainCreateRemoveList()
    {
        var domain = new WorktreeDomain(
            create: i => new WorktreeResult(i.Directory, i.Branch ?? "main"),
            remove: i => new WorktreeResult(i.Directory, Removed: true),
            list: () => [new WorktreeEntry("/w", "main", "abc")]);
        Assert.Equal("dev", domain.Create(new WorktreeCreateInput("/w", "dev")).Branch);
        Assert.True(domain.Remove(new WorktreeRemoveInput("/w")).Removed);
        Assert.Single(domain.List());
    }
}
