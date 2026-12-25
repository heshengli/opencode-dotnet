namespace OpenCodeNet.Util;

/// <summary>
/// Artifact MIME and display kind from file extension (upstream artifact.ts).
/// </summary>
public static class Artifact
{
    private static readonly Dictionary<string, string> Mimes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["png"] = "image/png", ["jpg"] = "image/jpeg", ["jpeg"] = "image/jpeg", ["gif"] = "image/gif",
        ["webp"] = "image/webp", ["avif"] = "image/avif", ["bmp"] = "image/bmp", ["ico"] = "image/x-icon",
        ["tif"] = "image/tiff", ["tiff"] = "image/tiff", ["heic"] = "image/heic", ["svg"] = "image/svg+xml",
        ["mp3"] = "audio/mpeg", ["wav"] = "audio/wav", ["ogg"] = "audio/ogg", ["oga"] = "audio/ogg",
        ["m4a"] = "audio/mp4", ["aac"] = "audio/aac", ["flac"] = "audio/flac", ["opus"] = "audio/ogg",
        ["weba"] = "audio/webm", ["mp4"] = "video/mp4", ["m4v"] = "video/mp4", ["webm"] = "video/webm",
        ["mov"] = "video/quicktime", ["ogv"] = "video/ogg", ["mkv"] = "video/x-matroska",
        ["pdf"] = "application/pdf", ["html"] = "text/html", ["htm"] = "text/html",
        ["md"] = "text/markdown", ["markdown"] = "text/markdown", ["mdx"] = "text/markdown",
        ["mmd"] = "text/vnd.mermaid", ["mermaid"] = "text/vnd.mermaid",
        ["csv"] = "text/csv", ["tsv"] = "text/tab-separated-values",
        ["ttf"] = "font/ttf", ["otf"] = "font/otf", ["woff"] = "font/woff", ["woff2"] = "font/woff2",
        ["docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ["xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        ["pptx"] = "application/vnd.openxmlformats-officedocument.presentationml.presentation",
    };

    private static readonly Dictionary<string, string> OfficeKinds = new(StringComparer.Ordinal)
    {
        ["application/vnd.openxmlformats-officedocument.wordprocessingml.document"] = "document",
        ["application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"] = "spreadsheet",
        ["application/vnd.openxmlformats-officedocument.presentationml.presentation"] = "presentation",
    };

    public static string? Extension(string path)
    {
        var name = path.Split(['/', '\\']).LastOrDefault() ?? "";
        var index = name.LastIndexOf('.');
        return index <= 0 ? "" : name[(index + 1)..].ToLowerInvariant();
    }

    public static string? Mime(string path) =>
        Mimes.TryGetValue(Extension(path) ?? "", out var mime) ? mime : null;

    public static string Kind(string path)
    {
        var mime = Mime(path);
        if (mime is null) return "text";
        if (mime == "image/svg+xml") return "svg";
        if (mime == "application/pdf") return "pdf";
        if (mime == "text/html") return "html";
        if (mime == "text/markdown") return "markdown";
        if (mime == "text/vnd.mermaid") return "mermaid";
        if (mime is "text/csv" or "text/tab-separated-values") return "table";
        if (mime.StartsWith("image/", StringComparison.Ordinal)) return "image";
        if (mime.StartsWith("audio/", StringComparison.Ordinal)) return "audio";
        if (mime.StartsWith("font/", StringComparison.Ordinal)) return "font";
        return OfficeKinds.TryGetValue(mime, out var kind) ? kind : "video";
    }
}
