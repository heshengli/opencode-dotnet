using System.Text.Json;
using System.Text.RegularExpressions;

namespace OpenCodeNet.Plugin;

public sealed record RuntimeModule(string Specifier, Func<object> Loader);

/// <summary>
/// Registry of host-provided runtime modules (effect, @opencode/plugin).
/// </summary>
public sealed class RuntimeModuleRegistry
{
    private readonly Dictionary<string, Func<object>> _modules = new(StringComparer.Ordinal);

    public void Register(string specifier, Func<object> loader) => _modules[specifier] = loader;

    public bool Provides(string specifier) => _modules.ContainsKey(specifier);

    public IReadOnlyDictionary<string, Func<object>> Snapshot() =>
        new Dictionary<string, Func<object>>(_modules, StringComparer.Ordinal);
}

/// <summary>
/// Port of packages/plugin/src/runtime.ts and runtime-modules.ts: host runtime module provisioning
/// and foreign-package rejection (plugins must use the host's effect and @opencode/plugin).
/// </summary>
public static partial class PluginRuntime
{
    public static readonly string[] RuntimePackages = ["effect", "@opencode/plugin"];

    private const string ForeignPkgSuffix =
        @"(?:node_modules[/\\](@opencode[/\\]plugin|effect)|(@opencode[/\\]plugin|effect)@[^/\\]+@@@\d+)";

    public static readonly Regex ForeignPkgPattern =
        new(@"^(.*[/\\]" + ForeignPkgSuffix + @")[/\\](.+)$", RegexOptions.Compiled);

    private static readonly RuntimeModuleRegistry Registry = new();
    private static IReadOnlyDictionary<string, Func<object>>? _installed;

    public static bool Provides(string specifier) =>
        _installed is not null && _installed.ContainsKey(specifier);

    public static IReadOnlyDictionary<string, Func<object>> EnsurePluginRuntime()
    {
        var modules = Registry.Snapshot();
        foreach (var module in modules) _installed = modules;
        return _installed ?? modules;
    }

    public static void Provide(string specifier, Func<object> loader)
    {
        Registry.Register(specifier, loader);
        _installed = Registry.Snapshot();
    }

    public static Regex CreateForeignPackageFilter(IEnumerable<string>? rootsInput = null)
    {
        var suffix = @"[/\\]" + ForeignPkgSuffix + @"[/\\].*\.[cm]?[jt]sx?(?:[?#].*)?$";
        var roots = rootsInput is null ? Array.Empty<string>() : rootsInput.Distinct().ToArray();
        if (roots.Length == 0) return new Regex(suffix, RegexOptions.Compiled);
        var escaped = string.Join("|", roots.Select(value =>
            NormalizeSeparatorsPattern().Replace(EscapeRegex().Replace(value, @"\$&"), @"[/\\]")));
        return new Regex($"^(?!(?:{escaped})[/\\\\]).*{suffix}", RegexOptions.Compiled);
    }

    public static string? ForeignTarget(string path)
    {
        var match = ForeignPkgPattern.Match(path);
        if (!match.Success) return null;
        var pkg = match.Groups[2].Success ? match.Groups[2].Value : match.Groups[3].Value;
        return $"{pkg}/{match.Groups[4].Value}".Replace('\\', '/');
    }

    /// <summary>
    /// Discovers host runtime module specifiers from a package root, mirroring Bun.Glob scan + exclusions.
    /// </summary>
    public static IReadOnlyDictionary<string, string> DiscoverPluginRuntimeSpecifiers(
        string packageRoot, string packageName, string ext = ".js")
    {
        var entries = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [packageName] = packageRoot,
        };
        if (!Directory.Exists(packageRoot)) return entries;

        foreach (var file in Directory.EnumerateFiles(packageRoot, "*" + ext, SearchOption.AllDirectories))
        {
            var normalized = Path.GetRelativePath(packageRoot, file).Replace('\\', '/');
            if (normalized.StartsWith("internal/", StringComparison.Ordinal) ||
                normalized.Contains("/internal/", StringComparison.Ordinal) ||
                normalized.StartsWith("source.", StringComparison.Ordinal) ||
                normalized.StartsWith("runtime", StringComparison.Ordinal) ||
                normalized.StartsWith("gui/", StringComparison.Ordinal) ||
                normalized.StartsWith("gui-experimental/", StringComparison.Ordinal))
                continue;

            var baseName = normalized[..^ext.Length];
            if (baseName == "index") continue;
            string[] candidates = baseName.EndsWith("/index", StringComparison.Ordinal)
                ? [$"{packageName}/{baseName[..^6]}", $"{packageName}/{baseName}"]
                : [$"{packageName}/{baseName}"];
            foreach (var specifier in candidates)
            {
                if (entries.ContainsKey(specifier)) continue;
                entries[specifier] = file;
            }
        }
        return entries;
    }

    public static string PluginRuntimeLoaderCode(string specifier, IReadOnlyDictionary<string, string> entries)
    {
        if (specifier.StartsWith("effect/", StringComparison.Ordinal))
        {
            var slash = specifier.LastIndexOf('/');
            var parent = specifier[..slash];
            var member = specifier[(slash + 1)..];
            if (member != "index" && entries.ContainsKey(parent) && entries.ContainsKey(specifier))
                return $"() => require({JsonSerializer.Serialize(parent)})[{JsonSerializer.Serialize(member)}]";
        }
        return $"() => require({JsonSerializer.Serialize(specifier)})";
    }

    [GeneratedRegex(@"[.*+?^${}()|[\]\\]")]
    private static partial Regex EscapeRegex();

    [GeneratedRegex(@"(?:\\/|\\\\|/)+")]
    private static partial Regex NormalizeSeparatorsPattern();
}
