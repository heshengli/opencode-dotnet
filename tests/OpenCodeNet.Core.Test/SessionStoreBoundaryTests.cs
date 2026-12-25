using System.Text.Json;
using OpenCodeNet.Core.Agents;
using OpenCodeNet.Core.Chat;
using OpenCodeNet.Core.Sessions;

namespace OpenCodeNet.Tests;

/// <summary>对齐上游 session 存储的搜索（all words）、fork/revert、导入安全与消息编辑边界。</summary>
public sealed class SessionStoreBoundaryTests
{
    private static Session Make(string title, params ChatMessage[] messages)
    {
        var s = Session.New(AgentKind.Build, "test-model");
        s.Title = title;
        s.Messages.AddRange(messages);
        return s;
    }

    [Fact]
    public async Task SaveAndLoad_RoundTripsMessagesAndMetadata()
    {
        using var ws = new TempDir();
        using var store = new SessionStore(ws.Root);
        var s = Make("demo", ChatMessage.User("hello"),
            ChatMessage.Assistant("world", [new ToolCall { Id = "c1", Name = "bash", ArgumentsJson = "{\"cmd\":\"ls\"}" }]),
            ChatMessage.ToolResult("c1", "bash", "a.txt"));
        s.ParentId = "parent-1";

        await store.SaveAsync(s);
        var loaded = await store.LoadAsync(s.Id);

        Assert.NotNull(loaded);
        Assert.Equal("demo", loaded!.Title);
        Assert.Equal("test-model", loaded.Model);
        Assert.Equal("parent-1", loaded.ParentId);
        Assert.Equal(AgentKind.Build, loaded.AgentKind);
        Assert.Equal(3, loaded.Messages.Count);
        Assert.Equal(ChatRole.Tool, loaded.Messages[2].Role);
        Assert.Equal("c1", loaded.Messages[2].ToolCallId);
        Assert.Equal("bash", loaded.Messages[1].ToolCalls![0].Name);
    }

    [Theory]
    [InlineData("")]
    [InlineData("../escape")]
    [InlineData("bad/id")]
    [InlineData("has space")]
    [InlineData("a.b")]
    public async Task UnsafeId_IsRejectedAcrossOperations(string id)
    {
        using var ws = new TempDir();
        using var store = new SessionStore(ws.Root);
        Assert.Null(await store.LoadAsync(id));
        Assert.False(store.Delete(id));
        Assert.Equal("", store.GetPath(id));
    }

    [Fact]
    public async Task Search_RequiresAllWords_MatchesTitleAndBody_AndCapsSnippet()
    {
        using var ws = new TempDir();
        using var store = new SessionStore(ws.Root);
        var a = Make("alpha topic", ChatMessage.User("the quick brown fox"));
        var b = Make("beta", ChatMessage.User("quick fox jumps"), ChatMessage.User("brown dog"));
        await store.SaveAsync(a);
        await store.SaveAsync(b);

        // 全部关键词需命中，且可跨标题与正文
        Assert.Equal([a.Id], store.Search("alpha quick").Select(h => h.Id).ToArray());
        // 关键词分散在不同消息时命中会话，但无单条消息匹配 => MessageIndex 为 null
        var split = store.Search("quick brown").First(h => h.Id == b.Id);
        Assert.Null(split.MessageIndex);
        // 单条消息全部命中时给出索引
        var single = Assert.Single(store.Search("fox jumps"), h => h.Id == b.Id);
        Assert.Equal(0, single.MessageIndex);
        Assert.Empty(store.Search("   "));
        Assert.Empty(store.Search("alpha nonexistent"));

        var longText = Make("long", ChatMessage.User(new string('z', 300)));
        await store.SaveAsync(longText);
        var hit = Assert.Single(store.Search("long", 20), h => h.Id == longText.Id);
        Assert.Equal(200, hit.Snippet!.Length);
    }

    [Fact]
    public async Task Search_RespectsLimit()
    {
        using var ws = new TempDir();
        using var store = new SessionStore(ws.Root);
        for (var i = 0; i < 5; i++) await store.SaveAsync(Make($"s{i}", ChatMessage.User("common")));
        Assert.Equal(2, store.Search("common", 2).Count);
    }

    [Fact]
    public async Task Fork_CopiesPrefix_ClampsIndex_AndMarksTitle()
    {
        using var ws = new TempDir();
        using var store = new SessionStore(ws.Root);
        var src = Make("base", ChatMessage.User("u1"), ChatMessage.Assistant("a1"), ChatMessage.User("u2"));
        await store.SaveAsync(src);

        var fork = await store.ForkAsync(src.Id, 2);
        Assert.NotNull(fork);
        Assert.NotEqual(src.Id, fork!.Id);
        Assert.Equal("base (fork)", fork.Title);
        Assert.Equal(["u1", "a1"], fork.Messages.Select(m => m.Content ?? "").ToArray());

        var clamped = await store.ForkAsync(src.Id, 999);
        Assert.Equal(3, clamped!.Messages.Count);
        var empty = await store.ForkAsync(src.Id, -5);
        Assert.Empty(empty!.Messages);
        Assert.Null(await store.ForkAsync("missing", null));
    }

    [Fact]
    public async Task Revert_TruncatesMessages_AndWritesRecoverySnapshot()
    {
        using var ws = new TempDir();
        using var store = new SessionStore(ws.Root);
        var s = Make("rev", ChatMessage.User("u1"), ChatMessage.Assistant("a1"), ChatMessage.User("u2"));
        await store.SaveAsync(s);

        var reverted = await store.RevertAsync(s.Id, 1);
        Assert.NotNull(reverted);
        Assert.Equal(["u1"], reverted!.Messages.Select(m => m.Content ?? "").ToArray());
        Assert.Single(Directory.GetFiles(Path.Combine(store.DirectoryPath, "snapshots"), "*.json"));
        // 回退后原库已更新
        Assert.Single((await store.LoadAsync(s.Id))!.Messages);

        var clamped = await store.RevertAsync(s.Id, 999);
        Assert.Single(clamped!.Messages);
        Assert.Null(await store.RevertAsync("missing", 0));
    }

    [Fact]
    public async Task Rename_AndEditMessage_ValidateBounds()
    {
        using var ws = new TempDir();
        using var store = new SessionStore(ws.Root);
        var s = Make("  spaced  ", ChatMessage.User("first"), ChatMessage.Assistant("second"));
        await store.SaveAsync(s);

        Assert.True(await store.RenameAsync(s.Id, "  new title  "));
        Assert.True(await store.EditMessageAsync(s.Id, 0, "edited"));
        Assert.False(await store.EditMessageAsync(s.Id, -1, "x"));
        Assert.False(await store.EditMessageAsync(s.Id, 2, "x"));
        Assert.False(await store.RenameAsync("missing", "x"));

        var loaded = await store.LoadAsync(s.Id);
        Assert.Equal("new title", loaded!.Title);
        Assert.Equal("edited", loaded.Messages[0].Content);
        Assert.Equal("second", loaded.Messages[1].Content);
    }

    [Fact]
    public async Task ExportImport_RoundTrips_AndRejectsUnsafeId()
    {
        using var ws = new TempDir();
        using var store = new SessionStore(ws.Root);
        var s = Make("export", ChatMessage.User("payload"));
        await store.SaveAsync(s);

        var json = await store.ExportAsync(s.Id);
        Assert.Contains("payload", json);
        var imported = await store.ImportAsync(json);
        Assert.Equal(s.Id, imported!.Id);
        Assert.Equal("payload", (await store.LoadAsync(s.Id))!.Messages[0].Content);

        await Assert.ThrowsAsync<JsonException>(() => store.ImportAsync("not json"));
        var unsafeJson = System.Text.Json.JsonSerializer.Serialize(
            new Session { Id = "../evil" });
        await Assert.ThrowsAsync<JsonException>(() => store.ImportAsync(unsafeJson));
    }

    [Fact]
    public async Task List_AndDelete_ReflectLatestUpdates()
    {
        using var ws = new TempDir();
        using var store = new SessionStore(ws.Root);
        var first = Make("first", ChatMessage.User("a"));
        await store.SaveAsync(first);
        await Task.Delay(5);
        var second = Make("second", ChatMessage.User("b"));
        await store.SaveAsync(second);

        var list = store.List();
        Assert.Equal(2, list.Count);
        Assert.Equal(second.Id, list[0].Id);
        Assert.Equal(1, list[0].MessageCount);

        Assert.True(store.Delete(first.Id));
        Assert.False(store.Delete(first.Id));
        Assert.Null(await store.LoadAsync(first.Id));
        Assert.Equal(second.Id, (await store.FindLatestAsync())!.Id);
    }
}
