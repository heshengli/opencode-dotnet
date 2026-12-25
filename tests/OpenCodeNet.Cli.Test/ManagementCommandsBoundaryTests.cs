using System.Text.Json;
using OpenCodeNet.Cli.Commands;
using OpenCodeNet.Core.Config;

namespace OpenCodeNet.Tests;

/// <summary>T3：ManagementCommands 各子命令（service/reload/upgrade/uninstall/pair/acp/machine/auth/mcp/plugin）边界与错误路径。</summary>
public sealed class ManagementCommandsBoundaryTests : IDisposable
{
    private readonly TempDir _ws = new();
    public void Dispose() => _ws.Dispose();

    private async Task<(int Code, string Out, string Err)> Run(string cmd, params string[] args)
    {
        var o = new StringWriter(); var e = new StringWriter();
        var code = await ManagementCommands.ExecuteAsync(cmd, args, _ws.Root, o, e);
        return (code, o.ToString(), e.ToString());
    }

    [Fact]
    public async Task Service_Status_StoppedPort_AndUnknownSubcommand()
    {
        var status = await Run("service", "status", "--url", "http://127.0.0.1:1");
        Assert.Equal(1, status.Code);
        Assert.Contains("stopped", status.Out);
        Assert.Contains("127.0.0.1:1", status.Out);

        var bad = await Run("service", "bogus");
        Assert.Equal(1, bad.Code);
        Assert.Contains("未知 service 子命令", bad.Err);

        Assert.Contains("未托管系统服务", (await Run("service", "restart")).Out);
        Assert.Contains("OPENCODE_NET_SERVER", (await Run("service", "set")).Out);
        Assert.Equal(0, (await Run("service", "unset", "--base-url", "http://example.invalid")).Code);
    }

    [Fact]
    public async Task Service_Get_RespectsBaseUrlAndUrlFlags()
    {
        var byUrl = await Run("service", "get", "--url", "http://localhost:4321");
        Assert.Equal(0, byUrl.Code);
        using var doc = JsonDocument.Parse(byUrl.Out);
        Assert.Equal("http://localhost:4321", doc.RootElement.GetProperty("serverUrl").GetString());
        Assert.Equal("manual", doc.RootElement.GetProperty("mode").GetString());

        var byBase = await Run("service", "get", "--base-url", "http://127.0.0.1:9999");
        Assert.Contains("http://127.0.0.1:9999", byBase.Out);
    }

    [Fact]
    public async Task Reload_MalformedConfig_ReturnsOne()
    {
        _ws.Write("opencode-net.json", "{invalid-json");
        var r = await Run("reload");
        Assert.Equal(1, r.Code);
        Assert.Contains("配置加载失败", r.Out);
    }

    [Fact]
    public async Task Upgrade_Pair_And_Acp_IncludeTargetAndEndpoints()
    {
        var up = await Run("upgrade", "v9.9.9");
        Assert.Equal(0, up.Code);
        Assert.Contains("v9.9.9", up.Out);

        var pair = await Run("pair", "--url", "http://127.0.0.1:7788");
        Assert.Equal(0, pair.Code);
        Assert.Contains("http://127.0.0.1:7788/api/event", pair.Out);

        Assert.Equal(0, (await Run("acp")).Code);
    }

    [Fact]
    public async Task Uninstall_PreservesWorkspaceData()
    {
        var data = _ws.Write(".opencode-net/account.json", "{}");
        Assert.Equal(0, (await Run("uninstall", "--dry-run")).Code);
        Assert.Equal(0, (await Run("uninstall")).Code);
        Assert.True(File.Exists(data));
        Assert.Contains("不会删除 .opencode-net", (await Run("uninstall")).Out);
    }

    [Fact]
    public async Task Machine_AddDuplicateAndMissingArgs()
    {
        Assert.Contains("未配置远程机器", (await Run("machine", "list")).Out);
        Assert.Equal(0, (await Run("machine", "add", "gpu-1")).Code);
        Assert.Equal(0, (await Run("machine", "add", "gpu-1")).Code);
        var list = await Run("machine", "list");
        Assert.Equal("gpu-1", list.Out.Trim());

        Assert.Equal(1, (await Run("machine", "add")).Code);
        Assert.Equal(1, (await Run("machine", "remove")).Code);
        Assert.Equal(1, (await Run("machine", "unknown")).Code);
        Assert.Equal(0, (await Run("machine", "remove", "absent")).Code);
    }

    [Fact]
    public async Task Auth_ListLoginLogoutSwitchAndUnknown()
    {
        var list = await Run("auth", "list");
        Assert.Equal(0, list.Code);
        Assert.Contains("OpenCode: 未连接（匿名）", list.Out);
        Assert.Contains("提供商凭据: 无", list.Out);

        _ws.Write(".opencode-net/credentials.json", """{"openai":"sk-demo"}""");
        Assert.Contains("bytes", (await Run("auth", "list")).Out);

        Assert.Contains("connect opencode", (await Run("auth", "login")).Out);
        Assert.Contains("暂未实现", (await Run("auth", "switch")).Out);

        var account = _ws.Write(".opencode-net/account.json", "{}");
        Assert.Equal(0, (await Run("auth", "logout")).Code);
        Assert.False(File.Exists(account));

        var bad = await Run("auth", "bogus");
        Assert.Equal(1, bad.Code);
        Assert.Contains("未知 auth 子命令", bad.Out);
    }

    [Fact]
    public async Task Mcp_AddHttpAndStdio_Remove_Logout_AndValidation()
    {
        Assert.Contains("未配置 MCP 服务器", (await Run("mcp", "list")).Out);

        Assert.Equal(0, (await Run("mcp", "add", "fs", "npx", "stdio")).Code);
        Assert.Equal(0, (await Run("mcp", "add", "remote", "https://mcp.example.invalid/sse", "--", "http")).Code);
        var servers = ConfigLoader.LoadMcpServers(_ws.Root).ToDictionary(s => s.Name);
        Assert.Equal("stdio", servers["fs"].Type);
        Assert.Equal("http", servers["remote"].Type);
        Assert.Equal("https://mcp.example.invalid/sse", servers["remote"].Url);

        Assert.Equal(1, (await Run("mcp", "add", "only-name")).Code);
        Assert.Equal(1, (await Run("mcp", "remove", "absent")).Code);
        Assert.Contains("OAuth", (await Run("mcp", "logout")).Out);
        Assert.Equal(1, (await Run("mcp", "bogus")).Code);

        Assert.Equal(0, (await Run("mcp", "remove", "remote")).Code);
        Assert.DoesNotContain("remote", (await Run("mcp", "list")).Out);
    }

    [Fact]
    public async Task Plugin_AddFromPath_Check_RemoveMissing_AndValidation()
    {
        Assert.Contains("未安装插件", (await Run("plugin", "list")).Out);

        var added = await Run("plugin", "add", "C:/plugins/my-plugin");
        Assert.Equal(0, added.Code);
        Assert.Contains("my-plugin", added.Out);
        Assert.Contains("my-plugin", (await Run("plugin", "list")).Out);
        Assert.True(File.Exists(Path.Combine(_ws.Root, ".opencode-net", "plugins", "my-plugin", "plugin.json")));

        Assert.Contains("不连接插件市场", (await Run("plugin", "check")).Out);
        Assert.Equal(1, (await Run("plugin", "add")).Code);
        Assert.Equal(1, (await Run("plugin", "remove")).Code);
        Assert.Equal(1, (await Run("plugin", "remove", "absent")).Code);
        Assert.Equal(1, (await Run("plugin", "bogus")).Code);

        Assert.Equal(0, (await Run("plugin", "remove", "my-plugin")).Code);
    }

    [Fact]
    public async Task UnknownCommand_ReturnsMinusOne()
    {
        var r = await Run("not-a-management-command");
        Assert.Equal(-1, r.Code);
    }
}
