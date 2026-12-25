using OpenCodeNet.Util;

namespace OpenCodeNet.PluginBrowser;

/// <summary>
/// Port of packages/plugin-browser/src/workspace.ts: both the name and its resolved target must be
/// within the same workspace. Compares physical names exactly, even on Windows.
/// </summary>
public static class Workspace
{
    public static string? Target(string file, IReadOnlyList<string> roots)
    {
        if (string.IsNullOrEmpty(file) || roots.Count == 0) return null;
        string normalizedFile;
        try { normalizedFile = Path.GetFullPath(file); }
        catch { return null; }

        var candidates = roots.Where(root =>
        {
            try
            {
                var fullRoot = Path.GetFullPath(root);
                var child = Path.GetRelativePath(fullRoot, normalizedFile);
                return child != ".." && !child.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
                       !Path.IsPathRooted(child);
            }
            catch { return false; }
        }).ToArray();
        if (candidates.Length == 0) return null;

        var target = ResolvePhysicalPath(normalizedFile);
        if (target is null) return null;
        var href = ToFileUrl(target);
        foreach (var root in candidates)
        {
            var physicalRoot = ResolvePhysicalPath(Path.GetFullPath(root));
            if (physicalRoot is null) continue;
            var baseUrl = ToFileUrl(physicalRoot);
            var baseNoSlash = baseUrl.TrimEnd('/');
            if (string.Equals(href, baseUrl, StringComparison.Ordinal) ||
                href.StartsWith(baseNoSlash + "/", StringComparison.Ordinal) ||
                PathUtil.ContainsDirectory(physicalRoot, target))
                return target;
        }
        return null;
    }

    private static string ToFileUrl(string path) => new Uri(Path.GetFullPath(path)).AbsoluteUri;

    /// <summary>
    /// Resolves symlinks / reparse points on every path segment (equivalent to POSIX realpath),
    /// with a bounded hop count to break symlink loops.
    /// </summary>
    public static string? ResolvePhysicalPath(string path, int maxHops = 40)
    {
        try
        {
            var full = Path.GetFullPath(path);
            var root = Path.GetPathRoot(full) ?? "";
            if (string.IsNullOrEmpty(root)) return null;
            var segments = full[root.Length..].Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries);
            var current = root;
            var hops = 0;
            var i = 0;
            while (i < segments.Length)
            {
                var next = Path.Combine(current, segments[i]);
                FileSystemInfo info = Directory.Exists(next) ? new DirectoryInfo(next) : new FileInfo(next);
                if (info.LinkTarget is not null)
                {
                    if (++hops > maxHops) return null;
                    var resolved = info.ResolveLinkTarget(returnFinalTarget: false)?.FullName;
                    if (resolved is null) return null;
                    var remainder = segments.Skip(i + 1).ToArray();
                    var combined = Path.Combine([resolved, .. remainder]);
                    return ResolvePhysicalPath(combined, maxHops - hops);
                }
                current = next;
                i++;
            }
            return Directory.Exists(current) || File.Exists(current) ? Path.GetFullPath(current) : null;
        }
        catch
        {
            return null;
        }
    }
}
