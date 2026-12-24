using OpenCodeNet.Core.Config;

namespace OpenCodeNet.Tests;

public sealed class ProviderPolicyTests
{
    [Fact]
    public void DefaultPolicy_AllowsEverything()
    {
        var p = ProviderPolicy.LoadFromJson("{}");
        Assert.True(p.IsProviderAllowed("openai"));
        Assert.True(p.IsMcpAllowed("fs"));
    }

    [Fact]
    public void DenyAndLastMatchWins()
    {
        var json = """
            {
              "experimental": {
                "policies": [
                  { "effect": "deny", "action": "provider.use", "resource": "company-*" },
                  { "effect": "allow", "action": "provider.use", "resource": "company-eu" }
                ]
              }
            }
            """;
        var p = ProviderPolicy.LoadFromJson(json);
        Assert.False(p.IsProviderAllowed("company-us"));
        Assert.True(p.IsProviderAllowed("company-eu"));
        Assert.True(p.IsProviderAllowed("openai"));
    }

    [Fact]
    public void WildcardMatch_IsCaseInsensitive()
    {
        Assert.True(ProviderPolicy.WildcardMatch("shell:sudo *", "shell:sudo rm -rf"));
        Assert.True(ProviderPolicy.WildcardMatch("OPENAI", "openai"));
        Assert.False(ProviderPolicy.WildcardMatch("openai", "anthropic"));
    }

    [Fact]
    public void InvalidAction_IsDropped()
    {
        var json = """{"experimental":{"policies":[{"effect":"deny","action":"unknown.action","resource":"*"}]}}""";
        var p = ProviderPolicy.LoadFromJson(json);
        Assert.True(p.IsProviderAllowed("openai"));
    }
}
