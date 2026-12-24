using System.Text;
using System.Text.RegularExpressions;

namespace OpenCodeNet.Core.Media;

/// <summary>媒体生成类型（对齐 origin/dev MediaModel.Kind）。</summary>
public enum MediaKind
{
    Image,
    Video,
}

/// <summary>模型引用 providerID/modelID#variant（对齐 origin/dev Model.Ref）。</summary>
public sealed record MediaModelRef(string ProviderId, string Id, string? Variant = null)
{
    public override string ToString() => $"{ProviderId}/{Id}" + (Variant is null ? "" : $"#{Variant}");

    /// <summary>解析 providerID/modelID 或 providerID/modelID#variant，失败返回 null。</summary>
    public static MediaModelRef? TryParse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var parts = value.Split('#');
        if (parts.Length > 2) return null;
        var variant = parts.Length == 2 ? parts[1].Trim() : null;
        if (variant is not null && variant.Length == 0) return null;
        var slash = parts[0].Split('/');
        if (slash.Length != 2) return null;
        var provider = slash[0].Trim();
        var id = slash[1].Trim();
        if (provider.Length == 0 || id.Length == 0) return null;
        return new MediaModelRef(provider, id, variant);
    }
}

/// <summary>可用于媒体生成的模型信息（对齐 origin/dev Model.Info 的相关字段）。</summary>
public sealed record MediaModelInfo(
    string ProviderId,
    string Id,
    IReadOnlyList<string> Variants,
    IReadOnlyList<string> InputCapabilities,
    MediaKind Kind,
    int Order = 0)
{
    public string Ref => $"{ProviderId}/{Id}";
    public bool AcceptsImages => InputCapabilities.Any(c => c.StartsWith("image", StringComparison.OrdinalIgnoreCase));
}

/// <summary>解析结果：选定模型、可选 variant、以及默认模型回退时的说明。</summary>
public sealed record MediaModelResolution(MediaModelInfo Model, string? Variant, string? Note = null);

/// <summary>对齐 origin/dev 的 media-model.ts：模型解析、默认选择与后台完成通知。</summary>
public static class MediaModel
{
    /// <summary>
    /// 解析显式 model 或配置默认模型；对齐 MediaModel.resolveModel。
    /// 显式引用要求类型匹配、variant 存在且（images 时）支持输入图片。
    /// 配置默认模型不可用时自动回退并给出 note；无可用模型时返回错误信息。
    /// </summary>
    public static (MediaModelResolution? Resolution, string? Error) Resolve(
        string? input,
        IReadOnlyList<MediaModelInfo> available,
        string kind,
        string? configured = null,
        string? sessionProviderId = null,
        bool images = false,
        bool fallbackNote = false)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            var configuredRef = MediaModelRef.TryParse(configured);
            var preferred = configuredRef is null
                ? null
                : available.FirstOrDefault(m => m.ProviderId == configuredRef.ProviderId && m.Id == configuredRef.Id);
            var variantMissing = configuredRef?.Variant is not null && preferred is not null &&
                                 !preferred.Variants.Contains(configuredRef.Variant, StringComparer.Ordinal);
            if (preferred is not null && !variantMissing && (!images || preferred.AcceptsImages))
                return (new MediaModelResolution(preferred, configuredRef?.Variant), null);

            var model = DefaultModel(available, sessionProviderId, images);
            if (model is null)
            {
                var message = kind == "image" && images
                    ? "None of the available image models accept input images."
                    : $"No {kind} model is available.";
                return (null, message);
            }
            if (configuredRef is null || !fallbackNote)
                return (new MediaModelResolution(model, null), null);

            var reason = preferred is null ? "isn't available"
                : variantMissing ? $"has no variant \"{configuredRef.Variant}\""
                : "doesn't accept input images";
            var note = $" {configuredRef} {reason}; used {model.Ref}.";
            return (new MediaModelResolution(model, null, note), null);
        }

        var refValue = MediaModelRef.TryParse(input);
        if (refValue is null)
            return (null, kind == "decision"
                ? $"Invalid model \"{input}\". Use \"providerID/modelID\"."
                : $"Invalid model \"{input}\". Use \"providerID/modelID\" or \"providerID/modelID#variant\".");

        var target = available.FirstOrDefault(m => m.ProviderId == refValue.ProviderId && m.Id == refValue.Id);
        if (target is null || target.Kind.ToString().ToLowerInvariant() != kind)
            return (null, $"Model \"{refValue}\" is not an available {kind} model. Use the models tool with type: \"{kind}\" to see what is available.");

        if (refValue.Variant is not null && !target.Variants.Contains(refValue.Variant, StringComparer.Ordinal))
        {
            var err = target.Variants.Count == 0
                ? $"Model \"{refValue.ProviderId}/{refValue.Id}\" has no variants. Omit the variant."
                : $"Variant \"{refValue.Variant}\" is not available for \"{refValue.ProviderId}/{refValue.Id}\". Available: {string.Join(", ", target.Variants)}.";
            return (null, err);
        }

        if (images && !target.AcceptsImages)
        {
            var capable = available.Where(acceptsImages).Take(3).ToList();
            var err = capable.Count == 0
                ? $"Model \"{refValue.ProviderId}/{refValue.Id}\" does not accept input images, and no available image model does."
                : $"Model \"{refValue.ProviderId}/{refValue.Id}\" does not accept input images. Image models that do: {string.Join(", ", capable.Select(m => m.Ref))}.";
            return (null, err);
        }
        return (new MediaModelResolution(target, refValue.Variant), null);
    }

    /// <summary>会话 provider 优先，否则最新可用模型（对齐 MediaModel.defaultModel）。</summary>
    public static MediaModelInfo? DefaultModel(
        IReadOnlyList<MediaModelInfo> available, string? providerId, bool images)
    {
        var candidates = images ? available.Where(a => a.AcceptsImages).ToList() : available;
        return candidates.FirstOrDefault(m => m.ProviderId == providerId) ?? candidates.FirstOrDefault();
    }

    public static string? ConfiguredModel(string? configuredRef) => MediaModelRef.TryParse(configuredRef)?.ToString();

    /// <summary>后台完成通知标签（对齐 MediaModel.notice + BackgroundResult.render）。</summary>
    public static string Notice(string kind, string id, string state, string body) =>
        $"<background-result kind=\"{kind}\" id=\"{id}\" state=\"{state}\">\n{body}\n</background-result>";

    private static bool acceptsImages(MediaModelInfo model) => model.AcceptsImages;
}

/// <summary>媒体 MIME 检测、扩展名映射与 aspect 校验（对齐 image-generate.ts / video-generate.ts）。</summary>
public static class MediaMime
{
    public static readonly IReadOnlyDictionary<string, string> Extensions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["image/png"] = ".png",
        ["image/jpeg"] = ".jpg",
        ["image/webp"] = ".webp",
        ["image/gif"] = ".gif",
        ["image/svg+xml"] = ".svg",
        ["image/avif"] = ".avif",
        ["image/heic"] = ".heic",
        ["image/heif"] = ".heif",
        ["image/bmp"] = ".bmp",
        ["image/tiff"] = ".tiff",
        ["video/mp4"] = ".mp4",
        ["video/webm"] = ".webm",
        ["video/quicktime"] = ".mov",
        ["audio/mpeg"] = ".mp3",
        ["audio/wav"] = ".wav",
        ["audio/mp4"] = ".m4a",
        ["audio/ogg"] = ".ogg",
        ["audio/flac"] = ".flac",
    };

    /// <summary>输入图片允许类型（对齐 image-generate.ts INPUT_TYPES）。</summary>
    public static readonly HashSet<string> ImageInputTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/png", "image/jpeg", "image/webp", "image/gif",
    };

    public static readonly HashSet<string> MediaInputTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/png", "image/jpeg", "image/webp", "image/gif",
        "image/svg+xml", "image/avif", "image/heic", "image/heif",
        "image/bmp", "image/tiff",
        "video/mp4", "video/webm", "video/quicktime",
        "audio/mpeg", "audio/wav", "audio/mp4", "audio/ogg", "audio/flac",
    };

    /// <summary>按文件头（magic bytes）检测媒体 MIME，对齐 Mime.detectMedia 的核心格式。</summary>
    public static string? Detect(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 8 && bytes[..8].SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }))
            return "image/png";
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            return "image/jpeg";
        if (bytes.Length >= 12 && bytes[..4].SequenceEqual("RIFF"u8) &&
            bytes[8..12].SequenceEqual("WEBP"u8))
            return "image/webp";
        if (bytes.Length >= 6 && (bytes[..6].SequenceEqual("GIF87a"u8) || bytes[..6].SequenceEqual("GIF89a"u8)))
            return "image/gif";
        if (bytes.Length >= 12 && bytes[..4].SequenceEqual("RIFF"u8) && bytes[8..12].SequenceEqual("WAVE"u8))
            return "audio/wav";
        if (bytes.Length >= 12 && bytes[4..8].SequenceEqual("ftyp"u8))
        {
            var brand = System.Text.Encoding.ASCII.GetString(bytes[8..12]);
            if (brand.Contains("isom", StringComparison.Ordinal) || brand.Contains("mp4", StringComparison.Ordinal) ||
                brand.Contains("avc1", StringComparison.Ordinal) || brand.Contains("M4V", StringComparison.Ordinal))
                return "video/mp4";
            if (brand.Contains("M4A", StringComparison.Ordinal))
                return "audio/mp4";
            if (brand.Contains("qt", StringComparison.Ordinal))
                return "video/quicktime";
        }
        if (bytes.Length >= 4 && bytes[..4].SequenceEqual(new byte[] { 0x1A, 0x45, 0xDF, 0xA3 }))
            return "video/webm";
        if (bytes.Length >= 3 && bytes[..3].SequenceEqual("ID3"u8))
            return "audio/mpeg";
        if (bytes.Length >= 2 && bytes[0] == 0xFF && (bytes[1] & 0xE0) == 0xE0)
            return "audio/mpeg";
        if (bytes.Length >= 4 && bytes[..4].SequenceEqual("fLaC"u8))
            return "audio/flac";
        if (bytes.Length >= 4 && bytes[..4].SequenceEqual("OggS"u8))
            return "audio/ogg";
        if (bytes.Length >= 2 && bytes[0] == 0x42 && bytes[1] == 0x4D)
            return "image/bmp";
        if (bytes.Length >= 4 && bytes[..4].SequenceEqual(new byte[] { 0x49, 0x49, 0x2A, 0x00 }) ||
            bytes.Length >= 4 && bytes[..4].SequenceEqual(new byte[] { 0x4D, 0x4D, 0x00, 0x2A }))
            return "image/tiff";
        if (bytes.Length >= 12 && bytes[..4].SequenceEqual("RIFF"u8) && bytes[8..12].SequenceEqual("AVI "u8))
            return "video/avi";
        return null;
    }

    /// <summary>按声明 MIME（essence）或检测 MIME 推断扩展名，默认 .png（图片）/ .mp4（视频）。</summary>
    public static string ExtensionFor(string? detectedMime, string? declaredMime, MediaKind kind)
    {
        if (detectedMime is not null && Extensions.TryGetValue(essence(detectedMime), out var ext)) return ext;
        if (declaredMime is not null && Extensions.TryGetValue(essence(declaredMime), out ext)) return ext;
        return kind == MediaKind.Image ? ".png" : ".mp4";
    }

    public static string Essence(string mime)
    {
        var semi = mime.IndexOf(';');
        return (semi >= 0 ? mime[..semi] : mime).Trim().ToLowerInvariant();
    }

    /// <summary>宽高比校验："width:height"（正整数）或视频 "auto"。</summary>
    public static bool IsValidAspect(string? aspect, MediaKind kind, out string? error)
    {
        error = null;
        if (aspect is null) return true;
        if (kind == MediaKind.Video && aspect == "auto") return true;
        if (!Regex.IsMatch(aspect, @"^\d+:\d+$") ||
            !int.TryParse(aspect.Split(':')[0], out var w) || w <= 0 ||
            !int.TryParse(aspect.Split(':')[1], out var h) || h <= 0)
        {
            error = $"Invalid aspect \"{aspect}\". Use \"width:height\", such as \"16:9\" or \"1:1\".";
            return false;
        }
        return true;
    }

    private static string essence(string mime) => Essence(mime);
}

/// <summary>对齐 origin/dev VideoGeneration.videoPath：第 index 个输出在扩展名前加 -index。</summary>
public static class MediaPaths
{
    public static string VideoPath(string file, int index)
    {
        if (index == 0) return file;
        var ext = Path.GetExtension(file);
        var stem = file[..(file.Length - ext.Length)];
        return $"{stem}-{index}{ext}";
    }

    /// <summary>生成会话临时目录中的默认文件名基（不含扩展名）。</summary>
    public static string DefaultStem(string workspace, string sessionId, string prefix, string id)
    {
        var dir = Path.Combine(workspace, ".opencode-net", "tmp", prefix, sanitize(sessionId));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, $"{prefix}_{id}");
    }

    private static string sanitize(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s)
            sb.Append(char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_');
        return sb.ToString();
    }
}
