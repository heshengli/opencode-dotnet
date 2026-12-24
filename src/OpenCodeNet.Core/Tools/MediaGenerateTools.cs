using System.Text;
using System.Text.Json;
using OpenCodeNet.Core.Config;
using OpenCodeNet.Core.Media;

namespace OpenCodeNet.Core.Tools;

/// <summary>可用媒体模型目录（对齐 origin/dev Model.available(["image"|"video"])）。</summary>
public sealed class MediaModelCatalog
{
    private readonly IReadOnlyList<MediaModelInfo> _models;

    public MediaModelCatalog(IEnumerable<MediaModelInfo>? models = null) => _models = models?.ToArray() ?? [];

    public IReadOnlyList<MediaModelInfo> Available(MediaKind kind) =>
        _models.Where(m => m.Kind == kind).ToArray();

    /// <summary>从配置与环境变量推断默认媒体模型；真实服务可注入完整目录。</summary>
    public static MediaModelCatalog FromWorkspace(string workspace)
    {
        OpenCodeNetConfig config;
        try { config = ConfigLoader.Load(workspace); }
        catch { config = new OpenCodeNetConfig(); }
        var models = new List<MediaModelInfo>();
        var provider = "openai";
        var chat = config.Model ?? Environment.GetEnvironmentVariable("OPENCODE_MODEL");
        if (!string.IsNullOrWhiteSpace(chat))
        {
            var slash = chat.IndexOf('/');
            if (slash > 0) { provider = chat[..slash]; chat = chat[(slash + 1)..]; }
        }
        var image = Environment.GetEnvironmentVariable("OPENCODE_IMAGE_MODEL") ?? chat;
        var video = Environment.GetEnvironmentVariable("OPENCODE_VIDEO_MODEL");
        if (!string.IsNullOrWhiteSpace(image))
        {
            var ip = provider;
            var islash = image.IndexOf('/');
            if (islash > 0) { ip = image[..islash]; image = image[(islash + 1)..]; }
            models.Add(new MediaModelInfo(ip, image, [], ["image/png", "image/jpeg"], MediaKind.Image, 0));
        }
        if (!string.IsNullOrWhiteSpace(video))
        {
            var vp = provider;
            var vslash = video.IndexOf('/');
            if (vslash > 0) { vp = video[..vslash]; video = video[(vslash + 1)..]; }
            models.Add(new MediaModelInfo(vp, video, [], ["image/png", "image/jpeg"], MediaKind.Video, 0));
        }
        return new MediaModelCatalog(models);
    }
}

/// <summary>从 ToolContext.Services 解析媒体服务并向工具注入的简单服务容器。</summary>
public static class MediaToolServices
{
    public static IServiceProvider CreateProvider(
        IMediaGenerator? generator = null,
        MediaJobRegistry? jobs = null,
        MediaModelCatalog? catalog = null,
        string? workspace = null)
    {
        var map = new Dictionary<Type, object>();
        if (generator is not null) map[typeof(IMediaGenerator)] = generator;
        if (jobs is not null) map[typeof(MediaJobRegistry)] = jobs;
        if (catalog is not null) map[typeof(MediaModelCatalog)] = catalog;
        if (workspace is not null) map[typeof(string)] = workspace;
        return new SimpleProvider(map);
    }

    private sealed class SimpleProvider(Dictionary<Type, object> map) : IServiceProvider
    {
        public object? GetService(Type serviceType) => map.GetValueOrDefault(serviceType);
    }
}

/// <summary>媒体生成工具共享的输入读取、模型解析与后台落盘逻辑。</summary>
internal static class MediaToolCommon
{
    public const int MaxImageInputBytes = 20 * 1024 * 1024;
    public const int MaxVideoInputBytes = 100 * 1024 * 1024;
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromSeconds(30);
    private static readonly HttpClient Http = new() { Timeout = DownloadTimeout };

    public static readonly string ImageFormatList = "PNG, JPEG, WebP or GIF";
    public static readonly string VideoFormatList = ".mp4, .mov or .webm";

    public static (IMediaGenerator Generator, MediaJobRegistry Jobs, MediaModelCatalog Catalog, string Workspace) Resolve(
        ToolContext context, MediaJobRegistry fallbackJobs)
    {
        var sp = context.Services;
        var generator = sp?.GetService(typeof(IMediaGenerator)) as IMediaGenerator
            ?? OpenAiCompatibleMediaGenerator.FromWorkspace(context.WorkspaceRoot);
        var jobs = sp?.GetService(typeof(MediaJobRegistry)) as MediaJobRegistry ?? fallbackJobs;
        var catalog = sp?.GetService(typeof(MediaModelCatalog)) as MediaModelCatalog
            ?? MediaModelCatalog.FromWorkspace(context.WorkspaceRoot);
        return (generator, jobs, catalog, context.WorkspaceRoot);
    }

    public static string NewId(string prefix)
    {
        var bytes = new byte[6];
        System.Security.Cryptography.RandomNumberGenerator.Fill(bytes);
        return $"{prefix}_{Convert.ToHexString(bytes).ToLowerInvariant()}";
    }

    public static string ResolvePath(string? requested, string workspace, string sessionId, string id, string prefix)
    {
        if (string.IsNullOrWhiteSpace(requested))
            return MediaPaths.DefaultStem(workspace, string.IsNullOrWhiteSpace(sessionId) ? "default" : sessionId, prefix, id);
        string full;
        if (Path.IsPathRooted(requested))
        {
            full = Path.GetFullPath(requested);
        }
        else
        {
            full = Path.GetFullPath(Path.Combine(workspace, requested));
            var root = Path.GetFullPath(workspace).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"Path escapes workspace: {requested}");
        }
        var ext = Path.GetExtension(full);
        return full[..(full.Length - ext.Length)];
    }

    public static async Task<MediaAsset> ReadMediaAsync(
        string source, string workspace, int maxBytes, bool imagesOnly, CancellationToken ct)
    {
        byte[] bytes;
        string name;
        if (Uri.TryCreate(source, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            req.Headers.UserAgent.ParseAdd("OpenCodeNet/0.4 (+https://opencode.ai)");
            using var res = await Http.SendAsync(req, ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
                throw new ArgumentException($"Unable to download {source}: HTTP {(int)res.StatusCode}");
            bytes = await res.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            if (bytes.Length > maxBytes) throw new ArgumentException($"{source} is larger than {maxBytes / (1024 * 1024)} MiB.");
            name = Path.GetFileName(uri.LocalPath);
        }
        else
        {
            var full = Path.IsPathRooted(source) ? Path.GetFullPath(source) : Path.GetFullPath(Path.Combine(workspace, source));
            if (!File.Exists(full)) throw new ArgumentException($"File not found: {source}");
            var info = new FileInfo(full);
            if (info.Length > maxBytes) throw new ArgumentException($"{source} is larger than {maxBytes / (1024 * 1024)} MiB.");
            bytes = await File.ReadAllBytesAsync(full, ct).ConfigureAwait(false);
            name = Path.GetFileName(full);
        }

        var mime = MediaMime.Detect(bytes);
        if (mime is null || !(imagesOnly ? MediaMime.ImageInputTypes : MediaMime.MediaInputTypes).Contains(mime))
            throw new ArgumentException(imagesOnly
                ? $"{source} is not a PNG, JPEG, WebP or GIF image."
                : $"{source} is not a supported media file.");
        return new MediaAsset(Convert.ToBase64String(bytes), mime);
    }

    public static string SaveOutputs(
        IReadOnlyList<MediaAsset> outputs,
        string stem,
        MediaKind kind)
    {
        if (outputs.Count == 0)
            throw new InvalidOperationException("Provider returned no media.");
        var written = new List<string>();
        for (var i = 0; i < outputs.Count; i++)
        {
            var asset = outputs[i];
            var bytes = asset.Bytes;
            var detected = MediaMime.Detect(bytes);
            var ext = MediaMime.ExtensionFor(detected, asset.Mime, kind);
            var file = MediaPaths.VideoPath(stem + ext, i);
            Directory.CreateDirectory(Path.GetDirectoryName(file) ?? ".");
            File.WriteAllBytes(file, bytes);
            written.Add(file);
        }
        var label = kind == MediaKind.Image ? "image" : "video";
        var body = written.Count == 1
            ? $"{(kind == MediaKind.Image ? "Image" : "Video")} request finished. Saved {label}: {written[0]}."
            : $"{(kind == MediaKind.Image ? "Image" : "Video")} request finished. Saved {written.Count} {label}s: {string.Join(", ", written)}.";
        return body + $"\nUse the read tool on {(written.Count == 1 ? "this path" : "these paths")} to view the {label}{(written.Count == 1 ? "" : "s")}.";
    }
}

/// <summary>对齐 origin/dev image-generate.ts：生成或编辑单张图片，后台 Job 执行并通知路径。</summary>
public sealed class GenerateImageTool : IAgentTool
{
    private readonly MediaJobRegistry _fallbackJobs;

    public GenerateImageTool(MediaJobRegistry? jobs = null) => _fallbackJobs = jobs ?? new MediaJobRegistry();

    public string Name => "generate_image";
    public bool IsReadOnly => false;

    public string Description =>
        "Generates a new image, or edits existing ones. Only call this when the user asks you to create or edit an image. " +
        "Each call makes one image; for several images, call it once per image. Runs in the background: starts a job and " +
        "returns right away, and you are notified automatically when the image is saved. Never poll, sleep, or check for the file while you wait.";

    public string ParametersJsonSchema => """
    {
      "type": "object",
      "properties": {
        "prompt": { "type": "string", "minLength": 1, "description": "What to create, or for edits, what to change." },
        "images": { "type": "array", "minItems": 1, "maxItems": 16, "items": { "type": "string", "minLength": 1 }, "description": "Images to edit or use as references (up to 16), local paths or http(s) URLs." },
        "aspect": { "type": "string", "description": "Aspect ratio as width:height, such as 16:9 or 1:1." },
        "resolution": { "type": "string", "description": "Output size tier, such as 1K, 2K or 4K." },
        "model": { "type": "string", "description": "providerID/modelID or providerID/modelID#variant; set only when the user asks for a specific image model." },
        "path": { "type": "string", "description": "Where to save the image, relative to the workspace or absolute; extension follows the real image format." }
      },
      "required": ["prompt"],
      "additionalProperties": false
    }
    """;

    public async Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken)
    {
        var (generator, jobs, catalog, workspace) = MediaToolCommon.Resolve(context, _fallbackJobs);
        var prompt = JsonArgs.RequireString(args, "prompt");
        var aspect = JsonArgs.OptionalString(args, "aspect");
        if (!MediaMime.IsValidAspect(aspect, MediaKind.Image, out var aspectError))
            return new ToolResult(aspectError!, true);

        var imageSources = new List<string>();
        if (args.TryGetProperty("images", out var imgs) && imgs.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in imgs.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String) imageSources.Add(item.GetString()!);
        }
        if (imageSources.Count > 16)
            return new ToolResult("At most 16 images are allowed.", true);

        var configured = Environment.GetEnvironmentVariable("OPENCODE_IMAGE_MODEL");
        var (resolved, modelError) = MediaModel.Resolve(
            JsonArgs.OptionalString(args, "model"), catalog.Available(MediaKind.Image), "image", configured,
            sessionProviderId: null, images: imageSources.Count > 0, fallbackNote: true);
        if (resolved is null) return new ToolResult(modelError!, true);

        var id = MediaToolCommon.NewId("image");
        string stem;
        try { stem = MediaToolCommon.ResolvePath(JsonArgs.OptionalString(args, "path"), workspace, context.SessionId, id, "images"); }
        catch (ArgumentException ex) { return new ToolResult(ex.Message, true); }

        var inputs = new List<MediaAsset>();
        try
        {
            foreach (var src in imageSources)
                inputs.Add(await MediaToolCommon.ReadMediaAsync(src, workspace, MediaToolCommon.MaxImageInputBytes, true, cancellationToken).ConfigureAwait(false));
        }
        catch (ArgumentException ex) { return new ToolResult(ex.Message, true); }

        var model = resolved.Model;
        var refName = $"{model.ProviderId}/{model.Id}" + (resolved.Variant is null ? "" : $"#{resolved.Variant}");
        var resolution = JsonArgs.OptionalString(args, "resolution");
        var request = new MediaGenerateRequest(
            new MediaModelRef(model.ProviderId, model.Id, resolved.Variant), prompt, MediaKind.Image,
            Images: inputs.Count > 0 ? inputs : null, Aspect: aspect, Resolution: resolution);

        jobs.Start(id, Name, prompt, stem, refName, async ct =>
        {
            var result = await generator.GenerateAsync(request, ct).ConfigureAwait(false);
            var body = MediaToolCommon.SaveOutputs(result.Outputs, stem, MediaKind.Image);
            if (result.Warnings is { Count: > 0 })
                body += "\n" + string.Join("\n", result.Warnings.Select(w => $"Note: {w}."));
            return body + $"\n({refName})";
        });

        return new ToolResult(string.Join("\n",
            $"Image job {id} started in the background with {refName}. It will be saved as {stem} with the extension of its real format ({MediaToolCommon.ImageFormatList}); the notice gives the exact path.{resolved.Note ?? ""}",
            "You will be notified automatically when it finishes or fails.",
            "DO NOT sleep, poll, check whether the file exists, or request the same image again while it runs.",
            "Work on other tasks, or briefly tell the user what you started and end your response."));
    }
}

/// <summary>对齐 origin/dev video-generate.ts：从提示词生成视频，后台 Job 执行并通知每个保存的文件。</summary>
public sealed class GenerateVideoTool : IAgentTool
{
    private readonly MediaJobRegistry _fallbackJobs;

    public GenerateVideoTool(MediaJobRegistry? jobs = null) => _fallbackJobs = jobs ?? new MediaJobRegistry();

    public string Name => "generate_video";
    public bool IsReadOnly => false;

    public string Description =>
        "Generates a video from a prompt, optionally starting or ending on given images and guided by reference images, videos or audio. " +
        "Only call this when the user asks for a video: videos are slow and expensive. Runs in the background, and you are notified " +
        "with every saved file when it finishes. Never poll, sleep, or check for the file while you wait.";

    public string ParametersJsonSchema => """
    {
      "type": "object",
      "properties": {
        "prompt": { "type": "string", "minLength": 1, "description": "What happens in the video." },
        "start": { "type": "string", "description": "Image the video starts on exactly, local path or http(s) URL." },
        "end": { "type": "string", "description": "Image the video ends on exactly, local path or http(s) URL." },
        "references": { "type": "array", "minItems": 1, "items": { "type": "string", "minLength": 1 }, "description": "Images, videos or audio that guide the subject, style, motion or voice." },
        "duration": { "type": "integer", "minimum": 1, "description": "Length in seconds." },
        "aspect": { "type": "string", "description": "Aspect ratio as width:height, or auto to follow the start image." },
        "resolution": { "type": "string", "description": "Output resolution such as 480p, 720p, 1080p or 4k." },
        "sound": { "type": "boolean", "description": "Whether the video has generated sound." },
        "model": { "type": "string", "description": "providerID/modelID or providerID/modelID#variant; set only when the user asks for a specific video model." },
        "path": { "type": "string", "description": "Where to save the video, relative to the workspace or absolute, usually ending in .mp4." }
      },
      "required": ["prompt"],
      "additionalProperties": false
    }
    """;

    public async Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken)
    {
        var (generator, jobs, catalog, workspace) = MediaToolCommon.Resolve(context, _fallbackJobs);
        var prompt = JsonArgs.RequireString(args, "prompt");
        var aspect = JsonArgs.OptionalString(args, "aspect");
        if (!MediaMime.IsValidAspect(aspect, MediaKind.Video, out var aspectError))
            return new ToolResult(aspectError!, true);
        var duration = JsonArgs.OptionalInt(args, "duration");
        if (duration is <= 0) return new ToolResult("duration must be a positive integer.", true);

        var start = JsonArgs.OptionalString(args, "start");
        var end = JsonArgs.OptionalString(args, "end");
        var references = new List<string>();
        if (args.TryGetProperty("references", out var refs) && refs.ValueKind == JsonValueKind.Array)
            foreach (var item in refs.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String) references.Add(item.GetString()!);

        var configured = Environment.GetEnvironmentVariable("OPENCODE_VIDEO_MODEL");
        var (resolved, modelError) = MediaModel.Resolve(
            JsonArgs.OptionalString(args, "model"), catalog.Available(MediaKind.Video), "video", configured,
            sessionProviderId: null, images: false, fallbackNote: true);
        if (resolved is null) return new ToolResult(modelError!, true);

        var id = MediaToolCommon.NewId("video");
        string stem;
        try { stem = MediaToolCommon.ResolvePath(JsonArgs.OptionalString(args, "path"), workspace, context.SessionId, id, "videos"); }
        catch (ArgumentException ex) { return new ToolResult(ex.Message, true); }

        MediaAsset? startAsset = null, endAsset = null;
        var referenceAssets = new List<MediaAsset>();
        try
        {
            if (start is not null)
                startAsset = await MediaToolCommon.ReadMediaAsync(start, workspace, MediaToolCommon.MaxVideoInputBytes, true, cancellationToken).ConfigureAwait(false);
            if (end is not null)
                endAsset = await MediaToolCommon.ReadMediaAsync(end, workspace, MediaToolCommon.MaxVideoInputBytes, true, cancellationToken).ConfigureAwait(false);
            foreach (var r in references)
                referenceAssets.Add(await MediaToolCommon.ReadMediaAsync(r, workspace, MediaToolCommon.MaxVideoInputBytes, false, cancellationToken).ConfigureAwait(false));
        }
        catch (ArgumentException ex) { return new ToolResult(ex.Message, true); }

        var model = resolved.Model;
        var refName = $"{model.ProviderId}/{model.Id}" + (resolved.Variant is null ? "" : $"#{resolved.Variant}");
        var sound = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("sound", out var sv) &&
                    sv.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? sv.GetBoolean() : (bool?)null;
        var request = new MediaGenerateRequest(
            new MediaModelRef(model.ProviderId, model.Id, resolved.Variant), prompt, MediaKind.Video,
            References: referenceAssets.Count > 0 ? referenceAssets : null,
            Aspect: aspect, Resolution: JsonArgs.OptionalString(args, "resolution"),
            Duration: duration, Sound: sound, Start: startAsset, End: endAsset);

        jobs.Start(id, Name, prompt, stem, refName, async ct =>
        {
            var result = await generator.GenerateAsync(request, ct).ConfigureAwait(false);
            var body = MediaToolCommon.SaveOutputs(result.Outputs, stem, MediaKind.Video);
            if (result.Warnings is { Count: > 0 })
                body += "\n" + string.Join("\n", result.Warnings.Select(w => $"Note: {w}."));
            return body + $"\n({refName})";
        });

        return new ToolResult(string.Join("\n",
            $"Video job {id} started in the background with {refName}. It will be saved as {stem} with the extension of its real format ({MediaToolCommon.VideoFormatList}); the notice gives the exact path.{resolved.Note ?? ""}",
            "You will be notified automatically when it finishes or fails.",
            "DO NOT sleep, poll, check whether the file exists, or request the same video again while it runs.",
            "Work on other tasks, or briefly tell the user what you started and end your response."));
    }
}
