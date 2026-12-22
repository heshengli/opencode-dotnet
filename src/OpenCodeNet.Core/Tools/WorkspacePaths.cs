using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;

namespace OpenCodeNet.Core.Tools;

/// <summary>工作区路径解析：拒绝把 ../ 或绝对路径解析到工作区之外。</summary>
public static class WorkspacePaths
{
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static string Resolve(string root, string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) path = ".";
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var combined = Path.IsPathRooted(path) ? path : Path.Combine(fullRoot, path);
        var full = Path.GetFullPath(combined);
        var rootPrefix = fullRoot + Path.DirectorySeparatorChar;
        if (!full.Equals(fullRoot, PathComparison) && !full.StartsWith(rootPrefix, PathComparison))
            throw new ArgumentException($"路径超出工作区范围: {path}");
        return full;
    }

    public static string Relative(string root, string fullPath) =>
        Path.GetRelativePath(root, fullPath).Replace('\\', '/');

    public static bool IsInside(string root, string fullPath)
    {
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return fullPath.Equals(fullRoot, PathComparison) ||
               fullPath.StartsWith(fullRoot + Path.DirectorySeparatorChar, PathComparison);
    }
}

/// <summary>路径用 glob：* 不跨目录，** 跨目录，? 单字符。</summary>
public static class GlobMatcher
{
    private static readonly ConcurrentDictionary<string, Regex> Cache = new();
    private static readonly RegexOptions Options =
        RegexOptions.Compiled | RegexOptions.CultureInvariant |
        (OperatingSystem.IsWindows() ? RegexOptions.IgnoreCase : RegexOptions.None);

    public static bool IsMatch(string glob, string path) => ToRegex(glob).IsMatch(path);

    public static Regex ToRegex(string glob) => Cache.GetOrAdd(glob,
        g => new Regex("^" + ToRegexPattern(g) + "$", Options, TimeSpan.FromSeconds(1)));

    public static string ToRegexPattern(string glob)
    {
        var normalized = glob.Replace('\\', '/').TrimStart('/');
        var sb = new StringBuilder();
        for (var i = 0; i < normalized.Length; i++)
        {
            var c = normalized[i];
            if (c == '*')
            {
                if (i + 1 < normalized.Length && normalized[i + 1] == '*')
                {
                    i++;
                    if (i + 1 < normalized.Length && normalized[i + 1] == '/')
                    {
                        i++;
                        sb.Append("(?:.*/)?");
                    }
                    else
                    {
                        sb.Append(".*");
                    }
                }
                else
                {
                    sb.Append("[^/]*");
                }
            }
            else if (c == '?')
            {
                sb.Append("[^/]");
            }
            else
            {
                sb.Append(Regex.Escape(c.ToString()));
            }
        }
        return sb.ToString();
    }
}

/// <summary>权限用通配符：* 匹配任意字符（含空格/斜杠），? 匹配单字符。</summary>
public static class Wildcard
{
    public static bool IsMatch(string pattern, string input)
    {
        var sb = new StringBuilder("^");
        foreach (var c in pattern)
        {
            if (c == '*') sb.Append(".*");
            else if (c == '?') sb.Append('.');
            else sb.Append(Regex.Escape(c.ToString()));
        }
        sb.Append('$');
        try
        {
            return Regex.IsMatch(input, sb.ToString(), RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }
}
