using System.Text.Json;
using System.Text.Json.Serialization;
using OpenCodeNet.Persistence;

namespace OpenCodeNet.Core.Sessions;

/// <summary>inbox 项类型（对齐 specs/v2/session.md：user / synthetic / compaction / move 控制项）。</summary>
public enum InboxItemType { User, Synthetic, Compaction, Move }

/// <summary>交付模式：steer 在下一个 Safe Step Boundary 交付；queue 在空闲边界一次交付一条。</summary>
public enum InboxDelivery { Steer, Queue }

public sealed record InboxItem(
    string Id,
    string SessionId,
    InboxItemType Type,
    string Text,
    InboxDelivery Delivery,
    bool Resume,
    DateTimeOffset EnqueuedAt,
    string Status = "pending",      // pending | delivered | cancelled
    DateTimeOffset? DeliveredAt = null);

public sealed record AdmissionResult(InboxItem Item, bool Duplicate, bool ShouldWake);

/// <summary>
/// 会话 inbox 准入与交付状态机（对齐 specs/v2/session.md）：
/// - Prompt Admission Precedes Execution：先发布 durable `session.inbox.enqueued`，delivery 前不属于 Session History；
/// - 幂等：同 Session 同类型复用 ID 首次准入生效；跨 Session/跨类型冲突；
/// - resume 只控制调度，不控制持久化；
/// - delivery：steer 优先；queue 仅空闲边界交付一条；control item（compaction/move）形成交付边界；
/// - 后端为 Drizzle 兼容的结构化表 session_inbox（payload 存完整项，enqueued_seq 与 event.seq 共享聚合序列）。
/// </summary>
public sealed class SessionInbox : IDisposable
{
    private readonly string _workspaceRoot;
    private readonly StructuredDatabase _db;
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    public SessionInbox(string workspaceRoot)
    {
        _workspaceRoot = workspaceRoot;
        _db = StructuredDatabase.Open(StructuredDatabase.DefaultPath(workspaceRoot));
    }

    public StructuredDatabase Database => _db;

    private void Save(InboxItem item)
    {
        _db.EnsureSession(item.SessionId, _workspaceRoot);
        var seq = _db.Scalar<long?>("SELECT enqueued_seq FROM session_inbox WHERE id=$id", ("$id", item.Id)) ??
                  _db.NextEventSeq(item.SessionId);
        _db.Run("""
            INSERT INTO session_inbox (id, session_id, type, payload, delivery, wake_on_restart, enqueued_seq, time_created)
            VALUES ($id, $sid, $type, $payload, $delivery, $wake, $seq, $at)
            ON CONFLICT(id) DO UPDATE SET type=$type, payload=$payload, delivery=$delivery, wake_on_restart=$wake
            """,
            ("$id", item.Id), ("$sid", item.SessionId), ("$type", item.Type.ToString()),
            ("$payload", JsonSerializer.Serialize(item, JsonOpts)), ("$delivery", item.Delivery.ToString()),
            ("$wake", item.Resume ? 1 : 0), ("$seq", seq), ("$at", item.EnqueuedAt.ToUnixTimeMilliseconds()));
    }

    public IReadOnlyList<InboxItem> Load(string sessionId) =>
        _db.QueryInboxPayloads(sessionId)
            .Select(p => { try { return JsonSerializer.Deserialize<InboxItem>(p, JsonOpts); } catch (JsonException) { return null; } })
            .Where(x => x is not null).Select(x => x!).ToList();

    /// <summary>跨 Session 查找 inbox 项：v2 要求跨 Session / 跨类型复用 ID 失败。</summary>
    private InboxItem? FindAnywhere(string itemId)
    {
        var payload = _db.Scalar<string?>("SELECT payload FROM session_inbox WHERE id=$id", ("$id", itemId));
        if (payload is null) return null;
        try { return JsonSerializer.Deserialize<InboxItem>(payload, JsonOpts); }
        catch (JsonException) { return null; }
    }

    /// <summary>准入一条输入（幂等）。ShouldWake 决定是否应调度 SessionExecution.wake。</summary>
    public AdmissionResult Admit(
        string sessionId,
        string text,
        string? itemId = null,
        InboxItemType type = InboxItemType.User,
        InboxDelivery delivery = InboxDelivery.Steer,
        bool resume = true)
    {
        var id = itemId ?? Guid.NewGuid().ToString("N");
        var existing = FindAnywhere(id);
        if (existing is not null)
        {
            if (existing.SessionId == sessionId && existing.Type == type)
                return new AdmissionResult(existing, true, false);
            throw new InvalidOperationException($"inbox 项 {id} 已被其它 Session 或类型占用");
        }
        var item = new InboxItem(id, sessionId, type, text, delivery, resume, DateTimeOffset.UtcNow);
        Save(item);
        return new AdmissionResult(item, false, resume);
    }

    public IReadOnlyList<InboxItem> Pending(string sessionId) =>
        Load(sessionId).Where(x => x.Status == "pending").ToList();

    /// <summary>
    /// 在 Safe Step Boundary 取下一个应交付项：steer 优先；遇到 control item 停止（形成边界）。
    /// </summary>
    public InboxItem? DeliverAtBoundary(string sessionId, bool idle = false)
    {
        var pending = Pending(sessionId);
        if (pending.Count == 0) return null;
        var first = pending[0];
        if (first.Type is InboxItemType.Compaction or InboxItemType.Move) return null;

        var steer = pending.FirstOrDefault(x => x.Delivery == InboxDelivery.Steer &&
                                                 x.Type is InboxItemType.User or InboxItemType.Synthetic);
        var chosen = steer ?? (idle ? pending.FirstOrDefault(x => x.Delivery == InboxDelivery.Queue) : null);
        return chosen is null ? null : MarkDelivered(sessionId, chosen.Id);
    }

    /// <summary>领取并标记已交付（幂等：已被领取返回 null）。</summary>
    public InboxItem? MarkDelivered(string sessionId, string itemId)
    {
        var item = FindAnywhere(itemId);
        if (item is null || item.SessionId != sessionId || item.Status != "pending") return null;
        var updated = item with { Status = "delivered", DeliveredAt = DateTimeOffset.UtcNow };
        Save(updated);
        return updated;
    }

    /// <summary>取消所有 pending 项（不删除已交付项，符合 v2「interruption 不删除 pending input」）。</summary>
    public int CancelPending(string sessionId)
    {
        var n = 0;
        foreach (var item in Load(sessionId))
        {
            if (item.Status != "pending") continue;
            Save(item with { Status = "cancelled" });
            n++;
        }
        return n;
    }

    public void Dispose() => _db.Dispose();

    /// <summary>取出待执行的控制项（compaction/move），不改变 transcript。</summary>
    public InboxItem? TakeControl(string sessionId)
    {
        var item = Load(sessionId).FirstOrDefault(x =>
            x.Status == "pending" && x.Type is InboxItemType.Compaction or InboxItemType.Move);
        return item is null ? null : MarkDelivered(sessionId, item.Id);
    }
}
