using System.Text;
using System.Text.RegularExpressions;

namespace OpenCodeNet.Util;

/// <summary>
/// Path normalization, machine/workspace paths, line ranges and filesystem containment
/// (upstream path.ts, fs-util.ts pure helpers).
/// </summary>
public static partial class PathUtil
{
    public static string GetFilename(string? path)
    {
        if (string.IsNullOrEmpty(path)) return "";
        var trimmed = path.TrimEnd('/', '\\');
        var index = Math.Max(trimmed.LastIndexOf('/'), trimmed.LastIndexOf('\\'));
        return trimmed[(index + 1)..];
    }

    public static string GetDirectory(string? path)
    {
        if (string.IsNullOrEmpty(path)) return "";
        var trimmed = path.TrimEnd('/', '\\');
        var parts = Regex.Split(trimmed, @"[/\\]");
        return string.Join("/", parts.Take(parts.Length - 1)) + "/";
    }

    public static string GetFilenameTruncated(string? path, int maxLength = 20)
    {
        var filename = GetFilename(path);
        if (filename.Length <= maxLength) return filename;
        var lastDot = filename.LastIndexOf('.');
        var extension = lastDot <= 0 ? "" : filename[lastDot..];
        var available = maxLength - extension.Length - 1;
        if (available <= 0) return filename[..(maxLength - 1)] + "…";
        return filename[..available] + "…" + extension;
    }

    public static string TruncateMiddle(string text, int maxLength = 20)
    {
        if (maxLength <= 0) return "";
        if (text.Length <= maxLength) return text;
        var available = maxLength - 1;
        var start = (int)Math.Ceiling(available / 2.0);
        var end = available / 2;
        if (end <= 0) return text[..start] + "…";
        return text[..start] + "…" + text[^end..];
    }

    private static bool IsDrive(string value) =>
        value.Length == 2 && value[1] == ':' &&
        ((value[0] >= 'A' && value[0] <= 'Z') || (value[0] >= 'a' && value[0] <= 'z'));

    private static string TrimTrailingSlashes(string value) => value.TrimEnd('/');

    private static bool IsWindowsPath(string value) =>
        value.Length > 1 && (value[1] == ':' || value.StartsWith(@"\\", StringComparison.Ordinal));

    /// <summary>Comparable directory form: forward slashes on Windows, no trailing slash except roots.</summary>
    public static string ComparablePath(string path)
    {
        var value = IsWindowsPath(path) ? path.Replace('\\', '/') : path;
        var trimmed = TrimTrailingSlashes(value);
        if (trimmed.Length == 0 && value.StartsWith('/')) return "/";
        if (IsDrive(trimmed)) return $"{trimmed}/";
        return trimmed;
    }

    /// <summary>ComparablePath plus case-insensitive normalization for Windows drive and UNC paths.</summary>
    public static string ComparablePathKey(string path)
    {
        var key = ComparablePath(path);
        return DriveOrUnc.IsMatch(key) ? key.ToLowerInvariant() : key;
    }

    /// <summary>Whether `child` is `parent` or inside it (Windows drive/UNC paths case-insensitively).</summary>
    public static bool ContainsDirectory(string parent, string child)
    {
        var root = ComparablePathKey(parent);
        var target = ComparablePathKey(child);
        return target == root || target.StartsWith(root.EndsWith('/') ? root : root + "/", StringComparison.Ordinal);
    }

    public static bool SameDirectory(string a, string b) =>
        ContainsDirectory(a, b) && ContainsDirectory(b, a);

    private static readonly Regex DriveOrUnc = new(@"^[a-z]:/|^//", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MachineName = new("^[a-z][a-z0-9-]{1,62}$", RegexOptions.Compiled);
    private static readonly Regex WorkspaceId = new("^wrk_[A-Za-z0-9_-]+$", RegexOptions.Compiled);
    private static readonly Regex WorkspacePath = new(@"^(?:/|~(?:$|/))", RegexOptions.Compiled);
    private static readonly Regex MachinePath = new(@"^(?:/|~(?:$|[\\/])|[A-Za-z]:[\\/])", RegexOptions.Compiled);

    /// <summary>
    /// Splits a machine path (`gpu:/work/a.png`, `gpu:~/a.png`, `win:C:\a.png`) or a workspace path
    /// (`wrk_…:/a.png`) into machine and path. Rejects URLs, `local:`, relative paths, network shares and
    /// device paths (upstream path.ts parseMachinePath).
    /// </summary>
    public static MachinePathParts? ParseMachinePath(string text)
    {
        var colon = text.IndexOf(':');
        if (colon <= 1) return null;
        var machine = text[..colon];
        var path = text[(colon + 1)..];
        if (machine == "local" || path.StartsWith(@"\\", StringComparison.Ordinal) ||
            path.StartsWith("//", StringComparison.Ordinal)) return null;
        var valid = WorkspaceId.IsMatch(machine) ? WorkspacePath.IsMatch(path)
            : MachineName.IsMatch(machine) && MachinePath.IsMatch(path);
        return valid ? new MachinePathParts(machine, path) : null;
    }

    public static bool IsMachinePath(string text) => ParseMachinePath(text) is not null;

    /// <summary>Server URL that reads or lists a machine file, with Windows separators as `/`.</summary>
    public static string? MachineFileUrl(string server, string text, string action = "read")
    {
        var parsed = ParseMachinePath(text);
        if (parsed is null) return null;
        var path = Regex.IsMatch(parsed.Path, @"^(?:[A-Za-z]:|~\\)")
            ? parsed.Path.Replace('\\', '/') : parsed.Path;
        var query = Uri.EscapeDataString($"{parsed.Machine}:{path}");
        return $"{server.TrimEnd('/')}/api/experimental/machine/file/{action}?path={query}";
    }

    public static string EncodeFilePath(string filepath)
    {
        var normalized = filepath.Replace('\\', '/');
        var rooted = Regex.IsMatch(normalized, @"^[A-Za-z]:") ? "/" + normalized : normalized;
        var segments = rooted.Split('/');
        var sb = new StringBuilder();
        for (var i = 0; i < segments.Length; i++)
        {
            if (i > 0) sb.Append('/');
            sb.Append(i == 1 && Regex.IsMatch(segments[i], @"^[A-Za-z]:$")
                ? segments[i]
                : Uri.EscapeDataString(segments[i]));
        }
        return sb.ToString();
    }

    private const int MaxLineNumber = 1_000_000;
    private static readonly Regex LineHashPattern = new(@"^#L(\d+)(?:C\d+)?(?:-L?(\d+)(?:C\d+)?)?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex LineHashSuffixPattern = new(@"^(.*?)#L(\d+)(?:C\d+)?(?:-L?(\d+)(?:C\d+)?)?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex LineColonSuffixPattern = new(@"^(.*?):(\d+)(?::\d+)?(?:-(\d+)(?::\d+)?)?:?$", RegexOptions.Compiled);

    public static bool IsLineRangeHash(string hash) => LineHashPattern.IsMatch(hash);

    /// <summary>Parses a trailing `#L10-L20` or `:10:3-20:5` line selection off a path.</summary>
    public static PathLineResult ParsePathLineSuffix(string input)
    {
        var hashMatch = LineHashSuffixPattern.Match(input);
        if (hashMatch.Success)
        {
            var first = int.Parse(hashMatch.Groups[2].Value);
            var second = hashMatch.Groups[3].Success ? int.Parse(hashMatch.Groups[3].Value) : first;
            return new PathLineResult(hashMatch.Groups[1].Value, ToLineRange(first, second));
        }
        var colonMatch = LineColonSuffixPattern.Match(input);
        if (colonMatch.Success && !Regex.IsMatch(colonMatch.Groups[1].Value, @"^[a-z]:?$", RegexOptions.IgnoreCase))
        {
            var first = int.Parse(colonMatch.Groups[2].Value);
            var second = colonMatch.Groups[3].Success ? int.Parse(colonMatch.Groups[3].Value) : first;
            return new PathLineResult(colonMatch.Groups[1].Value, ToLineRange(first, second));
        }
        return new PathLineResult(input, null);
    }

    private static LineRange? ToLineRange(long first, long second)
    {
        if (first < 1 || second < 1 || first > MaxLineNumber || second > MaxLineNumber) return null;
        return new LineRange((int)Math.Min(first, second), (int)Math.Max(first, second));
    }

    public static readonly string[] IgnoredDirectories = ["node_modules", ".git", ".venv", "venv", "__pycache__"];
    public static readonly string[] IgnoreGlobs =
        [.. IgnoredDirectories, $"**/{{{string.Join(",", IgnoredDirectories)}}}/**"];

    /// <summary>Windows path normalization from MSYS/Cygwin root forms (upstream fs-util.ts windowsPath).</summary>
    public static string WindowsPath(string p)
    {
        if (!OperatingSystem.IsWindows()) return p;
        return Regex.Replace(p, @"^/(?:cygdrive/|mnt/)?([a-zA-Z])(?::)?(?:[\\/]|$)",
            m => $"{char.ToUpperInvariant(m.Groups[1].Value[0])}:/");
    }

    /// <summary>Whether `child` is `parent` or inside it using filesystem-relative semantics.</summary>
    public static bool Contains(string parent, string child)
    {
        var relative = Path.GetRelativePath(parent, child);
        return relative == "" ||
               (!Path.IsPathRooted(relative) && relative != ".." &&
                !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal));
    }

    public static bool Overlaps(string a, string b) => Contains(a, b) || Contains(b, a);
}

public sealed record MachinePathParts(string Machine, string Path);
public sealed record LineRange(int Start, int End);
public sealed record PathLineResult(string Path, LineRange? Selection);
