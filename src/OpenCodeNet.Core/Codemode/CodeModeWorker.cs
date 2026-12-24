using System.Text.Json;
using System.Threading.Channels;

namespace OpenCodeNet.Core.Codemode;

/// <summary>worker 的 stop 中断信号（不参与重试）。</summary>
internal sealed class CodeModeWorkerStoppedException : Exception;

/// <summary>
/// 对齐 origin/dev packages/core/src/tool/plugin/codemode-worker.ts：
/// 单个 worker 的 ask / stop / close 通过单一 FIFO 队列串行化，同步入队保证 JS 调用顺序。
/// - epoch 使 stop 之前入队的 ask 在轮到时以 "was stopped" 失败；
/// - stop 取消活跃 ask 并清空排队 ask，但不关闭句柄，之后仍可 ask；
/// - close 幂等，取消后台 job 与子会话，保留 transcript 可读但不可再提示。
/// </summary>
public sealed class CodeModeWorker : ICodeModeAgentWorker, IDisposable
{
    private abstract record Command;
    private sealed record AskCommand(int Epoch, string Message, JsonElement? Schema, bool Wrapped, int Retries,
        TaskCompletionSource<object?> Done) : Command;
    private sealed record StopCommand(TaskCompletionSource<bool> Done) : Command;
    private sealed record CloseCommand(TaskCompletionSource<bool> Done) : Command;

    private readonly Channel<Command> _queue = Channel.CreateUnbounded<Command>(new UnboundedChannelOptions
    {
        SingleReader = true,
        SingleWriter = false,
    });
    private readonly Func<string, JsonElement?, bool, int, Func<bool>, CancellationToken, Task<object?>> _runAsk;
    private readonly Func<CancellationToken, Task<IReadOnlyList<CodeModeWorkerJob>>> _listJobs;
    private readonly Func<CancellationToken, Task> _onStop;
    private readonly Func<CancellationToken, Task> _onClose;
    private readonly Action _onRelease;
    private readonly Action _onMarkStopping;
    private readonly Action _onUnmarkStopping;
    private readonly Func<Exception, CodeModeAgentException> _callError;
    private readonly Func<int, Func<CancellationToken, Task<object?>>, CancellationToken, Task<object?>> _gate;
    private readonly object _gateLock = new();

    private int _epoch;
    private CancellationTokenSource? _activeCancel;
    private TaskCompletionSource<bool>? _closing;
    private Exception? _dead;
    private readonly List<TaskCompletionSource<bool>> _deferredStops = [];
    private readonly TaskCompletionSource<bool> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _lifetime = new();

    public CodeModeWorker(
        string id,
        Func<string, JsonElement?, bool, int, Func<bool>, CancellationToken, Task<object?>> runAsk,
        Func<CancellationToken, Task<IReadOnlyList<CodeModeWorkerJob>>> listJobs,
        Func<CancellationToken, Task> onStop,
        Func<CancellationToken, Task> onClose,
        Func<int, Func<CancellationToken, Task<object?>>, CancellationToken, Task<object?>> gate,
        Func<Exception, CodeModeAgentException> callError,
        Action? onRelease = null,
        Action? onMarkStopping = null,
        Action? onUnmarkStopping = null)
    {
        Id = id;
        _runAsk = runAsk;
        _listJobs = listJobs;
        _onStop = onStop;
        _onClose = onClose;
        _gate = gate;
        _callError = callError;
        _onRelease = onRelease ?? (() => { });
        _onMarkStopping = onMarkStopping ?? (() => { });
        _onUnmarkStopping = onUnmarkStopping ?? (() => { });
        _ = Task.Run(LoopAsync);
    }

    public string Id { get; }

    private bool IsClosing { get { lock (_gateLock) return _closing is not null; } }

    private CodeModeAgentException ClosedError() => new($"Worker {Id} is closed.");

    private CodeModeAgentException StoppedError() =>
        new(IsClosing ? $"Worker {Id} is closed." : $"Worker {Id} was stopped.");

    private Exception? Dead { get { lock (_gateLock) return _dead; } }

    public Task<object?> AskAsync(string message, JsonElement? schema, bool wrapped, int retries, CancellationToken ct)
    {
        lock (_gateLock)
        {
            if (_closing is not null) return Task.FromException<object?>(ClosedError());
            if (_dead is not null) return Task.FromException<object?>(_callError(_dead));
            var done = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _queue.Writer.TryWrite(new AskCommand(_epoch, message, schema, wrapped, retries, done));
            return done.Task.WaitAsync(ct);
        }
    }

    public Task<IReadOnlyList<CodeModeWorkerJob>> JobsAsync(CancellationToken ct)
    {
        lock (_gateLock)
        {
            if (_closing is not null) return Task.FromException<IReadOnlyList<CodeModeWorkerJob>>(ClosedError());
            if (_dead is not null) return Task.FromException<IReadOnlyList<CodeModeWorkerJob>>(_callError(_dead));
        }
        return _listJobs(ct);
    }

    public Task StopAsync(CancellationToken ct)
    {
        lock (_gateLock)
        {
            if (_closing is not null) return Task.FromException(ClosedError());
            if (_dead is not null) return Task.FromException(_callError(_dead));
            _epoch++;
            CancelActiveLocked();
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _queue.Writer.TryWrite(new StopCommand(done));
            return done.Task.WaitAsync(ct);
        }
    }

    public Task CloseAsync(CancellationToken ct = default)
    {
        TaskCompletionSource<bool> finished;
        lock (_gateLock)
        {
            if (_closing is not null) return _closing.Task.WaitAsync(ct);
            finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _closing = finished;
            _epoch++;
            _onRelease();
            _onMarkStopping();
            _lifetime.Cancel();
            CancelActiveLocked();
            var handled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _queue.Writer.TryWrite(new CloseCommand(handled));
            _ = FinishCloseAsync(handled, finished);
        }
        return finished.Task.WaitAsync(ct);
    }

    private void CancelActiveLocked()
    {
        _activeCancel?.Cancel();
        _activeCancel = null;
    }

    private async Task FinishCloseAsync(TaskCompletionSource<bool> handled, TaskCompletionSource<bool> finished)
    {
        try
        {
            await Task.WhenAny(handled.Task, _exited.Task).ConfigureAwait(false);
            if (!handled.Task.IsCompleted)
            {
                await RunOnCloseAsync().ConfigureAwait(false);
                handled.TrySetResult(true);
            }
            _queue.Writer.TryComplete();
        }
        finally
        {
            _onUnmarkStopping();
            finished.TrySetResult(true);
        }
    }

    private async Task RunOnCloseAsync()
    {
        try { await _onClose(CancellationToken.None).ConfigureAwait(false); }
        catch { /* close 清理异常不覆盖结果 */ }
        lock (_gateLock)
        {
            foreach (var stop in _deferredStops.ToArray()) stop.TrySetResult(true);
            _deferredStops.Clear();
        }
    }

    private async Task LoopAsync()
    {
        try
        {
            while (await _queue.Reader.WaitToReadAsync(_lifetime.Token).ConfigureAwait(false))
            {
                while (_queue.Reader.TryRead(out var command))
                {
                    if (command is CloseCommand close)
                    {
                        await RunOnCloseAsync().ConfigureAwait(false);
                        close.Done.TrySetResult(true);
                        return;
                    }
                    if (command is StopCommand stop)
                    {
                        lock (_gateLock)
                        {
                            if (_closing is not null)
                            {
                                _deferredStops.Add(stop.Done);
                                continue;
                            }
                        }
                        try { await _onStop(_lifetime.Token).ConfigureAwait(false); stop.Done.TrySetResult(true); }
                        catch (Exception ex) { stop.Done.TrySetException(_callError(ex)); }
                        continue;
                    }
                    var ask = (AskCommand)command;
                    if (ask.Epoch < _epoch)
                    {
                        ask.Done.TrySetException(StoppedError());
                        continue;
                    }
                    using var cancel = new CancellationTokenSource();
                    lock (_gateLock)
                    {
                        _activeCancel = cancel;
                        if (_closing is not null)
                        {
                            ask.Done.TrySetException(ClosedError());
                            continue;
                        }
                    }
                    try
                    {
                        var value = await _gate(ask.Retries, ct => AwaitWithCancelAsync(
                            _runAsk(ask.Message, ask.Schema, ask.Wrapped, ask.Retries, () => IsClosing, ct),
                            cancel.Token), _lifetime.Token).ConfigureAwait(false);
                        ask.Done.TrySetResult(value);
                    }
                    catch (Exception ex)
                    {
                        ask.Done.TrySetException(ex is CodeModeWorkerStoppedException ? StoppedError() : _callError(ex));
                    }
                    finally
                    {
                        lock (_gateLock)
                            if (ReferenceEquals(_activeCancel, cancel)) _activeCancel = null;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            lock (_gateLock)
            {
                _dead ??= ex;
                _activeCancel?.Cancel();
                _activeCancel = null;
            }
            var error = _callError(ex);
            while (_queue.Reader.TryRead(out var item))
            {
                if (item is AskCommand a) a.Done.TrySetException(error);
                if (item is StopCommand s)
                {
                    lock (_gateLock)
                    {
                        if (_closing is not null) _deferredStops.Add(s.Done);
                        else s.Done.TrySetException(error);
                    }
                }
            }
            lock (_gateLock)
            {
                if (_closing is null)
                    foreach (var st in _deferredStops.ToArray()) st.TrySetException(error);
            }
        }
        finally
        {
            _queue.Writer.TryComplete();
            _exited.TrySetResult(true);
        }
    }

    private static async Task<object?> AwaitWithCancelAsync(Task<object?> task, CancellationToken cancel)
    {
        var cancelled = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var reg = cancel.Register(() => cancelled.TrySetException(new CodeModeWorkerStoppedException()));
        return await Task.WhenAny(task, cancelled.Task).ConfigureAwait(false) == task
            ? await task.ConfigureAwait(false)
            : await cancelled.Task.ConfigureAwait(false);
    }

    public void Dispose()
    {
        _lifetime.Cancel();
        _onUnmarkStopping();
        _lifetime.Dispose();
    }
}
