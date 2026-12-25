using System.Text;
using System.Text.RegularExpressions;

namespace OpenCodeNet.Util;

/// <summary>
/// Minimatch-compatible glob compile/match and filesystem scan (upstream glob.ts).
/// Supports `*`, `?`, `[...]`, `**`, `{a,b}`, `!` negation in brackets, and dotfile gating.
/// </summary>
public static class GlobUtil
{
    public sealed record Options
    {
        public string? Cwd { get; init; }
        public bool Absolute { get; init; }
        public string Include { get; init; } = "file";
        public bool Dot { get; init; }
        public bool Symlink { get; init; }
        public string[]? Ignore { get; init; }
    }

    public static bool Match(string pattern, string filepath, bool dot = true) =>
        Compile(pattern, dot).IsMatch(filepath.Replace('\\', '/'));

    public static Func<string, bool> Matcher(string pattern, bool dot = true)
    {
        var regex = Compile(pattern, dot);
        return filepath => regex.IsMatch(filepath.Replace('\\', '/'));
    }

    /// <summary>Recursively scans `pattern` under `options.Cwd` (or current directory).</summary>
    public static List<string> Scan(string pattern, Options? options = null)
    {
        var opts = options ?? new Options();
        var root = opts.Cwd ?? Directory.GetCurrentDirectory();
        var normalized = pattern.Replace('\\', '/');
        var isAbsolute = Path.IsPathRooted(normalized);
        var baseDir = isAbsolute ? "/" : root.Replace('\\', '/').TrimEnd('/');
        if (baseDir.Length == 0) baseDir = "/";

        // Split the glob into a fixed directory prefix and the first segment containing a wildcard.
        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var fixedPrefix = new List<string>();
        var firstGlob = segments.Length;
        for (var i = 0; i < segments.Length; i++)
        {
            if (segments[i] is "." or "..") { fixedPrefix.Add(segments[i]); continue; }
            if (ContainsGlob(segments[i])) { firstGlob = i; break; }
            fixedPrefix.Add(segments[i]);
        }
        var startDir = Path.GetFullPath(Path.Combine([baseDir, .. fixedPrefix]));
        var globRest = string.Join('/', segments.Skip(firstGlob));
        var matcher = Compile(globRest, opts.Dot, anchored: true, allowGlobstar: true);
        var ignores = (opts.Ignore ?? []).Select(p => Compile(p, true, false, true)).ToArray();

        var results = new List<string>();
        if (!Directory.Exists(startDir)) return results;

        void Walk(string dir, string relative)
        {
            IEnumerable<string> entries;
            try
            {
                entries = Directory.EnumerateFileSystemEntries(dir);
            }
            catch (UnauthorizedAccessException) { return; }
            catch (DirectoryNotFoundException) { return; }

            foreach (var entry in entries)
            {
                var name = Path.GetFileName(entry);
                var rel = relative.Length == 0 ? name : $"{relative}/{name}";
                var isDir = Directory.Exists(entry);
                if (opts.Ignore is not null && ignores.Any(x => x.IsMatch(rel))) continue;
                if (!opts.Dot && name.StartsWith('.')) continue;
                if (matcher.IsMatch(rel))
                {
                    if (!isDir || opts.Include == "all")
                    {
                        var full = opts.Absolute || isAbsolute
                            ? Path.GetFullPath(entry).Replace('\\', '/')
                            : rel;
                        results.Add(full);
                    }
                }
                if (isDir && (globRest.Contains("**") || globRest.Contains('/')))
                    Walk(entry, rel);
            }
        }

        Walk(startDir, "");
        return results.OrderBy(x => x, StringComparer.Ordinal).ToList();
    }

    private static bool ContainsGlob(string s) =>
        s.IndexOfAny(['*', '?', '[', '{']) >= 0;

    private static Regex Compile(string pattern, bool dot, bool anchored = true, bool allowGlobstar = true)
    {
        var trimmed = pattern.Replace('\\', '/').TrimStart('/');
        var regex = new StringBuilder();
        if (anchored) regex.Append('^');

        for (var i = 0; i < trimmed.Length; i++)
        {
            var c = trimmed[i];
            switch (c)
            {
                case '*':
                    if (allowGlobstar && i + 1 < trimmed.Length && trimmed[i + 1] == '*')
                    {
                        // `**/` matches zero or more directory segments; `**` matches anything.
                        var slashAfter = i + 2 < trimmed.Length && trimmed[i + 2] == '/';
                        if (slashAfter)
                        {
                            regex.Append("(?:.*/)?");
                            i += 2;
                        }
                        else
                        {
                            regex.Append(".*");
                            i++;
                        }
                    }
                    else
                    {
                        regex.Append(dot ? "[^/]*" : "(?!\\.)[^/]*");
                    }
                    break;
                case '?':
                    regex.Append(dot ? "[^/]" : "(?!\\.)[^/]");
                    break;
                case '[':
                {
                    var end = trimmed.IndexOf(']', i + 1);
                    if (end > i + 1)
                    {
                        var body = trimmed[(i + 1)..end];
                        var negate = body.StartsWith('!') || body.StartsWith('^');
                        if (negate) body = body[1..];
                        regex.Append('[').Append(negate ? "^" : "").Append(Regex.Escape(body).Replace(@"\]", "")).Append(']');
                        i = end;
                    }
                    else regex.Append(@"\[");
                    break;
                }
                case '{':
                {
                    var end = FindClosingBrace(trimmed, i);
                    if (end > i + 1)
                    {
                        var alternatives = SplitTopLevel(trimmed[(i + 1)..end], ',')
                            .Select(a => Compile(a, dot, false, allowGlobstar).ToString());
                        regex.Append("(?:").Append(string.Join('|', alternatives)).Append(')');
                        i = end;
                    }
                    else regex.Append(@"\{");
                    break;
                }
                default:
                    regex.Append(Regex.Escape(c.ToString()));
                    break;
            }
        }
        if (anchored) regex.Append('$');
        return new Regex(regex.ToString(), RegexOptions.Compiled);
    }

    private static int FindClosingBrace(string s, int open)
    {
        var depth = 0;
        for (var i = open; i < s.Length; i++)
        {
            if (s[i] == '{') depth++;
            else if (s[i] == '}')
            {
                depth--;
                if (depth == 0) return i;
            }
        }
        return -1;
    }

    private static List<string> SplitTopLevel(string s, char sep)
    {
        var parts = new List<string>();
        var depth = 0;
        var start = 0;
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] == '{') depth++;
            else if (s[i] == '}') depth--;
            else if (s[i] == sep && depth == 0)
            {
                parts.Add(s[start..i]);
                start = i + 1;
            }
        }
        parts.Add(s[start..]);
        return parts;
    }
}
