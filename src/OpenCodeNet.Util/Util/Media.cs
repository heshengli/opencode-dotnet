using System.Text.RegularExpressions;

namespace OpenCodeNet.Util;

/// <summary>
/// Session asset classification and media mention extraction (upstream media.ts).
/// Shared by server asset indexing and clients so both agree on what counts as an asset.
/// </summary>
public static partial class Media
{
    public static readonly Dictionary<string, string> AssetExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        [".avif"] = "image/avif", [".bmp"] = "image/bmp", [".gif"] = "image/gif",
        [".heic"] = "image/heic", [".heif"] = "image/heif", [".ico"] = "image/x-icon",
        [".jpeg"] = "image/jpeg", [".jpg"] = "image/jpeg", [".png"] = "image/png",
        [".svg"] = "image/svg+xml", [".tif"] = "image/tiff", [".tiff"] = "image/tiff",
        [".webp"] = "image/webp", [".avi"] = "video/x-msvideo", [".m4v"] = "video/mp4",
        [".mkv"] = "video/x-matroska", [".mov"] = "video/quicktime", [".mp4"] = "video/mp4",
        [".ogv"] = "video/ogg", [".webm"] = "video/webm", [".aac"] = "audio/aac",
        [".aif"] = "audio/aiff", [".aiff"] = "audio/aiff", [".caf"] = "audio/x-caf",
        [".flac"] = "audio/flac", [".m4a"] = "audio/mp4", [".mp3"] = "audio/mpeg",
        [".oga"] = "audio/ogg", [".ogg"] = "audio/ogg", [".opus"] = "audio/ogg",
        [".wav"] = "audio/wav", [".weba"] = "audio/webm", [".doc"] = "application/msword",
        [".docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        [".epub"] = "application/epub+zip", [".key"] = "application/vnd.apple.keynote",
        [".numbers"] = "application/vnd.apple.numbers",
        [".odp"] = "application/vnd.oasis.opendocument.presentation",
        [".ods"] = "application/vnd.oasis.opendocument.spreadsheet",
        [".odt"] = "application/vnd.oasis.opendocument.text",
        [".pages"] = "application/vnd.apple.pages", [".pdf"] = "application/pdf",
        [".ppt"] = "application/vnd.ms-powerpoint",
        [".pptx"] = "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        [".rtf"] = "application/rtf", [".xls"] = "application/vnd.ms-excel",
        [".xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        [".zip"] = "application/zip",
    };

    private static readonly HashSet<string> DocumentMimes = BuildDocumentMimes();

    private static HashSet<string> BuildDocumentMimes()
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var mime in AssetExtensions.Values)
            if (mime.StartsWith("application/", StringComparison.Ordinal)) set.Add(mime);
        foreach (var extra in new[]
                 {
                     "application/x-iwork-pages-sffpages", "application/x-iwork-numbers-sffnumbers",
                     "application/x-iwork-keynote-sffkey", "application/x-iwork-keynote-sffkeynote",
                     "application/x-zip-compressed", "text/rtf",
                 })
            set.Add(extra);
        return set;
    }

    private static readonly Regex AssetExtensionPattern = new(
        @"\.(?:" + string.Join("|", AssetExtensions.Keys.Select(k => Regex.Escape(k[1..]))) + @")(?![\p{L}\p{N}_])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string? AssetMime(string name)
    {
        var ext = Path.GetExtension(name);
        return AssetExtensions.TryGetValue(ext, out var mime) ? mime : null;
    }

    public static string? AssetType(string mime, string? name = null)
    {
        var type = mime.Split(';')[0].Trim().ToLowerInvariant();
        if (type.StartsWith("image/")) return "image";
        if (type.StartsWith("video/")) return "video";
        if (type.StartsWith("audio/")) return "audio";
        if (DocumentMimes.Contains(type)) return "document";
        if (type.Length > 0 && type != "application/octet-stream") return null;
        var sniffed = name is not null ? AssetMime(name) : null;
        return sniffed is not null ? AssetType(sniffed) : null;
    }

    public sealed record Mention(string Text, string Mime, IReadOnlyList<string> Candidates);

    /// <summary>
    /// Extracts media files named in each text of a reply, in order, with candidate server paths
    /// (absolute, `file://`, `~/`, relative to `directory`, folder-relative and stitched project forms).
    /// </summary>
    public static List<List<Mention>> MentionedAssets(IReadOnlyList<string> texts, string directory, string? home = null)
    {
        var windows = IsWindowsPath(directory);
        string? folder = null;
        var result = new List<List<Mention>>();

        foreach (var text in texts)
        {
            var found = new Dictionary<string, Mention>(StringComparer.Ordinal);
            var clean = FencedCode().Replace(text, "");
            foreach (var line in clean.Split('\n'))
            {
                foreach (var mention in Mentions(line))
                {
                    var file = MentionPath(mention, windows, home);
                    if (file is null) continue;
                    var mime = AssetMime(file);
                    if (mime is null)
                    {
                        if (IsAbsolute(file, windows) && (file.EndsWith('/') || file.EndsWith('\\')))
                            folder = file;
                        continue;
                    }
                    if (found.ContainsKey(file) || NetworkPath(file)) continue;
                    var candidates = new List<string>();
                    if (folder is not null && !IsAbsolute(file, windows))
                        candidates.Add(Combine(folder, file, windows));
                    candidates.Add(Resolve(directory, file, windows));
                    candidates.AddRange(Stitched(file, directory, windows));
                    found[file] = new Mention(mention, mime, candidates.Distinct(StringComparer.Ordinal).ToList());
                }
            }
            result.Add(found.Values.ToList());
        }
        return result;
    }

    private static List<string> Stitched(string file, string directory, bool windows)
    {
        var relative = MakeRelative(directory, file, windows);
        if (IsAbsolute(file, windows) && !relative.StartsWith("..", StringComparison.Ordinal) &&
            !IsAbsolute(relative, windows)) return [];
        var parts = Regex.Replace(file, @"^[a-z]:", "", RegexOptions.IgnoreCase)
            .Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries)
            .Where(p => p != ".").ToArray();
        var dirName = Path.GetFileName(directory.TrimEnd('/', '\\'));
        var project = -1;
        for (var i = 0; i < parts.Length - 1; i++)
            if (string.Equals(parts[i], dirName, StringComparison.Ordinal)) project = i;
        var list = new List<string>();
        if (IsAbsolute(file, windows)) list.Add(Combine(directory, string.Join("/", parts), windows));
        if (project != -1) list.Add(Combine(directory, string.Join("/", parts.Skip(project + 1)), windows));
        return list;
    }

    private static IEnumerable<string> Mentions(string line)
    {
        if (!AssetExtensionPattern.IsMatch(line) && !Regex.IsMatch(line, @"[\\/`]")) return [];
        var spans = new List<string>();
        foreach (Match match in MentionPattern().Matches(line))
        {
            var target = match.Groups[4].Success ? match.Groups[4].Value
                : match.Groups[5].Success ? Regex.Replace(match.Groups[5].Value, @"\s""[^""\n]*""$", "") : null;
            if (target is not null)
            {
                var trimmed = target.Trim();
                spans.Add(trimmed.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
                    ? trimmed : Decode(trimmed) ?? trimmed);
                continue;
            }
            var span = (match.Groups[1].Success ? match.Groups[1].Value
                : match.Groups[2].Success ? match.Groups[2].Value
                : match.Groups[3].Success ? match.Groups[3].Value
                : match.Groups[6].Value).Trim();
            if (!Regex.IsMatch(span, @"\s"))
                spans.Add(match.Groups[1].Success ? span : CleanWord(span));
            else
            {
                spans.Add(span);
                foreach (Match part in WordPattern().Matches(span))
                    spans.Add(CleanWord(part.Groups[1].Value));
            }
        }
        return spans;
    }

    private static string CleanWord(string text)
    {
        var bare = Regex.Replace(text, @"(?<![.,;:!?。、，．；：！？…])[.,;:!?。、，．；：！？…]+$", "");
        bare = Regex.Replace(bare, @"(?<!\*)\*+$", "");
        bare = Regex.Replace(bare, @"^\*+(?=[^*/.\\])", "");
        return Regex.Replace(bare, @"^[\w-]+=", "");
    }

    private static string? MentionPath(string mention, bool windows, string? home)
    {
        var file = Regex.IsMatch(mention, @"[*?]") || Regex.IsMatch(mention, @"^[@-]")
            ? null
            : mention.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
                ? FileUrlPath(mention) : mention;
        if (file is null || NetworkPath(file)) return null;
        if (Regex.IsMatch(file, @"^[a-z]:[\\/]", RegexOptions.IgnoreCase))
            return windows ? file : null;
        if (Regex.IsMatch(file, @"^[a-z][a-z\d+.-]*:", RegexOptions.IgnoreCase)) return null;
        if (Regex.IsMatch(file, @"^~[\\/]")) return home is not null ? Combine(home, file[2..], windows) : null;
        return file;
    }

    /// <summary>Whether a path is a UNC/device path or protocol-relative URL naming another host.</summary>
    public static bool NetworkPath(string file) => file.StartsWith(@"\\", StringComparison.Ordinal) ||
                                                    file.StartsWith("//", StringComparison.Ordinal);

    /// <summary>Server path a `file://` URL names, or null for a host, fragment or malformed escape.</summary>
    public static string? FileUrlPath(string mention)
    {
        if (!Uri.TryCreate(mention, UriKind.Absolute, out var url) ||
            url.Scheme != "file" || !string.IsNullOrEmpty(url.Fragment) || !string.IsNullOrEmpty(url.Host))
            return null;
        var decoded = Decode(url.AbsolutePath);
        return decoded is null ? null : Regex.Replace(decoded, @"^/(?=[a-z]:/)", "", RegexOptions.IgnoreCase);
    }

    private static string? Decode(string text)
    {
        try { return Uri.UnescapeDataString(text); }
        catch (UriFormatException) { return null; }
    }

    public static bool IsWindowsPath(string directory) =>
        Regex.IsMatch(directory, @"^(?:[a-z]:[\\/]|\\\\)", RegexOptions.IgnoreCase);

    private static bool IsAbsolute(string path, bool windows) =>
        windows ? Path.IsPathRooted(path.Replace('/', '\\')) : path.StartsWith('/');

    private static string Combine(string a, string b, bool windows)
    {
        var sep = windows ? "\\" : "/";
        return a.TrimEnd('/', '\\') + sep + b.TrimStart('/', '\\');
    }

    private static string Resolve(string directory, string file, bool windows)
    {
        if (IsAbsolute(file, windows)) return file;
        return Combine(directory, file, windows);
    }

    private static string MakeRelative(string directory, string file, bool windows)
    {
        if (!IsAbsolute(file, windows)) return file;
        var baseParts = directory.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var fileParts = file.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var common = 0;
        while (common < baseParts.Length && common < fileParts.Length &&
               string.Equals(baseParts[common], fileParts[common], StringComparison.OrdinalIgnoreCase)) common++;
        var ups = Enumerable.Repeat("..", baseParts.Length - common);
        return string.Join("/", ups.Concat(fileParts.Skip(common)));
    }

    [GeneratedRegex(@"^(`{3,}|~{3,})[^\n]*\n[\s\S]*?(?:^\1[^\n]*$|$)", RegexOptions.Multiline)]
    private static partial Regex FencedCode();

    [GeneratedRegex(@"`([^`\n]+)`|(?<![\p{L}\p{N}_])""([^""\n]+)""(?![\p{L}\p{N}_])|(?<![\p{L}\p{N}_])'([^'\n]+)'(?![\p{L}\p{N}_])|\[[^[\]\n]*\]\((?:<([^<>\n]+)>|([^()\n]*(?:\([^()\n]*\)[^()\n]*)*))\)|\(?((?:[^\s`""'()[\]<>]|\([^\s`""'()[\]<>]*\))+)\)?", RegexOptions.Compiled)]
    private static partial Regex MentionPattern();

    [GeneratedRegex(@"\(?((?:[^\s`""'()[\]<>]|\([^\s`""'()[\]<>]*\))+)\)?")]
    private static partial Regex WordPattern();
}
