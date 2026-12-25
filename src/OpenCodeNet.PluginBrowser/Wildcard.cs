using System.Text.RegularExpressions;

namespace OpenCodeNet.PluginBrowser;

/// <summary>
/// Port of packages/plugin-browser/src/wildcard.ts (private copy of core's permission wildcard match).
/// Backslashes normalize to '/'; '*' -> '.*', '?' -> '.'; a trailing " *" becomes "( .*)?".
/// </summary>
public static partial class Wildcard
{
    public static bool Match(string input, string pattern, bool ignoreCase)
    {
        var normalized = input.Replace('\\', '/');
        var escaped = Regex.Escape(pattern.Replace('\\', '/'))
            .Replace(@"\*", ".*")
            .Replace(@"\?", ".");
        // Regex.Escape turns a space into "\ "; upstream leaves it bare, so its trailing " .*" is "\ .*" here.
        if (escaped.EndsWith(@"\ .*", StringComparison.Ordinal))
            escaped = escaped[..^4] + "( .*)?";
        return PatternRegex(escaped, ignoreCase).IsMatch(normalized);
    }

    private static Regex PatternRegex(string escaped, bool ignoreCase) =>
        new("^" + escaped + "$",
            RegexOptions.Singleline | (ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None) |
            RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(250));
}
