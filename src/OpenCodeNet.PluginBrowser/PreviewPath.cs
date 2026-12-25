using System.Text.RegularExpressions;

namespace OpenCodeNet.PluginBrowser;

/// <summary>
/// Port of packages/plugin-browser/src/preview-path.ts: remote preview requests use portable
/// workspace-relative segments, never a server or OS address.
/// </summary>
public static partial class PreviewPath
{
    public static bool IsValid(string path, bool windows = false)
    {
        if (DrivePrefix().IsMatch(path)) return false;
        foreach (var part in path.Split('/'))
        {
            if (string.IsNullOrEmpty(part) || part == "." || part == "..") return false;
            if (ControlOrBackslash().IsMatch(part)) return false;
            if (windows && !WindowsSegment(part)) return false;
        }
        return true;
    }

    public static bool WindowsSegment(string part) => !WindowsInvalidSegment().IsMatch(part);

    public static string WorkspacePrefix(string session) => $"workspace://{session.ToLowerInvariant()}/";

    public static string? RemotePath(string address, string prefix, bool windows = false)
    {
        if (!address.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        var rest = address[prefix.Length..];
        var split = rest.IndexOfAny(['?', '#']);
        var encoded = split >= 0 ? rest[..split] : rest;
        if (string.IsNullOrEmpty(encoded) || EncodedSeparator().IsMatch(encoded)) return null;
        try
        {
            var decoded = Uri.UnescapeDataString(encoded);
            return IsValid(decoded, windows) ? decoded : null;
        }
        catch
        {
            return null;
        }
    }

    [GeneratedRegex(@"^[a-z]:/", RegexOptions.IgnoreCase)]
    private static partial Regex DrivePrefix();

    [GeneratedRegex(@"[\\\u0000-\u001f]")]
    private static partial Regex ControlOrBackslash();

    [GeneratedRegex(@"[:\\]|[. ]$|^(?:con(?:in\$|out\$)?|nul|prn|aux|com[1-9]|lpt[1-9])(?:\.|$)", RegexOptions.IgnoreCase)]
    private static partial Regex WindowsInvalidSegment();

    [GeneratedRegex(@"%(?:2f|5c)", RegexOptions.IgnoreCase)]
    private static partial Regex EncodedSeparator();
}
