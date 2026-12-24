using System.Text.Json;
using OpenCodeNet.Core.Config;
using OpenCodeNet.Core.Infrastructure;
using OpenCodeNet.Core.Sessions;
using OpenCodeNet.Persistence;

namespace OpenCodeNet.Cli.Commands;

/// <summary>
/// 对齐 origin/dev packages/cli/src/commands/commands.ts 的本地命令子集：
/// config / auth / mcp / plugin / session / automation / worktree / debug。
/// 返回 0 成功、1 失败；输出写入传入的 TextWriter 便于测试。
/// </summary>
public static class ExtendedCommands
{
    public static async Task<int> ExecuteAsync(
        string command, string[] args, string workspaceRoot, TextWriter stdout, TextWriter stderr)
    {
        switch (command.ToLowerInvariant())
        {
            case "config":
                return Config(args, workspaceRoot, stdout, stderr);
            case "auth":
                return Auth(args, workspaceRoot, stdout);
            case "mcp":
                return Mcp(args, workspaceRoot, stdout);
            case "plugin":
                return Plugin(args, workspaceRoot, stdout);
            case "session":
                return await SessionAsync(args, workspaceRoot, stdout, stderr);
            case "automation":
                return Automation(args, workspaceRoot, stdout);
            case "worktree":
                return Worktree(args, workspaceRoot, stdout, stderr);
            case "debug":
                return Debug(args, workspaceRoot, stdout);
            default:
                return -1; // 未识别，交由既有分派器
        }
    }

    private static int Config(string[] args, string ws, TextWriter o, TextWriter e)
    {
        var cfg = ConfigLoader.Load(ws);
        var sub = args.Length > 0 ? args[0].ToLowerInvariant() : "list";
        if (sub == "list" || sub == "get")
        {
            o.WriteLine(JsonSerializer.Serialize(new
            {
                cfg.Model, cfg.BaseUrl, cfg.ApiKeyEnv, cfg.MaxSteps, cfg.Temperature,
                mcpServers = ConfigLoader.LoadMcpServers(ws).Count,
                instructions = ConfigLoader.LoadInstructions(ws).Count,
                policies = ProviderPolicy.Load(ws),
            }, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }
        if (sub == "sources")
        {
            foreach (var f in new[] { Path.Combine(ws, ConfigLoader.FileName), Path.Combine(ws, "AGENTS.md"),
                                      Path.Combine(ws, ".opencode-net", "desktop-settings.json") })
                o.WriteLine($"{(File.Exists(f) ? "[loaded]" : "[missing]")} {f}");
            return 0;
        }
        e.WriteLine($"未知 config 子命令: {sub}（list/get/sources）");
        return 1;
    }

    private static int Auth(string[] args, string ws, TextWriter o)
    {
        var path = Path.Combine(ws, ".opencode-net", "account.json");
        var sub = args.Length > 0 ? args[0].ToLowerInvariant() : "status";
        if (sub == "status")
        {
            if (!File.Exists(path)) { o.WriteLine("未登录（匿名免费模式）"); return 0; }
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                var kind = doc.RootElement.TryGetProperty("kind", out var k) ? k.GetString() : "anonymous";
                var email = doc.RootElement.TryGetProperty("email", out var em) ? em.GetString() : null;
                o.WriteLine($"账号类型: {kind}" + (string.IsNullOrEmpty(email) ? "" : $" · {email}"));
            }
            catch (JsonException) { o.WriteLine("账号凭据损坏，请重新登录"); }
            return 0;
        }
        if (sub == "logout")
        {
            if (File.Exists(path)) File.Delete(path);
            o.WriteLine("已退出登录");
            return 0;
        }
        o.WriteLine("登录请使用桌面端「连接 OpenCode 账号」或 `opencodenet connect`");
        return 0;
    }

    private static int Mcp(string[] args, string ws, TextWriter o)
    {
        var servers = ConfigLoader.LoadMcpServers(ws);
        var sub = args.Length > 0 ? args[0].ToLowerInvariant() : "list";
        if (sub == "list")
        {
            if (servers.Count == 0) { o.WriteLine("未配置 MCP 服务器（在 opencode-net.json 的 mcp 节点添加）"); return 0; }
            foreach (var s in servers) o.WriteLine($"{s.Name}\t{s.Type}\t{s.Command ?? s.Url}");
            return 0;
        }
        o.WriteLine($"未知 mcp 子命令: {sub}（list）");
        return 1;
    }

    private static int Plugin(string[] args, string ws, TextWriter o)
    {
        var sub = args.Length > 0 ? args[0].ToLowerInvariant() : "list";
        if (sub == "list")
        {
            var dir = Path.Combine(ws, ".opencode-net", "plugins");
            var skills = Path.Combine(ws, ".opencode-net", "skills");
            o.WriteLine($"插件目录: {dir} ({(Directory.Exists(dir) ? Directory.GetDirectories(dir).Length : 0)} 个)");
            o.WriteLine($"技能目录: {skills} ({(Directory.Exists(skills) ? Directory.GetDirectories(skills).Length : 0)} 个)");
            foreach (var p in ConfigLoader.LoadInstructions(ws)) o.WriteLine($"指令: {p[..Math.Min(60, p.Length)]}...");
            return 0;
        }
        o.WriteLine($"未知 plugin 子命令: {sub}（list）");
        return 1;
    }

    private static async Task<int> SessionAsync(string[] args, string ws, TextWriter o, TextWriter e)
    {
        var store = new SessionStore(ws);
        var sub = args.Length > 0 ? args[0].ToLowerInvariant() : "list";
        switch (sub)
        {
            case "list":
                foreach (var s in store.List()) o.WriteLine($"{s.Id}\t{s.Title}\t{s.MessageCount} 条");
                return 0;
            case "search":
            {
                var q = string.Join(" ", args.Skip(1));
                if (string.IsNullOrWhiteSpace(q)) { e.WriteLine("用法: session search <关键词>"); return 1; }
                foreach (var hit in store.Search(q)) o.WriteLine($"{hit.Id}\t{hit.Title}\t{hit.Snippet}");
                return 0;
            }
            case "fork":
            {
                if (args.Length < 2) { e.WriteLine("用法: session fork <id> [消息索引]"); return 1; }
                int? idx = args.Length > 2 && int.TryParse(args[2], out var n) ? n : null;
                var fork = await store.ForkAsync(args[1], idx);
                if (fork is null) { e.WriteLine("会话不存在"); return 1; }
                o.WriteLine(fork.Id);
                return 0;
            }
            case "revert":
            {
                if (args.Length < 3 || !int.TryParse(args[2], out var idx)) { e.WriteLine("用法: session revert <id> <消息索引>"); return 1; }
                var s = await store.RevertAsync(args[1], idx);
                if (s is null) { e.WriteLine("会话不存在"); return 1; }
                o.WriteLine($"已回退到 {s.Messages.Count} 条消息（快照已保存）");
                return 0;
            }
            case "rename":
            {
                if (args.Length < 3) { e.WriteLine("用法: session rename <id> <新标题>"); return 1; }
                var ok = await store.RenameAsync(args[1], args[2]);
                o.WriteLine(ok ? "已重命名" : "会话不存在");
                return ok ? 0 : 1;
            }
            case "export":
            {
                if (args.Length < 2) { e.WriteLine("用法: session export <id>"); return 1; }
                var json = await store.ExportAsync(args[1]);
                o.WriteLine(json);
                return 0;
            }
            case "import":
            {
                var json = await Console.In.ReadToEndAsync();
                var s = await store.ImportAsync(json);
                if (s is null) { e.WriteLine("导入失败"); return 1; }
                o.WriteLine(s.Id);
                return 0;
            }
            default:
                e.WriteLine($"未知 session 子命令: {sub}");
                return 1;
        }
    }

    private static int Automation(string[] args, string ws, TextWriter o)
    {
        var store = new AutomationStore(ws);
        var sub = args.Length > 0 ? args[0].ToLowerInvariant() : "list";
        switch (sub)
        {
            case "list":
                foreach (var a in store.List()) o.WriteLine($"{a.Id}\t{(a.Enabled ? "on" : "off")}\t{a.Trigger}\t{a.Name}");
                return 0;
            case "add":
                if (args.Length < 4) { o.WriteLine("用法: automation add <名称> <提示词> <cron|event|manual> [调度]"); return 1; }
                var created = store.Add(args[1], args[2], args[3], args.Length > 4 ? args[4] : null);
                o.WriteLine(created.Id);
                return 0;
            case "remove":
                if (args.Length < 2) return 1;
                o.WriteLine(store.Remove(args[1]) ? "已删除" : "不存在");
                return 0;
            case "enable":
            case "disable":
                if (args.Length < 2) return 1;
                o.WriteLine(store.SetEnabled(args[1], sub == "enable") ? "已更新" : "不存在");
                return 0;
            default:
                o.WriteLine($"未知 automation 子命令: {sub}");
                return 1;
        }
    }

    private static int Worktree(string[] args, string ws, TextWriter o, TextWriter e)
    {
        var wm = new WorktreeManager(ws);
        var sub = args.Length > 0 ? args[0].ToLowerInvariant() : "list";
        switch (sub)
        {
            case "list":
                foreach (var w in wm.List()) o.WriteLine($"{w.Type}\t{w.Directory}");
                return 0;
            case "add":
                if (args.Length < 2) { e.WriteLine("用法: worktree add <目录> [分支]"); return 1; }
                var r = wm.Create(args[1], args.Length > 2 ? args[2] : null);
                o.WriteLine(r.Message);
                return r.Success ? 0 : 1;
            case "remove":
                if (args.Length < 2) { e.WriteLine("用法: worktree remove <目录>"); return 1; }
                var rm = wm.Remove(args[1], args.Contains("--force"));
                o.WriteLine(rm.Message);
                return rm.Success ? 0 : 1;
            default:
                e.WriteLine($"未知 worktree 子命令: {sub}");
                return 1;
        }
    }

    private static int Debug(string[] args, string ws, TextWriter o)
    {
        var sub = args.Length > 0 ? args[0].ToLowerInvariant() : "paths";
        if (sub == "paths")
        {
            foreach (var p in new[] { ws, Path.Combine(ws, ".opencode-net"),
                                      Path.Combine(ws, ".opencode-net", "sessions"),
                                      Path.Combine(ws, ".opencode-net", "blobs") })
                o.WriteLine(p);
            return 0;
        }
        if (sub == "policies")
        {
            var p = ProviderPolicy.Load(ws);
            o.WriteLine($"策略引擎已加载 · provider.use(openai)={p.IsProviderAllowed("openai")}");
            return 0;
        }
        if (sub == "db")
            return DebugDb(args[1..], ws, o);

        o.WriteLine($"未知 debug 子命令: {sub}（paths/policies/db）");
        return 1;
    }

    private static int DebugDb(string[] args, string ws, TextWriter o)
    {
        var action = args.Length > 0 && !args[0].StartsWith("--") ? args[0].ToLowerInvariant() : "status";
        var dbIdx = Array.IndexOf(args, "--db");
        var dbPath = dbIdx >= 0 && dbIdx + 1 < args.Length
            ? args[dbIdx + 1]
            : Path.Combine(ws, ".opencode-net", "opencode.db");
        var opts = new JsonSerializerOptions { WriteIndented = true };

        switch (action)
        {
            case "status":
            case "migrate":
            {
                var status = DatabaseMigrationRunner.Apply(dbPath);
                o.WriteLine(JsonSerializer.Serialize(new
                {
                    status.Bootstrapped,
                    tables = status.TableCount,
                    indexes = status.IndexCount,
                    applied = status.Applied.Count,
                    pending = status.Pending,
                }, opts));
                return 0;
            }
            case "schema":
                o.Write(DatabaseMigrationRunner.SchemaGenSql);
                return 0;
            case "tables":
                o.WriteLine(string.Join('\n', DatabaseMigrationRunner.Status(dbPath).Tables));
                return 0;
            case "import":
            {
                using var db = StructuredDatabase.Open(dbPath);
                var n = db.ImportFromWorkspace(ws);
                o.WriteLine($"已导入 {n} 条记录到 {dbPath}");
                return 0;
            }
            default:
                o.WriteLine($"未知 debug db 子命令: {action}（status/migrate/schema/tables/import）");
                return 1;
        }
    }
}
