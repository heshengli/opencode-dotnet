using OpenCodeNet.Core.Sessions;

namespace OpenCodeNet.Tests;

/// <summary>对齐上游 specs/v2/session.md 与 session-inbox-plan / session-runner 的边界场景。</summary>
public sealed class SessionInboxBoundaryTests
{
    [Fact]
    public void Admit_CrossSessionSameId_Throws()
    {
        using var temp = new TempDir();
        using var inbox = new SessionInbox(temp.Root);
        inbox.Admit("s1", "hello", itemId: "same-id");
        var ex = Assert.Throws<InvalidOperationException>(() => inbox.Admit("s2", "world", itemId: "same-id"));
        Assert.Contains("已被其它 Session 或类型占用", ex.Message);
    }

    [Fact]
    public void Admit_CrossTypeSameId_Throws()
    {
        using var temp = new TempDir();
        using var inbox = new SessionInbox(temp.Root);
        inbox.Admit("s1", "hello", itemId: "same-id", type: InboxItemType.User);
        Assert.Throws<InvalidOperationException>(() =>
            inbox.Admit("s1", "ctrl", itemId: "same-id", type: InboxItemType.Compaction));
    }

    [Fact]
    public void Admit_SameSessionAndType_DuplicateReturnsExistingWithoutWake()
    {
        using var temp = new TempDir();
        using var inbox = new SessionInbox(temp.Root);
        var first = inbox.Admit("s1", "hello", itemId: "id-1");
        Assert.False(first.Duplicate);
        Assert.True(first.ShouldWake);
        var second = inbox.Admit("s1", "changed", itemId: "id-1");
        Assert.True(second.Duplicate);
        Assert.False(second.ShouldWake);
        Assert.Equal("hello", second.Item.Text); // 幂等：不覆盖原内容
        Assert.Single(inbox.Pending("s1"));
    }

    [Fact]
    public void Admit_ResumeFalse_PersistsButDoesNotWake()
    {
        using var temp = new TempDir();
        using var inbox = new SessionInbox(temp.Root);
        var res = inbox.Admit("s1", "queued", resume: false, delivery: InboxDelivery.Queue);
        Assert.False(res.ShouldWake);
        Assert.False(res.Item.Resume);
        Assert.Single(inbox.Load("s1"));
        Assert.Single(inbox.Pending("s1"));
    }

    [Fact]
    public void DeliverAtBoundary_ControlItemFirst_BlocksAllDeliveryUntilTaken()
    {
        using var temp = new TempDir();
        using var inbox = new SessionInbox(temp.Root);
        inbox.Admit("s1", "compact", type: InboxItemType.Compaction);
        inbox.Admit("s1", "steer me", delivery: InboxDelivery.Steer);
        Assert.Null(inbox.DeliverAtBoundary("s1", idle: true));

        var control = inbox.TakeControl("s1");
        Assert.NotNull(control);
        Assert.Equal(InboxItemType.Compaction, control.Type);
        Assert.Equal("delivered", control.Status);
        Assert.Null(inbox.TakeControl("s1")); // 幂等

        var delivered = inbox.DeliverAtBoundary("s1", idle: true);
        Assert.NotNull(delivered);
        Assert.Equal("steer me", delivered.Text);
    }

    [Fact]
    public void MarkDelivered_WrongSessionOrAlreadyDelivered_ReturnsNull()
    {
        using var temp = new TempDir();
        using var inbox = new SessionInbox(temp.Root);
        var r = inbox.Admit("s1", "hello", itemId: "id-x");
        Assert.Null(inbox.MarkDelivered("s2", "id-x"));
        Assert.NotNull(inbox.MarkDelivered("s1", "id-x"));
        Assert.Null(inbox.MarkDelivered("s1", "id-x"));
        Assert.Null(inbox.MarkDelivered("s1", "nonexistent"));
    }

    [Fact]
    public void CancelPending_KeepsDelivered_AndCancelledItemsNotRedelivered()
    {
        using var temp = new TempDir();
        using var inbox = new SessionInbox(temp.Root);
        inbox.Admit("s1", "first", itemId: "a");
        inbox.Admit("s1", "second", itemId: "b");
        Assert.NotNull(inbox.MarkDelivered("s1", "a"));
        Assert.Equal(1, inbox.CancelPending("s1"));
        Assert.Equal(0, inbox.CancelPending("s1"));
        Assert.Null(inbox.DeliverAtBoundary("s1", idle: true));
        Assert.Equal(2, inbox.Load("s1").Count); // 交付 + 取消都持久化
    }
}
