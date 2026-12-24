using System.Text.Json;
using OpenCodeNet.Core.Chat;
using OpenCodeNet.Core.Codemode;
using OpenCodeNet.Core.Config;
using OpenCodeNet.Core.Providers;
using OpenCodeNet.Core.Tools;
using OpenCodeNet.Persistence;

namespace OpenCodeNet.Cli.Commands;

/// <summary>CLI `codemode` 命令：catalog / instructions / search / execute / suspend / resume / snapshots（对齐 origin/dev Code Mode）。</summary>
public static class CodeModeCommand
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static async Task<int> ExecuteAsync(string[] args, string workspace, TextWriter stdout, TextWriter stderr)
    {
        var action = args.Length == 0 ? "catalog" : args[0].ToLowerInvariant();
        var registry = new ToolRegistry(BuiltInTools.CreateAll());
        var context = new ToolContext { WorkspaceRoot = workspace, SessionId = "cli" };
        var runtime = CodeModeToolBridge.CreateRuntime(registry, context, agents: CreateAgents(workspace));

        switch (action)
        {
            case "catalog":
                stdout.WriteLine(JsonSerializer.Serialize(runtime.Catalog(), JsonOpts));
                return 0;

            case "instructions":
                stdout.WriteLine(runtime.RenderInstructions());
                return 0;

            case "search":
            {
                var query = args.Length > 1 ? string.Join(' ', args[1..]) : "";
                var res = CodeModeCatalogBuilder.Search(runtime.Catalog(), query);
                stdout.WriteLine(JsonSerializer.Serialize(res, JsonOpts));
                return 0;
            }

            case "execute" or "eval":
            {
                var code = args.Length > 1 ? string.Join(' ', args[1..]) : Console.In.ReadToEnd();
                if (string.IsNullOrWhiteSpace(code))
                {
                    stderr.WriteLine("用法: codemode execute '<js>' 或从 stdin 读取脚本");
                    return 1;
                }
                var result = await runtime.ExecuteAsync(code, "cli");
                stdout.WriteLine(JsonSerializer.Serialize(result, JsonOpts));
                return result.Ok ? 0 : 1;
            }

            case "suspend":
                return await SuspendAsync(args[1..], workspace, stdout, stderr);

            case "resume":
                return await ResumeAsync(args[1..], workspace, stdout, stderr);

            case "snapshots":
                return Snapshots(args[1..], workspace, stdout, stderr);

            default:
                stderr.WriteLine("用法: codemode <catalog|instructions|search|execute|suspend|resume|snapshots> [参数]");
                return 1;
        }
    }

    private static CodeModeRuntime BuildRuntime(
        string workspace, string sessionId, int? maxBytes = null, int? maxToolCalls = null)
    {
        var registry = new ToolRegistry(BuiltInTools.CreateAll());
        var context = new ToolContext { WorkspaceRoot = workspace, SessionId = sessionId };
        return new CodeModeRuntime(
            CodeModeToolBridge.Specs(registry, context),
            new CodeModeLimits(MaxToolCalls: maxToolCalls),
            sessionId: sessionId,
            extensions: ["builtin"],
            agents: CreateAgents(workspace));
    }

    private static async Task<int> SuspendAsync(string[] args, string workspace, TextWriter stdout, TextWriter stderr)
    {
        var code = args.Length > 0 && !args[0].StartsWith("--") ? args[0] : Console.In.ReadToEnd();
        var options = ParseOptions(args, args.Length > 0 && !args[0].StartsWith("--") ? 1 : 0);
        if (string.IsNullOrWhiteSpace(code))
        {
            stderr.WriteLine("用法: codemode suspend '<js>' [--delay-ms=20] [--max-bytes=N] [--session=id] [--db=path]");
            return 1;
        }
        var sessionId = options.GetValueOrDefault("session", "cli");
        var delayMs = options.TryGetValue("delay-ms", out var d) && int.TryParse(d, out var dv) ? dv : 20;
        var maxBytes = options.TryGetValue("max-bytes", out var mb) && int.TryParse(mb, out var mbv) ? mbv : (int?)null;
        var dbPath = options.GetValueOrDefault("db");

        var runtime = BuildRuntime(workspace, sessionId);
        var program = runtime.Program(code, Guid.NewGuid().ToString("N"));
        var running = program.RunAsync();
        try
        {
            if (delayMs > 0) await Task.Delay(delayMs);
            var outcome = await program.SuspendAsync(
                new CodeModeSuspendOptions(maxBytes),
                TimeSpan.FromSeconds(10));
            if (!outcome.Suspended)
            {
                stdout.WriteLine(JsonSerializer.Serialize(new { suspended = false, result = outcome.Result }, JsonOpts));
                return outcome.Result?.Ok == true ? 0 : 1;
            }
            string? hash = null;
            if (dbPath is not null)
            {
                using var db = StructuredDatabase.Open(dbPath);
                var store = new CodeModeSnapshotStore(db);
                hash = store.Save(sessionId, outcome.State!);
            }
            stdout.WriteLine(JsonSerializer.Serialize(new
            {
                suspended = true,
                hash,
                sessionId,
                runId = outcome.State!.RunId,
                snapshot = outcome.State,
            }, JsonOpts));
            return 0;
        }
        catch (CodeModeSuspendException ex)
        {
            stderr.WriteLine($"挂起失败 ({ex.Kind}): {ex.Message}");
            var finished = await running;
            if (finished.Result is not null)
                stdout.WriteLine(JsonSerializer.Serialize(finished.Result, JsonOpts));
            return 1;
        }
    }

    private static async Task<int> ResumeAsync(string[] args, string workspace, TextWriter stdout, TextWriter stderr)
    {
        var options = ParseOptions(args, 0);
        var sessionId = options.GetValueOrDefault("session", "cli");
        var dbPath = options.GetValueOrDefault("db");
        var input = args.Length > 0 && !args[0].StartsWith("--") ? args[0] : null;

        CodeModeSnapshot? state = null;
        if (dbPath is not null)
        {
            using var db = StructuredDatabase.Open(dbPath);
            state = new CodeModeSnapshotStore(db).Load(sessionId);
            if (state is null)
            {
                stderr.WriteLine($"会话 {sessionId} 没有可恢复的 Code Mode 快照。");
                return 1;
            }
        }
        else
        {
            var json = input is not null && File.Exists(input)
                ? File.ReadAllText(input)
                : input ?? Console.In.ReadToEnd();
            state = CodeModeSnapshot.FromJson(JsonDocument.Parse(json).RootElement);
            if (state is null)
            {
                stderr.WriteLine("无效的 Code Mode 快照 JSON。");
                return 1;
            }
        }

        var runtime = BuildRuntime(workspace, state.SessionId ?? sessionId);
        try
        {
            var outcome = await runtime.Resume(state).RunAsync();
            if (outcome.Suspended)
            {
                stdout.WriteLine(JsonSerializer.Serialize(new { suspended = true, snapshot = outcome.State }, JsonOpts));
                return 0;
            }
            stdout.WriteLine(JsonSerializer.Serialize(outcome.Result, JsonOpts));
            return outcome.Result?.Ok == true ? 0 : 1;
        }
        catch (CodeModeSuspendException ex)
        {
            stderr.WriteLine($"恢复被拒绝 ({ex.Kind}): {ex.Message}");
            return 1;
        }
    }

    private static int Snapshots(string[] args, string workspace, TextWriter stdout, TextWriter stderr)
    {
        var options = ParseOptions(args, 0);
        var dbPath = options.GetValueOrDefault("db") ?? StructuredDatabase.DefaultPath(workspace);
        if (!File.Exists(dbPath))
        {
            stderr.WriteLine($"数据库不存在: {dbPath}");
            return 1;
        }
        using var db = StructuredDatabase.Open(dbPath);
        var rows = new CodeModeSnapshotStore(db).List();
        stdout.WriteLine(JsonSerializer.Serialize(rows, JsonOpts));
        return 0;
    }

    private static Dictionary<string, string> ParseOptions(string[] args, int start)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = start; i < args.Length; i++)
        {
            var a = args[i];
            if (!a.StartsWith("--")) continue;
            var eq = a.IndexOf('=');
            if (eq > 2) map[a[2..eq]] = a[(eq + 1)..];
            else if (eq == -1 && i + 1 < args.Length) map[a[2..]] = args[++i];
        }
        return map;
    }

    private static ICodeModeAgentsImplementation? CreateAgents(string workspace)
    {
        var config = ConfigLoader.Load(workspace);
        var baseUrl = Environment.GetEnvironmentVariable("OPENAI_BASE_URL");
        if (string.IsNullOrWhiteSpace(baseUrl)) baseUrl = config.BaseUrl;
        if (string.IsNullOrWhiteSpace(baseUrl)) baseUrl = "https://api.openai.com/v1";
        var modelName = Environment.GetEnvironmentVariable("OPENCODE_MODEL");
        if (string.IsNullOrWhiteSpace(modelName)) modelName = config.Model;
        var apiKeyEnv = string.IsNullOrWhiteSpace(config.ApiKeyEnv) ? "OPENAI_API_KEY" : config.ApiKeyEnv;
        var apiKey = Environment.GetEnvironmentVariable(apiKeyEnv);
        var isLocal = baseUrl.Contains("localhost", StringComparison.OrdinalIgnoreCase) ||
                      baseUrl.Contains("127.0.0.1", StringComparison.Ordinal);
        if (string.IsNullOrWhiteSpace(modelName) || (string.IsNullOrEmpty(apiKey) && !isLocal))
            return null;
        var subagents = new LocalSubagentHost(workspace);
        var admin = new LocalSessionAdminHost(workspace);
        var runner = new CliCodeModeAgentTurnRunner(baseUrl, apiKey, modelName, config.Temperature);
        return new LocalCodeModeAgentsHost(subagents, runner,
            new CodeModeAgentTranscriptStore(workspace), null, admin);
    }

    private sealed class CliCodeModeAgentTurnRunner(
        string baseUrl, string? apiKey, string modelName, double? temperature) : ICodeModeAgentTurnRunner
    {
        public async Task<CodeModeAgentTurnResult> RunAsync(CodeModeAgentTurnRequest request, CancellationToken ct)
        {
            var clean = string.IsNullOrWhiteSpace(request.Model) ? modelName : request.Model!;
            if (clean.Contains('#')) clean = clean[..clean.IndexOf('#')];
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(180) };
            IChatModel model = new OpenAiCompatibleModel(http, new OpenAiModelOptions
            {
                BaseUrl = baseUrl, ApiKey = apiKey, Model = clean, Temperature = temperature,
            });
            return await new LocalCodeModeAgentTurnRunner(model).RunAsync(request, ct).ConfigureAwait(false);
        }
    }
}
