using System.Text.Json;

namespace OpenCodeNet.Util;

/// <summary>
/// Filesystem helpers (upstream fs-util.ts): safe reads, JSON I/O, atomic directory creation,
/// upward target/glob discovery and containment.
/// </summary>
public static class FileSystemUtil
{
    public sealed record UpOptions(
        IReadOnlyList<string> Targets,
        string Start,
        string? Stop = null,
        string Mode = "all",
        string? Type = null);

    public static bool ExistsSafe(string path)
    {
        try { return File.Exists(path) || Directory.Exists(path); }
        catch (UnauthorizedAccessException) { return false; }
        catch (IOException) { return false; }
    }

    public static bool IsDir(string path)
    {
        try { return Directory.Exists(path); }
        catch (UnauthorizedAccessException) { return false; }
        catch (IOException) { return false; }
    }

    public static bool IsFile(string path)
    {
        try { return File.Exists(path); }
        catch (UnauthorizedAccessException) { return false; }
        catch (IOException) { return false; }
    }

    public static string? ReadFileStringSafe(string path)
    {
        try { return File.ReadAllText(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        catch (IOException) { return null; }
    }

    public static T? ReadJson<T>(string path)
    {
        var text = File.ReadAllText(path);
        return JsonSerializer.Deserialize<T>(text);
    }

    public static object? ReadJson(string path)
    {
        var text = File.ReadAllText(path);
        return JsonSerializer.Deserialize<object>(text);
    }

    public static void WriteJson(string path, object? data, int? mode = null)
    {
        File.WriteAllText(path, JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }));
        if (mode.HasValue && !OperatingSystem.IsWindows()) ApplyMode(path, mode.Value);
    }

    public static void EnsureDir(string path) => Directory.CreateDirectory(path);

    public static void WriteWithDirs(string path, string content, int? mode = null)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(path, content);
        if (mode.HasValue && !OperatingSystem.IsWindows()) ApplyMode(path, mode.Value);
    }

    public static void WriteWithDirs(string path, byte[] content, int? mode = null)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllBytes(path, content);
        if (mode.HasValue && !OperatingSystem.IsWindows()) ApplyMode(path, mode.Value);
    }

    private static void ApplyMode(string path, int mode)
    {
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                var info = new FileInfo(path);
                info.UnixFileMode = (UnixFileMode)(mode & 0x777);
            }
        }
        catch (PlatformNotSupportedException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>Canonicalizes a path via realpath where possible, else returns the normalized absolute path.</summary>
    public static string Resolve(string path)
    {
        var resolved = Path.GetFullPath(PathUtil.WindowsPath(path));
        try
        {
            var real = Path.GetFullPath(resolved);
            if (File.Exists(resolved) || Directory.Exists(resolved))
            {
                // FileInfo/DirectoryInfo ResolveLinkTarget handles symlinks on .NET 6+.
                var link = Directory.Exists(resolved)
                    ? new DirectoryInfo(resolved).ResolveLinkTarget(true)
                    : new FileInfo(resolved).ResolveLinkTarget(true);
                if (link is not null) real = Path.GetFullPath(link.FullName);
            }
            return OperatingSystem.IsWindows() && string.Equals(real, resolved, StringComparison.OrdinalIgnoreCase)
                ? resolved : real;
        }
        catch (IOException) { return resolved; }
        catch (UnauthorizedAccessException) { return resolved; }
    }

    public static List<string> FindUp(string target, string start, string? stop = null) =>
        Up(new UpOptions([target], start, stop));

    /// <summary>Walks from `start` toward the filesystem root collecting matching `targets`.</summary>
    public static List<string> Up(UpOptions options)
    {
        var result = new List<string>();
        var current = Path.GetFullPath(options.Start);
        while (true)
        {
            foreach (var target in options.Targets)
            {
                var search = Path.Combine(current, target);
                var found = options.Type switch
                {
                    "file" => IsFile(search),
                    "directory" => IsDir(search),
                    _ => ExistsSafe(search),
                };
                if (found)
                {
                    result.Add(search);
                    if (options.Mode == "first") return result;
                }
            }
            if (options.Stop is not null && PathUtil.SameDirectory(options.Stop, current)) break;
            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || parent == current) break;
            current = parent;
        }
        return result;
    }

    /// <summary>Walks upward from `start` scanning each directory for `pattern`.</summary>
    public static List<string> GlobUp(string pattern, string start, string? stop = null)
    {
        var result = new List<string>();
        var current = Path.GetFullPath(start);
        while (true)
        {
            try
            {
                result.AddRange(GlobUtil.Scan(pattern, new GlobUtil.Options
                {
                    Cwd = current,
                    Absolute = true,
                    Include = "file",
                    Dot = true,
                }));
            }
            catch (IOException) { }
            if (stop is not null && PathUtil.SameDirectory(stop, current)) break;
            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || parent == current) break;
            current = parent;
        }
        return result;
    }

    public static List<string> Scan(string pattern, GlobUtil.Options? options = null) =>
        GlobUtil.Scan(pattern, options);

    public static bool GlobMatch(string pattern, string filepath) => GlobUtil.Match(pattern, filepath);

    /// <summary>Best-effort MIME lookup from extension (upstream fs-util.ts mimeType).</summary>
    public static string MimeType(string path) =>
        Media.AssetMime(path) ?? Artifact.Mime(path) ??
        Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".txt" => "text/plain",
            ".json" => "application/json",
            ".js" or ".mjs" or ".cjs" => "text/javascript",
            ".ts" or ".tsx" => "text/typescript",
            ".css" => "text/css",
            ".xml" => "application/xml",
            ".yaml" or ".yml" => "application/yaml",
            ".sh" => "application/x-sh",
            ".py" => "text/x-python",
            ".go" => "text/x-go",
            ".rs" => "text/x-rust",
            ".cs" => "text/x-csharp",
            ".log" => "text/plain",
            _ => "application/octet-stream",
        };

    /// <summary>Normalize filesystem path (realpath on Windows; identity elsewhere).</summary>
    public static string NormalizePath(string path) => OperatingSystem.IsWindows() ? Resolve(path) : path;
}
