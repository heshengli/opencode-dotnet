using OpenCodeNet.Core.Config;
using OpenCodeNet.Core.Tools;

namespace OpenCodeNet.Tests;

public sealed class McpAndPluginTests : IDisposable
{
    private readonly TempDir _ws = new();
    public void Dispose() => _ws.Dispose();

    [Fact]
    public void LoadMcpServers_ParsesStdioAndHttp()
    {
        _ws.Write("opencode-net.json", """
            {
              "mcp": {
                "fs": { "type": "stdio", "command": "npx", "arguments": ["-y", "@mcp/fs"], "cwd": "/tmp" },
                "remote": { "type": "http", "url": "https://mcp.example.com/mcp" }
              }
            }
            """);
        var servers = ConfigLoader.LoadMcpServers(_ws.Root);
        Assert.Equal(2, servers.Count);
        var fs = servers.Single(s => s.Name == "fs");
        Assert.Equal("stdio", fs.Type);
        Assert.Equal("npx", fs.Command);
        Assert.Equal(2, fs.Arguments!.Count);
        Assert.Equal("/tmp", fs.WorkingDirectory);
        var remote = servers.Single(s => s.Name == "remote");
        Assert.Equal("http", remote.Type);
        Assert.Equal("https://mcp.example.com/mcp", remote.Url);
    }

    [Fact]
    public void LoadMcpServers_NoConfigReturnsEmpty()
    {
        Assert.Empty(ConfigLoader.LoadMcpServers(_ws.Root));
    }

    [Fact]
    public void LoadInstructions_CollectsAgentsMdAndInstructionFiles()
    {
        _ws.Write("AGENTS.md", "# 项目规范");
        _ws.Write(".opencode/instructions/style.md", "使用 C# 12 风格");
        _ws.Write(".opencode/instructions/testing.md", "每功能补测试");
        var list = ConfigLoader.LoadInstructions(_ws.Root);
        Assert.Equal(3, list.Count);
        Assert.Contains("# 项目规范", list);
        Assert.Contains("使用 C# 12 风格", list);
    }

    [Fact]
    public async Task CreateAllWithMcpAsync_WithoutMcpConfigReturnsBuiltIns()
    {
        await using var bundle = await BuiltInTools.CreateAllWithMcpAsync(_ws.Root);
        Assert.True(bundle.Tools.Count >= 13);
        Assert.Contains(bundle.Tools, t => t.Name == "patch");
    }
}
