using OpenCodeNet.Core.Config;

namespace OpenCodeNet.Tests;

/// <summary>对齐上游 specs/v2/provider-policy.md 的加载容错、通配符与决策边界。</summary>
public sealed class ProviderPolicyBoundaryTests
{
    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"experimental":null}""")]
    [InlineData("""{"experimental":{"policies":{}}}""")]
    [InlineData("""{"experimental":{"policies":"deny all"}}""")]
    public void LoadFromJson_MalformedOrNonArray_FallsBackToAllowAll(string json)
    {
        var p = ProviderPolicy.LoadFromJson(json);
        Assert.True(p.IsProviderAllowed("openai"));
        Assert.True(p.IsMcpAllowed("fs"));
        Assert.True(p.IsSkillAllowed("review"));
    }

    [Fact]
    public void LoadFromJson_DropsInvalidEffectAndEmptyResource()
    {
        var json = """
            {
              "experimental": {
                "policies": [
                  { "effect": "maybe", "action": "provider.use", "resource": "*" },
                  { "effect": "deny", "action": "provider.use", "resource": "" },
                  { "effect": "deny", "action": "provider.use", "resource": 42 },
                  { "effect": "deny", "action": "provider.use", "resource": "blocked" }
                ]
              }
            }
            """;
        var p = ProviderPolicy.LoadFromJson(json);
        Assert.False(p.IsProviderAllowed("blocked"));
        Assert.True(p.IsProviderAllowed("allowed"));
    }

    [Fact]
    public void Evaluate_ReturnsLastMatchingStatement()
    {
        var json = """
            {
              "experimental": {
                "policies": [
                  { "effect": "deny", "action": "tool.use", "resource": "*" },
                  { "effect": "allow", "action": "tool.use", "resource": "read:*" }
                ]
              }
            }
            """;
        var p = ProviderPolicy.LoadFromJson(json);
        var allow = p.Evaluate("tool.use", "read:file");
        var deny = p.Evaluate("tool.use", "bash");
        var none = p.Evaluate("plugin.use", "x");

        Assert.True(allow.Allowed);
        Assert.Equal("allow tool.use read:*", allow.MatchedStatement);
        Assert.False(deny.Allowed);
        Assert.Equal("deny tool.use *", deny.MatchedStatement);
        Assert.True(none.Allowed);
        Assert.Null(none.MatchedStatement);
    }

    [Fact]
    public void ConvenienceHelpers_UseDistinctActions()
    {
        var p = new ProviderPolicy([
            new PolicyStatement("deny", "provider.use", "corp-*"),
            new PolicyStatement("deny", "mcp.use", "danger"),
            new PolicyStatement("deny", "skill.use", "admin"),
        ]);
        Assert.False(p.IsProviderAllowed("corp-eu"));
        Assert.True(p.IsMcpAllowed("corp-eu"));
        Assert.False(p.IsMcpAllowed("danger"));
        Assert.True(p.IsSkillAllowed("review"));
        Assert.False(p.IsSkillAllowed("admin"));
    }

    [Theory]
    [InlineData("", "anything", false)]
    [InlineData("*", "", true)]
    [InlineData("a*b*c", "aXXbYYc", true)]
    [InlineData("a*b*c", "aXXbYY", false)]
    [InlineData("shell:*", "SHELL:RM", true)]
    [InlineData("a.b", "axb", false)]
    public void WildcardMatch_Boundaries(string pattern, string value, bool expected) =>
        Assert.Equal(expected, ProviderPolicy.WildcardMatch(pattern, value));

    [Fact]
    public void Load_ReadsWorkspaceConfigFile()
    {
        using var ws = new TempDir();
        ws.Write(ConfigLoader.FileName, """
            {
              "experimental": {
                "policies": [
                  { "effect": "deny", "action": "provider.use", "resource": "local-*" }
                ]
              }
            }
            """);
        var p = ProviderPolicy.Load(ws.Root);
        Assert.False(p.IsProviderAllowed("local-llm"));
        Assert.True(p.IsProviderAllowed("openai"));
    }
}
