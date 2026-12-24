using System.Text.Json;
using OpenCodeNet.Core.Acp;
using OpenCodeNet.Core.Identity;
using OpenCodeNet.Core.Providers;

namespace OpenCodeNet.Cli.Commands;

/// <summary>企业身份联合 / GitHub Copilot / ACP 的 CLI 入口。</summary>
public static class EnterpriseCommands
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static async Task<int> ExecuteAsync(
        string subcommand, string[] args, string workspace, TextWriter stdout, TextWriter stderr)
    {
        switch (subcommand)
        {
            case "identity": return await Identity(args, workspace, stdout, stderr);
            case "copilot": return await Copilot(args, workspace, stdout, stderr);
            case "acp": return await Acp(args, stdout, stderr);
            case "models-dev": return await ModelsDev(args, stdout, stderr);
            case "usage-limits": return await UsageLimits(args, workspace, stdout, stderr);
            default: return -1;
        }
    }

    // ---------- identity ----------
    private static async Task<int> Identity(string[] args, string ws, TextWriter o, TextWriter e)
    {
        var manager = new IdentityManager(ws);
        var action = args.Length > 0 ? args[0].ToLowerInvariant() : "list";
        var id = args.Length > 1 ? args[1] : "";
        switch (action)
        {
            case "list":
                o.WriteLine(JsonSerializer.Serialize(manager.LoadConfigs().Values.Select(c => new
                {
                    c.Id, c.Name, c.Type, c.Issuer, c.ClientId,
                    connected = manager.GetCredential(c.Id, c) is not null,
                }).ToList(), JsonOpts));
                return 0;
            case "token":
                if (string.IsNullOrEmpty(id)) { e.WriteLine("用法: identity token <id>"); return 1; }
                try { o.WriteLine(await manager.GetTokenAsync(id)); return 0; }
                catch (IdentitySignInRequiredException ex) { e.WriteLine(ex.Message); return 1; }
            case "signout":
                if (string.IsNullOrEmpty(id)) { e.WriteLine("用法: identity signout <id>"); return 1; }
                o.WriteLine(manager.SignOut(id) ? $"已退出 identity:{id}" : $"identity:{id} 未登录");
                return 0;
            case "signin":
                if (string.IsNullOrEmpty(id)) { e.WriteLine("用法: identity signin <id>"); return 1; }
                var cfg = manager.FindConfig(id);
                if (cfg.Type == IdentityKind.Command)
                    o.WriteLine(JsonSerializer.Serialize(await manager.SignInCommandAsync(id), JsonOpts));
                else
                    o.WriteLine(JsonSerializer.Serialize(await manager.SignInOidcAsync(id), JsonOpts));
                return 0;
            default:
                e.WriteLine("用法: identity <list|token|signin|signout> [id]");
                return 1;
        }
    }

    // ---------- copilot ----------
    private static string TokenPath(string ws) => Path.Combine(ws, ".opencode-net", "copilot-token.txt");

    private static async Task<int> Copilot(string[] args, string ws, TextWriter o, TextWriter e)
    {
        var provider = new GitHubCopilotProvider();
        var action = args.Length > 0 ? args[0].ToLowerInvariant() : "models";
        switch (action)
        {
            case "login":
            {
                var device = await provider.StartDeviceLoginAsync();
                o.WriteLine($"打开 {device.VerificationUri} 并输入验证码: {device.UserCode}");
                var token = await provider.PollDeviceTokenAsync(device.DeviceCode, device.Interval);
                Directory.CreateDirectory(Path.GetDirectoryName(TokenPath(ws))!);
                File.WriteAllText(TokenPath(ws), token.AccessToken);
                o.WriteLine($"Copilot 登录成功 (chat_enabled={token.ChatEnabled})");
                return 0;
            }
            case "models":
            {
                var token = File.Exists(TokenPath(ws)) ? File.ReadAllText(TokenPath(ws)).Trim() : null;
                if (string.IsNullOrEmpty(token)) { e.WriteLine("请先运行 copilot login"); return 1; }
                o.WriteLine(JsonSerializer.Serialize(await provider.DiscoverModelCatalogAsync(token), JsonOpts));
                return 0;
            }
            case "catalog":
            {
                var token = File.Exists(TokenPath(ws)) ? File.ReadAllText(TokenPath(ws)).Trim() : null;
                if (string.IsNullOrEmpty(token)) { e.WriteLine("请先运行 copilot login"); return 1; }
                o.WriteLine(JsonSerializer.Serialize(await provider.DiscoverFullCatalogAsync(token), JsonOpts));
                return 0;
            }
            case "tiers":
            {
                var token = File.Exists(TokenPath(ws)) ? File.ReadAllText(TokenPath(ws)).Trim() : null;
                if (string.IsNullOrEmpty(token)) { e.WriteLine("请先运行 copilot login"); return 1; }
                o.WriteLine(JsonSerializer.Serialize(await provider.LoadTiersAsync(token), JsonOpts));
                return 0;
            }
            case "auto":
            {
                var token = File.Exists(TokenPath(ws)) ? File.ReadAllText(TokenPath(ws)).Trim() : null;
                if (string.IsNullOrEmpty(token)) { e.WriteLine("请先运行 copilot login"); return 1; }
                var prompt = args.Length > 1 ? args[1] : "";
                var tier = args.Length > 2 ? args[2] : null;
                o.WriteLine(JsonSerializer.Serialize(await provider.AutoRouteAsync(token, prompt, tier: tier), JsonOpts));
                return 0;
            }
            default:
                e.WriteLine("用法: copilot <login|models|catalog|tiers|auto>");
                return 1;
        }
    }

    // ---------- models.dev / usage-limits ----------
    private static async Task<int> ModelsDev(string[] args, TextWriter o, TextWriter e)
    {
        var action = args.Length > 0 ? args[0].ToLowerInvariant() : "catalog";
        var target = args.Length > 1 ? args[1] : null;
        if (action == "file" && string.IsNullOrEmpty(target)) { e.WriteLine("用法: models-dev file <path>"); return 1; }
        var snapshots = await OpenCodeNet.Core.Providers.ModelsDevCatalog.LoadAsync(
            url: action == "url" ? target : null,
            file: action == "file" ? target : null);
        o.WriteLine(JsonSerializer.Serialize(snapshots, JsonOpts));
        return 0;
    }

    private static async Task<int> UsageLimits(string[] args, string ws, TextWriter o, TextWriter e)
    {
        var workspaceId = args.Length > 0 ? args[0] : null;
        var token = Environment.GetEnvironmentVariable("OPENCODE_API_KEY") ??
                    (File.Exists(TokenPath(ws)) ? File.ReadAllText(TokenPath(ws)).Trim() : null);
        if (string.IsNullOrEmpty(workspaceId) || string.IsNullOrEmpty(token))
        {
            e.WriteLine("用法: usage-limits <workspaceID>（需 OPENCODE_API_KEY 或 copilot token）");
            return 1;
        }
        try
        {
            var info = await new OpenCodeNet.Core.Providers.UsageLimitsService().GetAsync(
                token, workspaceId,
                args.Length > 1 ? args[1] : null,
                args.Length > 2 ? args[2] : null);
            o.WriteLine(JsonSerializer.Serialize(info, JsonOpts));
            return 0;
        }
        catch (OpenCodeNet.Core.Providers.UsageLimitsUnavailableException ex)
        {
            e.WriteLine(ex.Message);
            return 1;
        }
    }

    // ---------- acp ----------
    private sealed class ConsolePeer(TextWriter output) : IAcpPeer
    {
        public Task NotifyAsync(string method, object parameters, CancellationToken ct = default)
        {
            var json = JsonSerializer.Serialize(new { jsonrpc = "2.0", method, @params = parameters },
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            output.WriteLine(json);
            return Task.CompletedTask;
        }

        public Task<JsonElement> RequestAsync(string method, JsonElement parameters, CancellationToken ct = default) =>
            Task.FromResult(JsonSerializer.SerializeToElement(new { }));
    }

    private static async Task<int> Acp(string[] args, TextWriter o, TextWriter e)
    {
        var action = args.Length > 0 ? args[0].ToLowerInvariant() : "serve";
        var agent = new AcpLocalAgent((_, text, _) => Task.FromResult($"[OpenCodeNet ACP] {text}"));
        var peer = new ConsolePeer(o);
        var server = agent.CreateServer(peer);
        if (action == "initialize")
        {
            var resp = await server.HandleLineAsync(
                "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{}}", peer);
            if (resp is not null) o.WriteLine(resp);
            return 0;
        }
        if (action == "serve")
        {
            await using var duplex = new AcpDuplexPeer(Console.In, o);
            await duplex.RunAsync(server);
            return 0;
        }
        e.WriteLine("用法: acp <serve|initialize>");
        return 1;
    }
}
