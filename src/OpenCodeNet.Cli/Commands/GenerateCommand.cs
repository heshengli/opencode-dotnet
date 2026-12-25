using System.Text.Json;
using OpenCodeNet.Core.Media;
using OpenCodeNet.Core.Tools;

namespace OpenCodeNet.Cli.Commands;

/// <summary>
/// CLI `generate` 命令：image / video / models / jobs（对齐 origin/dev generate_image / generate_video）。
/// 用法：
///   generate image "&lt;prompt&gt;" [--model=p/m#v] [--aspect=16:9] [--resolution=1K] [--images=a.png,b.png] [--path=out.png] [--wait]
///   generate video "&lt;prompt&gt;" [--start=a.png] [--end=b.png] [--references=a.png,b.mp4] [--duration=5] [--aspect=16:9] [--resolution=720p] [--sound=true] [--model=p/m] [--path=out.mp4] [--wait]
///   generate models [--kind=image|video]
///   generate jobs [--wait=id] [--cancel=id]
/// </summary>
public static class GenerateCommand
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    public static async Task<int> ExecuteAsync(
        string[] args, string workspace, TextWriter stdout, TextWriter stderr, CancellationToken ct = default)
    {
        if (args.Length == 0)
        {
            PrintUsage(stderr);
            return 1;
        }
        var sub = args[0].ToLowerInvariant();
        var options = ParseOptions(args, 1);
        var jobs = new MediaJobRegistry();
        var services = MediaToolServices.CreateProvider(
            generator: OpenAiCompatibleMediaGenerator.FromWorkspace(workspace),
            jobs: jobs,
            catalog: MediaModelCatalog.FromWorkspace(workspace),
            workspace: workspace);
        var context = new ToolContext
        {
            WorkspaceRoot = workspace,
            SessionId = options.GetValueOrDefault("session") ?? "cli",
            Services = services,
        };

        switch (sub)
        {
            case "models":
            {
                var kind = string.Equals(options.GetValueOrDefault("kind"), "video", StringComparison.OrdinalIgnoreCase)
                    ? MediaKind.Video : MediaKind.Image;
                var catalog = MediaModelCatalog.FromWorkspace(workspace).Available(kind);
                stdout.WriteLine(JsonSerializer.Serialize(catalog.Select(m => new
                {
                    m.ProviderId, m.Id, m.Ref, m.Variants, InputCapabilities = m.InputCapabilities, m.Kind,
                }), JsonOpts));
                return 0;
            }
            case "jobs":
            {
                if (options.TryGetValue("cancel", out var cancelId))
                {
                    stdout.WriteLine(JsonSerializer.Serialize(new { cancelled = jobs.Cancel(cancelId) }, JsonOpts));
                    return 0;
                }
                if (options.TryGetValue("wait", out var waitId))
                {
                    if (jobs.Get(waitId) is null)
                    {
                        stderr.WriteLine($"未知媒体任务: {waitId}");
                        return 1;
                    }
                    var rec = await jobs.WaitAsync(waitId, ct);
                    stdout.WriteLine(JsonSerializer.Serialize(rec, JsonOpts));
                    return rec.State == "completed" ? 0 : 1;
                }
                stdout.WriteLine(JsonSerializer.Serialize(jobs.List(), JsonOpts));
                return 0;
            }
            case "image" or "video":
            {
                var prompt = args.Length > 1 && !args[1].StartsWith("--") ? args[1] : null;
                if (string.IsNullOrWhiteSpace(prompt))
                {
                    stderr.WriteLine($"用法: generate {sub} \"<prompt>\" [选项]");
                    return 1;
                }
                var argObj = BuildToolArgs(sub, prompt, options);
                IAgentTool tool = sub == "image" ? new GenerateImageTool(jobs) : new GenerateVideoTool(jobs);
                var result = await tool.ExecuteAsync(argObj, context, ct);
                stdout.WriteLine(result.Output);
                if (result.IsError) return 1;
                if (options.ContainsKey("wait"))
                {
                    // --wait 表示等待本进程启动的最后一个 job（后台任务与即时输出同一进程）
                    var id = ExtractJobId(result.Output);
                    if (id is not null)
                    {
                        var rec = await jobs.WaitAsync(id, ct);
                        stdout.WriteLine(rec.Notice ?? "");
                        return rec.State == "completed" ? 0 : 1;
                    }
                }
                return 0;
            }
            default:
                PrintUsage(stderr);
                return 1;
        }
    }

    private static JsonElement BuildToolArgs(string kind, string prompt, Dictionary<string, string> options)
    {
        var obj = new System.Text.Json.Nodes.JsonObject { ["prompt"] = prompt };
        void Copy(string key, string? jsonKey = null)
        {
            if (options.TryGetValue(key, out var v)) obj[jsonKey ?? key] = v;
        }
        Copy("model"); Copy("aspect"); Copy("resolution"); Copy("path");
        if (options.TryGetValue("images", out var images))
        {
            var arr = new System.Text.Json.Nodes.JsonArray();
            foreach (var x in images.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                arr.Add(x);
            obj["images"] = arr;
        }
        if (options.TryGetValue("references", out var refs))
        {
            var arr = new System.Text.Json.Nodes.JsonArray();
            foreach (var x in refs.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                arr.Add(x);
            obj["references"] = arr;
        }
        foreach (var k in new[] { "start", "end" }) Copy(k);
        if (options.TryGetValue("duration", out var dur) && int.TryParse(dur, out var d)) obj["duration"] = d;
        if (options.TryGetValue("sound", out var sound) && bool.TryParse(sound, out var s)) obj["sound"] = s;
        return JsonDocument.Parse(obj.ToJsonString()).RootElement.Clone();
    }

    private static string? ExtractJobId(string output)
    {
        var marker = " job ";
        var idx = output.IndexOf(marker, StringComparison.Ordinal);
        if (idx < 0) return null;
        var rest = output[(idx + marker.Length)..];
        var sp = rest.IndexOf(' ');
        return sp > 0 ? rest[..sp] : null;
    }

    private static Dictionary<string, string> ParseOptions(string[] args, int start)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = start; i < args.Length; i++)
        {
            var a = args[i];
            if (!a.StartsWith("--")) continue;
            var eq = a.IndexOf('=');
            if (eq > 0) map[a[2..eq]] = a[(eq + 1)..];
            else if (i + 1 < args.Length && !args[i + 1].StartsWith("--")) map[a[2..]] = args[++i];
            else map[a[2..]] = "true";
        }
        return map;
    }

    private static void PrintUsage(TextWriter w) => w.WriteLine("""
        用法: generate <image|video|models|jobs> [参数]
          generate image "<prompt>" [--model=p/m#v] [--aspect=16:9] [--resolution=1K] [--images=a.png,b.png] [--path=out.png] [--wait]
          generate video "<prompt>" [--start=a.png] [--end=b.png] [--references=a.png,b.mp4] [--duration=5] [--aspect=16:9] [--resolution=720p] [--sound=true] [--model=p/m] [--path=out.mp4] [--wait]
          generate models [--kind=image|video]
          generate jobs [--wait=id | --cancel=id]
        """);
}
