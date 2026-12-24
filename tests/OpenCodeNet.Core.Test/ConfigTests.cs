using System.Text.Json;
using OpenCodeNet.Core.Config;

namespace OpenCodeNet.Tests;

public sealed class ConfigTests
{
    [Fact]
    public void ConfigLoader_Save_RoundTripsModelSettings()
    {
        using var temp = new TempDir();
        var config = new OpenCodeNetConfig
        {
            Model = "deepseek-chat",
            BaseUrl = "https://api.deepseek.com/v1",
            ApiKeyEnv = "DEEPSEEK_API_KEY",
            MaxSteps = 42,
            Temperature = 0.3,
            Permission = JsonDocument.Parse("""{"bash":{"git *":"allow"}}""").RootElement.Clone(),
        };

        ConfigLoader.Save(temp.Root, config);
        var loaded = ConfigLoader.Load(temp.Root);

        Assert.Equal("deepseek-chat", loaded.Model);
        Assert.Equal("https://api.deepseek.com/v1", loaded.BaseUrl);
        Assert.Equal("DEEPSEEK_API_KEY", loaded.ApiKeyEnv);
        Assert.Equal(42, loaded.MaxSteps);
        Assert.Equal(0.3, loaded.Temperature);
        Assert.Equal("allow", loaded.Permission!.Value.GetProperty("bash").GetProperty("git *").GetString());
    }
}
