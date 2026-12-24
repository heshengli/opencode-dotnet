using OpenCodeNet.Core.Chat;
using OpenCodeNet.Core.Sessions;

namespace OpenCodeNet.Tests;

public sealed class SessionV2Tests : IDisposable
{
    private readonly TempDir _ws = new();
    private readonly SessionStore _store;

    public SessionV2Tests() => _store = new SessionStore(_ws.Root);

    public void Dispose() => _ws.Dispose();

    [Fact]
    public async Task Search_MatchesAllWords()
    {
        var s = Session.New(OpenCodeNet.Core.Agents.AgentKind.Build, "m");
        s.Title = "实现 HTTP 服务端";
        s.Messages.Add(ChatMessage.User("配置 ASP.NET Core 路由"));
        await _store.SaveAsync(s);

        Assert.Single(_store.Search("http 路由"));
        Assert.Single(_store.Search("HTTP"));
        Assert.Empty(_store.Search("http python")); // all-words 必须全部命中
        var hit = _store.Search("http 路由").Single();
        Assert.Equal(s.Id, hit.Id);
        Assert.NotNull(hit.Snippet);
    }

    [Fact]
    public async Task Fork_CopiesPrefixIntoNewSession()
    {
        var s = Session.New(OpenCodeNet.Core.Agents.AgentKind.Build, "m");
        s.Title = "原会话";
        s.Messages.Add(ChatMessage.User("第一句"));
        s.Messages.Add(ChatMessage.Assistant("回复一"));
        s.Messages.Add(ChatMessage.User("第二句"));
        await _store.SaveAsync(s);

        var fork = await _store.ForkAsync(s.Id, 2);
        Assert.NotNull(fork);
        Assert.NotEqual(s.Id, fork.Id);
        Assert.Contains("(fork)", fork.Title);
        Assert.Equal(2, fork.Messages.Count);
        Assert.Equal("第一句", fork.Messages[0].Content);
        Assert.Equal(3, (await _store.LoadAsync(s.Id))!.Messages.Count);
    }

    [Fact]
    public async Task Revert_TruncatesAndSavesSnapshot()
    {
        var s = Session.New(OpenCodeNet.Core.Agents.AgentKind.Build, "m");
        s.Messages.Add(ChatMessage.User("A"));
        s.Messages.Add(ChatMessage.Assistant("B"));
        s.Messages.Add(ChatMessage.User("C"));
        await _store.SaveAsync(s);

        var reverted = await _store.RevertAsync(s.Id, 1);
        Assert.NotNull(reverted);
        Assert.Single(reverted.Messages);
        Assert.True(Directory.Exists(Path.Combine(_ws.Root, ".opencode-net", "sessions", "snapshots")));
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(_ws.Root, ".opencode-net", "sessions", "snapshots"), "*.json"));
    }

    [Fact]
    public async Task RenameAndEditMessage()
    {
        var s = Session.New(OpenCodeNet.Core.Agents.AgentKind.Build, "m");
        s.Title = "旧标题";
        s.Messages.Add(ChatMessage.User("旧内容"));
        await _store.SaveAsync(s);

        Assert.True(await _store.RenameAsync(s.Id, "新标题"));
        Assert.True(await _store.EditMessageAsync(s.Id, 0, "新内容"));
        var loaded = await _store.LoadAsync(s.Id);
        Assert.Equal("新标题", loaded!.Title);
        Assert.Equal("新内容", loaded.Messages[0].Content);
    }
}
