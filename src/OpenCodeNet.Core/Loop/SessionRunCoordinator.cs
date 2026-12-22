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
    DateTimeOffset EnqueuedAt = default);

/// <summary>
/// 会话级运行协调器：对照 OpenCode SessionRunCoordinator 的最小可用版本。
///
/// 关键保证：
/// - 同一 session 只有一个消费者（owner Task），并发 Submit 只加入等待；
/// - 门铃是布尔脏位，多次 ring 合并成一次 drain，不丢消息；
/// - steer 优先于 queue，允许在 step 边界插话；
/// - cancel 立即 Cancel CTS，不等待清理；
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

    private async Task EnqueueAsync(string sessionId, string text, RunDelivery delivery)
    {
        var request = new RunRequest(
            Guid.NewGuid().ToString("N"),
            sessionId,
            text,
            delivery,
            DateTimeOffset.UtcNow);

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

            if (execution.Inbox.Any(r => r.Id == request.Id)) return;

            if (delivery == RunDelivery.Steer)
                execution.Inbox.Insert(0, request);
            else
                execution.Inbox.Add(request);

            Ring(execution);
            StartIfNeeded(sessionId, execution);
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
                    request = Take(execution);
                    if (request is null) continue;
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
                        if (!execution.Stopping && execution.Inbox.Count > 0) Ring(execution);
                    }
                }

                lock (_gate)
                {
                    if (execution.Stopping || execution.InterruptEpoch != epoch) break;
                    if (execution.Inbox.Count == 0) break;
                    Ring(execution);
                }
            }
        }
        finally
        {
            bool goIdle;
            lock (_gate)
            {
                execution.Settling = true;
                var restart = !execution.Stopping && (execution.Recheck || execution.Inbox.Count > 0);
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
                    _executions.Remove(sessionId);
                }
            }

            if (goIdle && _store is not null)
                await _store.IdleAsync(sessionId, _ownerId, CancellationToken.None);
            if (goIdle) execution.Cts.Dispose();
        }
    }

    private static RunRequest? Take(Execution execution)
    {
        if (execution.Inbox.Count == 0) return null;
        var index = execution.Inbox.FindIndex(r => r.Delivery == RunDelivery.Steer);
        if (index < 0) index = 0;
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
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationTokenSource Cts { get; } = new();
        public List<RunRequest> Inbox { get; } = [];
        public Task? Owner { get; set; }
        public bool Stopping { get; set; }
        public bool RingPending { get; set; }
        public bool Settling { get; set; }
        public bool Recheck { get; set; }
        public int InterruptEpoch { get; set; }
    }
}
