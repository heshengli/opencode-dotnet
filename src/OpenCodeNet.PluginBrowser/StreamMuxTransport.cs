using System.Net.Sockets;
using System.Threading.Channels;

namespace OpenCodeNet.PluginBrowser;

/// <summary>
/// Full binary WebSocket transport required by the server/client mux, extending the minimal
/// scheduler socket with message/close/error/pong events and best-effort GOAWAY/lifecycle calls.
/// A null message payload represents a forbidden text frame.
/// </summary>
public interface IBinaryTransport : IBinarySocket
{
    IDisposable OnMessage(Action<byte[]?> handler);
    IDisposable OnClose(Action<int, string> handler);
    IDisposable OnError(Action<Exception> handler);
    IDisposable OnPong(Action handler);
    void SendRaw(byte[] frame);
    void Close(int code, string reason);
    void Terminate();
    void Ping();
}

public sealed record MuxCloseInfo(int Code, string Reason, bool Replaced);

/// <summary>A target TCP connection driven by the server mux.</summary>
public interface ITargetSocket : IDisposable
{
    Task<int> ReadAsync(byte[] buffer, CancellationToken ct);
    Task WriteAsync(byte[] data, CancellationToken ct);
    void EndWrite();
}

/// <summary>Adapts a TcpClient to ITargetSocket, caching NetworkStream for half-close semantics.</summary>
public sealed class TcpTargetSocket(TcpClient client) : ITargetSocket
{
    private readonly NetworkStream _stream = client.GetStream();

    public async Task<int> ReadAsync(byte[] buffer, CancellationToken ct)
        => await _stream.ReadAsync(buffer, ct).ConfigureAwait(false);

    public async Task WriteAsync(byte[] data, CancellationToken ct)
    {
        if (data.Length > 0) await _stream.WriteAsync(data, ct).ConfigureAwait(false);
        await _stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public void EndWrite()
    {
        try { client.Client.Shutdown(SocketShutdown.Send); }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
    }

    public void Dispose() => client.Dispose();
}

/// <summary>
/// Deterministic in-memory paired binary transports for multiplexer tests, mirroring upstream
/// createSocketPair(): optional deterministic manual flush (gateServerSends) and bufferedAmount
/// simulation, with strictly ordered FIFO delivery and no wall-clock races.
/// </summary>
public sealed class InMemoryTransportPair
{
    private readonly InMemoryBinaryTransport _client;
    private readonly InMemoryBinaryTransport _server;

    public InMemoryTransportPair(bool simulateBuffered = false, bool gateServerSends = false)
    {
        _client = new InMemoryBinaryTransport(simulateBuffered, gated: false);
        _server = new InMemoryBinaryTransport(simulateBuffered || gateServerSends, gated: gateServerSends);
        _client.ConnectPeer(_server);
        _server.ConnectPeer(_client);
    }

    public IBinaryTransport Client => _client;
    public IBinaryTransport Server => _server;
    public InMemoryBinaryTransport ClientRaw => _client;
    public InMemoryBinaryTransport ServerRaw => _server;

    public bool FlushOneServerFrame() => _server.FlushOnePending();

    public Task WaitIdleAsync() => Task.WhenAll(_client.WaitIdleAsync(), _server.WaitIdleAsync());
}

public sealed class InMemoryBinaryTransport : IBinaryTransport, IDisposable
{
    private readonly object _gate = new();
    private readonly bool _simulateBuffered;
    private readonly bool _gated;
    private readonly Channel<Action> _deliveries = Channel.CreateUnbounded<Action>(new UnboundedChannelOptions
    {
        SingleReader = true,
        SingleWriter = false,
    });
    private readonly List<StreamWire.Frame> _sentFrames = new();
    private readonly List<Action> _pendingSends = new();
    private readonly List<Action<byte[]?>> _messageListeners = new();
    private readonly List<Action<int, string>> _closeListeners = new();
    private readonly List<Action<Exception>> _errorListeners = new();
    private readonly List<Action> _pongListeners = new();
    private List<TaskCompletionSource> _idleWaiters = new();
    private InMemoryBinaryTransport? _peer;
    private int _inFlight;
    private long _bufferedAmount;
    private long _maxBufferedAmount;
    private int _readyState = StreamFrameScheduler.WsOpen;

    internal InMemoryBinaryTransport(bool simulateBuffered, bool gated)
    {
        _simulateBuffered = simulateBuffered;
        _gated = gated;
        _ = Task.Run(DrainDeliveriesAsync);
    }

    internal void ConnectPeer(InMemoryBinaryTransport peer) => _peer = peer;

    public int ReadyState { get { lock (_gate) return _readyState; } }
    public long BufferedAmount { get { lock (_gate) return _bufferedAmount; } }
    public long MaxBufferedAmount { get { lock (_gate) return _maxBufferedAmount; } }
    public IReadOnlyList<StreamWire.Frame> SentFrames { get { lock (_gate) return _sentFrames.ToArray(); } }
    public int PendingSends { get { lock (_gate) return _pendingSends.Count; } }

    private void Enqueue(Action action)
    {
        lock (_gate)
        {
            if (!_deliveries.Writer.TryWrite(action)) return;
            _inFlight++;
        }
    }

    private async Task DrainDeliveriesAsync()
    {
        await foreach (var action in _deliveries.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try { action(); }
            catch (Exception ex)
            {
                Action<Exception>[] listeners;
                lock (_gate) listeners = _errorListeners.ToArray();
                foreach (var listener in listeners) listener(ex);
            }
            finally
            {
                List<TaskCompletionSource>? ready = null;
                lock (_gate)
                {
                    _inFlight--;
                    if (_inFlight == 0 && _idleWaiters.Count > 0)
                    {
                        ready = _idleWaiters;
                        _idleWaiters = new();
                    }
                }
                if (ready is not null)
                    foreach (var waiter in ready) waiter.TrySetResult();
            }
        }
    }

    public Task WaitIdleAsync()
    {
        lock (_gate)
        {
            if (_inFlight == 0) return Task.CompletedTask;
            var waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _idleWaiters.Add(waiter);
            return waiter.Task;
        }
    }

    public void Send(byte[] frame, Action<Exception?> onWritten)
    {
        Action? dispatch;
        lock (_gate)
        {
            if (_readyState != StreamFrameScheduler.WsOpen)
            {
                dispatch = null;
            }
            else
            {
                var copy = (byte[])frame.Clone();
                _sentFrames.Add(StreamWire.DecodeFrame(copy));
                if (_simulateBuffered)
                {
                    _bufferedAmount += copy.Length;
                    if (_bufferedAmount > _maxBufferedAmount) _maxBufferedAmount = _bufferedAmount;
                }
                dispatch = () =>
                {
                    if (_simulateBuffered)
                    {
                        long remaining;
                        lock (_gate) remaining = Math.Max(0, _bufferedAmount - copy.Length);
                        UpdateBuffered(remaining);
                    }
                    onWritten(null);
                    _peer?.Deliver(copy);
                };
                if (_gated) _pendingSends.Add(dispatch);
            }
        }
        if (dispatch is null)
        {
            onWritten(new InvalidOperationException("socket closed"));
            return;
        }
        if (!_gated) Enqueue(dispatch);
    }

    private void UpdateBuffered(long value)
    {
        lock (_gate) _bufferedAmount = value;
    }

    public bool FlushOnePending()
    {
        Action? next;
        lock (_gate)
        {
            if (_pendingSends.Count == 0) return false;
            next = _pendingSends[0];
            _pendingSends.RemoveAt(0);
        }
        Enqueue(next);
        return true;
    }

    private void Deliver(byte[] frame)
    {
        Action<byte[]?>[] listeners;
        lock (_gate)
        {
            if (_readyState != StreamFrameScheduler.WsOpen) return;
            listeners = _messageListeners.ToArray();
        }
        foreach (var listener in listeners) listener(frame);
    }

    /// <summary>Delivers a forbidden text frame to this side to exercise protocol-fail handling.</summary>
    public void DeliverText()
    {
        Action<byte[]?>[] listeners;
        lock (_gate) listeners = _messageListeners.ToArray();
        foreach (var listener in listeners) listener(null);
    }

    private void FinishClose(int code, string reason)
    {
        Action<int, string>[] listeners;
        lock (_gate)
        {
            if (_readyState == 3) return;
            _readyState = 3;
            listeners = _closeListeners.ToArray();
        }
        foreach (var listener in listeners) listener(code, reason);
    }

    public void SendRaw(byte[] frame) => Send(frame, _ => { });

    public void Close(int code, string reason)
    {
        var peer = _peer;
        FinishClose(code, reason);
        if (peer is not null) peer.Enqueue(() => peer.FinishClose(code, reason));
    }

    public void Terminate()
    {
        var peer = _peer;
        FinishClose(1006, "terminated");
        if (peer is not null) peer.Enqueue(() => peer.FinishClose(1006, "terminated"));
    }

    public void Ping()
    {
        var peer = _peer;
        if (peer is null) return;
        peer.Enqueue(() =>
        {
            Action[] listeners;
            lock (peer._gate)
            {
                if (peer._readyState != StreamFrameScheduler.WsOpen || _readyState != StreamFrameScheduler.WsOpen) return;
                listeners = peer._pongListeners.ToArray();
            }
            foreach (var listener in listeners) listener();
        });
    }

    public IDisposable OnMessage(Action<byte[]?> handler)
    {
        lock (_gate) _messageListeners.Add(handler);
        return new Disposer(() => { lock (_gate) _messageListeners.Remove(handler); });
    }

    public IDisposable OnClose(Action<int, string> handler)
    {
        lock (_gate) _closeListeners.Add(handler);
        return new Disposer(() => { lock (_gate) _closeListeners.Remove(handler); });
    }

    public IDisposable OnError(Action<Exception> handler)
    {
        lock (_gate) _errorListeners.Add(handler);
        return new Disposer(() => { lock (_gate) _errorListeners.Remove(handler); });
    }

    public IDisposable OnPong(Action handler)
    {
        lock (_gate) _pongListeners.Add(handler);
        return new Disposer(() => { lock (_gate) _pongListeners.Remove(handler); });
    }

    public void Dispose()
    {
        _deliveries.Writer.TryComplete();
        lock (_gate) _readyState = 3;
    }

    private sealed class Disposer(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }
}
