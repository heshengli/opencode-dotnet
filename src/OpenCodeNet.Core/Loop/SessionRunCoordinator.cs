using System.Threading.Channels;

namespace OpenCodeNet.Core.Loop;

public enum RunDelivery
{
    Input,
    Queue,
    Steer,
}

public sealed record RunRequest(
    string Id,
    string SessionId,
    string Text,
    RunDelivery Delivery,
    DateTimeOffset EnqueuedAt = default,
    bool Resume = true);

/// <summary>
/// 会话级运行协调器：对照 OpenCode SessionRunCoordinator 的最小可用版本。
///
/// 关键保证：
/// - 同一 session 只有一个消费者（owner Task），并发 Submit 只加入等待；
/// - 门铃是布尔脏位，多次 ring 合并成一次 drain，不丢消息；
/// - steer 优先于 queue，按入队顺序在 Safe Step Boundary 交付；
/// - queue 仅在 idle 边界一次交付一条，交付期间到达的 steer 仍优先；
/// - resume=false 只入队记录，不按铃、不调度 wake；
/// - cancel 立即 Cancel CTS，不等待清理，且不删除 pending input；
/// - settle 阶段重读门铃，处理“结算期间又来消息”的竞态；
/// - 可选 IRunEventStore 把 inbox / 门铃 / 事件流持久化，支持崩溃恢复。
/// </summary>
public sealed class SessionRunCoordinator
{
    private readonly object _gate = new();
    private readonly Func<RunRequest, CancellationToken, Task> _handler;
    private readonly IRunEventStore? _store;
    private readonly string _ownerId = Guid.NewGuid().ToString("N");
    private readonly TimeSpan _lease = TimeSpan.FromMinutes(5);
    private readonly Dictionary<string, Execution> _executions = new(StringComparer.Ordinal);

    public SessionRunCoordinator(
        Func<RunRequest, CancellationToken, Task> handler,
        IRunEventStore? store = null)
    {
        _handler = handler;
        _store = store;
    }

    public string OwnerId => _ownerId;

    /// <summary>提交普通输入。若同一 session 正在运行，只入队并按铃。</summary>
    public Task SubmitAsync(string sessionId, string text, RunDelivery delivery = RunDelivery.Input) =>
        EnqueueAsync(sessionId, text, delivery);

    /// <summary>
    /// 对齐 v2 规格的 prompt admission：可指定幂等 ID、delivery(steer/queue) 与 resume。
    /// resume=false 只记录输入，不调度 wake；queue 只在 Session 空闲边界交付。
    /// </summary>
    public Task<RunRequest> AdmitAsync(
        string sessionId, string text, string? id = null,
        RunDelivery delivery = RunDelivery.Steer, bool resume = true) =>
        EnqueueAsync(sessionId, text, delivery, id, resume);

    /// <summary>插话：steer 优先于所有 queued/input。</summary>
    public Task SteerAsync(string sessionId, string text) =>
        EnqueueAsync(sessionId, text, RunDelivery.Steer);

    /// <summary>把恢复出来的请求重新放回内存队列（不重复持久化）。</summary>
    public Task RestoreAsync(IEnumerable<RunRequest> requests)
    {
        lock (_gate)
        {
            foreach (var request in requests)
            {
                if (!_executions.TryGetValue(request.SessionId, out var execution))
                {
                    execution = new Execution(request.SessionId);
                    _executions[request.SessionId] = execution;
                }
                if (execution.Inbox.Any(r => r.Id == request.Id)) continue;
                execution.Inbox.Add(request);
                Ring(execution);
                StartIfNeeded(request.SessionId, execution);
            }
        }
        return Task.CompletedTask;
    }

    /// <summary>等待当前 session 的 busy period 结束。</summary>
    public Task WaitAsync(string sessionId)
    {
        lock (_gate)
        {
            return _executions.TryGetValue(sessionId, out var execution)
                ? execution.Done.Task
                : Task.CompletedTask;
        }
    }

    /// <summary>当前尚未运行的请求数（不含正在执行的请求）。</summary>
    public int PendingCount(string sessionId)
    {
        lock (_gate)
        {
            return _executions.TryGetValue(sessionId, out var execution) ? execution.Inbox.Count : 0;
        }
    }

    /// <summary>是否有 steer 可在本 step 边界消费。</summary>
    public bool HasSteer(string sessionId)
    {
        lock (_gate)
        {
            return _executions.TryGetValue(sessionId, out var execution) &&
                   execution.Inbox.Any(r => r.Delivery == RunDelivery.Steer);
        }
    }

    /// <summary>在 step 边界取走一个 steer；若队列仍有工作则继续按铃。</summary>
    public RunRequest? TakeSteer(string sessionId)
    {
        lock (_gate)
        {
            if (!_executions.TryGetValue(sessionId, out var execution)) return null;
            var index = execution.Inbox.FindIndex(r => r.Delivery == RunDelivery.Steer);
            if (index < 0) return null;
            var request = execution.Inbox[index];
            execution.Inbox.RemoveAt(index);
            if (execution.Inbox.Count > 0) Ring(execution);
            return request;
        }
    }

    /// <summary>取消当前 busy period：静音门铃、递增 epoch、立即取消 CTS。</summary>
    public async Task CancelAsync(string sessionId)
    {
        if (_store is not null) await _store.MarkCancelledAsync(sessionId);
        lock (_gate)
        {
            if (!_executions.TryGetValue(sessionId, out var execution)) return;
            execution.Stopping = true;
            execution.RingPending = false;
            execution.InterruptEpoch++;
            execution.Cts.Cancel();
        }
    }

    private async Task<RunRequest> EnqueueAsync(
        string sessionId, string text, RunDelivery delivery, string? id = null, bool resume = true)
    {
        var request = new RunRequest(
            id ?? Guid.NewGuid().ToString("N"),
            sessionId,
            text,
            delivery,
            DateTimeOffset.UtcNow,
            resume);

        if (_store is not null) request = await _store.EnqueueAsync(request);

        lock (_gate)
        {
            if (!_executions.TryGetValue(sessionId, out var execution))
            {
                execution = new Execution(sessionId);
                _executions[sessionId] = execution;
            }

            if (execution.Stopping)
                throw new InvalidOperationException($"Session {sessionId} is stopping");

            // 幂等：inbox 中已存在或正在执行的同 ID 请求直接忽略（v2 first admission wins）
            if (execution.Inbox.Any(r => r.Id == request.Id) ||
                execution.ClaimedIds.Contains(request.Id)) return request;

            if (delivery == RunDelivery.Steer)
            {
                // 保持 steer 之间的入队顺序，且整体排在非 steer 之前
                var lastSteer = execution.Inbox.FindLastIndex(r => r.Delivery == RunDelivery.Steer);
                execution.Inbox.Insert(lastSteer + 1, request);
            }
            else
                execution.Inbox.Add(request);

            // resume=false 只记录，不按铃/不调度 wake
            if (request.Resume)
            {
                Ring(execution);
                StartIfNeeded(sessionId, execution);
            }
            return request;
        }
    }

    private void Ring(Execution execution)
    {
        if (execution.RingPending) return;
        execution.RingPending = true;
        execution.Bell.Writer.TryWrite(true);
        if (execution.Settling) execution.Recheck = true;
    }

    private void StartIfNeeded(string sessionId, Execution execution)
    {
        if (execution.Owner is not null || execution.Stopping) return;
        execution.Owner = Task.Run(() => DrainAsync(sessionId, execution));
    }

    private async Task DrainAsync(string sessionId, Execution execution)
    {
        try
        {
            // 一个 drain 周期起始时 Session 处于 idle 边界：可交付一条 queue。
            // 处理完首个请求后转为 step 边界：只消费 steer / 普通输入，queue 留待 idle。
            var atIdleBoundary = true;
            while (true)
            {
                RunRequest? request;
                try
                {
                    await execution.Bell.Reader.ReadAsync(execution.Cts.Token);
                }
                catch (OperationCanceledException) when (execution.Cts.IsCancellationRequested)
                {
                    break;
                }

                lock (_gate)
                {
                    if (execution.Stopping) break;
                    if (!execution.RingPending) continue;
                    execution.RingPending = false;
                    request = Take(execution, atIdleBoundary);
                    if (request is null) continue;
                    execution.ClaimedIds.Add(request.Id);
                    atIdleBoundary = false;
                }

                var epoch = execution.InterruptEpoch;
                try
                {
                    if (_store is not null)
                    {
                        var claimed = await _store.TryClaimAsync(sessionId, _ownerId, _lease, execution.Cts.Token);
                        if (!claimed)
                        {
                            // 另一个进程持有有效租约：退避后把请求放回队首，等待其释放或租约过期。
                            await Task.Delay(20, execution.Cts.Token);
                            lock (_gate)
                            {
                                execution.ClaimedIds.Remove(request.Id);
                                execution.Inbox.Insert(0, request);
                                Ring(execution);
                            }
                            continue;
                        }

                        var delivered = await _store.TryDeliverAsync(request.Id, _ownerId, execution.Cts.Token);
                        if (!delivered) continue; // 已被其他 owner 领取
                    }
                    await _handler(request, execution.Cts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception)
                {
                    lock (_gate)
                    {
                        if (!execution.Stopping && HasSchedulable(execution, idle: true)) Ring(execution);
                    }
                }

                lock (_gate)
                {
                    if (execution.Stopping || execution.InterruptEpoch != epoch) break;
                    if (HasSchedulable(execution, idle: false))
                    {
                        atIdleBoundary = false;
                        Ring(execution); // step 边界：消费 steer / 普通输入
                    }
                    else if (HasSchedulable(execution, idle: true))
                    {
                        atIdleBoundary = true;
                        Ring(execution); // 空闲边界：只交付一条 queue
                    }
                    else break;
                }
            }
        }
        finally
        {
            bool goIdle;
            bool keepExecution = false;
            lock (_gate)
            {
                execution.Settling = true;
                var restart = !execution.Stopping &&
                              (execution.Recheck || HasSchedulable(execution, idle: true));
                execution.Recheck = false;
                goIdle = !restart;

                if (restart)
                {
                    execution.RingPending = false;
                    Ring(execution);
                    execution.Owner = Task.Run(() => DrainAsync(sessionId, execution));
                }
                else
                {
                    execution.Owner = null;
                    execution.Done.TrySetResult();
                    if (execution.Inbox.Count == 0)
                    {
                        _executions.Remove(sessionId);
                    }
                    else
                    {
                        // 保留未调度的 pending 项（如 resume=false 输入 / interruption 后的剩余输入），
                        // 等待下次唤醒；重建 CTS 与 Done 以便后续调度。
                        keepExecution = true;
                        execution.Settling = false;
                        execution.Stopping = false;
                        execution.Cts.Dispose();
                        execution.Cts = new CancellationTokenSource();
                        execution.Done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    }
                }
            }

            if (goIdle && _store is not null)
                await _store.IdleAsync(sessionId, _ownerId, CancellationToken.None);
            if (goIdle && !keepExecution)
                execution.Cts.Dispose();
        }
    }

    /// <summary>是否存在应由调度器唤醒的可交付请求。resume=false 只记录，不参与调度。</summary>
    private static bool HasSchedulable(Execution execution, bool idle)
    {
        foreach (var r in execution.Inbox)
        {
            if (!r.Resume) continue;
            if (r.Delivery is RunDelivery.Steer or RunDelivery.Input) return true;
            if (idle && r.Delivery == RunDelivery.Queue) return true;
        }
        return false;
    }

    /// <summary>
    /// 取下一个请求：steer 与普通输入优先（按入队顺序）；queue 仅在 idle 边界交付一条。
    /// </summary>
    private static RunRequest? Take(Execution execution, bool idle)
    {
        if (execution.Inbox.Count == 0) return null;
        var index = execution.Inbox.FindIndex(r => r.Delivery is RunDelivery.Steer or RunDelivery.Input);
        if (index < 0 && idle)
            index = execution.Inbox.FindIndex(r => r.Delivery == RunDelivery.Queue);
        if (index < 0) return null;
        var request = execution.Inbox[index];
        execution.Inbox.RemoveAt(index);
        return request;
    }

    private sealed class Execution(string sessionId)
    {
        public string SessionId { get; } = sessionId;
        public Channel<bool> Bell { get; } = Channel.CreateUnbounded<bool>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
        });
        public TaskCompletionSource Done { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationTokenSource Cts { get; set; } = new();
        public List<RunRequest> Inbox { get; } = [];
        public HashSet<string> ClaimedIds { get; } = new(StringComparer.Ordinal);
        public Task? Owner { get; set; }
        public bool Stopping { get; set; }
        public bool RingPending { get; set; }
        public bool Settling { get; set; }
        public bool Recheck { get; set; }
        public int InterruptEpoch { get; set; }
    }
}
