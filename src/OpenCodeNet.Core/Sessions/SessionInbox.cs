using System.Text.Json;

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
///
/// - Prompt Admission Precedes Execution：`prompt(...)` 先发布 durable `session.inbox.enqueued`，
///   inbox 项在 delivery 前不属于 model-visible Session History。
/// - 幂等：复用 user/synthetic inbox 项 ID 时，同 Session 同类型首次准入生效，重试被忽略。
/// - resume 只控制调度，不控制持久化：resume=false 记录输入但不调度 wake。
/// - delivery：steer 在 Safe Step Boundary 按入队顺序交付（遇 control item 停止）；
///   queue 在空闲边界交付一条，steer 仍优先。
/// - control item（compaction/move）形成交付边界，不进入 transcript。
/// - 持久化到 `.opencode-net/sessions/{id}.inbox.json`，原子写入。
/// </summary>
public sealed class SessionInbox
{
    private readonly string _sessionsDir;
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };

    public SessionInbox(string workspaceRoot) =>
        _sessionsDir = Path.Combine(workspaceRoot, ".opencode-net", "sessions");

    private string PathFor(string sessionId) => Path.Combine(_sessionsDir, sessionId + ".inbox.json");

    public IReadOnlyList<InboxItem> Load(string sessionId)
    {
        var path = PathFor(sessionId);
        if (!File.Exists(path)) return [];
        try { return JsonSerializer.Deserialize<List<InboxItem>>(File.ReadAllText(path), JsonOpts) ?? []; }
        catch (JsonException) { return []; }
    }

    private void Save(string sessionId, IReadOnlyList<InboxItem> items)
    {
        Directory.CreateDirectory(_sessionsDir);
        var path = PathFor(sessionId);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(items, JsonOpts));
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>跨 Session 查找 inbox 项：v2 要求跨 Session / 跨类型复用 ID 失败。</summary>
    private InboxItem? FindAnywhere(string itemId)
    {
        if (!Directory.Exists(_sessionsDir)) return null;
        foreach (var file in Directory.EnumerateFiles(_sessionsDir, "*.inbox.json"))
        {
            try
            {
                var items = JsonSerializer.Deserialize<List<InboxItem>>(File.ReadAllText(file), JsonOpts);
                var hit = items?.FirstOrDefault(x => x.Id == itemId);
                if (hit is not null) return hit;
            }
            catch (JsonException) { /* 损坏文件跳过 */ }
        }
        return null;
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
        var list = Load(sessionId).ToList();
        var id = itemId ?? Guid.NewGuid().ToString("N");
        var existing = FindAnywhere(id);
        if (existing is not null)
        {
            // 同 Session 同类型：首次准入生效，重试忽略；跨 Session/跨类型视为冲突
            if (existing.SessionId == sessionId && existing.Type == type)
                return new AdmissionResult(existing, true, false);
            throw new InvalidOperationException($"inbox 项 {id} 已被其它 Session 或类型占用");
        }
        var item = new InboxItem(id, sessionId, type, text, delivery, resume, DateTimeOffset.UtcNow);
        list.Add(item);
        Save(sessionId, list);
        return new AdmissionResult(item, false, resume);
    }

    public IReadOnlyList<InboxItem> Pending(string sessionId) =>
        Load(sessionId).Where(x => x.Status == "pending").ToList();

    /// <summary>
    /// 在 Safe Step Boundary 取下一个应交付项：steer 优先；遇到 control item 停止（形成边界）。
    /// 返回 null 表示没有可交付项或应先执行控制操作。
    /// </summary>
    public InboxItem? DeliverAtBoundary(string sessionId, bool idle = false)
    {
        var list = Load(sessionId);
        var pending = list.Where(x => x.Status == "pending").ToList();
        if (pending.Count == 0) return null;

        // 控制项形成交付边界：若队首为控制项，不在本边界跨越它
        var first = pending[0];
        if (first.Type is InboxItemType.Compaction or InboxItemType.Move) return null;

        // steer 优先于 queue；queue 仅在空闲边界交付
        var steer = pending.FirstOrDefault(x => x.Delivery == InboxDelivery.Steer &&
                                                 x.Type is InboxItemType.User or InboxItemType.Synthetic);
        var chosen = steer ?? (idle ? pending.FirstOrDefault(x => x.Delivery == InboxDelivery.Queue) : null);
        if (chosen is null) return null;
        return MarkDelivered(sessionId, chosen.Id);
    }

    /// <summary>领取并标记已交付（幂等：已被领取返回 null）。</summary>
    public InboxItem? MarkDelivered(string sessionId, string itemId)
    {
        var list = Load(sessionId).ToList();
        var idx = list.FindIndex(x => x.Id == itemId && x.Status == "pending");
        if (idx < 0) return null;
        var item = list[idx] with { Status = "delivered", DeliveredAt = DateTimeOffset.UtcNow };
        list[idx] = item;
        Save(sessionId, list);
        return item;
    }

    /// <summary>取消所有 pending 项（不删除已交付项，符合 v2「interruption 不删除 pending input」的可选取消语义）。</summary>
    public int CancelPending(string sessionId)
    {
        var list = Load(sessionId).ToList();
        var n = 0;
        for (var i = 0; i < list.Count; i++)
            if (list[i].Status == "pending") { list[i] = list[i] with { Status = "cancelled" }; n++; }
        if (n > 0) Save(sessionId, list);
        return n;
    }

    /// <summary>取出待执行的控制项（compaction/move），不改变 transcript。</summary>
    public InboxItem? TakeControl(string sessionId)
    {
        var list = Load(sessionId).ToList();
        var idx = list.FindIndex(x => x.Status == "pending" &&
                                      x.Type is InboxItemType.Compaction or InboxItemType.Move);
        if (idx < 0) return null;
        return MarkDelivered(sessionId, list[idx].Id);
    }
}
