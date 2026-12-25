using System.Text.Json;
using System.Text.RegularExpressions;
using OpenCodeNet.Util;

namespace OpenCodeNet.Plugin;

/// <summary>
/// A plugin directory (optionally named as an installed package), matching upstream Target.
/// </summary>
public sealed record PluginTarget(string Directory, string? Name = null);

/// <summary>
/// A GUI entrypoint: either a Psychoscript plugin.toml manifest or a legacy Electron CJS bundle.
/// </summary>
public abstract record GuiEntrypoint;

public sealed record PsychoscriptGuiEntrypoint(string Manifest) : GuiEntrypoint;

public sealed record LegacyCjsGuiEntrypoint(string File) : GuiEntrypoint;

/// <summary>
/// Resolved entrypoints for a plugin, matching upstream Entrypoints.
/// </summary>
public sealed record Entrypoints(
    string? Server,
    string? Tui,
    string? Rpc,
    GuiEntrypoint? Gui,
    string? GuiError);

public sealed class ModuleResolutionException(string message, string code = "ERR_MODULE_NOT_FOUND")
    : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>
/// Faithful port of packages/plugin/src/host.ts and packages/util/src/runtime/import.node.ts:
/// synchronous, side-effect-free Node-style ESM entrypoint resolution.
/// </summary>
public static partial class PluginHost
{
    private static readonly HashSet<string> MissingCodes = new(StringComparer.Ordinal)
    {
        "ENOENT", "ENOTDIR", "MODULE_NOT_FOUND", "ERR_MODULE_NOT_FOUND",
        "ERR_PACKAGE_PATH_NOT_EXPORTED", "ERR_UNSUPPORTED_DIR_IMPORT",
    };

    private static readonly string[] ExtensionCandidates =
        [".ts", ".tsx", ".js", ".jsx", ".mts", ".mjs", ".cts", ".cjs"];

    // Active Node ESM conditions used when resolving `exports` (import, never require).
    private static readonly HashSet<string> ActiveConditions = new(StringComparer.Ordinal)
    {
        "import", "node", "default", "node-import",
    };

    private const int MaxNativeManifestBytes = 1024 * 1024;

    public static Entrypoints Resolve(PluginTarget input)
    {
        var directory = Path.GetFullPath(input.Directory);
        using var manifest = PackageManifest(directory);
        JsonElement exp = default;
        var hasExports = manifest is not null &&
            manifest.RootElement.TryGetProperty("exports", out exp) &&
            exp.ValueKind != JsonValueKind.Null &&
            exp.ValueKind != JsonValueKind.Undefined;
        var target = input.Name is null &&
                     manifest is not null &&
                     manifest.RootElement.TryGetProperty("name", out var nameEl) &&
                     nameEl.ValueKind == JsonValueKind.String &&
                     !string.IsNullOrEmpty(nameEl.GetString()) &&
                     hasExports
            ? input with { Directory = directory, Name = nameEl.GetString() }
            : input with { Directory = directory };

        string? Entry(string[] subpaths)
        {
            foreach (var subpath in subpaths)
            {
                var specifier = target.Name is not null
                    ? string.Join("/", new[] { target.Name, subpath }.Where(x => !string.IsNullOrEmpty(x)))
                    : Path.GetFullPath(Path.Combine(target.Directory, subpath.Length == 0 ? "index" : subpath));
                try
                {
                    return ResolveModule(specifier, target.Directory);
                }
                catch (ModuleResolutionException error) when (MissingCodes.Contains(error.Code))
                {
                    // try next candidate
                }
            }
            return null;
        }

        var server = Entry(["server", ""]);
        var tui = Entry(["tui"]);
        var rpc = Entry(["rpc"]);
        var (gui, guiError) = ResolveGui(target, hasExports ? exp : default, Entry);
        return new Entrypoints(server, tui, rpc, gui, guiError);
    }

    /// <summary>
    /// In .NET hosting there is no Node dynamic import; the host loader owns evaluation.
    /// </summary>
    public static Task<object> Load(string entrypoint) =>
        throw new NotSupportedException($"Dynamic import of '{entrypoint}' must be performed by the .NET plugin host loader.");

    public static string PackageID(PluginTarget target)
    {
        if (!string.IsNullOrEmpty(target.Name)) return target.Name;
        using var manifest = PackageManifest(Path.GetFullPath(target.Directory));
        if (manifest is not null &&
            manifest.RootElement.TryGetProperty("name", out var nameEl) &&
            nameEl.ValueKind == JsonValueKind.String &&
            !string.IsNullOrEmpty(nameEl.GetString()))
            return nameEl.GetString()!;
        return Path.GetFileName(Path.GetFullPath(target.Directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
    }

    /// <summary>
    /// Reads a top-level string key before the first [table] header, allowing single/double quotes and a trailing # comment.
    /// </summary>
    public static string? ManifestValue(string text, string key)
    {
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith('#')) continue;
            if (line.StartsWith('[')) return null;
            var eq = line.IndexOf('=');
            if (eq < 0 || line[..eq].Trim() != key) continue;
            var value = line[(eq + 1)..].TrimStart();
            if (value.Length == 0) return null;
            var quote = value[0];
            if (quote != '"' && quote != '\'') return null;
            var end = value.IndexOf(quote, 1);
            if (end < 0) return null;
            var rest = value[(end + 1)..].TrimStart();
            return rest.Length == 0 || rest.StartsWith('#') ? value[1..end] : null;
        }
        return null;
    }

    /// <summary>
    /// A package.json that is not a JSON object counts as missing, isolating one broken plugin directory.
    /// </summary>
    public static JsonDocument? PackageManifest(string directory)
    {
        var file = Path.Combine(directory, "package.json");
        if (!File.Exists(file)) return null;
        try
        {
            var doc = JsonDocument.Parse(File.ReadAllText(file));
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                doc.Dispose();
                return null;
            }
            return doc;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string PathToFileUrl(string path) => new Uri(Path.GetFullPath(path)).AbsoluteUri;

    public static string FileUrlToPath(string url)
    {
        var uri = new Uri(url);
        if (!uri.IsFile) throw new ArgumentException($"Not a file URL: {url}", nameof(url));
        return uri.LocalPath;
    }

    /// <summary>
    /// Node-compatible synchronous ESM module resolution with exports, main, extension inference and self-reference.
    /// Returns a file:// URL; never executes plugin code.
    /// </summary>
    public static string ResolveModule(string specifier, string directory)
    {
        directory = Path.GetFullPath(directory);

        if (specifier.StartsWith("file://", StringComparison.Ordinal))
            return ResolveLocalPath(FileUrlToPath(specifier), !HasExtensionLikeNode(specifier));

        if (Path.IsPathRooted(specifier) ||
            specifier.StartsWith("./", StringComparison.Ordinal) ||
            specifier.StartsWith("../", StringComparison.Ordinal) ||
            specifier == "." || specifier == "..")
        {
            var path = Path.GetFullPath(Path.Combine(directory, specifier));
            return ResolveLocalPath(path, !HasExtensionLikeNode(specifier));
        }

        if (specifier.StartsWith('#'))
            throw new ModuleResolutionException($"Package import '{specifier}' is not supported", "ERR_PACKAGE_PATH_NOT_EXPORTED");

        var (packageName, subpath) = SplitPackageSpecifier(specifier);
        var packageDir = FindPackageDirectory(packageName, directory);
        JsonDocument? selfManifest = null;

        // Node self-reference: a package may import itself by name when its own package.json declares exports.
        if (packageDir is null)
        {
            selfManifest = PackageManifest(directory);
            if (selfManifest is not null &&
                selfManifest.RootElement.TryGetProperty("name", out var selfName) &&
                selfName.ValueKind == JsonValueKind.String &&
                selfName.GetString() == packageName &&
                selfManifest.RootElement.TryGetProperty("exports", out _))
                packageDir = directory;
        }

        if (packageDir is null)
            throw new ModuleResolutionException($"Cannot find package '{packageName}' imported from '{directory}'", "ERR_MODULE_NOT_FOUND");

        using var manifest = selfManifest ?? PackageManifest(packageDir);
        JsonElement exports = default;
        var hasExports = manifest is not null &&
            manifest.RootElement.TryGetProperty("exports", out exports) &&
            exports.ValueKind != JsonValueKind.Null &&
            exports.ValueKind != JsonValueKind.Undefined;

        if (hasExports)
        {
            var target = ResolveExportTarget(exports, subpath, packageName);
            if (target is null)
                throw new ModuleResolutionException(
                    $"Package subpath '{specifier}' is not defined by 'exports' in '{packageDir}'",
                    "ERR_PACKAGE_PATH_NOT_EXPORTED");
            var resolved = Path.GetFullPath(Path.Combine(packageDir, target));
            if (!PathUtil.ContainsDirectory(packageDir, resolved))
                throw new ModuleResolutionException($"Invalid package target '{target}' escapes '{packageDir}'", "ERR_INVALID_PACKAGE_TARGET");
            return ResolveLocalPath(resolved, !HasExtensionLikeNode(target));
        }

        string relative;
        if (subpath.Length == 0)
        {
            relative = manifest is not null &&
                manifest.RootElement.TryGetProperty("main", out var mainEl) &&
                mainEl.ValueKind == JsonValueKind.String &&
                !string.IsNullOrEmpty(mainEl.GetString())
                ? mainEl.GetString()!
                : "index";
        }
        else
        {
            relative = subpath;
        }
        var candidate = Path.GetFullPath(Path.Combine(packageDir, relative));
        if (HasExtensionLikeNode(relative))
            return ResolveLocalPath(candidate, false);
        return ResolveLocalPath(candidate, true);
    }

    private static (GuiEntrypoint? Gui, string? GuiError) ResolveGui(
        PluginTarget target,
        JsonElement exports,
        Func<string[], string?> entry)
    {
        try
        {
            if (target.Name is not null)
            {
                var declared = exports.ValueKind == JsonValueKind.Object &&
                    exports.TryGetProperty("./gui-experimental", out var guiExp) &&
                    guiExp.ValueKind != JsonValueKind.Null &&
                    guiExp.ValueKind != JsonValueKind.Undefined;
                string file;
                try
                {
                    file = ResolveModule($"{target.Name}/gui-experimental", target.Directory);
                }
                catch (ModuleResolutionException error)
                {
                    if (declared || !MissingCodes.Contains(error.Code))
                        return (null, error.Message);
                    return (null, null);
                }
                var gui = ClassifyGui(file);
                return gui is not null
                    ? (gui, null)
                    : (null, $"Unsupported ./gui-experimental target: {file}");
            }

            var manifest = entry(["plugin.toml"]);
            var file2 = manifest is not null && !IsNativeTuiManifest(manifest, target.Directory)
                ? manifest
                : entry(["gui-experimental.cjs", "gui-experimental.js"]);
            if (file2 is not null)
            {
                var gui = ClassifyGui(file2);
                return gui is not null
                    ? (gui, null)
                    : (null, $"Invalid GUI entrypoint: {file2}");
            }
            if (manifest is not null) return (null, null);
            var localManifest = Path.Combine(target.Directory, "plugin.toml");
            if (Directory.Exists(localManifest)) return (null, $"plugin.toml is not a file: {localManifest}");
            return (null, null);
        }
        catch (Exception error)
        {
            return (null, error.Message);
        }
    }

    private static GuiEntrypoint? ClassifyGui(string file)
    {
        string pathname;
        try
        {
            pathname = FileUrlToPath(file);
        }
        catch
        {
            return null;
        }
        var info = new FileInfo(pathname);
        if (!info.Exists) return null;
        if (Path.GetFileName(pathname) == "plugin.toml")
            return new PsychoscriptGuiEntrypoint(file);
        if (LegacyCjsPattern().IsMatch(pathname))
            return new LegacyCjsGuiEntrypoint(file);
        return null;
    }

    private static bool IsNativeTuiManifest(string file, string root)
    {
        try
        {
            var pathname = FileUrlToPath(file);
            if (Path.GetFileName(pathname) != "plugin.toml") return false;
            var realManifest = Path.GetFullPath(pathname);
            var realRoot = Path.GetFullPath(root);
            if (!PathUtil.ContainsDirectory(realRoot, realManifest)) return false;
            var info = new FileInfo(realManifest);
            if (!info.Exists || info.Length > MaxNativeManifestBytes) return false;
            var contract = ManifestValue(File.ReadAllText(realManifest), "contract");
            return contract is not null && Contract2Pattern().IsMatch(contract);
        }
        catch
        {
            return false;
        }
    }

    private static string ResolveLocalPath(string path, bool inferExtension)
    {
        if (File.Exists(path)) return PathToFileUrl(path);
        if (Directory.Exists(path))
            throw new ModuleResolutionException($"Unsupported directory import: {path}", "ERR_UNSUPPORTED_DIR_IMPORT");
        if (inferExtension)
        {
            foreach (var ext in ExtensionCandidates)
            {
                var candidate = path + ext;
                if (File.Exists(candidate)) return PathToFileUrl(candidate);
            }
        }
        throw new ModuleResolutionException($"Cannot find module '{path}'", "ERR_MODULE_NOT_FOUND");
    }

    private static bool HasExtensionLikeNode(string specifier)
    {
        var last = specifier.LastIndexOfAny(['/', '\\']);
        var name = last >= 0 ? specifier[(last + 1)..] : specifier;
        return name.Contains('.');
    }

    private static (string Name, string Subpath) SplitPackageSpecifier(string specifier)
    {
        var parts = specifier.Split('/');
        var name = specifier.StartsWith('@') && parts.Length >= 2
            ? string.Join('/', parts[..2])
            : parts[0];
        var subpath = name.Length < specifier.Length ? specifier[(name.Length + 1)..] : "";
        return (name, subpath);
    }

    private static string? FindPackageDirectory(string packageName, string directory)
    {
        for (var dir = Path.GetFullPath(directory); ; dir = Path.GetDirectoryName(dir) ?? dir)
        {
            var candidate = Path.Combine(dir, "node_modules", packageName.Replace('/', Path.DirectorySeparatorChar));
            if (Directory.Exists(candidate) && File.Exists(Path.Combine(candidate, "package.json")))
                return candidate;
            var parent = Path.GetDirectoryName(dir);
            if (parent is null || parent == dir) return null;
        }
    }

    private static string? ResolveExportTarget(JsonElement exports, string subpath, string packageName)
    {
        if (exports.ValueKind == JsonValueKind.String || exports.ValueKind == JsonValueKind.Array)
            return subpath.Length == 0 ? ResolveConditionTarget(exports) : null;

        if (exports.ValueKind != JsonValueKind.Object) return null;

        var keys = exports.EnumerateObject().Select(p => p.Name).ToArray();
        var isSubpathMap = keys.Length > 0 && keys.All(k => k.StartsWith('.'));
        if (isSubpathMap)
        {
            var key = "." + (subpath.Length == 0 ? "" : "/" + subpath);
            if (exports.TryGetProperty(key, out var direct))
                return ResolveConditionTarget(direct);
            // pattern exports with a single trailing/embedded `*`
            foreach (var prop in exports.EnumerateObject())
            {
                var star = prop.Name.IndexOf('*');
                if (star < 0 || prop.Value.ValueKind != JsonValueKind.String) continue;
                var prefix = prop.Name[..star];
                var suffix = prop.Name[(star + 1)..];
                if (key.StartsWith(prefix, StringComparison.Ordinal) && key.EndsWith(suffix, StringComparison.Ordinal) &&
                    key.Length >= prefix.Length + suffix.Length)
                {
                    var matched = key[prefix.Length..(key.Length - suffix.Length)];
                    var resolved = ResolveConditionTarget(prop.Value);
                    if (resolved is not null) return resolved.Replace("*", matched);
                }
            }
            return null;
        }

        return subpath.Length == 0 ? ResolveConditionTarget(exports) : null;
    }

    private static string? ResolveConditionTarget(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Null:
                return null;
            case JsonValueKind.String:
            {
                var value = element.GetString();
                if (value is null || !value.StartsWith("./", StringComparison.Ordinal)) return null;
                return value[2..];
            }
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    var resolved = ResolveConditionTarget(item);
                    if (resolved is not null) return resolved;
                }
                return null;
            case JsonValueKind.Object:
                foreach (var prop in element.EnumerateObject())
                {
                    if (ActiveConditions.Contains(prop.Name))
                    {
                        var resolved = ResolveConditionTarget(prop.Value);
                        if (resolved is not null) return resolved;
                    }
                }
                return null;
            default:
                return null;
        }
    }

    [GeneratedRegex(@"\.c?js$")]
    private static partial Regex LegacyCjsPattern();

    [GeneratedRegex(@"^2\.\d+$")]
    private static partial Regex Contract2Pattern();
}
