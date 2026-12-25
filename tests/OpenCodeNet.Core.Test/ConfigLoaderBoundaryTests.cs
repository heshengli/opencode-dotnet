using System.Text.Json;
using OpenCodeNet.Core.Config;

namespace OpenCodeNet.Tests;

/// <summary>对齐上游 config/discovery、config/normalization、config/overlay、config/watch 的边界场景。</summary>
public sealed class ConfigLoaderBoundaryTests
{
    [Fact]
    public void Load_MissingFile_ReturnsEmptyConfig()
    {
        using var temp = new TempDir();
        var cfg = ConfigLoader.Load(temp.Root);
        Assert.Null(cfg.Model);
        Assert.Null(cfg.BaseUrl);
        Assert.Null(cfg.ApiKeyEnv);
        Assert.Null(cfg.MaxSteps);
        Assert.Null(cfg.Temperature);
        Assert.Null(cfg.Permission);
        Assert.Null(cfg.Mcp);
    }

    [Fact]
    public void Load_SupportsComments_TrailingCommas_AndCaseInsensitiveKeys()
    {
        using var temp = new TempDir();
        temp.Write(ConfigLoader.FileName, """
        {
          // 注释
          "Model": "qwen-max",
          "maxSteps": 12,
          "temperature": 0.7,
        }
        """);
        var cfg = ConfigLoader.Load(temp.Root);
        Assert.Equal("qwen-max", cfg.Model);
        Assert.Equal(12, cfg.MaxSteps);
        Assert.Equal(0.7, cfg.Temperature);
    }

    [Fact]
    public void Load_InvalidJson_ThrowsInvalidOperationWithFileName()
    {
        using var temp = new TempDir();
        temp.Write(ConfigLoader.FileName, "{ not json");
        var ex = Assert.Throws<InvalidOperationException>(() => ConfigLoader.Load(temp.Root));
        Assert.Contains(ConfigLoader.FileName, ex.Message);
        Assert.IsType<JsonException>(ex.InnerException);
    }

    [Fact]
    public void Save_IsAtomic_AndOverwritesExisting()
    {
        using var temp = new TempDir();
        ConfigLoader.Save(temp.Root, new OpenCodeNetConfig { Model = "first" });
        ConfigLoader.Save(temp.Root, new OpenCodeNetConfig { Model = "second", MaxSteps = 7 });
        Assert.False(File.Exists(Path.Combine(temp.Root, ConfigLoader.FileName + ".tmp")));
        Assert.Equal("second", ConfigLoader.Load(temp.Root).Model);
        Assert.Equal(7, ConfigLoader.Load(temp.Root).MaxSteps);
    }

    [Fact]
    public void LoadAgentsMd_ReturnsNullWhenMissing_AndContentWhenPresent()
    {
        using var temp = new TempDir();
        Assert.Null(ConfigLoader.LoadAgentsMd(temp.Root));
        temp.Write("AGENTS.md", "# Rules\nBe concise.\n");
        Assert.Contains("Be concise.", ConfigLoader.LoadAgentsMd(temp.Root)!);
    }

    [Fact]
    public void LoadInstructions_MergesAgentsMd_AndBothInstructionDirsInOrder()
    {
        using var temp = new TempDir();
        temp.Write("AGENTS.md", "agents");
        temp.Write(".opencode/instructions/01-a.md", "oc-a");
        temp.Write(".opencode/instructions/02-b.md", "oc-b");
        temp.Write(".opencode-net/instructions/03-c.md", "ocn-c");
        var list = ConfigLoader.LoadInstructions(temp.Root);
        Assert.Equal(new[] { "agents", "oc-a", "oc-b", "ocn-c" }, list);
    }

    [Fact]
    public void LoadInstructions_IgnoresBlankAgentsMd_AndNonMdFiles()
    {
        using var temp = new TempDir();
        temp.Write("AGENTS.md", "   \n  ");
        temp.Write(".opencode/instructions/readme.txt", "ignored");
        temp.Write(".opencode/instructions/valid.md", "kept");
        Assert.Equal(new[] { "kept" }, ConfigLoader.LoadInstructions(temp.Root));
    }

    [Fact]
    public void LoadMcpServers_ParsesStdioAndHttp_AndSkipsNonObjectEntries()
    {
        using var temp = new TempDir();
        temp.Write(ConfigLoader.FileName, """
        {
          "mcp": {
            "local": { "command": "npx", "arguments": ["-y", "srv"], "environment": { "KEY": "v" } },
            "remote": { "type": "http", "url": "https://example.com/mcp" },
            "bad": 123
          }
        }
        """);
        var servers = ConfigLoader.LoadMcpServers(temp.Root);
        Assert.Equal(2, servers.Count);
        var local = servers.Single(s => s.Name == "local");
        Assert.Equal("stdio", local.Type);
        Assert.Equal("npx", local.Command);
        Assert.Equal(new[] { "-y", "srv" }, local.Arguments);
        Assert.Equal("v", local.Environment!["KEY"]);
        var remote = servers.Single(s => s.Name == "remote");
        Assert.Equal("http", remote.Type);
        Assert.Equal("https://example.com/mcp", remote.Url);
    }

    [Fact]
    public void LoadMcpServers_MissingOrNonObjectMcp_ReturnsEmpty()
    {
        using var temp = new TempDir();
        Assert.Empty(ConfigLoader.LoadMcpServers(temp.Root));
        temp.Write(ConfigLoader.FileName, """{"mcp": ["not", "object"]}""");
        Assert.Empty(ConfigLoader.LoadMcpServers(temp.Root));
    }
}
