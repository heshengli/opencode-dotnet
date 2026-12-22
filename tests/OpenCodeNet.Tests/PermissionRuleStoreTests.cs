using OpenCodeNet.Core.Agents;
using OpenCodeNet.Core.Permissions;

namespace OpenCodeNet.Tests;

public sealed class PermissionRuleStoreTests
{
    [Fact]
    public void AddListRemove_Works()
    {
        using var ws = new TempDir();
        var store = new PermissionRuleStore(ws.Root);

        var rule = store.Add("bash", "git status*", PermissionBehavior.Allow, "safe git");

        Assert.Single(store.List());
        Assert.Equal("safe git", store.List()[0].Note);
        Assert.True(store.Remove(rule.Id));
        Assert.Empty(store.List());
    }

    [Fact]
    public void SavedRules_OverrideConfigRules()
    {
        using var ws = new TempDir();
        var store = new PermissionRuleStore(ws.Root);
        store.Add("bash", "git status*", PermissionBehavior.Allow);

        var config = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(
            """{"bash":{"*":"ask"}}""");
        var service = PermissionService.FromConfig(config, store.List());

        var decision = service.Decide("bash", "git status --short", isReadOnly: false, AgentKind.Build);

        Assert.Equal(PermissionBehavior.Allow, decision);
    }

    [Fact]
    public void LatestSavedRuleWins()
    {
        var rules = new[]
        {
            new SavedPermissionRule("1", "bash", "git status*", PermissionBehavior.Allow),
            new SavedPermissionRule("2", "bash", "git status*", PermissionBehavior.Deny),
        };
        var service = new PermissionService(savedRules: rules);

        var decision = service.Decide("bash", "git status", isReadOnly: false, AgentKind.Build);

        Assert.Equal(PermissionBehavior.Deny, decision);
    }
}
