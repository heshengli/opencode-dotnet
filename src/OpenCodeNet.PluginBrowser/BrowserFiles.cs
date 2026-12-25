using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace OpenCodeNet.PluginBrowser;

/// <summary>
/// Port of packages/plugin-browser/src/files.ts: pure workspace entry resolution, upload/export path
/// construction, MIME typing and error recovery text. Disk I/O and permission assertions stay in the host.
/// </summary>
public static partial class BrowserFiles
{
    public sealed record BrowserFile(string Id, string Name, string Mime, byte[] Data);
    public sealed record SavedFile(string Id, string Name, string Mime, int Bytes, string Path);

    public sealed record EntryResult(
        string Absolute,
        bool Outside = false,
        bool Invalid = false,
        bool Unresolved = false,
        string? Entry = null);

    [GeneratedRegex(@"^[a-z][a-z\d+.-]+:", RegexOptions.IgnoreCase)]
    private static partial Regex AddressPattern();

    [GeneratedRegex(@"(?:#L\d+(?:C\d+)?(?:-L?\d+(?:C\d+)?)?|:\d+(?::\d+)?(?:-\d+(?::\d+)?)?:?)$", RegexOptions.IgnoreCase)]
    private static partial Regex LineSuffixPattern();

    [GeneratedRegex(@"^(?:con|prn|aux|nul|com[1-9]|lpt[1-9])(?:\..*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex WindowsDevicePattern();

    [GeneratedRegex(@"[^a-zA-Z0-9._-]")]
    private static partial Regex SanitizePattern();

    private static readonly IReadOnlyDictionary<string, string> Types = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        [".txt"] = "text/plain",
        [".csv"] = "text/csv",
        [".json"] = "application/json",
        [".html"] = "text/html",
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".webp"] = "image/webp",
        [".gif"] = "image/gif",
        [".svg"] = "image/svg+xml",
        [".pdf"] = "application/pdf",
        [".zip"] = "application/zip",
        [".gz"] = "application/gzip",
    };

    public static string MimeType(string fileName) =>
        Types.TryGetValue(Path.GetExtension(fileName), out var mime) ? mime : "application/octet-stream";

    /// <summary>Whether a preview path is an address with a scheme (such as https:, skill:, file:). A drive letter is not.</summary>
    public static bool Address(string path) => AddressPattern().IsMatch(path.Trim());

    /// <summary>Lexical containment check matching core FileAccess's contains(directory, file).</summary>
    public static bool Contains(string directory, string file)
    {
        var root = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var candidate = Path.GetFullPath(file);
        if (string.Equals(root, candidate, StringComparison.Ordinal)) return true;
        var prefix = root + Path.DirectorySeparatorChar;
        return candidate.StartsWith(prefix, StringComparison.Ordinal);
    }

    /// <summary>
    /// The workspace entry a path or file: address names, decided from text alone with no disk access:
    /// percent-decoding, line suffix removal, and '.'/'..' resolution. Outside/invalid/unresolved are distinct.
    /// </summary>
    public static EntryResult? Entry(string path, string directory, bool windows = false)
    {
        var value = path.Trim();
        if (Address(value) && !value.StartsWith("file:", StringComparison.OrdinalIgnoreCase)) return null;
        var local = LocalPath(value);
        if (local is null) return new EntryResult(value, Unresolved: true);
        if (local.Length == 0) return new EntryResult(value, Outside: true);

        var plain = LineSuffixPattern().Replace(local, "");
        var absolute = Path.GetFullPath(Path.Combine(directory, plain));
        if (!Contains(directory, absolute)) return new EntryResult(absolute, Outside: true);

        var root = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var name = absolute.Length > root.Length ? absolute[(root.Length + 1)..] : "";
        name = name.Replace('\\', '/');
        if (name.Length > 0 && !PreviewPath.IsValid(name, windows)) return new EntryResult(absolute, Invalid: true);
        return new EntryResult(absolute, Entry: name);
    }

    /// <summary>A file: address as a local path with forward slashes; "" names another host.</summary>
    private static string? LocalPath(string value)
    {
        if (!value.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            return value.Replace('\\', '/');
        try
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out var url)) return null;
            if (!string.IsNullOrEmpty(url.Host)) return "";
            return Uri.UnescapeDataString(url.LocalPath).Replace('\\', '/');
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Expand ~ / ~/ against the home directory and resolve against directory.</summary>
    public static string UploadPath(string directory, string input, string? home = null)
    {
        var path = input.Replace('\\', '/');
        var root = home ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (path == "~") path = root;
        else if (path.StartsWith("~/", StringComparison.Ordinal)) path = Path.Combine(root, path[2..]);
        return Path.GetFullPath(Path.Combine(directory, path));
    }

    /// <summary>One private cache tree per session; session IDs are hashed, never interpreted as paths.</summary>
    public static string ExportRoot(string sessionID, string? cacheRoot = null)
    {
        var cache = cacheRoot ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "opencode", "cache");
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sessionID))).ToLowerInvariant();
        return Path.Combine(cache, "browser-exports", hash);
    }

    public static (string Directory, IReadOnlyList<string> Paths) ExportPaths(IReadOnlyList<BrowserFile> files, string root)
    {
        var directory = Path.Combine(root, Guid.NewGuid().ToString("N"));
        var paths = files.Select((file, index) => Path.Combine(directory, index.ToString(), CaptureName(file.Name))).ToArray();
        return (directory, paths);
    }

    /// <summary>Sanitize a capture filename: '.', '..' and Windows device names fall back to 'capture'.</summary>
    public static string CaptureName(string name)
    {
        var sanitized = SanitizePattern().Replace(name, "_");
        if (sanitized.Length > 160) sanitized = sanitized[^160..];
        if (sanitized.Length == 0 || sanitized is "." or ".." || WindowsDevicePattern().IsMatch(sanitized))
            return "capture";
        return sanitized;
    }

    public static string FailureMessage(string operation, Exception error)
    {
        var detail = error.Message.Length > 400 ? error.Message[..400] : error.Message;
        var recovery = operation == "save"
            ? "The browser may have completed the capture, but no server-local export is confirmed. Check free space and write access on the server. Use browser.files.list({tabID}) and browser.files.get({tabID,fileID}) to retrieve an existing completed capture instead of repeating its browser action."
            : "Upload paths are on the server, not the desktop. Check that each path exists, is a file, and is readable on the server; correct paths or select smaller files before retrying.";
        return $"Cannot {operation} browser files on the server. {recovery} Details: {detail}";
    }
}
