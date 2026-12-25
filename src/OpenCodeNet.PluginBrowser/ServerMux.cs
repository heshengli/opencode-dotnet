using System.Net.Sockets;
using System.Threading.Channels;

namespace OpenCodeNet.PluginBrowser;

public sealed class ServerMuxOptions
{
    public StreamMuxConfig.Options Config { get; init; } = new();
    public AttachmentPolicy? Policy { get; init; }
    public int ConnectTimeoutMs { get; init; } = 10_000;
    public Func<TunnelTarget, CancellationToken, Task<ITargetSocket>>? Connect { get; init; }
}

/// <summary>Shared timer-based heartbeat driver (disabled when intervalMs &lt;= 0 for deterministic tests).</summary>
internal sealed class StreamMuxHeartbeatDriver
{
    private readonly IBinaryTransport _socket;
    private readonly StreamFrameScheduler _writer;
    private readonly long _intervalMs;
    private readonly long _timeoutMs;
    private readonly Action _onTimeout;
    private Timer? _timer;
    private long _lastHeard;

    public StreamMuxHeartbeatDriver(
        IBinaryTransport socket,
        StreamFrameScheduler writer,
        long intervalMs,
        long timeoutMs,
        Action onTimeout)
    {
        _socket = socket;
        _writer = writer;
        _intervalMs = intervalMs;
        _timeoutMs = timeoutMs;
        _onTimeout = onTimeout;
        _lastHeard = Environment.TickCount64;
        if (intervalMs > 0)
            _timer = new Timer(_ => Tick(), null, TimeSpan.FromMilliseconds(intervalMs), TimeSpan.FromMilliseconds(intervalMs));
    }

    public void Heard() => Interlocked.Exchange(ref _lastHeard, Environment.TickCount64);

    private void Tick()
    {
        var now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastHeard) > _timeoutMs)
        {
            _onTimeout();
            return;
        }
        if (_socket.ReadyState != StreamFrameScheduler.WsOpen) return;
        try { _socket.Ping(); } catch { }
        _writer.EnqueueControl(new StreamWire.PingFrame(new byte[8]));
    }

    public void Stop() => _timer?.Dispose();
}

/// <summary>
/// Port of createServerMux in packages/plugin-browser/src/stream-mux.ts. Owns target TCP
/// connections for one live desktop browser attachment, enforcing egress policy, per-attachment
/// and global caps, credit-based flow control, half-close, RESET, and clean teardown.
/// </summary>
public sealed class ServerMux
{
    private readonly object _gate = new();
    private readonly IBinaryTransport _socket;
    private readonly StreamMuxConfig.Resolved _cfg;
    private readonly StreamFrameScheduler _writer;
    private readonly StreamMuxHeartbeatDriver _heartbeat;
    private readonly Func<TunnelTarget, CancellationToken, Task<ITargetSocket>> _connectTarget;
    private readonly TaskCompletionSource<MuxCloseInfo> _closedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Dictionary<int, ServerStream> _streams = new();
    private IDisposable? _offMessage;
    private IDisposable? _offClose;
    private IDisposable? _offError;
    private long _attachmentBytes;
    private int _pendingConnects;
    private bool _closed;

    public ServerMux(IBinaryTransport socket, ServerMuxOptions options)
    {
        _socket = socket;
        _cfg = StreamMuxConfig.Resolve(options.Config);
        _writer = new StreamFrameScheduler(socket, _cfg.MaxWsBufferedBytes, _ =>
            Shutdown(1006, "write failed", false), _gate);
        _heartbeat = new StreamMuxHeartbeatDriver(socket, _writer, _cfg.HeartbeatIntervalMs,
            _cfg.HeartbeatTimeoutMs, () => Shutdown(1001, "heartbeat timeout", true));
        var policy = options.Policy;
        _connectTarget = options.Connect ?? (async (target, ct) =>
        {
            var client = policy is not null
                ? await policy.ConnectAsync(target, ct, options.ConnectTimeoutMs).ConfigureAwait(false)
                : await ConnectLegacyAsync(target, ct).ConfigureAwait(false);
            return (ITargetSocket)new TcpTargetSocket(client);
        });

        _offMessage = socket.OnMessage(OnMessage);
        _offClose = socket.OnClose((code, reason) => Shutdown(code, reason, false));
        _offError = socket.OnError(error => Shutdown(1006, error.Message, true));
    }

    public Task<MuxCloseInfo> Closed => _closedTcs.Task;
    public int ActiveStreams { get { lock (_gate) return _streams.Count; } }
    public long BufferedBytes { get { lock (_gate) return _attachmentBytes; } }

    public void Close(int code = BrowserTunnelHost.CloseAttachmentClosed, string reason = "attachment closed")
    {
        lock (_gate)
        {
            if (_closed) return;
            if (_socket.ReadyState == StreamFrameScheduler.WsOpen)
            {
                try
                {
                    _socket.SendRaw(StreamWire.EncodeFrame(
                        new StreamWire.GoAwayFrame(StreamWire.ResetCode.AttachmentClosed, reason)));
                }
                catch { }
            }
        }
        Shutdown(code, reason, false);
    }

    private static async Task<TcpClient> ConnectLegacyAsync(TunnelTarget target, CancellationToken ct)
    {
        var client = new TcpClient { NoDelay = true };
        try
        {
            await client.ConnectAsync(target.Host, target.Port, ct).ConfigureAwait(false);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private bool ReserveBytesLocked(int bytes)
    {
        if (bytes <= 0) return true;
        if (_attachmentBytes + bytes > _cfg.MaxAttachmentBufferedBytes) return false;
        if (!_cfg.GlobalLimits.TryReserveBytes(bytes)) return false;
        _attachmentBytes += bytes;
        return true;
    }

    private void ReleaseBytesLocked(int bytes)
    {
        if (bytes <= 0) return;
        _attachmentBytes = Math.Max(0, _attachmentBytes - bytes);
        _cfg.GlobalLimits.ReleaseBytes(bytes);
    }

    private void CleanupStreamLocked(ServerStream stream, int? sendReset = null, string? resetReason = null)
    {
        if (stream.Status == "closed") return;
        var wasConnecting = stream.Status == "connecting";
        stream.Status = "closed";
        _streams.Remove(stream.Id);
        _cfg.GlobalLimits.ReleaseStream();
        if (wasConnecting)
        {
            _pendingConnects = Math.Max(0, _pendingConnects - 1);
            _cfg.GlobalLimits.ReleasePendingConnect();
            stream.ConnectAbort.Cancel();
        }
        if (stream.InboundPendingBytes > 0)
        {
            ReleaseBytesLocked(stream.InboundPendingBytes);
            stream.InboundPendingBytes = 0;
        }
        if (stream.OutboundBytes > 0)
        {
            ReleaseBytesLocked(stream.OutboundBytes);
            stream.OutboundBytes = 0;
        }
        stream.OutboundChunks.Clear();
        stream.OutboundOffset = 0;
        stream.InboundQueue.Writer.TryComplete();
        try { stream.Target?.Dispose(); } catch { }
        stream.Target = null;
        if (sendReset.HasValue && !_closed)
        {
            _writer.EnqueueControl(new StreamWire.ResetFrame(stream.Id, sendReset.Value, resetReason ?? ""));
        }
    }

    private void MaybeFinishStreamLocked(ServerStream stream)
    {
        if (stream.Status == "open" && stream.InboundFinReceived && stream.OutboundFinSent)
            CleanupStreamLocked(stream);
    }

    private void ProtocolFail(string reason)
    {
        lock (_gate)
        {
            if (_closed) return;
            _writer.EnqueueControl(new StreamWire.GoAwayFrame(StreamWire.ResetCode.ProtocolError, reason));
        }
        Shutdown(1002, reason, false);
    }

    private void OnMessage(byte[]? raw)
    {
        lock (_gate)
        {
            if (_closed) return;
            _heartbeat.Heard();
        }
        if (raw is null)
        {
            ProtocolFail("Text WebSocket frames are not permitted on browser stream tunnel.");
            return;
        }
        StreamWire.Frame frame;
        try { frame = StreamWire.DecodeFrame(raw); }
        catch (Exception ex) { ProtocolFail(ex.Message); return; }

        switch (frame)
        {
            case StreamWire.OpenFrame open: HandleOpen(open); return;
            case StreamWire.DataFrame data: HandleData(data); return;
            case StreamWire.WindowUpdateFrame window: HandleWindowUpdate(window); return;
            case StreamWire.FinFrame fin: HandleFin(fin); return;
            case StreamWire.ResetFrame reset: HandleReset(reset); return;
            case StreamWire.PingFrame ping: _writer.EnqueueControl(new StreamWire.PongFrame(ping.Token)); return;
            case StreamWire.PongFrame: return;
            case StreamWire.GoAwayFrame goaway: Shutdown(1000, string.IsNullOrEmpty(goaway.Reason) ? "peer goaway" : goaway.Reason, false); return;
            case StreamWire.OpenedFrame: ProtocolFail("Client may not send OPENED frames."); return;
        }
    }

    private void HandleOpen(StreamWire.OpenFrame frame)
    {
        lock (_gate)
        {
            if (_closed) return;
            if (_streams.ContainsKey(frame.StreamID))
            {
                ProtocolFail($"Duplicate streamID {frame.StreamID}.");
                return;
            }
            if (_streams.Count >= _cfg.MaxStreams || _pendingConnects >= _cfg.MaxPendingConnects)
            {
                _writer.EnqueueControl(new StreamWire.ResetFrame(frame.StreamID,
                    StreamWire.ResetCode.LimitExceeded, "Browser attachment stream limit exceeded."));
                return;
            }
            if (!_cfg.GlobalLimits.TryAcquireStream())
            {
                _writer.EnqueueControl(new StreamWire.ResetFrame(frame.StreamID,
                    StreamWire.ResetCode.LimitExceeded, "Server browser stream capacity reached."));
                return;
            }
            if (!_cfg.GlobalLimits.TryAcquirePendingConnect())
            {
                _cfg.GlobalLimits.ReleaseStream();
                _writer.EnqueueControl(new StreamWire.ResetFrame(frame.StreamID,
                    StreamWire.ResetCode.LimitExceeded, "Server pending connect capacity reached."));
                return;
            }
            _pendingConnects += 1;
            var stream = new ServerStream(frame.StreamID, frame.InitialWindow, _cfg, this);
            _streams[frame.StreamID] = stream;
            _ = Task.Run(() => ConnectTargetAsync(stream, new TunnelTarget(frame.Host, frame.Port)));
        }
    }

    private async Task ConnectTargetAsync(ServerStream stream, TunnelTarget target)
    {
        ITargetSocket? targetSocket = null;
        try
        {
            targetSocket = await _connectTarget(target, stream.ConnectAbort.Token).ConfigureAwait(false);
            lock (_gate)
            {
                if (_closed || stream.Status != "connecting")
                {
                    targetSocket.Dispose();
                    return;
                }
                _pendingConnects = Math.Max(0, _pendingConnects - 1);
                _cfg.GlobalLimits.ReleasePendingConnect();
                stream.Status = "open";
                stream.Target = targetSocket;
                stream.OpenedAt = Environment.TickCount64;
                _writer.EnqueueControl(new StreamWire.OpenedFrame(stream.Id, stream.RecvWindow));
            }
            _ = Task.Run(() => ReadTargetLoopAsync(stream, targetSocket));
            _ = Task.Run(() => DrainInboundLoopAsync(stream, targetSocket));
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                if (_closed || stream.Status != "connecting") return;
                var code = ex is EgressDeniedError ? StreamWire.ResetCode.PolicyDenied : StreamWire.ResetCode.ConnectFailed;
                CleanupStreamLocked(stream, code, Truncate(ex.Message, 200));
            }
        }
    }

    private async Task ReadTargetLoopAsync(ServerStream stream, ITargetSocket target)
    {
        var buffer = new byte[_cfg.FrameChunkBytes];
        try
        {
            while (true)
            {
                var read = await target.ReadAsync(buffer, stream.ConnectAbort.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    OnTargetEnd(stream);
                    return;
                }
                OnTargetData(stream, buffer[..read]);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            OnTargetError(stream, ex);
        }
    }

    private void OnTargetData(ServerStream stream, byte[] copy)
    {
        lock (_gate)
        {
            if (_closed || stream.Status != "open") return;
            if (!ReserveBytesLocked(copy.Length))
            {
                CleanupStreamLocked(stream, StreamWire.ResetCode.LimitExceeded, "Attachment buffer limit exceeded.");
                return;
            }
            stream.OutboundChunks.Enqueue(copy);
            stream.OutboundBytes += copy.Length;
            if (stream.OutboundBytes >= _cfg.StreamOutboundHighWaterBytes || stream.SendWindow == 0)
                stream.Paused = true;
            _writer.MarkWritable(stream);
        }
    }

    private void OnTargetEnd(ServerStream stream)
    {
        lock (_gate)
        {
            if (_closed || stream.Status != "open") return;
            stream.OutboundFinPending = true;
            _writer.MarkWritable(stream);
        }
    }

    private void OnTargetError(ServerStream stream, Exception ex)
    {
        lock (_gate)
        {
            if (_closed || stream.Status != "open") return;
            CleanupStreamLocked(stream, StreamWire.ResetCode.InternalError, Truncate(ex.Message, 200));
        }
    }

    private void HandleData(StreamWire.DataFrame frame)
    {
        lock (_gate)
        {
            if (_closed) return;
            var stream = _streams.GetValueOrDefault(frame.StreamID);
            if (stream is null) return;
            if (stream.Status != "open" || stream.Target is null || stream.InboundFinReceived)
            {
                CleanupStreamLocked(stream, StreamWire.ResetCode.ProtocolError, "DATA on non-writable stream.");
                return;
            }
            var len = frame.Data.Length;
            if (len > stream.RecvWindow)
            {
                CleanupStreamLocked(stream, StreamWire.ResetCode.ProtocolError, "Stream receive window exceeded.");
                return;
            }
            if (!ReserveBytesLocked(len))
            {
                CleanupStreamLocked(stream, StreamWire.ResetCode.LimitExceeded, "Attachment inbound buffer limit exceeded.");
                return;
            }
            stream.RecvWindow -= len;
            stream.InboundPendingBytes += len;
            // Node's socket.write preserves FIFO order on a target; enqueue into a per-stream
            // channel so the shared WS reader never blocks and writes stay strictly ordered.
            stream.InboundQueue.Writer.TryWrite(frame.Data);
        }
    }

    private async Task DrainInboundLoopAsync(ServerStream stream, ITargetSocket target)
    {
        try
        {
            await foreach (var item in stream.InboundQueue.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                if (item is null)
                {
                    // FIN sentinel: Node's socket.end() flushes queued writes before half-closing,
                    // so EndWrite must run only after every preceding DATA chunk was written.
                    lock (_gate)
                    {
                        if (_closed || stream.Status != "open") return;
                        try { target.EndWrite(); } catch { }
                        MaybeFinishStreamLocked(stream);
                    }
                    return;
                }
                var len = item.Length;
                Exception? failure = null;
                try { await target.WriteAsync(item, stream.ConnectAbort.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                catch (Exception ex) { failure = ex; }

                lock (_gate)
                {
                    if (stream.InboundPendingBytes >= len)
                    {
                        stream.InboundPendingBytes -= len;
                        ReleaseBytesLocked(len);
                    }
                    if (_closed || stream.Status != "open") return;
                    if (failure is not null)
                    {
                        CleanupStreamLocked(stream, StreamWire.ResetCode.InternalError, Truncate(failure.Message, 200));
                        return;
                    }
                    var delta = stream.Credit.Consume(len, stream.InboundFinReceived);
                    if (delta.HasValue)
                    {
                        stream.RecvWindow += delta.Value;
                        _writer.EnqueueControl(new StreamWire.WindowUpdateFrame(stream.Id, delta.Value));
                    }
                }
            }
        }
        catch (Exception) { /* channel completed or target disposed during cleanup */ }
    }

    private void HandleWindowUpdate(StreamWire.WindowUpdateFrame frame)
    {
        lock (_gate)
        {
            if (_closed) return;
            var stream = _streams.GetValueOrDefault(frame.StreamID);
            if (stream is null || stream.Status == "closed") return;
            if (StreamMuxAlgorithms.WouldOverflowSendWindow(stream.SendWindow, frame.Delta))
            {
                CleanupStreamLocked(stream, StreamWire.ResetCode.ProtocolError, "Send window overflow.");
                return;
            }
            stream.SendWindow += frame.Delta;
            if (stream.Status == "open")
            {
                _writer.MarkWritable(stream);
                if (stream.Paused && stream.OutboundBytes <= _cfg.StreamOutboundLowWaterBytes && stream.SendWindow > 0)
                    stream.Paused = false;
            }
        }
    }

    private void HandleFin(StreamWire.FinFrame frame)
    {
        lock (_gate)
        {
            if (_closed) return;
            var stream = _streams.GetValueOrDefault(frame.StreamID);
            if (stream is null || stream.Status != "open" || stream.Target is null) return;
            if (stream.InboundFinReceived) return;
            stream.InboundFinReceived = true;
            // Queued as a sentinel so EndWrite runs only after all preceding DATA has been written.
            stream.InboundQueue.Writer.TryWrite(null);
        }
    }

    private void HandleReset(StreamWire.ResetFrame frame)
    {
        lock (_gate)
        {
            if (_closed) return;
            if (_streams.TryGetValue(frame.StreamID, out var stream)) CleanupStreamLocked(stream);
        }
    }

    private void Shutdown(int code, string reason, bool terminate)
    {
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            _heartbeat.Stop();
            _offMessage?.Dispose();
            _offClose?.Dispose();
            _offError?.Dispose();
            foreach (var stream in _streams.Values.ToArray()) CleanupStreamLocked(stream);
            _writer.Close();
        }
        try
        {
            if (terminate) _socket.Terminate();
            else if (_socket.ReadyState == StreamFrameScheduler.WsOpen) _socket.Close(code, Truncate(reason, 120));
        }
        catch { }
        _closedTcs.TrySetResult(new MuxCloseInfo(code, reason, code == BrowserTunnelHost.CloseAttachmentReplaced));
    }

    internal static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max];

    internal sealed class ServerStream(int id, int initialWindow, StreamMuxConfig.Resolved cfg, ServerMux owner)
        : IWritableMuxStream
    {
        public int Id { get; } = id;
        public string Status { get; set; } = "connecting";
        public CancellationTokenSource ConnectAbort { get; } = new();
        public ITargetSocket? Target { get; set; }
        public long OpenedAt { get; set; }
        public int SendWindow { get; set; } = initialWindow;
        public int RecvWindow { get; set; } = cfg.StreamWindowBytes;
        public StreamMuxAlgorithms.CreditAccumulator Credit { get; } = new(cfg.CreditBatchBytes);
        public int InboundPendingBytes { get; set; }
        public Channel<byte[]?> InboundQueue { get; } = Channel.CreateUnbounded<byte[]?>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
        });
        public Queue<byte[]> OutboundChunks { get; } = new();
        public int OutboundOffset { get; set; }
        public int OutboundBytes { get; set; }
        public bool OutboundFinPending { get; set; }
        public bool OutboundFinSent { get; set; }
        public bool InboundFinReceived { get; set; }
        public bool Paused { get; set; }
        public bool InRoundRobin { get; set; }

        public bool HasWritableOutput()
        {
            if (Status != "open") return false;
            if (OutboundBytes > 0 && SendWindow > 0) return true;
            return OutboundBytes == 0 && OutboundFinPending && !OutboundFinSent;
        }

        public byte[]? NextOutboundFrame()
        {
            // Called only under owner._gate, which is shared with the frame scheduler.
            if (Status != "open") return null;
            if (OutboundBytes > 0 && SendWindow > 0)
            {
                var maxTake = Math.Min(cfg.FrameChunkBytes, SendWindow);
                var (bytes, nextOffset) = StreamMuxAlgorithms.TakeChunk(OutboundChunks, OutboundOffset, maxTake);
                OutboundOffset = nextOffset;
                OutboundBytes -= bytes.Length;
                SendWindow -= bytes.Length;
                owner.ReleaseBytesLocked(bytes.Length);
                if (Paused && OutboundBytes <= cfg.StreamOutboundLowWaterBytes && SendWindow > 0)
                    Paused = false;
                return StreamWire.EncodeFrame(new StreamWire.DataFrame(Id, bytes));
            }
            if (OutboundBytes == 0 && OutboundFinPending && !OutboundFinSent)
            {
                OutboundFinSent = true;
                var encoded = StreamWire.EncodeFrame(new StreamWire.FinFrame(Id));
                owner.MaybeFinishStreamLocked(this);
                return encoded;
            }
            return null;
        }
    }
}
