namespace OpenCodeNet.Core.Loop;

/// <summary>
/// 运行协调器的持久化边界：把 inbox、门铃 claim 与事件流落到可靠存储。
/// 内存实现可以为 null；SQLite 实现位于 OpenCodeNet.Persistence。
/// </summary>
public interface IRunEventStore
{
    /// <summary>确保 session 的运行状态行存在。</summary>
    Task InitializeAsync(string sessionId, CancellationToken cancellationToken = default);

    /// <summary>持久化入队请求并写入 run.enqueued 事件。</summary>
    Task<RunRequest> EnqueueAsync(RunRequest request, CancellationToken cancellationToken = default);

    /// <summary>请求被消费者取走：写 run.delivered 事件并清理 pending。</summary>
    Task MarkDeliveredAsync(string requestId, CancellationToken cancellationToken = default);

    /// <summary>原子领取单个请求：多进程下保证同一请求只执行一次。</summary>
    Task<bool> TryDeliverAsync(
        string requestId,
        string ownerId,
        CancellationToken cancellationToken = default) => Task.FromResult(true);


    /// <summary>取消 session：写 run.cancelled 事件并清空 pending/门铃。</summary>
    Task MarkCancelledAsync(string sessionId, CancellationToken cancellationToken = default);

    /// <summary>消费者认领门铃：写 run.claimed 事件。</summary>
    Task ClaimAsync(string sessionId, CancellationToken cancellationToken = default);

    /// <summary>
    /// 多进程安全认领：只有无主、租约过期或同 owner 时成功。
    /// 默认实现退化为单进程直接成功。
    /// </summary>
    Task<bool> TryClaimAsync(
        string sessionId,
        string ownerId,
        TimeSpan lease,
        CancellationToken cancellationToken = default) => Task.FromResult(true);

    /// <summary>消费者空闲：写 run.idle 事件并释放 claim。</summary>
    Task IdleAsync(string sessionId, CancellationToken cancellationToken = default);

    /// <summary>按 owner 释放 claim，避免误释放其他进程持有的租约。</summary>
    Task IdleAsync(string sessionId, string ownerId, CancellationToken cancellationToken = default) =>
        IdleAsync(sessionId, cancellationToken);

    /// <summary>崩溃恢复：把孤儿 claim 恢复为响铃，并返回尚未投递的请求。</summary>
    Task<IReadOnlyList<RunRequest>> RecoverAsync(string sessionId, CancellationToken cancellationToken = default);

    /// <summary>追加通用运行事件，供事件溯源/审计使用。</summary>
    Task AppendEventAsync(
        string sessionId,
        string type,
        string payloadJson,
        int version = 1,
        CancellationToken cancellationToken = default);
}
