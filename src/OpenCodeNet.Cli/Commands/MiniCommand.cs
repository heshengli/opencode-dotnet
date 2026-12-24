using System.Text;
using OpenCodeNet.Core.Agents;
using OpenCodeNet.Core.Chat;
using OpenCodeNet.Core.Codemode;
using OpenCodeNet.Core.Config;
using OpenCodeNet.Core.Loop;
using OpenCodeNet.Core.Media;
using OpenCodeNet.Core.Permissions;
using OpenCodeNet.Core.Providers;
using OpenCodeNet.Core.Sessions;
using OpenCodeNet.Core.Tools;

namespace OpenCodeNet.Cli.Commands;

public sealed record MiniOptions(
    bool Continue = false,
    string? Session = null,
    bool Fork = false,
    bool? Replay = null,
    int? ReplayLimit = null,
    string? Model = null,
    string? Agent = null,
    string? Prompt = null,
    bool Demo = false);

/// <summary>
/// CLI `mini` 命令：极简交互界面（对齐 origin/dev packages/cli/src/mini.ts + mini-host.ts）。
/// 支持 --continue/-c、--session/-s、--fork、--replay/--no-replay、--replay-limit、
/// --model/-m（provider/model[#variant]）、--agent、--prompt/-p、TTY 校验、管道输入合并与历史回放。
/// </summary>
public static class MiniCommand
{
    public const int DefaultReplayLimit = 200;
    public const string InteractiveInputError = "opencode mini requires a controlling terminal for input";

    public static (MiniOptions Options, string? Error) ParseOptions(string[] args)
    {
        bool cont = false, fork = false, demo = false;
        bool? replay = null;
        int? replayLimit = null;
        string? session = null, model = null, agent = null, prompt = null;

        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            var eq = a.IndexOf('=');
            var name = eq > 0 ? a[..eq] : a;
            var inline = eq > 0 ? a[(eq + 1)..] : null;
            string? Value()
            {
                if (inline is not null) return inline;
                if (i + 1 < args.Length && !args[i + 1].StartsWith("--")) return args[++i];
                return null;
            }
            switch (name)
            {
                case "--continue" or "-c": cont = true; break;
                case "--session" or "-s": session = Value(); break;
                case "--fork": fork = true; break;
                case "--replay": replay = true; break;
                case "--no-replay": replay = false; break;
                case "--replay-limit":
                    if (int.TryParse(Value(), out var rl)) replayLimit = rl;
                    break;
                case "--model" or "-m": model = Value(); break;
                case "--agent": agent = Value(); break;
                case "--prompt" or "-p": prompt = Value(); break;
                case "--demo": demo = true; break;
                default: return (new(), $"未知参数: {a}");
            }
        }
        return (new MiniOptions(cont, session, fork, replay, replayLimit, model, agent, prompt, demo), null);
    }

    /// <summary>对齐 origin/dev validateMiniTerminal + validate。</summary>
    public static string? Validate(MiniOptions options, bool requireTty = true)
    {
        if (requireTty && Console.IsOutputRedirected) return "opencode mini requires a TTY stdout";
        if (options.ReplayLimit is int limit && (limit <= 0)) return "--replay-limit must be a positive integer";
        if (options.Fork && !options.Continue && options.Session is null) return "--fork requires --continue or --session";
        if (options.Model is not null && MediaModelRef.TryParse(options.Model) is null)
            return "--model must use the format provider/model[#variant]";
        return null;
    }

    /// <summary>对齐 origin/dev mergeInput：管道输入与 --prompt 合并。</summary>
    public static string? MergeInput(string? piped, string? prompt)
    {
        if (string.IsNullOrEmpty(prompt)) return string.IsNullOrEmpty(piped) ? null : piped;
        if (string.IsNullOrEmpty(piped)) return prompt;
        return piped + "\n" + prompt;
    }

    /// <summary>对齐 origin/dev resolveSessionTarget：--session / --continue / --fork / 新建。</summary>
    public static async Task<(Session? Session, string? Error)> ResolveSessionTargetAsync(
        SessionStore store, MiniOptions options, string defaultModel, CancellationToken ct = default)
    {
        Session? session = null;
        if (options.Session is not null)
        {
            session = await store.LoadAsync(options.Session, ct);
            if (session is null)
            {
                session = Session.New(AgentKind.Build, options.Model ?? defaultModel);
                session.Id = options.Session;
            }
        }
        else if (options.Continue)
        {
            session = await store.FindLatestAsync(ct);
            if (session is null) return (null, "Session not found");
        }

        if (options.Fork)
        {
            if (session is null) return (null, "--fork requires --continue or --session");
            var forked = await store.ForkAsync(session.Id, cancellationToken: ct);
            if (forked is null) return (null, "Session not found");
            session = forked;
        }

        if (session is null)
            session = Session.New(AgentKind.Build, options.Model ?? defaultModel);
        else if (options.Model is not null)
            session.Model = options.Model;
        return (session, null);
    }

    /// <summary>回放会话历史（对齐 mini 的 replay / replay_limit，默认 200）。</summary>
    public static string RenderReplay(Session session, int limit = DefaultReplayLimit)
    {
        var messages = session.Messages.Where(m => m.Role is not (ChatRole.System or ChatRole.Tool) &&
                                                   !string.IsNullOrWhiteSpace(m.Content)).ToList();
        var skipped = Math.Max(0, messages.Count - limit);
        var shown = messages.Skip(skipped).Take(limit);
        var sb = new StringBuilder();
        sb.AppendLine($"mini session {session.Id}" +
                      (session.Model is null ? "" : $" · {session.Model}") +
                      (session.AgentKind == AgentKind.Plan ? " · plan" : ""));
        if (skipped > 0) sb.AppendLine($"... ({skipped} earlier messages omitted)");
        foreach (var m in shown)
        {
            var role = m.Role == ChatRole.User ? "you" : "opencode";
            var text = m.Content!.Replace("\r", "").TrimEnd();
            foreach (var line in text.Split('\n'))
                sb.AppendLine($"{role} | {line}");
        }
        return sb.ToString().TrimEnd();
    }

    public static async Task<int> ExecuteAsync(
        string[] args,
        string workspace,
        TextWriter stdout,
        TextWriter stderr,
        TextReader? stdin = null,
        bool requireTty = true,
        IChatModel? chatModelOverride = null,
        Func<PermissionRequest, Task<PermissionDecision>>? askPermission = null,
        CancellationToken cancellationToken = default)
    {
        var (options, parseError) = ParseOptions(args);
        if (parseError is not null) { stderr.WriteLine($"Error: {parseError}"); return 1; }
        var validation = Validate(options, requireTty);
        if (validation is not null) { stderr.WriteLine($"Error: {validation}"); return 1; }

        var reader = stdin ?? Console.In;
        var interactive = stdin is not null || !Console.IsInputRedirected;
        string? piped = null;
        if (!interactive)
        {
            piped = await reader.ReadToEndAsync(cancellationToken);
            interactive = true; // 有管道输入时仍按行处理剩余（通常为空）
        }
        var initialInput = MergeInput(piped, options.Prompt);

        using var store = new SessionStore(workspace);
        OpenCodeNetConfig config;
        try { config = ConfigLoader.Load(workspace); }
        catch { config = new OpenCodeNetConfig(); }
        var defaultModel = config.Model ?? Environment.GetEnvironmentVariable("OPENCODE_MODEL") ?? "";
        var (session, targetError) = await ResolveSessionTargetAsync(store, options, defaultModel, cancellationToken);
        if (session is null) { stderr.WriteLine($"Error: {targetError}"); return 1; }

        var replay = options.Replay ?? true;
        var replayLimit = options.ReplayLimit ?? DefaultReplayLimit;
        if (replay && session.Messages.Count > 0)
            stdout.WriteLine(RenderReplay(session, replayLimit));
        else
            stdout.WriteLine($"mini session {session.Id}" + (session.Model is null ? "" : $" · {session.Model}"));

        var runner = new MiniRunner(workspace, config, chatModelOverride, askPermission);
        async Task RunTurnAsync(string text)
        {
            var answer = await runner.RunAsync(session, text, options.Agent, cancellationToken);
            if (!string.IsNullOrWhiteSpace(answer)) stdout.WriteLine(answer);
            await store.SaveAsync(session, cancellationToken);
        }

        if (initialInput is not null)
        {
            await RunTurnAsync(initialInput);
            if (!interactive) return 0;
            if (options.Prompt is not null && stdin is null && Console.IsInputRedirected) return 0;
        }

        while (true)
        {
            stdout.Write("> ");
            stdout.Flush();
            var line = await reader.ReadLineAsync(cancellationToken);
            if (line is null) break;
            line = line.Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith('/'))
            {
                var parts = line.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                var cmd = parts[0].ToLowerInvariant();
                var arg = parts.Length > 1 ? parts[1].Trim() : "";
                if (cmd is "/exit" or "/quit")
                {
                    await store.SaveAsync(session, cancellationToken);
                    return 0;
                }
                switch (cmd)
                {
                    case "/help":
                        stdout.WriteLine("/exit  /new  /model <provider/model>  /agent <name>  /replay  /help");
                        break;
                    case "/new":
                        await store.SaveAsync(session, cancellationToken);
                        session = Session.New(session.AgentKind, session.Model);
                        stdout.WriteLine($"mini session {session.Id}");
                        break;
                    case "/model":
                        if (MediaModelRef.TryParse(arg) is null) stdout.WriteLine("用法: /model provider/model[#variant]");
                        else { session.Model = arg; stdout.WriteLine($"model: {arg}"); }
                        break;
                    case "/agent":
                        if (arg.Length == 0) stdout.WriteLine("用法: /agent <name>");
                        else { options = options with { Agent = arg }; stdout.WriteLine($"agent: {arg}"); }
                        break;
                    case "/replay":
                        stdout.WriteLine(RenderReplay(session, replayLimit));
                        break;
                    default:
                        stdout.WriteLine($"未知命令: {cmd}（/help 查看）");
                        break;
                }
                continue;
            }
            await RunTurnAsync(line);
        }
        return 0;
    }

    private sealed class MiniRunner
    {
        private readonly string _workspace;
        private readonly OpenCodeNetConfig _config;
        private readonly IChatModel? _override;
        private readonly Func<PermissionRequest, Task<PermissionDecision>>? _ask;

        public MiniRunner(string workspace, OpenCodeNetConfig config, IChatModel? modelOverride,
            Func<PermissionRequest, Task<PermissionDecision>>? ask)
        {
            _workspace = workspace;
            _config = config;
            _override = modelOverride;
            _ask = ask;
        }

        public async Task<string?> RunAsync(Session session, string input, string? requestedAgent, CancellationToken ct)
        {
            IChatModel model = _override ?? BuildModel();
            var tools = new ToolRegistry(BuiltInTools.CreateAll());
            var permissions = PermissionService.FromConfig(_config.Permission, new PermissionRuleStore(_workspace).List());
            var services = MediaToolServices.CreateProvider(workspace: _workspace);
            var loop = new AgentLoop(model, tools, permissions, _workspace,
                new AgentLoopOptions { MaxSteps = _config.MaxSteps ?? 30 }, services);
            var kind = requestedAgent?.Equals("plan", StringComparison.OrdinalIgnoreCase) == true
                ? AgentKind.Plan : session.AgentKind;
            var prompt = PromptBuilder.Build(kind, _workspace, ConfigLoader.LoadAgentsMd(_workspace),
                CodeModeToolBridge.RenderInstructions(tools, _workspace, kind.ToString().ToLowerInvariant(), session.Id));
            session.Messages.Add(ChatMessage.User(input));
            var ask = _ask ?? (_ => Task.FromResult(PermissionDecision.Deny));
            var result = await loop.RunAsync(session, kind, prompt, ask, cancellationToken: ct);
            return result.FinalText;
        }

        private IChatModel BuildModel()
        {
            var baseUrl = Environment.GetEnvironmentVariable("OPENAI_BASE_URL") ?? _config.BaseUrl ?? "https://api.openai.com/v1";
            var modelName = Environment.GetEnvironmentVariable("OPENCODE_MODEL") ?? _config.Model;
            if (string.IsNullOrWhiteSpace(modelName))
                throw new InvalidOperationException("mini 未配置模型：设置 OPENCODE_MODEL 或在 opencode-net.json 中配置 model。");
            var keyEnv = _config.ApiKeyEnv ?? "OPENAI_API_KEY";
            var apiKey = Environment.GetEnvironmentVariable(keyEnv);
            var isLocal = baseUrl.Contains("localhost", StringComparison.OrdinalIgnoreCase) || baseUrl.Contains("127.0.0.1");
            return new OpenAiCompatibleModel(new HttpClient { Timeout = TimeSpan.FromSeconds(180) },
                new OpenAiModelOptions { BaseUrl = baseUrl, ApiKey = apiKey, Model = modelName, Temperature = _config.Temperature });
        }
    }
}
