using OpenCodeNet.Cli.Commands;
using OpenCodeNet.Core.Config;

namespace OpenCodeNet.Tests;

public sealed class ManagementCommandsTests : IDisposable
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
    public async Task Reload_Upgrade_Uninstall_Pair_Acp()
    {
        var r = await Run("reload");
        Assert.Equal(0, r.Code);
        Assert.Contains("配置已重新加载", r.Out);

        Assert.Equal(0, (await Run("upgrade")).Code);
        Assert.Equal(0, (await Run("uninstall", "--dry-run")).Code);
        Assert.Contains("保留会话数据", (await Run("uninstall")).Out);
        Assert.Contains("api/event", (await Run("pair")).Out);
        Assert.Equal(0, (await Run("acp")).Code);
    }

    [Fact]
    public async Task Service_Status_And_Get()
    {
        var get = await Run("service", "get", "--url", "http://127.0.0.1:4096");
        Assert.Equal(0, get.Code);
        Assert.Contains("serverUrl", get.Out);
        Assert.Equal(0, (await Run("service", "start")).Code);
        Assert.Equal(0, (await Run("service", "stop")).Code);
    }

    [Fact]
    public async Task Machine_Add_List_Remove()
    {
        Assert.Equal(0, (await Run("machine", "add", "gpu-1")).Code);
        Assert.Contains("gpu-1", (await Run("machine", "list")).Out);
        Assert.Equal(0, (await Run("machine", "remove", "gpu-1")).Code);
        Assert.DoesNotContain("gpu-1", (await Run("machine", "list")).Out);
    }

    [Fact]
    public async Task Mcp_Add_Remove_PersistsConfig()
    {
        Assert.Equal(0, (await Run("mcp", "add", "fs", "npx", "stdio")).Code);
        Assert.Contains("fs", (await Run("mcp", "list")).Out);
        Assert.Single(ConfigLoader.LoadMcpServers(_ws.Root));

        Assert.Equal(0, (await Run("mcp", "remove", "fs")).Code);
        Assert.Empty(ConfigLoader.LoadMcpServers(_ws.Root));
    }

    [Fact]
    public async Task Plugin_Add_List_Remove()
    {
        Assert.Equal(0, (await Run("plugin", "add", "demo-plugin")).Code);
        Assert.Contains("demo-plugin", (await Run("plugin", "list")).Out);
        Assert.Equal(0, (await Run("plugin", "remove", "demo-plugin")).Code);
        Assert.DoesNotContain("demo-plugin", (await Run("plugin", "list")).Out);
    }

    [Fact]
    public async Task Auth_Logout_ClearsAccount()
    {
        var path = Path.Combine(_ws.Root, ".opencode-net", "account.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{}");
        Assert.Equal(0, (await Run("auth", "logout")).Code);
        Assert.False(File.Exists(path));
    }
}
