using OpenCodeNet.Core.Agents;
using OpenCodeNet.Core.Permissions;

namespace OpenCodeNet.Tests;

/// <summary>对齐上游 config/policy 与 permission 规则的持久化/损坏容错边界。</summary>
public sealed class PermissionRuleStoreBoundaryTests
{
    [Fact]
    public void List_MissingOrCorruptedFile_ReturnsEmpty()
    {
        using var ws = new TempDir();
        var store = new PermissionRuleStore(ws.Root);
        Assert.Empty(store.List());
        Directory.CreateDirectory(store.DirectoryPath);
        File.WriteAllText(store.FilePath, "{ broken json");
        Assert.Empty(store.List());
    }

    [Fact]
    public void Add_PersistsAcrossInstances_AndTrimsFields()
    {
        using var ws = new TempDir();
        var first = new PermissionRuleStore(ws.Root).Add("  bash  ", "  git *  ", PermissionBehavior.Allow, "  note  ");
        Assert.Equal("bash", first.Tool);
        Assert.Equal("git *", first.Pattern);
        Assert.Equal("note", first.Note);

        var reloaded = new PermissionRuleStore(ws.Root).List();
        Assert.Single(reloaded);
        Assert.Equal(first.Id, reloaded[0].Id);
        Assert.Equal(PermissionBehavior.Allow, reloaded[0].Behavior);
        Assert.False(File.Exists(new PermissionRuleStore(ws.Root).FilePath + ".tmp"));
    }

    [Fact]
    public void Add_BlankNote_BecomesNull()
    {
        using var ws = new TempDir();
        var store = new PermissionRuleStore(ws.Root);
        Assert.Null(store.Add("read", "*.md", PermissionBehavior.Allow, "   ").Note);
    }

    [Fact]
    public void Remove_IsCaseInsensitive_AndReturnsFalseWhenMissing()
    {
        using var ws = new TempDir();
        var store = new PermissionRuleStore(ws.Root);
        var rule = store.Add("bash", "git *", PermissionBehavior.Deny);
        Assert.False(store.Remove("no-such-id"));
        Assert.True(store.Remove(rule.Id.ToUpperInvariant()));
        Assert.Empty(store.List());
    }

    [Fact]
    public void Clear_DeletesFile_AndAllowsReAdd()
    {
        using var ws = new TempDir();
        var store = new PermissionRuleStore(ws.Root);
        store.Add("bash", "git *", PermissionBehavior.Allow);
        Assert.True(File.Exists(store.FilePath));
        store.Clear();
        Assert.False(File.Exists(store.FilePath));
        Assert.Empty(store.List());
        store.Add("read", "*", PermissionBehavior.Allow);
        Assert.Single(store.List());
    }

    [Fact]
    public void FromConfig_WithSavedRules_SavedDenyOverridesConfigAllow()
    {
        using var ws = new TempDir();
        var store = new PermissionRuleStore(ws.Root);
        store.Add("bash", "rm *", PermissionBehavior.Deny);
        var cfg = System.Text.Json.JsonDocument.Parse("""{"bash":{"*":"allow"}}""");
        var svc = PermissionService.FromConfig(cfg.RootElement, store.List());
        Assert.Equal(PermissionBehavior.Deny, svc.Decide("bash", "rm -rf tmp", false, AgentKind.Build));
        Assert.Equal(PermissionBehavior.Allow, svc.Decide("bash", "git status", false, AgentKind.Build));
    }
}
