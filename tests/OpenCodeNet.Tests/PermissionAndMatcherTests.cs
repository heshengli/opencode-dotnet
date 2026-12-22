using System.Text.Json;
using OpenCodeNet.Core.Agents;
using OpenCodeNet.Core.Permissions;
using OpenCodeNet.Core.Tools;

namespace OpenCodeNet.Tests;

public sealed class PermissionAndMatcherTests
{
    [Fact]
    public void Glob_HandlesDoubleStar_AndSingleStar()
    {
        Assert.True(GlobMatcher.IsMatch("**/*.cs", "Program.cs"));
        Assert.True(GlobMatcher.IsMatch("**/*.cs", "src/a/b.cs"));
        Assert.True(GlobMatcher.IsMatch("src/**/*.ts", "src/a.ts"));
        Assert.True(GlobMatcher.IsMatch("src/**/*.ts", "src/x/y/a.ts"));
        Assert.False(GlobMatcher.IsMatch("src/**/*.ts", "lib/a.ts"));
        Assert.False(GlobMatcher.IsMatch("*.cs", "src/a.cs"));
        Assert.True(GlobMatcher.IsMatch("src/*.cs", "src/a.cs"));
    }

    [Fact]
    public void Wildcard_StarMatchesEverything()
    {
        Assert.True(Wildcard.IsMatch("git *", "git status"));
        Assert.True(Wildcard.IsMatch("*", "cat src/a.cs"));
        Assert.True(Wildcard.IsMatch("npm *", "npm run build"));
        Assert.False(Wildcard.IsMatch("git *", "npm test"));
    }

    [Fact]
    public void PlanMode_AlwaysDeniesNonReadOnly_EvenIfRuleSaysAllow()
    {
        using var doc = JsonDocument.Parse("""{"write":"allow"}""");
        var p = PermissionService.FromConfig(doc.RootElement);

        Assert.Equal(PermissionBehavior.Deny, p.Decide("write", "a.txt", isReadOnly: false, AgentKind.Plan));
        Assert.Equal(PermissionBehavior.Allow, p.Decide("write", "a.txt", isReadOnly: false, AgentKind.Build));
        Assert.Equal(PermissionBehavior.Allow, p.Decide("read", "a.txt", isReadOnly: true, AgentKind.Plan));
    }

    [Fact]
    public void ConfigRules_AreMatchedInOrder_FallbackIsReadOnlyAllowElseAsk()
    {
        using var doc = JsonDocument.Parse("""
        { "bash": { "git *": "allow", "rm *": "deny", "*": "ask" }, "read": "allow" }
        """);
        var p = PermissionService.FromConfig(doc.RootElement);

        Assert.Equal(PermissionBehavior.Allow, p.Decide("bash", "git status", false, AgentKind.Build));
        Assert.Equal(PermissionBehavior.Deny, p.Decide("bash", "rm -rf build", false, AgentKind.Build));
        Assert.Equal(PermissionBehavior.Ask, p.Decide("bash", "npm test", false, AgentKind.Build));
        Assert.Equal(PermissionBehavior.Allow, p.Decide("read", "src/a.cs", true, AgentKind.Build));
        // 未配置的工具：只读放行，可写询问
        Assert.Equal(PermissionBehavior.Ask, p.Decide("write", "src/a.cs", false, AgentKind.Build));
        Assert.Equal(PermissionBehavior.Allow, p.Decide("glob", "**/*.cs", true, AgentKind.Build));
    }

    [Fact]
    public void RememberAlways_OnlyAffectsExactFingerprint()
    {
        var p = new PermissionService();
        Assert.Equal(PermissionBehavior.Ask, p.Decide("bash", "npm test", false, AgentKind.Build));

        p.RememberAlways("bash", "npm test");
        Assert.Equal(PermissionBehavior.Allow, p.Decide("bash", "npm test", false, AgentKind.Build));
        Assert.Equal(PermissionBehavior.Ask, p.Decide("bash", "npm publish", false, AgentKind.Build));
    }
}
