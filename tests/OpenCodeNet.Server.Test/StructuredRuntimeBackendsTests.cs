using System.Text.Json;
using OpenCodeNet.Core.Agents;
using OpenCodeNet.Core.Chat;
using OpenCodeNet.Core.Sessions;
using OpenCodeNet.Persistence;

namespace OpenCodeNet.Tests;

/// <summary>验证 SessionStore / SessionInbox / InstructionAssembler 已切换到 StructuredDatabase 后端。</summary>
public sealed class StructuredRuntimeBackendsTests
{
    [Fact]
    public async Task SessionStore_PersistsToStructuredTables()
    {
        using var ws = new TempDir();
        using var store = new SessionStore(ws.Root);
        var session = Session.New(AgentKind.Build, "gpt-4.1");
        session.Title = "结构化会话";
        session.Messages.Add(new ChatMessage { Role = ChatRole.User, Content = "hello world" });
        session.Messages.Add(new ChatMessage { Role = ChatRole.Assistant, Content = "hi there" });
        await store.SaveAsync(session);

        using var db = StructuredDatabase.Open(StructuredDatabase.DefaultPath(ws.Root));
        Assert.Equal("结构化会话", db.GetSession(session.Id)?.Title);
        Assert.Equal(2, db.MessageCount(session.Id));
        Assert.Single(db.ListProjects());

        var loaded = await store.LoadAsync(session.Id);
        Assert.NotNull(loaded);
        Assert.Equal("hello world", loaded!.Messages[0].Content);
        Assert.Single(store.List());
        Assert.Single(store.Search("hello"));
        Assert.True(await store.RenameAsync(session.Id, "重命名"));
        Assert.Equal("重命名", (await store.LoadAsync(session.Id))!.Title);
        Assert.True(await store.EditMessageAsync(session.Id, 1, "edited"));
        Assert.Equal("edited", (await store.LoadAsync(session.Id))!.Messages[1].Content);

        var fork = await store.ForkAsync(session.Id, 1);
        Assert.NotNull(fork);
        Assert.Single(fork!.Messages);
        Assert.True(store.Delete(session.Id));
        Assert.Null(db.GetSession(session.Id));
        Assert.Empty(db.ListMessages(session.Id)); // 级联删除
    }

    [Fact]
    public void SessionInbox_PersistsToStructuredTables_AndSharesEventSeq()
    {
        using var ws = new TempDir();
        using var inbox = new SessionInbox(ws.Root);
        var r = inbox.Admit("s1", "first", itemId: "i1", delivery: InboxDelivery.Steer);
        Assert.False(r.Duplicate);
        Assert.True(r.ShouldWake);

        using var db = StructuredDatabase.Open(StructuredDatabase.DefaultPath(ws.Root));
        Assert.Single(db.ListInbox("s1"));
        Assert.Equal(1, db.ListInbox("s1")[0].EnqueuedSeq);
        Assert.Equal(2, db.AppendEvent("s1", "session.inbox.enqueued", "{}")); // 与 inbox 共享序列

        var r2 = inbox.Admit("s1", "second", itemId: "i2", delivery: InboxDelivery.Queue);
        Assert.Equal(3, db.ListInbox("s1")[1].EnqueuedSeq);

        var delivered = inbox.DeliverAtBoundary("s1", idle: false);
        Assert.Equal("i1", delivered!.Id);
        Assert.Equal("delivered", db.QueryInboxPayloads("s1")
            .Select(p => JsonDocument.Parse(p).RootElement.GetProperty("status").GetString()).First());
        Assert.Single(inbox.Pending("s1"));
        Assert.Equal(1, inbox.CancelPending("s1"));
    }

    [Fact]
    public void InstructionAssembler_PersistsToStructuredTables()
    {
        using var ws = new TempDir();
        ws.Write("AGENTS.md", "be concise");
        using var asm = new InstructionAssembler(ws.Root);
        var first = asm.Sync();
        Assert.Equal(2, first.Count); // builtin + AGENTS.md
        Assert.Empty(asm.Sync());

        using var db = StructuredDatabase.Open(StructuredDatabase.DefaultPath(ws.Root));
        var state = db.GetInstructionState("_global_instructions");
        Assert.NotNull(state);
        Assert.Contains("AGENTS.md", state!.CurrentValues);
        Assert.Equal(2, db.ListInstructionEntries("_global_instructions").Count);
        foreach (var d in first)
            Assert.Equal(d.Text, db.GetInstructionBlob(d.Hash!));

        ws.Write("AGENTS.md", "be very concise");
        using var asm2 = new InstructionAssembler(ws.Root);
        var changed = asm2.Sync();
        Assert.Single(changed);
        Assert.Equal("AGENTS.md", changed[0].Key);
    }

    [Fact]
    public async Task LegacyJsonFiles_AreMigratedOnFirstOpen()
    {
        using var ws = new TempDir();
        ws.Write(".opencode-net/sessions/s1.json", """
            { "id": "s1", "title": "旧会话", "createdAt": "2026-12-24T00:00:00Z",
              "updatedAt": "2026-12-24T00:00:00Z", "agentKind": "Build",
              "messages": [ { "role": "User", "content": "legacy message" } ] }
            """);
        ws.Write(".opencode-net/sessions/s1.inbox.json", """
            [ { "Id": "i1", "SessionId": "s1", "Type": "User", "Text": "legacy inbox",
                "Delivery": "Steer", "Resume": true, "EnqueuedAt": "2026-12-24T00:00:00Z", "Status": "pending" } ]
            """);
        ws.Write(".opencode-net/instruction_state.json", """{ "builtin": "oldhash" }""");
        ws.Write(".opencode-net/blobs/oldhash", "legacy instruction");

        using (var store = new SessionStore(ws.Root))
        {
            var s = await store.LoadAsync("s1");
            Assert.Equal("旧会话", s!.Title);
            Assert.Equal("legacy message", s.Messages[0].Content);
        }
        using (var inbox = new SessionInbox(ws.Root))
            Assert.Single(inbox.Pending("s1"));
        using (var asm = new InstructionAssembler(ws.Root))
            Assert.Single(asm.Sync()); // builtin 内容变化产出 1 个 delta

        using var db = StructuredDatabase.Open(StructuredDatabase.DefaultPath(ws.Root));
        Assert.Equal("legacy instruction", db.GetInstructionBlob("oldhash"));
        Assert.Equal("1", db.GetKv("session_store_migrated"));
        Assert.Equal("1", db.GetKv("instruction_state_migrated"));
    }

    [Fact]
    public async Task ThreeComponents_ShareSingleDatabase()
    {
        using var ws = new TempDir();
        using var store = new SessionStore(ws.Root);
        using var inbox = new SessionInbox(ws.Root);
        using var asm = new InstructionAssembler(ws.Root);

        var session = Session.New(AgentKind.Plan, null);
        await store.SaveAsync(session);
        inbox.Admit(session.Id, "hello", itemId: "i1");
        asm.Sync();

        using var db = StructuredDatabase.Open(StructuredDatabase.DefaultPath(ws.Root));
        Assert.Equal(34, db.Tables.Count); // 33 Drizzle + migration
        Assert.NotNull(db.GetSession(session.Id));
        Assert.Single(db.ListInbox(session.Id));
        Assert.NotNull(db.GetInstructionState("_global_instructions"));
    }
}
