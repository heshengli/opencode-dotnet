using OpenCodeNet.Core.Agents;
using OpenCodeNet.Core.Chat;
using OpenCodeNet.Core.Sessions;

namespace OpenCodeNet.Tests;

public sealed class SessionStoreTests : IDisposable
{
    private readonly TempDir _ws = new();

    public void Dispose() => _ws.Dispose();

    [Fact]
    public async Task SaveLoad_List_FindLatest_Roundtrip()
    {
        var store = new SessionStore(_ws.Root);
        Assert.Empty(store.List());

        var s1 = Session.New(AgentKind.Build, "fake-model");
        s1.Title = "第一个会话";
        s1.Messages.Add(ChatMessage.User("hi"));
        s1.Messages.Add(ChatMessage.Assistant("hello", [new ToolCall { Id = "c1", Name = "read", ArgumentsJson = """{"path":"a"}""" }]));
        s1.Messages.Add(ChatMessage.ToolResult("c1", "read", "file content"));
        s1.Messages.Add(ChatMessage.Assistant("done"));
        await store.SaveAsync(s1);

        var s2 = Session.New(AgentKind.Plan, "fake-model");
        s2.Title = "第二个会话";
        s2.Messages.Add(ChatMessage.User("plan"));
        await Task.Delay(20);
        await store.SaveAsync(s2);

        // 重新 new 一个 store 读取，验证真实落盘
        var reader = new SessionStore(_ws.Root);
        var loaded = await reader.LoadAsync(s1.Id);
        Assert.NotNull(loaded);
        Assert.Equal("第一个会话", loaded!.Title);
        Assert.Equal(4, loaded.Messages.Count);
        Assert.Equal(ChatRole.Tool, loaded.Messages[2].Role);
        Assert.Equal("c1", loaded.Messages[2].ToolCallId);
        Assert.Equal("read", loaded.Messages[1].ToolCalls![0].Name);

        var list = reader.List();
        Assert.Equal(2, list.Count);
        Assert.Equal(s2.Id, list[0].Id); // 最近更新的在前

        var latest = await reader.FindLatestAsync();
        Assert.Equal(s2.Id, latest!.Id);
        Assert.Equal(AgentKind.Plan, latest.AgentKind);
    }

    [Fact]
    public async Task Load_RejectsUnsafeOrUnknownIds()
    {
        var store = new SessionStore(_ws.Root);
        Assert.Null(await store.LoadAsync("../secret"));
        Assert.Null(await store.LoadAsync("a/b"));
        Assert.Null(await store.LoadAsync("does-not-exist"));
    }
}
