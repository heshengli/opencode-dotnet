using System.Diagnostics;
using System.Text.Json;
using OpenCodeNet.Client;
using OpenCodeNet.Core.Config;

namespace OpenCodeNet.Cli.Commands;

/// <summary>
/// 对齐 origin/dev packages/cli/src/commands/commands.ts 的管理命令：
/// service / reload / upgrade / uninstall / pair / acp / machine / auth / mcp / plugin。
/// 纯本地逻辑与 HTTP 调用，输出写入 TextWriter 便于测试。
/// </summary>
public static class ManagementCommands
{
    public static async Task<int> ExecuteAsync(
        string command, string[] args, string workspaceRoot, TextWriter stdout, TextWriter stderr)
    {
        switch (command.ToLowerInvariant())
        {
            case "service": return Service(args, stdout, stderr);
            case "reload": return Reload(args, workspaceRoot, stdout);
            case "upgrade": return Upgrade(args, stdout);
            case "uninstall": return Uninstall(args, workspaceRoot, stdout);
            case "pair": return Pair(args, stdout);
            case "acp": return Acp(args, stdout);
            case "machine": return Machine(args, workspaceRoot, stdout);
            case "auth": return Auth(args, workspaceRoot, stdout);
            case "mcp": return Mcp(args, workspaceRoot, stdout, stderr);
            case "plugin": return Plugin(args, workspaceRoot, stdout, stderr);
            default: return -1;
        }
    }

    private static string? ServerUrl(string[] args)
    {
        var idx = Array.FindIndex(args, a => a == "--base-url" || a == "--url");
        if (idx >= 0 && idx + 1 < args.Length) return args[idx + 1];
        return Environment.GetEnvironmentVariable("OPENCODE_NET_SERVER") ?? "http://127.0.0.1:4096";
    }

    private static async Task<(bool Ok, string Detail)> ProbeAsync(string url)
    {
        try
        {
            var client = new OpenCodeClient(url);
            var info = await client.Server.GetInfoAsync();
            return (true, $"running · {url} · {info?.GetType().Name ?? "ok"}");
        }
        catch (Exception ex) { return (false, $"stopped · {url} · {ex.Message}"); }
    }

    private static int Service(string[] args, TextWriter o, TextWriter e)
    {
        var sub = args.Length > 0 ? args[0].ToLowerInvariant() : "status";
        var url = ServerUrl(args) ?? "http://127.0.0.1:4096";
        switch (sub)
        {
            case "status":
            {
                var (ok, detail) = ProbeAsync(url).GetAwaiter().GetResult();
                o.WriteLine(detail);
                return ok ? 0 : 1;
            }
            case "start":
                o.WriteLine($"后台服务器启动请运行: opencodenet serve {url}（本构建不安装系统服务）");
                return 0;
            case "stop":
            case "restart":
                o.WriteLine($"{sub}: 未托管系统服务，若 {url} 正在运行请直接结束对应进程。");
                return 0;
            case "get":
                o.WriteLine(JsonSerializer.Serialize(new { serverUrl = url, mode = "manual" }, new JsonSerializerOptions { WriteIndented = true }));
                return 0;
            case "set":
            case "unset":
                o.WriteLine($"服务配置 {sub}：设置环境变量 OPENCODE_NET_SERVER={url}（本构建不持久化系统服务配置）。");
                return 0;
            default:
                e.WriteLine($"未知 service 子命令: {sub}（start/restart/status/stop/get/set/unset）");
                return 1;
        }
    }

    private static int Reload(string[] args, string ws, TextWriter o)
    {
        try
        {
            var cfg = ConfigLoader.Load(ws);
            o.WriteLine($"配置已重新加载：model={cfg.Model ?? "(未设置)"} · mcp={ConfigLoader.LoadMcpServers(ws).Count} · instructions={ConfigLoader.LoadInstructions(ws).Count}");
            return 0;
        }
        catch (Exception ex) { o.WriteLine($"配置加载失败: {ex.Message}"); return 1; }
    }

    private static int Upgrade(string[] args, TextWriter o)
    {
        var target = args.Length > 0 ? args[0] : "latest";
        o.WriteLine($"当前构建版本号见 VERSION 文件。升级到 {target} 请重新获取源码/安装包并运行 dotnet build（本学习型实现不含自动更新器）。");
        return 0;
    }

    private static int Uninstall(string[] args, string ws, TextWriter o)
    {
        var dry = args.Contains("--dry-run");
        var dir = Path.Combine(ws, ".opencode-net");
        o.WriteLine($"{(dry ? "[dry-run] " : "")}保留会话数据、配置与状态目录: {dir}");
        o.WriteLine("卸载只需删除程序目录；不会删除 .opencode-net 与 opencode-net.json。");
        return 0;
    }

    private static int Pair(string[] args, TextWriter o)
    {
        var url = ServerUrl(args);
        o.WriteLine($"浏览器/应用连接地址: {url}");
        o.WriteLine($"SSE 事件流: {url}/api/event");
        o.WriteLine("说明：本实现提供本地 HTTP API，不含云端一次性配对码。");
        return 0;
    }

    private static int Acp(string[] args, TextWriter o)
    {
        o.WriteLine("ACP（Agent Client Protocol）服务端尚未实现；当前可通过 `opencodenet serve` 使用 HTTP/SSE 接口。");
        return 0;
    }

    private static int Machine(string[] args, string ws, TextWriter o)
    {
        var sub = args.Length > 0 ? args[0].ToLowerInvariant() : "list";
        var path = Path.Combine(ws, ".opencode-net", "machines.json");
        var list = File.Exists(path)
            ? JsonSerializer.Deserialize<List<string>>(File.ReadAllText(path)) ?? [] : [];
        switch (sub)
        {
            case "list":
                o.WriteLine(list.Count == 0 ? "未配置远程机器" : string.Join("\n", list));
                return 0;
            case "add":
                if (args.Length < 2) { o.WriteLine("用法: machine add <名称>"); return 1; }
                if (!list.Contains(args[1])) list.Add(args[1]);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, JsonSerializer.Serialize(list));
                o.WriteLine($"已添加机器: {args[1]}");
                return 0;
            case "remove":
                if (args.Length < 2) { o.WriteLine("用法: machine remove <名称>"); return 1; }
                if (list.Remove(args[1])) File.WriteAllText(path, JsonSerializer.Serialize(list));
                o.WriteLine($"已移除机器: {args[1]}");
                return 0;
            default:
                o.WriteLine($"未知 machine 子命令: {sub}（list/add/remove）");
                return 1;
        }
    }

    private static int Auth(string[] args, string ws, TextWriter o)
    {
        var sub = args.Length > 0 ? args[0].ToLowerInvariant() : "list";
        var accountPath = Path.Combine(ws, ".opencode-net", "account.json");
        var credPath = Path.Combine(ws, ".opencode-net", "credentials.json");
        switch (sub)
        {
            case "list":
                o.WriteLine(File.Exists(accountPath) ? "OpenCode: 已连接账号" : "OpenCode: 未连接（匿名）");
                o.WriteLine(File.Exists(credPath) ? $"提供商凭据: {File.ReadAllText(credPath).Length} bytes" : "提供商凭据: 无");
                return 0;
            case "login":
                o.WriteLine("连接账号请运行 `opencodenet connect opencode` 或在桌面端点击「连接 OpenCode 账号」。");
                return 0;
            case "logout":
                if (File.Exists(accountPath)) File.Delete(accountPath);
                o.WriteLine("已退出 OpenCode 账号");
                return 0;
            case "switch":
                o.WriteLine("多账号切换暂未实现（当前仅支持单一账号）。");
                return 0;
            default:
                o.WriteLine($"未知 auth 子命令: {sub}（list/login/logout/switch）");
                return 1;
        }
    }

    private static int Mcp(string[] args, string ws, TextWriter o, TextWriter e)
    {
        var sub = args.Length > 0 ? args[0].ToLowerInvariant() : "list";
        var path = Path.Combine(ws, "opencode-net.json");
        var servers = ConfigLoader.LoadMcpServers(ws).ToDictionary(s => s.Name);
        if (sub == "list")
        {
            foreach (var s in servers.Values) o.WriteLine($"{s.Name}\t{s.Type}\t{s.Command ?? s.Url}");
            if (servers.Count == 0) o.WriteLine("未配置 MCP 服务器");
            return 0;
        }
        if (sub == "add")
        {
            if (args.Length < 3) { e.WriteLine("用法: mcp add <名称> <命令或URL> [-- http|stdio]"); return 1; }
            var name = args[1];
            var isHttp = args.Contains("http") || args[1].StartsWith("http", StringComparison.OrdinalIgnoreCase);
            using var doc = File.Exists(path) ? JsonDocument.Parse(File.ReadAllText(path)) : JsonDocument.Parse("{}");
            var root = new Dictionary<string, object?>();
            foreach (var p in doc.RootElement.EnumerateObject())
                root[p.Name] = JsonSerializer.Deserialize<object>(p.Value.GetRawText());
            var mcpObj = root.TryGetValue("mcp", out var m) && m is JsonElement
                ? JsonSerializer.Deserialize<Dictionary<string, object?>>(((JsonElement)m).GetRawText()) ?? []
                : [];
            mcpObj[name] = isHttp
                ? new Dictionary<string, object?> { ["type"] = "http", ["url"] = args[2] }
                : new Dictionary<string, object?> { ["type"] = "stdio", ["command"] = args[2] };
            root["mcp"] = mcpObj;
            File.WriteAllText(path, JsonSerializer.Serialize(root, new JsonSerializerOptions { WriteIndented = true }));
            o.WriteLine($"已添加 MCP 服务器: {name}");
            return 0;
        }
        if (sub == "remove")
        {
            if (args.Length < 2 || !servers.ContainsKey(args[1])) { e.WriteLine("MCP 服务器不存在"); return 1; }
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = new Dictionary<string, object?>();
            foreach (var p in doc.RootElement.EnumerateObject())
                root[p.Name] = JsonSerializer.Deserialize<object>(p.Value.GetRawText());
            if (root.TryGetValue("mcp", out var m) && m is JsonElement)
            {
                var mcpObj = JsonSerializer.Deserialize<Dictionary<string, object?>>(((JsonElement)m).GetRawText()) ?? [];
                mcpObj.Remove(args[1]);
                root["mcp"] = mcpObj;
                File.WriteAllText(path, JsonSerializer.Serialize(root, new JsonSerializerOptions { WriteIndented = true }));
            }
            o.WriteLine($"已移除 MCP 服务器: {args[1]}");
            return 0;
        }
        if (sub == "logout") { o.WriteLine("MCP OAuth 凭据清理：删除 .opencode-net/ 下对应凭据文件。"); return 0; }
        e.WriteLine($"未知 mcp 子命令: {sub}（list/add/remove/logout）");
        return 1;
    }

    private static int Plugin(string[] args, string ws, TextWriter o, TextWriter e)
    {
        var sub = args.Length > 0 ? args[0].ToLowerInvariant() : "list";
        var dir = Path.Combine(ws, ".opencode-net", "plugins");
        if (sub == "list")
        {
            o.WriteLine(Directory.Exists(dir)
                ? string.Join("\n", Directory.GetDirectories(dir).Select(Path.GetFileName))
                : "未安装插件");
            return 0;
        }
        if (sub == "add")
        {
            if (args.Length < 2) { e.WriteLine("用法: plugin add <名称|路径>"); return 1; }
            Directory.CreateDirectory(dir);
            var dest = Path.Combine(dir, Path.GetFileName(args[1].TrimEnd('/', '\\')));
            Directory.CreateDirectory(dest);
            File.WriteAllText(Path.Combine(dest, "plugin.json"),
                JsonSerializer.Serialize(new { name = Path.GetFileName(dest), source = args[1] }, new JsonSerializerOptions { WriteIndented = true }));
            o.WriteLine($"已登记插件: {dest}");
            return 0;
        }
        if (sub == "remove")
        {
            if (args.Length < 2) { e.WriteLine("用法: plugin remove <名称>"); return 1; }
            var dest = Path.Combine(dir, args[1]);
            if (!Directory.Exists(dest)) { e.WriteLine("插件不存在"); return 1; }
            Directory.Delete(dest, recursive: true);
            o.WriteLine($"已移除插件: {args[1]}");
            return 0;
        }
        if (sub == "check") { o.WriteLine("插件更新检查：本学习型实现不连接插件市场。"); return 0; }
        e.WriteLine($"未知 plugin 子命令: {sub}（list/add/remove/check）");
        return 1;
    }
}
