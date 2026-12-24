using System.Text;
using System.Text.Json;
using OpenCodeNet.Cli.Commands;
using OpenCodeNet.Core.Chat;
using OpenCodeNet.Core.Media;
using OpenCodeNet.Core.Sessions;
using OpenCodeNet.Core.Tools;

namespace OpenCodeNet.Tests;

public class MediaAndMiniTests
{
    private static readonly byte[] PngHeader =
        [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D];

    private static readonly byte[] Mp4Header =
        [0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70, 0x69, 0x73, 0x6F, 0x6D, 0x00, 0x00, 0x02, 0x00];

    private static readonly byte[] JpegHeader = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46];

    private static JsonElement Args(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private sealed class StubMediaGenerator : IMediaGenerator
    {
        private readonly Func<MediaGenerateRequest, MediaGenerateResult> _handler;
        public MediaGenerateRequest? LastRequest { get; private set; }

        public StubMediaGenerator(Func<MediaGenerateRequest, MediaGenerateResult>? handler = null) =>
            _handler = handler ?? (_ => new MediaGenerateResult([new MediaAsset(Convert.ToBase64String(PngHeader), "image/png")]));

        public Task<MediaGenerateResult> GenerateAsync(MediaGenerateRequest request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            return Task.FromResult(_handler(request));
        }
    }

    private sealed class StubChatModel : IChatModel
    {
        private readonly Func<IReadOnlyList<ChatMessage>, string> _reply;
        public List<ChatMessage> LastMessages { get; private set; } = [];

        public StubChatModel(Func<IReadOnlyList<ChatMessage>, string>? reply = null) =>
            _reply = reply ?? (_ => "stub-reply");

        public Task<AssistantTurn> CompleteAsync(
            IReadOnlyList<ChatMessage> messages, IReadOnlyList<ToolSpec> tools, CancellationToken cancellationToken = default)
        {
            LastMessages = messages.ToList();
            return Task.FromResult(new AssistantTurn(_reply(messages), [], null));
        }
    }

    private static MediaModelCatalog TestCatalog() => new([
        new MediaModelInfo("openai", "gpt-image-1", ["1K", "2K"], ["image/png", "image/jpeg"], MediaKind.Image, 0),
        new MediaModelInfo("google", "imagen-3", [], [], MediaKind.Image, 1),
        new MediaModelInfo("openai", "sora-2", [], ["image/png"], MediaKind.Video, 0),
    ]);

    private static ToolContext Context(TempDir dir, StubMediaGenerator generator, MediaJobRegistry jobs,
        MediaModelCatalog? catalog = null, string sessionId = "sess-1") =>
        new()
        {
            WorkspaceRoot = dir.Root,
            SessionId = sessionId,
            Services = MediaToolServices.CreateProvider(generator, jobs, catalog ?? TestCatalog(), dir.Root),
        };

    // ---------- MediaModelRef / MediaModel.Resolve ----------

    [Fact]
    public void MediaModelRef_TryParse_ValidAndInvalid()
    {
        var r = MediaModelRef.TryParse("openai/gpt-image-1#2K");
        Assert.NotNull(r);
        Assert.Equal("openai", r.ProviderId);
        Assert.Equal("gpt-image-1", r.Id);
        Assert.Equal("2K", r.Variant);
        Assert.Equal("openai/gpt-image-1#2K", r.ToString());

        Assert.Equal("openai", MediaModelRef.TryParse("openai/gpt-image-1")?.Variant is null ? "openai" : "bad");
        Assert.Null(MediaModelRef.TryParse("gpt-image-1"));
        Assert.Null(MediaModelRef.TryParse("a/b#"));
        Assert.Null(MediaModelRef.TryParse("a/b#c#d"));
        Assert.Null(MediaModelRef.TryParse("/b"));
        Assert.Null(MediaModelRef.TryParse("a/"));
        Assert.Null(MediaModelRef.TryParse(" "));
    }

    [Fact]
    public void MediaModel_Resolve_ExplicitModelVariantAndCapabilities()
    {
        var models = TestCatalog().Available(MediaKind.Image);
        var (res, err) = MediaModel.Resolve("openai/gpt-image-1#2K", models, "image", images: true);
        Assert.Null(err);
        Assert.NotNull(res);
        Assert.Equal("gpt-image-1", res.Model.Id);
        Assert.Equal("2K", res.Variant);
        Assert.Null(res.Note);

        // 不支持输入图片
        var (_, imgErr) = MediaModel.Resolve("google/imagen-3", models, "image", images: true);
        Assert.NotNull(imgErr);
        Assert.Contains("does not accept input images", imgErr);

        // variant 不存在
        var (_, varErr) = MediaModel.Resolve("openai/gpt-image-1#8K", models, "image");
        Assert.NotNull(varErr);
        Assert.Contains("Available: 1K, 2K", varErr);

        // 类型不匹配
        var (_, kindErr) = MediaModel.Resolve("openai/sora-2", models, "image");
        Assert.NotNull(kindErr);
        Assert.Contains("not an available image model", kindErr);

        // 格式非法
        var (_, parseErr) = MediaModel.Resolve("bad-model", models, "image");
        Assert.NotNull(parseErr);
        Assert.Contains("Use \"providerID/modelID\"", parseErr);
    }

    [Fact]
    public void MediaModel_Resolve_DefaultAndFallbackNote()
    {
        var models = TestCatalog().Available(MediaKind.Image);
        var (res, err) = MediaModel.Resolve(null, models, "image", configured: "google/missing", fallbackNote: true);
        Assert.Null(err);
        Assert.NotNull(res);
        Assert.Equal("openai/gpt-image-1", res.Model.Ref);
        Assert.Contains("google/missing isn't available", res.Note);

        // configured 有效时优先使用，无 note
        var (ok, okErr) = MediaModel.Resolve(null, models, "image", configured: "google/imagen-3");
        Assert.Null(okErr);
        Assert.Equal("google/imagen-3", ok!.Model.Ref);
        Assert.Null(ok.Note);

        // images 时默认模型过滤到支持输入图片的模型
        var (img, imgErr) = MediaModel.Resolve(null, models, "image", configured: "google/imagen-3", images: true, fallbackNote: true);
        Assert.Null(imgErr);
        Assert.Equal("openai/gpt-image-1", img!.Model.Ref);
        Assert.Contains("doesn't accept input images", img.Note);

        // 无可用模型
        var (_, noneErr) = MediaModel.Resolve(null, models, "image", images: false, sessionProviderId: "missing");
        // sessionProviderId 只是优先，不限制；显式传空目录才报错
        Assert.Null(noneErr);
        var (_, emptyErr) = MediaModel.Resolve(null, [], "image", images: true);
        Assert.Equal("None of the available image models accept input images.", emptyErr);
    }

    [Fact]
    public void MediaModel_Notice_Format()
    {
        var notice = MediaModel.Notice("image", "img_1", "completed", "Saved a.png.");
        Assert.Equal("<background-result kind=\"image\" id=\"img_1\" state=\"completed\">\nSaved a.png.\n</background-result>", notice);
    }

    // ---------- MediaMime / MediaPaths ----------

    [Fact]
    public void MediaMime_Detect_MagicBytes()
    {
        Assert.Equal("image/png", MediaMime.Detect(PngHeader));
        Assert.Equal("image/jpeg", MediaMime.Detect(JpegHeader));
        Assert.Equal("image/gif", MediaMime.Detect("GIF89a000000"u8));
        Assert.Equal("image/webp", MediaMime.Detect("RIFF____WEBP"u8));
        Assert.Equal("audio/wav", MediaMime.Detect("RIFF____WAVE"u8));
        Assert.Equal("video/mp4", MediaMime.Detect(Mp4Header));
        Assert.Equal("video/webm", MediaMime.Detect([0x1A, 0x45, 0xDF, 0xA3]));
        Assert.Equal("audio/flac", MediaMime.Detect("fLaC0000"u8));
        Assert.Equal("audio/ogg", MediaMime.Detect("OggS0000"u8));
        Assert.Equal("image/bmp", MediaMime.Detect("BM0000"u8));
        Assert.Equal("image/tiff", MediaMime.Detect([0x49, 0x49, 0x2A, 0x00]));
        Assert.Null(MediaMime.Detect("hello world"u8));
        Assert.Null(MediaMime.Detect([]));
    }

    [Fact]
    public void MediaMime_ExtensionForAndAspect()
    {
        Assert.Equal(".png", MediaMime.ExtensionFor("image/png", null, MediaKind.Image));
        Assert.Equal(".jpg", MediaMime.ExtensionFor(null, "image/jpeg; charset=utf-8", MediaKind.Image));
        Assert.Equal(".mp4", MediaMime.ExtensionFor(null, null, MediaKind.Video));
        Assert.Equal(".png", MediaMime.ExtensionFor(null, null, MediaKind.Image));
        Assert.Equal("image/jpeg", MediaMime.Essence("IMAGE/JPEG; charset=utf-8"));

        Assert.True(MediaMime.IsValidAspect("16:9", MediaKind.Image, out _));
        Assert.True(MediaMime.IsValidAspect("1:1", MediaKind.Image, out _));
        Assert.True(MediaMime.IsValidAspect("auto", MediaKind.Video, out _));
        Assert.False(MediaMime.IsValidAspect("auto", MediaKind.Image, out var imgErr));
        Assert.Contains("width:height", imgErr!);
        Assert.False(MediaMime.IsValidAspect("16:0", MediaKind.Video, out _));
        Assert.False(MediaMime.IsValidAspect("abc", MediaKind.Image, out _));
        Assert.True(MediaMime.IsValidAspect(null, MediaKind.Image, out _));
    }

    [Fact]
    public void MediaPaths_VideoPathAndDefaultStem()
    {
        Assert.Equal("out.mp4", MediaPaths.VideoPath("out.mp4", 0));
        Assert.Equal("out-1.mp4", MediaPaths.VideoPath("out.mp4", 1));
        Assert.Equal("out-2.mp4", MediaPaths.VideoPath("out.mp4", 2));

        using var dir = new TempDir();
        var stem = MediaPaths.DefaultStem(dir.Root, "sess/1", "images", "img_1");
        Assert.Contains("images", stem);
        Assert.EndsWith("img_1", stem);
        Assert.True(Directory.Exists(Path.GetDirectoryName(stem)));
    }

    // ---------- MediaJobRegistry ----------

    [Fact]
    public async Task MediaJobRegistry_StartWaitCancelAndNotice()
    {
        var jobs = new MediaJobRegistry();
        var id = jobs.Start("job-1", "generate_image", "a cat", "out", "openai/gpt-image-1",
            _ => Task.FromResult("Saved out.png."));
        Assert.Equal("job-1", id);
        var done = await jobs.WaitAsync(id, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("completed", done.State);
        Assert.Equal("Saved out.png.", done.Output);
        Assert.Contains("state=\"completed\"", done.Notice!);
        Assert.Single(jobs.List());

        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        jobs.Start("job-2", "generate_video", "a dog", "out", "openai/sora-2", async ct =>
        {
            started.TrySetResult();
            await running.Task.WaitAsync(ct);
            return "";
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("running", jobs.Get("job-2")!.State);
        Assert.Null(jobs.Get("job-2")!.Notice);
        Assert.True(jobs.Cancel("job-2"));
        var cancelled = await jobs.WaitAsync("job-2", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("cancelled", cancelled.State);
        Assert.Contains("was cancelled", cancelled.Notice!);
        Assert.False(jobs.Cancel("missing"));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => jobs.WaitAsync("missing"));
    }

    // ---------- GenerateImageTool ----------

    [Fact]
    public async Task GenerateImageTool_ValidationErrors()
    {
        using var dir = new TempDir();
        var generator = new StubMediaGenerator();
        var jobs = new MediaJobRegistry();
        var ctx = Context(dir, generator, jobs);

        var badAspect = await new GenerateImageTool(jobs).ExecuteAsync(Args("""{"prompt":"a","aspect":"auto"}"""), ctx, default);
        Assert.True(badAspect.IsError);
        Assert.Contains("Invalid aspect", badAspect.Output);

        var badPath = await new GenerateImageTool(jobs).ExecuteAsync(Args("""{"prompt":"a","path":"../escape.png"}"""), ctx, default);
        Assert.True(badPath.IsError);
        Assert.Contains("escapes workspace", badPath.Output);

        var badModel = await new GenerateImageTool(jobs).ExecuteAsync(Args("""{"prompt":"a","model":"openai/sora-2"}"""), ctx, default);
        Assert.True(badModel.IsError);
        Assert.Contains("not an available image model", badModel.Output);

        var missingFile = await new GenerateImageTool(jobs).ExecuteAsync(Args("""{"prompt":"a","images":["nope.png"]}"""), ctx, default);
        Assert.True(missingFile.IsError);
        Assert.Contains("File not found", missingFile.Output);

        dir.Write("bad.txt", "not an image");
        var badMime = await new GenerateImageTool(jobs).ExecuteAsync(Args("""{"prompt":"a","images":["bad.txt"]}"""), ctx, default);
        Assert.True(badMime.IsError);
        Assert.Contains("not a PNG, JPEG, WebP or GIF", badMime.Output);

        Assert.Empty(jobs.List());
    }

    [Fact]
    public async Task GenerateImageTool_BackgroundJobSavesRealFormatAndNotifies()
    {
        using var dir = new TempDir();
        dir.Write("ref.png", Convert.ToBase64String(PngHeader)); // 仅文件存在即可，接下来覆盖为真实头
        File.WriteAllBytes(Path.Combine(dir.Root, "ref.png"), JpegHeader);
        var generator = new StubMediaGenerator(_ => new MediaGenerateResult(
            [new MediaAsset(Convert.ToBase64String(JpegHeader), "image/jpeg")], ["revised"]));
        var jobs = new MediaJobRegistry();
        var tool = new GenerateImageTool(jobs);
        var ctx = Context(dir, generator, jobs);

        var result = await tool.ExecuteAsync(Args("""
            {"prompt":"edit cat","model":"openai/gpt-image-1#2K","aspect":"16:9","resolution":"2K",
             "images":["ref.png"],"path":"out/cat.png"}
            """), ctx, default);
        Assert.False(result.IsError);
        Assert.Contains("job ", result.Output);
        Assert.Contains("openai/gpt-image-1#2K", result.Output);

        var id = jobs.List().Single().Id;
        var done = await jobs.WaitAsync(id, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("completed", done.State);
        Assert.NotNull(generator.LastRequest);
        Assert.Equal("edit cat", generator.LastRequest!.Prompt);
        Assert.Equal("16:9", generator.LastRequest.Aspect);
        Assert.Equal("2K", generator.LastRequest.Resolution);
        Assert.Equal("2K", generator.LastRequest.Model.Variant);
        Assert.Single(generator.LastRequest.Images!);
        Assert.Equal("image/jpeg", generator.LastRequest.Images![0].Mime);
        var saved = Path.Combine(dir.Root, "out", "cat.jpg"); // 真实格式为 JPEG
        Assert.True(File.Exists(saved));
        Assert.Contains("revised", done.Output!);
        Assert.Contains("state=\"completed\"", done.Notice!);
    }

    [Fact]
    public async Task GenerateImageTool_MultipleOutputsNumbered()
    {
        using var dir = new TempDir();
        var generator = new StubMediaGenerator(_ => new MediaGenerateResult([
            new MediaAsset(Convert.ToBase64String(PngHeader), "image/png"),
            new MediaAsset(Convert.ToBase64String(PngHeader), "image/png"),
        ]));
        var jobs = new MediaJobRegistry();
        var tool = new GenerateImageTool(jobs);
        var result = await tool.ExecuteAsync(Args("""{"prompt":"two","model":"openai/gpt-image-1","path":"multi.png"}"""),
            Context(dir, generator, jobs), default);
        Assert.False(result.IsError);
        var id = jobs.List().Single().Id;
        var done = await jobs.WaitAsync(id, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("completed", done.State);
        Assert.True(File.Exists(Path.Combine(dir.Root, "multi.png")));
        Assert.True(File.Exists(Path.Combine(dir.Root, "multi-1.png")));
        Assert.Contains("Saved 2 images", done.Output!);
    }

    // ---------- GenerateVideoTool ----------

    [Fact]
    public async Task GenerateVideoTool_FullInputAndBackgroundResult()
    {
        using var dir = new TempDir();
        dir.Write("start.png", "x");
        File.WriteAllBytes(Path.Combine(dir.Root, "start.png"), PngHeader);
        dir.Write("end.png", "x");
        File.WriteAllBytes(Path.Combine(dir.Root, "end.png"), PngHeader);
        dir.Write("clip.mp4", "x");
        File.WriteAllBytes(Path.Combine(dir.Root, "clip.mp4"), Mp4Header);

        var generator = new StubMediaGenerator(_ => new MediaGenerateResult(
            [new MediaAsset(Convert.ToBase64String(Mp4Header), "video/mp4")]));
        var jobs = new MediaJobRegistry();
        var tool = new GenerateVideoTool(jobs);
        var result = await tool.ExecuteAsync(Args("""
            {"prompt":"a flying bird","model":"openai/sora-2","start":"start.png","end":"end.png",
             "references":["clip.mp4"],"duration":5,"aspect":"auto","resolution":"720p","sound":true,"path":"bird.mp4"}
            """), Context(dir, generator, jobs), default);

        Assert.False(result.IsError);
        var id = jobs.List().Single().Id;
        var done = await jobs.WaitAsync(id, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("completed", done.State);
        var req = generator.LastRequest!;
        Assert.Equal(MediaKind.Video, req.Kind);
        Assert.Equal(5, req.Duration);
        Assert.Equal("auto", req.Aspect);
        Assert.Equal("720p", req.Resolution);
        Assert.True(req.Sound);
        Assert.Equal("image/png", req.Start!.Mime);
        Assert.Equal("image/png", req.End!.Mime);
        Assert.Single(req.References!);
        Assert.Equal("video/mp4", req.References![0].Mime);
        Assert.True(File.Exists(Path.Combine(dir.Root, "bird.mp4")));
        Assert.Contains("kind=\"video\"", done.Notice!);
    }

    [Fact]
    public async Task GenerateVideoTool_ValidationErrors()
    {
        using var dir = new TempDir();
        var jobs = new MediaJobRegistry();
        var tool = new GenerateVideoTool(jobs);
        var ctx = Context(dir, new StubMediaGenerator(), jobs);

        var badDuration = await tool.ExecuteAsync(Args("""{"prompt":"a","duration":0}"""), ctx, default);
        Assert.True(badDuration.IsError);
        Assert.Contains("positive integer", badDuration.Output);

        var badAspect = await tool.ExecuteAsync(Args("""{"prompt":"a","aspect":"auto-ish"}"""), ctx, default);
        Assert.True(badAspect.IsError);
        Assert.Contains("Invalid aspect", badAspect.Output);

        var badPath = await tool.ExecuteAsync(Args("""{"prompt":"a","path":"../x.mp4"}"""), ctx, default);
        Assert.True(badPath.IsError);
        Assert.Contains("escapes workspace", badPath.Output);

        Assert.Empty(jobs.List());
    }

    // ---------- GenerateCommand ----------

    [Fact]
    public async Task GenerateCommand_ModelsAndUsage()
    {
        using var dir = new TempDir();
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        Assert.Equal(1, await GenerateCommand.ExecuteAsync([], dir.Root, stdout, stderr));
        Assert.Contains("用法", stderr.ToString());

        var prev = Environment.GetEnvironmentVariable("OPENCODE_IMAGE_MODEL");
        try
        {
            Environment.SetEnvironmentVariable("OPENCODE_IMAGE_MODEL", "openai/gpt-image-1");
            stdout = new StringWriter();
            stderr = new StringWriter();
            Assert.Equal(0, await GenerateCommand.ExecuteAsync(["models", "--kind=image"], dir.Root, stdout, stderr));
            using var doc = JsonDocument.Parse(stdout.ToString().Trim());
            Assert.Equal("gpt-image-1", doc.RootElement[0].GetProperty("id").GetString());
        }
        finally
        {
            Environment.SetEnvironmentVariable("OPENCODE_IMAGE_MODEL", prev);
        }
    }

    // ---------- MiniCommand ----------

    [Fact]
    public void MiniCommand_ParseOptions_AllFlags()
    {
        var (o, err) = MiniCommand.ParseOptions([
            "-c", "-s", "s1", "--fork", "--no-replay", "--replay-limit=50",
            "-m", "openai/gpt-4o#low", "--agent", "plan", "-p", "hello", "--demo",
        ]);
        Assert.Null(err);
        Assert.True(o.Continue);
        Assert.Equal("s1", o.Session);
        Assert.True(o.Fork);
        Assert.False(o.Replay);
        Assert.Equal(50, o.ReplayLimit);
        Assert.Equal("openai/gpt-4o#low", o.Model);
        Assert.Equal("plan", o.Agent);
        Assert.Equal("hello", o.Prompt);
        Assert.True(o.Demo);

        var (_, bad) = MiniCommand.ParseOptions(["--unknown"]);
        Assert.NotNull(bad);
    }

    [Fact]
    public void MiniCommand_Validate_WithTtyBypass()
    {
        Assert.Null(MiniCommand.Validate(new MiniOptions(), requireTty: false));
        Assert.Equal("--replay-limit must be a positive integer",
            MiniCommand.Validate(new MiniOptions(ReplayLimit: 0), requireTty: false));
        Assert.Equal("--replay-limit must be a positive integer",
            MiniCommand.Validate(new MiniOptions(ReplayLimit: -2), requireTty: false));
        Assert.Equal("--fork requires --continue or --session",
            MiniCommand.Validate(new MiniOptions(Fork: true), requireTty: false));
        Assert.Null(MiniCommand.Validate(new MiniOptions(Fork: true, Continue: true), requireTty: false));
        Assert.Equal("--model must use the format provider/model[#variant]",
            MiniCommand.Validate(new MiniOptions(Model: "gpt-4o"), requireTty: false));
        Assert.Null(MiniCommand.Validate(new MiniOptions(Model: "openai/gpt-4o#low"), requireTty: false));
    }

    [Fact]
    public void MiniCommand_MergeInput()
    {
        Assert.Null(MiniCommand.MergeInput(null, null));
        Assert.Equal("hi", MiniCommand.MergeInput(null, "hi"));
        Assert.Equal("piped", MiniCommand.MergeInput("piped", ""));
        Assert.Equal("piped\nprompt", MiniCommand.MergeInput("piped", "prompt"));
    }

    [Fact]
    public async Task MiniCommand_ResolveSessionTarget_NewContinueSessionFork()
    {
        using var dir = new TempDir();
        using var store = new SessionStore(dir.Root);

        var (fresh, e1) = await MiniCommand.ResolveSessionTargetAsync(store, new MiniOptions(), "openai/m");
        Assert.Null(e1);
        Assert.NotNull(fresh);
        Assert.Equal("openai/m", fresh!.Model);
        await store.SaveAsync(fresh);

        var (continued, e2) = await MiniCommand.ResolveSessionTargetAsync(store, new MiniOptions(Continue: true), "openai/m");
        Assert.Null(e2);
        Assert.Equal(fresh.Id, continued!.Id);

        var (byId, e3) = await MiniCommand.ResolveSessionTargetAsync(store, new MiniOptions(Session: "custom-1", Model: "x/y"), "openai/m");
        Assert.Null(e3);
        Assert.Equal("custom-1", byId!.Id);
        Assert.Equal("x/y", byId.Model);
        await store.SaveAsync(byId);

        var (forked, e4) = await MiniCommand.ResolveSessionTargetAsync(store, new MiniOptions(Session: "custom-1", Fork: true), "openai/m");
        Assert.Null(e4);
        Assert.NotNull(forked);
        Assert.NotEqual("custom-1", forked!.Id);

        var (_, e5) = await MiniCommand.ResolveSessionTargetAsync(store, new MiniOptions(Continue: true, Fork: true), "openai/m");
        // 表中有会话，可 fork 最近会话
        Assert.Null(e5);
    }

    [Fact]
    public void MiniCommand_RenderReplay_LimitAndRoles()
    {
        using var dir = new TempDir();
        var session = OpenCodeNet.Core.Sessions.Session.New(OpenCodeNet.Core.Agents.AgentKind.Build, "openai/m");
        session.Messages.Add(ChatMessage.System("hidden"));
        for (var i = 1; i <= 5; i++)
        {
            session.Messages.Add(ChatMessage.User($"u{i}\nline2"));
            session.Messages.Add(ChatMessage.Assistant($"a{i}"));
            session.Messages.Add(ChatMessage.ToolResult("t", "read", "tool-hidden"));
        }
        var all = MiniCommand.RenderReplay(session);
        Assert.Contains("u1", all);
        Assert.Contains("a5", all);
        Assert.Contains("you | u1", all);
        Assert.Contains("opencode | a5", all);
        Assert.DoesNotContain("hidden", all);
        Assert.DoesNotContain("tool-hidden", all);

        var limited = MiniCommand.RenderReplay(session, 2);
        Assert.Contains("(8 earlier messages omitted)", limited);
        Assert.DoesNotContain("u4", limited);
        Assert.Contains("a5", limited);
    }

    [Fact]
    public async Task MiniCommand_ExecuteAsync_PromptAndSlashCommands()
    {
        using var dir = new TempDir();
        var model = new StubChatModel(messages =>
        {
            var last = messages.LastOrDefault(x => x.Role == ChatRole.User)?.Content ?? "";
            return "echo:" + last;
        });
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        using var stdin = new StringReader("/help\n/model openai/gpt-4o\n/replay\n/exit\n");

        var code = await MiniCommand.ExecuteAsync(
            ["-s", "mini-1", "-p", "hello"], dir.Root, stdout, stderr, stdin,
            requireTty: false, chatModelOverride: model);

        Assert.Equal(0, code);
        Assert.Empty(stderr.ToString());
        var output = stdout.ToString();
        Assert.Contains("mini session mini-1", output);
        Assert.Contains("echo:hello", output);
        Assert.Contains("/exit  /new  /model", output);
        Assert.Contains("model: openai/gpt-4o", output);
        Assert.Contains("you | hello", output);

        using var store = new SessionStore(dir.Root);
        var saved = await store.LoadAsync("mini-1");
        Assert.NotNull(saved);
        Assert.Equal("openai/gpt-4o", saved!.Model);
        Assert.Contains(saved.Messages, m => m.Role == ChatRole.User && m.Content == "hello");
    }

    [Fact]
    public async Task MiniCommand_ExecuteAsync_ValidationError()
    {
        using var dir = new TempDir();
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var code = await MiniCommand.ExecuteAsync(["--replay-limit=0"], dir.Root, stdout, stderr,
            new StringReader(""), requireTty: false);
        Assert.Equal(1, code);
        Assert.Contains("--replay-limit must be a positive integer", stderr.ToString());
    }
}
