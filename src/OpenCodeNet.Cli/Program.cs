using System.Diagnostics;
using System.Text;
using System.Text.Json;
using OpenCodeNet.Client;
using OpenCodeNet.Core.Agents;
using OpenCodeNet.Core.Loop;
using OpenCodeNet.Core.Chat;
using OpenCodeNet.Core.Config;
using OpenCodeNet.Core.Permissions;
using OpenCodeNet.Core.Providers;
using OpenCodeNet.Core.Services;
using OpenCodeNet.Core.Sessions;
using OpenCodeNet.Core.Tools;
using OpenCodeNet.Persistence;
using OpenCodeNet.Server;

Console.OutputEncoding = Encoding.UTF8;
var workspace = Directory.GetCurrentDirectory();

// ---------- OpenCode 风格子命令 ----------
if (args.Length > 0 && !args[0].StartsWith("--", StringComparison.Ordinal))
{
    var subcommand = args[0].ToLowerInvariant();
    if (subcommand is "codegen")
        return await RunCodegenAsync(args[1..], workspace);

    if (subcommand is "serve")
    {
        var url = args.Length > 1 ? args[1] : "http://127.0.0.1:4096";
        await ServerApp.RunAsync([], workspace, url);
        return 0;
    }

    if (subcommand is "api")
        return await RunApiCommandAsync(args[1..]);

    if (subcommand is "codemode")
        return await OpenCodeNet.Cli.Commands.CodeModeCommand.ExecuteAsync(args[1..], workspace, Console.Out, Console.Error);

    if (subcommand is "generate")
        return await OpenCodeNet.Cli.Commands.GenerateCommand.ExecuteAsync(args[1..], workspace, Console.Out, Console.Error);

    if (subcommand is "mini")
        return await OpenCodeNet.Cli.Commands.MiniCommand.ExecuteAsync(args[1..], workspace, Console.Out, Console.Error);

    if (subcommand is "job")
        return await OpenCodeNet.Cli.Commands.JobCommand.ExecuteAsync(args[1..], workspace, Console.Out, Console.Error);

    if (subcommand is "space" or "project" or "vcs")
        return await OpenCodeNet.Cli.Commands.SpaceProjectVcsCommand.ExecuteAsync(
            subcommand, args[1..], workspace, Console.Out, Console.Error);

    // 企业身份联合 / GitHub Copilot / ACP（对齐 origin/dev）
    var ent = await OpenCodeNet.Cli.Commands.EnterpriseCommands.ExecuteAsync(
        subcommand, args[1..], workspace, Console.Out, Console.Error);
    if (ent >= 0) return ent;

    if (subcommand is "permission")
        return await RunPermissionCommandAsync(args[1..], workspace);

    // 对齐 origin/dev 的管理命令（service/reload/upgrade/uninstall/pair/acp/machine/auth/mcp/plugin）
    var mgmt = await OpenCodeNet.Cli.Commands.ManagementCommands.ExecuteAsync(
        subcommand, args[1..], workspace, Console.Out, Console.Error);
    if (mgmt >= 0) return mgmt;

    // 对齐 origin/dev 的扩展命令（config/auth/mcp/plugin/session/automation/worktree/debug）
    var ext = await OpenCodeNet.Cli.Commands.ExtendedCommands.ExecuteAsync(
        subcommand, args[1..], workspace, Console.Out, Console.Error);
    if (ext >= 0) return ext;

    if (subcommand is "session" or "sessions" or "models" or "agents" or "status" or "debug")
        return await RunSubCommandAsync(subcommand, args[1..], workspace);
}

// ---------- 命令行参数 ----------
string? modelArg = null, baseUrlArg = null, promptArg = null, resumeArg = null;
var forcePlan = false;
var listSessions = false;
var showHelp = false;

for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--plan": forcePlan = true; break;
        case "--build": forcePlan = false; break;
        case "--model": modelArg = Next(args, ref i); break;
        case "--base-url": baseUrlArg = Next(args, ref i); break;
        case "--prompt" or "-p": promptArg = Next(args, ref i); break;
        case "--resume": resumeArg = Next(args, ref i); break;
        case "--list-sessions": listSessions = true; break;
        case "--help" or "-h": showHelp = true; break;
        default:
            Console.Error.WriteLine($"未知参数: {args[i]}（用 --help 查看用法）");
            return 1;
    }
}

if (showHelp)
{
    PrintHelpText();
    return 0;
}

var store = new SessionStore(workspace);
if (listSessions)
{
    PrintSessions();
    return 0;
}

// ---------- 配置与装配 ----------
OpenCodeNetConfig config;
try
{
    config = ConfigLoader.Load(workspace);
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}

var baseUrl = baseUrlArg ?? Environment.GetEnvironmentVariable("OPENAI_BASE_URL") ?? config.BaseUrl ?? "https://api.openai.com/v1";
var modelName = modelArg ?? Environment.GetEnvironmentVariable("OPENCODE_MODEL") ?? config.Model;
if (string.IsNullOrWhiteSpace(modelName))
{
    Console.Error.WriteLine("未指定模型。请设置环境变量 OPENCODE_MODEL，或在 opencode-net.json 中配置 model，或使用 --model。");
    return 1;
}

var apiKeyEnv = config.ApiKeyEnv ?? "OPENAI_API_KEY";
var apiKey = Environment.GetEnvironmentVariable(apiKeyEnv);
var isLocalEndpoint = baseUrl.Contains("localhost", StringComparison.OrdinalIgnoreCase) || baseUrl.Contains("127.0.0.1");
if (string.IsNullOrEmpty(apiKey) && !isLocalEndpoint)
{
    Console.Error.WriteLine($"缺少 API Key：请设置环境变量 {apiKeyEnv}（本地 Ollama/vLLM 等 localhost 端点可不设）。");
    return 1;
}

var http = new HttpClient { Timeout = TimeSpan.FromSeconds(180) };
IChatModel chatModel = new OpenAiCompatibleModel(http, new OpenAiModelOptions
{
    BaseUrl = baseUrl,
    ApiKey = apiKey,
    Model = modelName,
});

var tools = new ToolRegistry(BuiltInTools.CreateAll());
var permissions = PermissionService.FromConfig(config.Permission, new PermissionRuleStore(workspace).List());
var loopOptions = new AgentLoopOptions { MaxSteps = config.MaxSteps ?? 30 };
var loop = new AgentLoop(chatModel, tools, permissions, workspace, loopOptions);
var agentsMd = ConfigLoader.LoadAgentsMd(workspace);

var kind = forcePlan ? AgentKind.Plan : AgentKind.Build;
Session session;
if (!string.IsNullOrEmpty(resumeArg))
{
    var loaded = await store.LoadAsync(resumeArg);
    if (loaded is null)
    {
        Console.Error.WriteLine($"找不到会话: {resumeArg}（用 --list-sessions 查看）");
        return 1;
    }
    session = loaded;
    kind = session.AgentKind;
}
else
{
    session = Session.New(kind, modelName);
}

var interactive = promptArg is null;

// ---------- 启动 ----------
if (interactive)
{
    Console.WriteLine();
    Console.ForegroundColor = ConsoleColor.Cyan;
    Console.WriteLine("  OpenCodeNet  ·  用 .NET 10 重构的学习型编码 Agent");
    Console.ResetColor();
    Console.WriteLine($"  model:     {modelName} @ {baseUrl}");
    Console.WriteLine($"  workspace: {workspace}");
    Console.WriteLine($"  session:   {session.Id}   mode: {ModeName(kind)}");
    if (agentsMd is not null) Console.WriteLine("  AGENTS.md: 已加载");
    Console.WriteLine("  输入 /help 查看命令，/exit 退出。");
}

if (promptArg is not null)
{
    await RunTurnAsync(promptArg);
    return 0;
}

// ---------- REPL ----------
while (true)
{
    Console.WriteLine();
    Console.ForegroundColor = kind == AgentKind.Plan ? ConsoleColor.Yellow : ConsoleColor.Green;
    Console.Write(kind == AgentKind.Plan ? "plan> " : "build> ");
    Console.ResetColor();

    var line = Console.ReadLine();
    if (line is null) break;
    line = line.Trim();
    if (line.Length == 0) continue;

    if (line.StartsWith('/'))
    {
        var parts = line.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        var cmd = parts[0].ToLowerInvariant();
        var arg = parts.Length > 1 ? parts[1].Trim() : "";
        switch (cmd)
        {
            case "/exit" or "/quit":
                return 0;
            case "/help":
                PrintCommands();
                break;
            case "/plan":
                kind = AgentKind.Plan;
                session.AgentKind = kind;
                Console.WriteLine("已切换到 PLAN 模式（只读分析）。");
                break;
            case "/build":
                kind = AgentKind.Build;
                session.AgentKind = kind;
                Console.WriteLine("已切换到 BUILD 模式（可修改/执行，受权限约束）。");
                break;
            case "/new":
                if (session.Messages.Count > 0) await store.SaveAsync(session);
                session = Session.New(kind, modelName);
                Console.WriteLine($"新会话: {session.Id}");
                break;
            case "/sessions":
                PrintSessions();
                break;
            case "/resume":
            {
                var loaded = await store.LoadAsync(arg);
                if (loaded is null)
                {
                    Console.WriteLine($"找不到会话: {arg}（/sessions 查看列表）");
                    break;
                }
                session = loaded;
                kind = session.AgentKind;
                Console.WriteLine($"已恢复会话 {session.Id}（{session.Messages.Count} 条消息, {ModeName(kind)}）");
                break;
            }
            case "/tools":
                Console.WriteLine("工具列表（R=只读, W=可写）:");
                foreach (var t in tools.All)
                    Console.WriteLine($"  {(t.IsReadOnly ? "R" : "W")} {t.Name,-6} — {OneLine(t.Description, 60)}");
                break;
            case "/status":
                Console.WriteLine($"  model:     {modelName} @ {baseUrl}");
                Console.WriteLine($"  workspace: {workspace}");
                Console.WriteLine($"  session:   {session.Id}（{session.Messages.Count} 条消息）");
                Console.WriteLine($"  mode:      {ModeName(kind)}   maxSteps={loopOptions.MaxSteps}");
                Console.WriteLine($"  AGENTS.md: {(agentsMd is null ? "未找到" : "已加载")}");
                Console.WriteLine($"  sessions:  {store.DirectoryPath}");
                break;
            default:
                Console.WriteLine($"未知命令: {cmd}（/help 查看）");
                break;
        }
        continue;
    }

    await RunTurnAsync(line);
}
return 0;

// ==================== 本地函数 ====================

static string? Next(string[] a, ref int i) => i + 1 < a.Length ? a[++i] : null;

static string ModeName(AgentKind k) => k == AgentKind.Plan ? "PLAN" : "BUILD";

static string OneLine(string? s, int max)
{
    if (string.IsNullOrEmpty(s)) return "";
    var one = s.ReplaceLineEndings(" ").Trim();
    return one.Length <= max ? one : one[..max] + "…";
}

void OnEvent(AgentEvent ev)
{
    switch (ev)
    {
        case StepStarted s:
            Console.ForegroundColor = ConsoleColor.DarkGray;
            Console.WriteLine($"\n── step {s.Step} ──");
            Console.ResetColor();
            break;
        case AssistantMessage m:
            Console.WriteLine();
            Console.WriteLine(m.Text);
            Console.WriteLine();
            break;
        case ToolCallStarted t:
            Console.ForegroundColor = ConsoleColor.Cyan;
            Console.WriteLine($"  → {t.Name} {OneLine(t.ArgsJson, 200)}");
            Console.ResetColor();
            break;
        case ToolCallFinished f:
            Console.ForegroundColor = f.IsError ? ConsoleColor.Red : ConsoleColor.Green;
            Console.WriteLine($"  ← {f.Name} {(f.IsError ? "error" : "ok")}: {f.OutputPreview}");
            Console.ResetColor();
            break;
        case ContextCompacted c:
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine($"  [上下文压缩] 清理了 {c.RemovedToolOutputs} 条早期工具输出");
            Console.ResetColor();
            break;
    }
}

Task<PermissionDecision> AskAsync(PermissionRequest req)
{
    if (!interactive) return Task.FromResult(PermissionDecision.Deny);

    Console.WriteLine();
    Console.ForegroundColor = ConsoleColor.Yellow;
    Console.WriteLine($"[权限请求] {req.ToolName}: {OneLine(req.Fingerprint, 300)}");
    Console.ResetColor();
    Console.Write("允许执行？ [y] 仅本次 / [a] 本会话总是允许 / [n] 拒绝（默认 n）: ");
    var answer = Console.ReadLine()?.Trim().ToLowerInvariant();
    var decision = answer switch
    {
        "y" or "yes" => PermissionDecision.Allow,
        "a" or "always" => PermissionDecision.AlwaysAllow,
        _ => PermissionDecision.Deny,
    };
    return Task.FromResult(decision);
}

async Task RunTurnAsync(string input)
{
    if (string.IsNullOrEmpty(session.Title)) session.Title = OneLine(input, 48);
    session.Messages.Add(ChatMessage.User(input));
    session.Model = modelName;

    var systemPrompt = PromptBuilder.Build(kind, workspace, agentsMd, OpenCodeNet.Core.Codemode.CodeModeToolBridge.RenderInstructions(tools, workspace, kind.ToString().ToLowerInvariant(), session.Id));
    var sw = Stopwatch.StartNew();
    var result = await loop.RunAsync(session, kind, systemPrompt, AskAsync, OnEvent);

    if (result.HitMaxSteps || result.Failed)
    {
        Console.ForegroundColor = result.Failed ? ConsoleColor.Red : ConsoleColor.Yellow;
        Console.WriteLine();
        Console.WriteLine(result.FinalText);
        Console.ResetColor();
    }

    Console.ForegroundColor = ConsoleColor.DarkGray;
    Console.WriteLine($"  ({result.Steps} steps · {result.TotalUsage.InputTokens} in / {result.TotalUsage.OutputTokens} out tokens · {sw.Elapsed.TotalSeconds:F1}s · session {session.Id})");
    Console.ResetColor();
    await store.SaveAsync(session);
}

void PrintSessions()
{
    var list = store.List();
    if (list.Count == 0)
    {
        Console.WriteLine("还没有保存的会话。");
        return;
    }
    Console.WriteLine("会话列表（最近更新在前）:");
    foreach (var s in list)
        Console.WriteLine($"  {s.Id}  [{ModeName(s.AgentKind)}]  {s.MessageCount,3} msgs  {s.UpdatedAt.LocalDateTime:yyyy-MM-dd HH:mm}  {s.Title}");
}

void PrintJson(object value) =>
    Console.WriteLine(JsonSerializer.Serialize(value, new JsonSerializerOptions(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    }));

async Task<int> RunCodegenAsync(string[] rest, string ws)
{
    var action = rest.Length == 0 ? "events" : rest[0].ToLowerInvariant();
    var projectRoot = Directory.Exists(Path.Combine(ws, "opencode-dotnet")) ? Path.Combine(ws, "opencode-dotnet") : ws;
    var input = Path.Combine(projectRoot, "schemas", "run-events.json");
    var output = Path.Combine(projectRoot, "src", "OpenCodeNet.Persistence", "Generated", "EventContracts.g.cs");
    var baseline = "";
    var lang = "all";
    var check = false;

    for (var i = 1; i < rest.Length; i++)
    {
        if (rest[i] == "--input" && i + 1 < rest.Length) input = rest[++i];
        else if (rest[i] == "--output" && i + 1 < rest.Length) output = rest[++i];
        else if (rest[i] == "--baseline" && i + 1 < rest.Length) baseline = rest[++i];
        else if (rest[i] == "--lang" && i + 1 < rest.Length) lang = rest[++i].ToLowerInvariant();
        else if (rest[i] == "--check") check = true;
    }

    try
    {
        if (action is "schema")
        {
            var schema = EventSchemaGenerator.Load(input);
            var generatedDir = Path.Combine(projectRoot, "schemas", "generated");
            var targets = lang switch
            {
                "ts" or "typescript" => new[] { ("events.ts", EventSchemaGenerator.GenerateTypescript(schema)) },
                "py" or "python" => new[] { ("events.py", EventSchemaGenerator.GeneratePython(schema)) },
                "cs" or "csharp" => new[] { ("EventContracts.g.cs", EventSchemaGenerator.Generate(schema)) },
                "all" => new[]
                {
                    ("events.ts", EventSchemaGenerator.GenerateTypescript(schema)),
                    ("events.py", EventSchemaGenerator.GeneratePython(schema)),
                    ("EventContracts.g.cs", EventSchemaGenerator.Generate(schema)),
                },
                _ => [],
            };
            if (targets.Length == 0)
            {
                Console.Error.WriteLine($"未知目标语言: {lang}（ts/py/cs/all）");
                return 1;
            }
            Directory.CreateDirectory(generatedDir);
            var stale = false;
            foreach (var (file, content) in targets)
            {
                var path = Path.Combine(generatedDir, file);
                if (check)
                {
                    var current = File.Exists(path) ? await File.ReadAllTextAsync(path) : "";
                    if (current == content) Console.WriteLine($"生成代码已是最新: {path}");
                    else { Console.Error.WriteLine($"生成代码已过期: {path}"); stale = true; }
                    continue;
                }
                await File.WriteAllTextAsync(path, content);
                Console.WriteLine($"已生成 {path}");
            }
            return stale ? 1 : 0;
        }

        if (action is "check")
        {
            if (string.IsNullOrWhiteSpace(baseline))
            {
                Console.Error.WriteLine("用法: codegen check --baseline <old-schema.json> [--input <new-schema.json>]");
                return 1;
            }
            var report = SchemaCompatibilityAnalyzer.Compare(
                EventSchemaGenerator.Load(baseline),
                EventSchemaGenerator.Load(input));
            foreach (var issue in report.Issues)
                Console.WriteLine($"[{issue.Severity}] {issue.Code}: {issue.Message}");
            Console.WriteLine(report.IsCompatible ? "兼容性检查通过" : "发现破坏性变更");
            return report.IsCompatible ? 0 : 1;
        }

        if (action is not "events")
        {
            Console.Error.WriteLine($"未知 codegen 子命令: {action}（events/check）");
            return 1;
        }

        var code = EventSchemaGenerator.Generate(EventSchemaGenerator.Load(input));
        if (check)
        {
            var current = File.Exists(output) ? await File.ReadAllTextAsync(output) : "";
            if (current == code)
            {
                Console.WriteLine($"生成代码已是最新: {output}");
                return 0;
            }
            Console.Error.WriteLine($"生成代码已过期: {output}（运行 codegen events 更新）");
            return 1;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        await File.WriteAllTextAsync(output, code);
        Console.WriteLine($"已生成 {output}");
        return 0;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"生成失败: {ex.Message}");
        return 1;
    }
}

async Task<int> RunApiCommandAsync(string[] rest)
{
    var baseUrl = Environment.GetEnvironmentVariable("OPENCODE_NET_SERVER") ?? "http://127.0.0.1:4096";
    var args = rest.ToList();
    var idx = args.IndexOf("--base-url");
    if (idx >= 0 && idx + 1 < args.Count)
    {
        baseUrl = args[idx + 1];
        args.RemoveRange(idx, 2);
    }

    var action = args.Count == 0 ? "info" : args[0].ToLowerInvariant();
    var client = new OpenCodeClient(baseUrl);
    try
    {
        switch (action)
        {
            case "info": PrintJson(await client.Server.GetInfoAsync()); return 0;
            case "agents": PrintJson(await client.Agent.ListAsync()); return 0;
            case "models":
            {
                string? provider = null;
                var p = args.IndexOf("--provider");
                if (p >= 0 && p + 1 < args.Count) provider = args[p + 1];
                PrintJson(await client.Model.ListAsync(provider));
                return 0;
            }
            case "sessions":
            {
                int? take = null;
                var n = args.IndexOf("--take");
                if (n >= 0 && n + 1 < args.Count && int.TryParse(args[n + 1], out var parsed)) take = parsed;
                PrintJson(await client.Session.ListAsync(take));
                return 0;
            }
            case "stats": PrintJson(await client.Session.StatsAsync()); return 0;
            case "paths": PrintJson(await client.Debug.PathsAsync()); return 0;
            default:
                Console.Error.WriteLine($"未知 api 命令: {action}（info/agents/models/sessions/stats/paths）");
                return 1;
        }
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"调用服务端失败: {ex.Message}");
        return 1;
    }
}

async Task<int> RunPermissionCommandAsync(string[] rest, string ws)
{
    var store = new PermissionRuleStore(ws);
    var json = rest.Contains("--json", StringComparer.OrdinalIgnoreCase);
    var action = rest.Length == 0 ? "list" : rest[0].ToLowerInvariant();

    if (action is "list")
    {
        var rules = store.List();
        if (json) PrintJson(rules);
        else if (rules.Count == 0) Console.WriteLine("还没有保存的权限规则。");
        else foreach (var rule in rules)
            Console.WriteLine($"  {rule.Id}  {rule.Tool,-8} {rule.Behavior,-5}  {rule.Pattern}  {rule.Note}");
        return 0;
    }

    if (action is "add")
    {
        if (rest.Length < 4 || !PermissionService.TryParse(rest[3], out var behavior))
        {
            Console.Error.WriteLine("用法: permission add <tool> <pattern> <allow|ask|deny> [--note text]");
            return 1;
        }
        string? note = null;
        var noteIndex = Array.FindIndex(rest, x => x is "--note");
        if (noteIndex >= 0 && noteIndex + 1 < rest.Length) note = rest[noteIndex + 1];
        var rule = store.Add(rest[1], rest[2], behavior, note);
        if (json) PrintJson(rule);
        else Console.WriteLine($"已添加规则 {rule.Id}");
        return 0;
    }

    if (action is "remove")
    {
        if (rest.Length < 2) { Console.Error.WriteLine("用法: permission remove <id>"); return 1; }
        var ok = store.Remove(rest[1]);
        Console.WriteLine(ok ? $"已删除规则 {rest[1]}" : $"找不到规则 {rest[1]}");
        return ok ? 0 : 1;
    }

    if (action is "clear")
    {
        store.Clear();
        Console.WriteLine("已清空权限规则。");
        return 0;
    }

    Console.Error.WriteLine($"未知 permission 子命令: {action}（list/add/remove/clear）");
    return 1;
}

async Task<int> RunSubCommandAsync(string command, string[] rest, string ws)
{
    var json = rest.Contains("--json", StringComparer.OrdinalIgnoreCase);

    if (command is "sessions")
        rest = ["list", .. rest];

    if (command is "session" or "sessions")
    {
        var action = rest.Length == 0 ? "list" : rest[0].ToLowerInvariant();
        var services = new SessionService(ws);

        if (action is "list")
        {
            var take = 20;
            for (var i = 1; i < rest.Length; i++)
                if (rest[i] is "-n" && i + 1 < rest.Length && int.TryParse(rest[++i], out var n)) take = n;
            var list = services.List(take);
            if (json) PrintJson(list);
            else if (list.Count == 0) Console.WriteLine("还没有保存的会话。");
            else foreach (var s in list)
                Console.WriteLine($"  {s.Id}  [{ModeName(s.AgentKind)}]  {s.MessageCount,3} msgs  {s.UpdatedAt.LocalDateTime:yyyy-MM-dd HH:mm}  {s.Title}");
            return 0;
        }

        if (action is "stats")
        {
            var stats = services.Stats();
            if (json) PrintJson(stats);
            else Console.WriteLine($"sessions: {stats.Sessions}  messages: {stats.Messages}  last: {stats.LastUpdated:u}");
            return 0;
        }

        if (action is "delete" or "remove")
        {
            if (rest.Length < 2) { Console.Error.WriteLine("用法: session delete <id>"); return 1; }
            var ok = services.Delete(rest[1]);
            Console.WriteLine(ok ? $"已删除会话 {rest[1]}" : $"找不到会话 {rest[1]}");
            return ok ? 0 : 1;
        }

        if (action is "export")
        {
            if (rest.Length < 2) { Console.Error.WriteLine("用法: session export <id> [--out <file>] [--json]"); return 1; }
            var exported = await services.ExportAsync(rest[1]);
            var outIndex = Array.FindIndex(rest, x => x is "--out");
            if (outIndex >= 0 && outIndex + 1 < rest.Length)
            {
                await File.WriteAllTextAsync(rest[outIndex + 1], exported);
                Console.WriteLine($"已导出到 {rest[outIndex + 1]}");
            }
            else if (json) Console.WriteLine(exported);
            else Console.WriteLine(exported);
            return 0;
        }

        if (action is "import")
        {
            if (rest.Length < 2) { Console.Error.WriteLine("用法: session import <file>"); return 1; }
            var imported = await services.ImportAsync(await File.ReadAllTextAsync(rest[1]));
            Console.WriteLine($"已导入会话 {imported?.Id}");
            return 0;
        }

        Console.Error.WriteLine($"未知 session 子命令: {action}（list/stats/delete/export/import）");
        return 1;
    }

    if (command is "models")
    {
        string? provider = null;
        for (var i = 0; i < rest.Length; i++)
            if (rest[i] is "--provider" && i + 1 < rest.Length) provider = rest[++i];
        var models = new ModelService().List(provider);
        if (json) PrintJson(models);
        else foreach (var m in models)
            Console.WriteLine($"  {m.Id,-32} {m.Provider,-14} {m.DisplayName}");
        return 0;
    }

    if (command is "agents")
    {
        var agents = new AgentService().List();
        if (json) PrintJson(agents);
        else foreach (var a in agents)
            Console.WriteLine($"  {a.Name,-8} [{a.Kind}] {a.Description}\n            tools: {string.Join(", ", a.Tools)}");
        return 0;
    }

    if (command is "status")
    {
        var cfg = ConfigLoader.Load(ws);
        var status = new
        {
            workspace = ws,
            model = cfg.Model,
            baseUrl = cfg.BaseUrl,
            apiKeyEnv = cfg.ApiKeyEnv,
            maxSteps = cfg.MaxSteps,
            sessions = new SessionService(ws).Stats(),
            agents = new AgentService().List().Select(a => a.Name).ToList(),
        };
        if (json) PrintJson(status);
        else
        {
            Console.WriteLine($"workspace: {status.workspace}");
            Console.WriteLine($"model:     {status.model} @ {status.baseUrl}");
            Console.WriteLine($"apiKeyEnv: {status.apiKeyEnv}");
            Console.WriteLine($"maxSteps:  {status.maxSteps}");
            Console.WriteLine($"sessions:  {status.sessions.Sessions} / messages {status.sessions.Messages}");
            Console.WriteLine($"agents:    {string.Join(", ", status.agents)}");
        }
        return 0;
    }

    if (command is "debug")
    {
        var action = rest.Length == 0 ? "paths" : rest[0].ToLowerInvariant();
        if (action is "paths")
        {
            var paths = new
            {
                workspace = ws,
                config = Path.Combine(ws, "opencode-net.json"),
                agentsMd = Path.Combine(ws, "AGENTS.md"),
                sessions = new SessionService(ws).DirectoryPath,
                desktopSettings = Path.Combine(ws, ".opencode-net", "desktop-settings.json"),
            };
            if (json) PrintJson(paths);
            else foreach (var p in paths.GetType().GetProperties())
                Console.WriteLine($"  {p.Name,-16} {p.GetValue(paths)}");
            return 0;
        }
        if (action is "recovery")
        {
            var db = Path.Combine(ws, ".opencode-net", "recovery-drill.db");
            var session = "drill";
            for (var i = 1; i < rest.Length; i++)
            {
                if (rest[i] == "--session" && i + 1 < rest.Length) session = rest[++i];
                else if (!rest[i].StartsWith("--", StringComparison.Ordinal)) db = rest[i];
            }

            var request = new RunRequest(Guid.NewGuid().ToString("N"), session, "recovery drill", RunDelivery.Input, DateTimeOffset.UtcNow);
            var beforeCrash = new SqliteRunEventStore(db);
            await beforeCrash.InitializeAsync(session);
            await beforeCrash.EnqueueAsync(request);
            await beforeCrash.TryClaimAsync(session, "proc-A", TimeSpan.FromMinutes(5));

            var afterCrash = new SqliteRunEventStore(db);
            var pending = await afterCrash.RecoverAsync(session);
            var tookOver = await afterCrash.TryClaimAsync(session, "proc-B", TimeSpan.FromMinutes(5));
            await afterCrash.MarkDeliveredAsync(request.Id);
            await afterCrash.IdleAsync(session, "proc-B");

            var events = await afterCrash.ReadEventsAsync(session);
            var state = RunProjector.Project(session, events);
            var result = new
            {
                database = db,
                session,
                recovered = pending.Count,
                takeoverByProcB = tookOver,
                finalStatus = state.Status,
                eventVersions = events.Select(e => $"{e.Type}:v{e.Version}").ToList(),
            };
            if (json) PrintJson(result);
            else
            {
                Console.WriteLine($"database:        {result.database}");
                Console.WriteLine($"session:         {result.session}");
                Console.WriteLine($"recovered:       {result.recovered}");
                Console.WriteLine($"takeover proc-B: {result.takeoverByProcB}");
                Console.WriteLine($"final status:    {result.finalStatus}");
                Console.WriteLine($"events:          {string.Join(", ", result.eventVersions)}");
            }
            return 0;
        }
        if (action is "archive")
        {
            var db = Path.Combine(ws, ".opencode-net", "runs.db");
            var session = "desktop";
            var keep = 100;
            for (var i = 1; i < rest.Length; i++)
            {
                if (rest[i] == "--session" && i + 1 < rest.Length) session = rest[++i];
                else if (rest[i] == "--keep" && i + 1 < rest.Length && int.TryParse(rest[++i], out var k)) keep = k;
                else if (!rest[i].StartsWith("--", StringComparison.Ordinal)) db = rest[i];
            }

            var archiver = new SqliteEventArchiver(db);
            var result = await archiver.ArchiveAsync(session, keep);
            var all = await archiver.ReadAllEventsAsync(session);
            if (json) PrintJson(new { result, allEvents = all.Count });
            else Console.WriteLine($"archived: {result.Archived}  lastSeq: {result.LastArchivedSeq}  allEvents: {all.Count}");
            return 0;
        }
        if (action is "compact")
        {
            var db = Path.Combine(ws, ".opencode-net", "runs.db");
            var session = "desktop";
            var keep = 100;
            for (var i = 1; i < rest.Length; i++)
            {
                if (rest[i] == "--session" && i + 1 < rest.Length) session = rest[++i];
                else if (rest[i] == "--keep" && i + 1 < rest.Length && int.TryParse(rest[++i], out var k)) keep = k;
                else if (!rest[i].StartsWith("--", StringComparison.Ordinal)) db = rest[i];
            }

            var archiver = new SqliteEventArchiver(db);
            var result = await archiver.CompactAsync(session, keep);
            var replay = await archiver.ReplayAsync(session);
            if (json) PrintJson(new { result, replay });
            else Console.WriteLine($"changed: {result.Changed}  seq: {result.Seq}  status: {replay.Status}  pending: {replay.Pending}");
            return 0;
        }
        Console.Error.WriteLine($"未知 debug 子命令: {action}");
        return 1;
    }

    Console.Error.WriteLine($"未知子命令: {command}");
    return 1;
}

void PrintHelpText()
{
    Console.WriteLine("""
    OpenCodeNet — 学习型开源编码 Agent（.NET 10 重构）

    用法:
      opencode-net [子命令] [选项]
      opencode-net [选项]              # 默认进入交互式 REPL

    子命令:
      session list [-n N] [--json]    列出会话
      session stats [--json]          会话统计
      permission list|add|remove|clear  管理持久化权限规则
      session delete <id>             删除会话
      session export <id> [--out f]   导出会话 JSON
      session import <file>           导入会话 JSON
      models [--provider p] [--json]  列出模型
      agents [--json]                 列出 Agent
      status [--json]                 查看工作区/模型/会话状态
      debug paths [--json]            打印关键路径
      debug recovery [db] [--session s] [--json]  跨进程崩溃恢复演练
      debug archive [db] [--session s] [--keep n] 归档旧 run 事件
      debug compact [db] [--session s] [--keep n] 快照压缩并验证重放
      mini [-c] [-s id] [--fork] [--replay|--no-replay] [--replay-limit N] [-m p/m] [-p text]
                                      极简交互界面（对齐 origin/dev mini）
      generate image|video|models|jobs  媒体生成（后台 Job + 通知）
      serve [url]                     启动本地 HTTP 服务，默认 http://127.0.0.1:4096
      api info|agents|models|sessions|stats|paths   通过 Client SDK 调用服务
      codegen events [--input f] [--output f] [--check]  从 schema 生成并检查代码差异
      codegen check --baseline f [--input f]        检查 schema 破坏性变更
      codegen schema --lang ts|py|cs|all [--check] 生成/检查多语言事件契约

    选项:
      --model <name>       模型名（覆盖 OPENCODE_MODEL / opencode-net.json）
      --base-url <url>     OpenAI 兼容接口地址（覆盖 OPENAI_BASE_URL）
      --plan               以 PLAN（只读）模式启动
      --build              以 BUILD 模式启动（默认）
      --prompt, -p <text>  单次运行后退出（非交互；权限询问自动拒绝）
      --resume <id>        恢复已有会话
      --list-sessions      列出会话
      --help, -h           显示帮助

    环境变量:
      OPENAI_API_KEY       模型接口密钥（本地 localhost 端点可省略）
      OPENAI_BASE_URL      接口地址，默认 https://api.openai.com/v1
      OPENCODE_MODEL       模型名，例如 deepseek-chat / qwen2.5-coder / gpt-4.1-mini

    工作区文件:
      opencode-net.json         模型与权限配置（见 README）
      AGENTS.md                 项目约定，自动加入 system prompt
      .opencode-net/sessions/   会话历史（JSON）
    """);
}

void PrintCommands()
{
    Console.WriteLine("""
    /help              显示命令
    /plan              切到 PLAN 模式（只读）
    /build             切到 BUILD 模式
    /new               新建会话
    /sessions          列出历史会话
    /resume <id>       恢复指定会话
    /tools             查看工具列表
    /status            查看当前配置
    /exit, /quit       退出
    """);
}
