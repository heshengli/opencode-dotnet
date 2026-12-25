using OpenCodeNet.Plugin;

namespace OpenCodeNet.Plugin.Test;

public class PluginHostBoundaryTests
{
    private const string Source = "throw new Error(\"Plugin code must not run during resolution\")";
    private const string Name = "@fixture/plugin";

    private sealed class Fixture : IDisposable
    {
        private readonly string _root;

        public PluginTarget Target { get; }

        public Fixture(Dictionary<string, string> files, bool installed = false, string name = Name)
        {
            _root = Path.Combine(Path.GetTempPath(), "ocn-plugin-test", $"fixture-{Guid.NewGuid():N}");
            var directory = installed ? Path.Combine(_root, "node_modules", name.Replace('/', Path.DirectorySeparatorChar)) : _root;
            Directory.CreateDirectory(directory);
            Target = installed ? new PluginTarget(directory, name) : new PluginTarget(directory);
            foreach (var (file, content) in files)
            {
                var full = Path.Combine(directory, file.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllText(full, content);
            }
        }

        public string Url(string file) =>
            PluginHost.PathToFileUrl(Path.Combine(Target.Directory, file.Replace('/', Path.DirectorySeparatorChar)));

        public string PathOf(string file) =>
            Path.Combine(Target.Directory, file.Replace('/', Path.DirectorySeparatorChar));

        public void Dispose()
        {
            try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public void ResolvesConventionalEntrypointsWithoutPackageJson()
    {
        using var plugin = new Fixture(new() { ["index.ts"] = Source, ["tui.tsx"] = Source, ["rpc.ts"] = Source });
        Assert.Equal(new Entrypoints(plugin.Url("index.ts"), plugin.Url("tui.tsx"), plugin.Url("rpc.ts"), null, null),
            PluginHost.Resolve(plugin.Target));
    }

    [Fact]
    public void ResolvesTuiOnlyDirectoryWithoutIndexOrPackageJson()
    {
        using var plugin = new Fixture(new() { ["tui.tsx"] = Source });
        Assert.Equal(new Entrypoints(null, plugin.Url("tui.tsx"), null, null, null),
            PluginHost.Resolve(plugin.Target));
    }

    [Theory]
    [InlineData(null, "index.js")]
    [InlineData("lib/backend.js", "lib/backend.js")]
    public void ResolvesPackagesWithoutExportsUsingMainOrDefaultIndex(string? main, string expected)
    {
        using var plugin = new Fixture(new()
        {
            ["package.json"] = System.Text.Json.JsonSerializer.Serialize(new { name = Name, main }),
            [expected] = Source,
            ["tui.js"] = Source,
            ["rpc.js"] = Source,
        }, installed: true);
        Assert.Equal(new Entrypoints(plugin.Url(expected), plugin.Url("tui.js"), plugin.Url("rpc.js"), null, null),
            PluginHost.Resolve(plugin.Target));
    }

    [Fact]
    public void ResolvesLocalConventionalEntrypointsWithPackageJsonButNoExports()
    {
        using var plugin = new Fixture(new()
        {
            ["package.json"] = """{ "name": "@fixture/plugin", "type": "module" }""",
            ["index.js"] = Source,
            ["tui.js"] = Source,
            ["rpc.js"] = Source,
        });
        Assert.Equal(new Entrypoints(plugin.Url("index.js"), plugin.Url("tui.js"), plugin.Url("rpc.js"), null, null),
            PluginHost.Resolve(plugin.Target));
    }

    [Fact]
    public void HonorsExportsAndPrefersExplicitServerOverRoot()
    {
        using var plugin = new Fixture(new()
        {
            ["package.json"] = """{ "name": "@fixture/plugin", "exports": { ".": "./dist/root.js", "./server": "./dist/backend.js", "./tui": "./dist/terminal.js", "./rpc": "./dist/contract.js" } }""",
            ["dist/root.js"] = Source,
            ["dist/backend.js"] = Source,
            ["dist/terminal.js"] = Source,
            ["dist/contract.js"] = Source,
        }, installed: true);
        Assert.Equal(new Entrypoints(plugin.Url("dist/backend.js"), plugin.Url("dist/terminal.js"), plugin.Url("dist/contract.js"), null, null),
            PluginHost.Resolve(plugin.Target));
    }

    [Fact]
    public void FallsBackToRootExportAndUsesImportRatherThanRequireConditions()
    {
        using var plugin = new Fixture(new()
        {
            ["package.json"] = """{ "name": "@fixture/plugin", "exports": { ".": { "import": "./dist/server.mjs", "require": "./dist/server.cjs" }, "./tui": { "import": "./dist/tui.mjs", "require": "./dist/tui.cjs" } } }""",
            ["dist/server.mjs"] = Source,
            ["dist/server.cjs"] = Source,
            ["dist/tui.mjs"] = Source,
            ["dist/tui.cjs"] = Source,
        }, installed: true);
        Assert.Equal(new Entrypoints(plugin.Url("dist/server.mjs"), plugin.Url("dist/tui.mjs"), null, null, null),
            PluginHost.Resolve(plugin.Target));
    }

    [Fact]
    public void SupportsTuiOnlyExportsWithoutFallingBackToUnexportedFiles()
    {
        using var plugin = new Fixture(new()
        {
            ["package.json"] = """{ "name": "@fixture/plugin", "exports": { "./tui": "./dist/terminal.js" } }""",
            ["dist/terminal.js"] = Source,
            ["index.js"] = Source,
            ["server.js"] = Source,
            ["rpc.js"] = Source,
        }, installed: true);
        Assert.Equal(new Entrypoints(null, plugin.Url("dist/terminal.js"), null, null, null),
            PluginHost.Resolve(plugin.Target));
    }

    [Fact]
    public void ResolvesPsychoscriptPluginTomlGuiEntrypointFromExports()
    {
        using var plugin = new Fixture(new()
        {
            ["package.json"] = """{ "name": "@fixture/plugin", "exports": { ".": "./dist/server.js", "./tui": "./dist/tui.js", "./gui-experimental": "./gui/plugin.toml" } }""",
            ["dist/server.js"] = Source,
            ["dist/tui.js"] = Source,
            ["gui/plugin.toml"] = "id = \"fixture-gui\"\n",
        }, installed: true);
        Assert.Equal(new Entrypoints(plugin.Url("dist/server.js"), plugin.Url("dist/tui.js"), null,
            new PsychoscriptGuiEntrypoint(plugin.Url("gui/plugin.toml")), null),
            PluginHost.Resolve(plugin.Target));
    }

    [Fact]
    public void ClassifiesLegacyCommonJsGuiExportAsLegacyCjs()
    {
        using var plugin = new Fixture(new()
        {
            ["package.json"] = """{ "name": "@fixture/plugin", "exports": { ".": "./dist/server.js", "./gui-experimental": "./dist/gui-experimental.cjs" } }""",
            ["dist/server.js"] = Source,
            ["dist/gui-experimental.cjs"] = Source,
        }, installed: true);
        Assert.Equal(new Entrypoints(plugin.Url("dist/server.js"), null, null,
            new LegacyCjsGuiEntrypoint(plugin.Url("dist/gui-experimental.cjs")), null),
            PluginHost.Resolve(plugin.Target));
    }

    [Fact]
    public void ResolvesLocalDirectoryThroughPackageJsonExportsAsPublishedPackage()
    {
        using var plugin = new Fixture(new()
        {
            ["package.json"] = """{ "name": "opencode-acme-plugin", "exports": { ".": "./src/index.ts", "./gui-experimental": "./gui/plugin.toml" } }""",
            ["src/index.ts"] = Source,
            ["gui/plugin.toml"] = "id = \"acme-gui\"\n",
            ["tui.tsx"] = Source,
            ["gui-experimental.cjs"] = Source,
        });
        Assert.Equal(new Entrypoints(plugin.Url("src/index.ts"), null, null,
            new PsychoscriptGuiEntrypoint(plugin.Url("gui/plugin.toml")), null),
            PluginHost.Resolve(plugin.Target));
    }

    [Fact]
    public void NamesPluginWithoutServerPartAfterPackageOrLocalDirectory()
    {
        using var named = new Fixture(new() { ["package.json"] = """{ "name": "@acme/opencode-gui" }""" });
        using var unnamed = new Fixture(new() { ["tui.tsx"] = Source });
        using var published = new Fixture(new() { ["package.json"] = """{ "name": "@fixture/plugin" }""" }, installed: true);
        Assert.Equal("@acme/opencode-gui", PluginHost.PackageID(named.Target));
        Assert.Equal(Path.GetFileName(unnamed.Target.Directory), PluginHost.PackageID(unnamed.Target));
        Assert.Equal(Name, PluginHost.PackageID(published.Target));
    }

    [Fact]
    public void TreatsUnparseablePackageJsonAsMissingAndFallsBackToRootFiles()
    {
        using var plugin = new Fixture(new()
        {
            ["package.json"] = "{ \"name\": \"bad\", ",
            ["index.ts"] = Source,
        });
        Assert.Equal(new Entrypoints(plugin.Url("index.ts"), null, null, null, null),
            PluginHost.Resolve(plugin.Target));
        Assert.Equal(Path.GetFileName(plugin.Target.Directory), PluginHost.PackageID(plugin.Target));
    }

    [Fact]
    public void PrefersConventionalPluginTomlOverLegacyGuiExperimental()
    {
        using var toml = new Fixture(new()
        {
            ["index.ts"] = Source,
            ["plugin.toml"] = "id = \"local-gui\"\n",
            ["gui-experimental.cjs"] = Source,
        });
        Assert.Equal(new PsychoscriptGuiEntrypoint(toml.Url("plugin.toml")), PluginHost.Resolve(toml.Target).Gui);

        using var legacy = new Fixture(new() { ["index.ts"] = Source, ["gui-experimental.js"] = Source });
        Assert.Equal(new LegacyCjsGuiEntrypoint(legacy.Url("gui-experimental.js")), PluginHost.Resolve(legacy.Target).Gui);
    }

    [Theory]
    [InlineData("id = \"native\"\ncontract = \"2.0\"\n", false)]
    [InlineData("id = 'native'\r\ncontract = '2.1' # native\r\n", false)]
    [InlineData("id = \"desktop\"\ncontract = \"1.19\"\n", true)]
    [InlineData("id = \"desktop\"\ncontract = \"1.20\" # \"2.0\"\n", true)]
    [InlineData("id = \"omitted\"\n", true)]
    [InlineData("id = \"table\"\n[meta]\ncontract = \"2.0\"\n", true)]
    [InlineData("id = \"bare\"\ncontract = \"2\"\n", true)]
    [InlineData("id = \"bad\"\ncontract = \"2.bad\"\n", true)]
    [InlineData("id = \"future\"\ncontract = \"3.0\"\n", true)]
    public void IgnoresConventionalContract2xPluginTomlManifests(string manifest, bool expected)
    {
        using var plugin = new Fixture(new() { ["plugin.toml"] = manifest, ["init.js"] = Source });
        var resolved = PluginHost.Resolve(plugin.Target);
        Assert.Null(resolved.GuiError);
        Assert.Equal(expected ? new PsychoscriptGuiEntrypoint(plugin.Url("plugin.toml")) : null, resolved.Gui);
    }

    [Fact]
    public void FallsBackToLegacyCjsWhenNativeTomlPresentAndAcceptsExplicitExportedV2()
    {
        using var fallback = new Fixture(new()
        {
            ["plugin.toml"] = "id = \"native\"\ncontract = \"2.0\"\n",
            ["gui-experimental.cjs"] = Source,
        });
        Assert.Equal(new LegacyCjsGuiEntrypoint(fallback.Url("gui-experimental.cjs")), PluginHost.Resolve(fallback.Target).Gui);

        using var exported = new Fixture(new()
        {
            ["package.json"] = """{ "name": "opencode-explicit-v2", "exports": { "./gui-experimental": "./gui/plugin.toml" } }""",
            ["gui/plugin.toml"] = "id = \"explicit\"\ncontract = \"2.0\"\n",
        });
        Assert.Equal(new PsychoscriptGuiEntrypoint(exported.Url("gui/plugin.toml")), PluginHost.Resolve(exported.Target).Gui);
    }

    [Theory]
    [InlineData("local")]
    [InlineData("mjs")]
    [InlineData("ts")]
    [InlineData("tsx")]
    [InlineData("otherToml")]
    public void RejectsTypeScriptEsModuleAndNonManifestTomlGuiSources(string kind)
    {
        Dictionary<string, string> files = kind switch
        {
            "local" => new() { ["index.ts"] = Source, ["gui.tsx"] = Source },
            "mjs" => new()
            {
                ["package.json"] = """{ "name": "@fixture/plugin", "exports": { ".": "./dist/server.js", "./gui-experimental": "./dist/gui-experimental.mjs" } }""",
                ["dist/server.js"] = Source, ["dist/gui-experimental.mjs"] = Source,
            },
            "ts" => new()
            {
                ["package.json"] = """{ "name": "@fixture/plugin", "exports": { ".": "./dist/server.js", "./gui-experimental": "./src/gui.ts" } }""",
                ["dist/server.js"] = Source, ["src/gui.ts"] = Source,
            },
            "tsx" => new()
            {
                ["package.json"] = """{ "name": "@fixture/plugin", "exports": { ".": "./dist/server.js", "./gui-experimental": "./src/gui.tsx" } }""",
                ["dist/server.js"] = Source, ["src/gui.tsx"] = Source,
            },
            _ => new()
            {
                ["package.json"] = """{ "name": "@fixture/plugin", "exports": { ".": "./dist/server.js", "./gui-experimental": "./gui/other.toml" } }""",
                ["dist/server.js"] = Source, ["gui/other.toml"] = "id = \"other\"\n",
            },
        };
        using var plugin = new Fixture(files, installed: kind != "local");
        Assert.Null(PluginHost.Resolve(plugin.Target).Gui);
    }

    [Theory]
    [InlineData("../gui/plugin.toml", false)]
    [InlineData("./gui/missing.toml", false)]
    [InlineData("./gui", true)]
    public void IsolatesInvalidMissingAndNonFileGuiExperimentalExports(string guiTarget, bool extraDir)
    {
        var files = new Dictionary<string, string>
        {
            ["package.json"] = System.Text.Json.JsonSerializer.Serialize(new
            {
                name = Name,
                exports = new Dictionary<string, object>
                {
                    ["./server"] = "./dist/server.js",
                    ["./tui"] = "./dist/tui.js",
                    ["./gui-experimental"] = guiTarget,
                },
            }),
            ["dist/server.js"] = Source,
            ["dist/tui.js"] = Source,
        };
        using var plugin = new Fixture(files, installed: true);
        if (extraDir) Directory.CreateDirectory(plugin.PathOf("gui"));
        if (extraDir) File.WriteAllText(plugin.PathOf("gui/plugin.toml"), "id = \"dir-target\"\n");
        var resolved = PluginHost.Resolve(plugin.Target);
        Assert.Equal(plugin.Url("dist/server.js"), resolved.Server);
        Assert.Equal(plugin.Url("dist/tui.js"), resolved.Tui);
        Assert.Null(resolved.Gui);
        Assert.NotNull(resolved.GuiError);
    }

    [Fact]
    public void DoesNotReturnExportedEntrypointWhoseFileIsMissing()
    {
        using var plugin = new Fixture(new()
        {
            ["package.json"] = """{ "name": "@fixture/plugin", "exports": { "./tui": "./missing.js" } }""",
        }, installed: true);
        Assert.Equal(new Entrypoints(null, null, null, null, null), PluginHost.Resolve(plugin.Target));
    }

    [Fact]
    public void ManifestValueReadsTopLevelKeyBeforeTableHeader()
    {
        Assert.Equal("2.0", PluginHost.ManifestValue("id = \"x\"\ncontract = \"2.0\" # native\n", "contract"));
        Assert.Equal("2.1", PluginHost.ManifestValue("id = 'x'\r\ncontract = '2.1'\r\n", "contract"));
        Assert.Null(PluginHost.ManifestValue("id = \"table\"\n[meta]\ncontract = \"2.0\"\n", "contract"));
        Assert.Null(PluginHost.ManifestValue("contract = \"2.0\" trailing\n", "contract"));
        Assert.Null(PluginHost.ManifestValue("contract = bare\n", "contract"));
        Assert.Null(PluginHost.ManifestValue("# contract = \"2.0\"\ncontract = \"1.0\"\n", "missing"));
    }
}
