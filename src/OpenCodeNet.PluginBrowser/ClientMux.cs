namespace OpenCodeNet.PluginBrowser;

/// <summary>
/// Port of createClientMux in packages/plugin-browser/src/stream-mux.ts. Desktop-side multiplexed
/// stream client bound to one binary WebSocket, returning MuxDuplex instances per target TCP
/// connection with end-to-end credit backpressure, half-close, RESET, and no automatic replay.
/// </summary>
public sealed class ClientMux
{
    private readonly object _gate = new();
    private readonly IBinaryTransport _socket;
    private readonly StreamMuxConfig.Resolved _cfg;
    private readonly StreamFrameScheduler _writer;
    private readonly StreamMuxHeartbeatDriver _heartbeat;
    private readonly TaskCompletionSource<MuxCloseInfo> _closedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Dictionary<int, ClientStream> _streams = new();
    private IDisposable? _offMessage;
    private IDisposable? _offClose;
    private IDisposable? _offError;
    private long _attachmentBytes;
    private int _pendingConnects;
    private int _nextStreamID = 1;
    private bool _closed;
    private string _closeReason = "Browser tunnel disconnected.";

    public ClientMux(IBinaryTransport socket, StreamMuxConfig.Options? options = null)
    {
        _socket = socket;
        var merged = (options ?? new StreamMuxConfig.Options()) with
        {
            StreamWindowBytes = options?.StreamWindowBytes ?? StreamWire.DefaultClientStreamWindowBytes,
        };
        _cfg = StreamMuxConfig.Resolve(merged);
        _writer = new StreamFrameScheduler(socket, _cfg.MaxWsBufferedBytes, error =>
            Shutdown(1006, error.Message, true), _gate);
        _heartbeat = new StreamMuxHeartbeatDriver(socket, _writer, _cfg.HeartbeatIntervalMs,
            _cfg.HeartbeatTimeoutMs, () => Shutdown(1001, "Browser tunnel heartbeat timed out.", true));
        _offMessage = socket.OnMessage(OnMessage);
        _offClose = socket.OnClose((code, reason) => Shutdown(code, reason ?? "Browser tunnel closed.", false));
        _offError = socket.OnError(error => Shutdown(1006, error.Message ?? "Browser tunnel socket error.", true));
    }

    public Task<MuxCloseInfo> Closed => _closedTcs.Task;
    public int ActiveStreams { get { lock (_gate) return _streams.Count; } }
    public long BufferedBytes { get { lock (_gate) return _attachmentBytes; } }
    public bool IsClosed { get { lock (_gate) return _closed; } }

    public void Ping()
    {
        lock (_gate)
        {
            if (_closed) return;
            _writer.EnqueueControl(new StreamWire.PingFrame(new byte[8]));
        }
    }

    public void Close(int code = 1000, string reason = "client closed")
    {
        lock (_gate)
        {
            if (_closed) return;
            if (_socket.ReadyState == StreamFrameScheduler.WsOpen)
            {
                try
                {
                    _socket.SendRaw(StreamWire.EncodeFrame(
                        new StreamWire.GoAwayFrame(StreamWire.ResetCode.Cancelled, reason)));
                }
                catch { }
            }
        }
        Shutdown(code, reason, false, normalClose: true);
    }

    public async Task<MuxDuplex> OpenStreamAsync(TunnelTarget target, CancellationToken ct = default)
    {
        ClientStream stream;
        lock (_gate)
        {
            if (_closed) throw new IOException(_closeReason);
            if (ct.IsCancellationRequested) throw new OperationCanceledException("Browser tunnel open was cancelled.");
            if (_streams.Count >= _cfg.MaxStreams || _pendingConnects >= _cfg.MaxPendingConnects)
                throw new IOException($"Browser attachment has reached its {_cfg.MaxStreams}-stream limit.");
            var id = _nextStreamID;
            _nextStreamID = _nextStreamID >= int.MaxValue - 1 ? 1 : _nextStreamID + 1;
            if (_streams.ContainsKey(id)) throw new IOException("Browser stream ID space exhausted.");
            stream = new ClientStream(id, _cfg, this);
            _streams[id] = stream;
            _pendingConnects += 1;
            _writer.EnqueueControl(new StreamWire.OpenFrame(id, target.Host, target.Port, _cfg.StreamWindowBytes));
        }

        using var registration = ct.Register(() =>
        {
            lock (_gate)
            {
                if (stream.Status != "opening") return;
                CleanupStreamLocked(stream, new OperationCanceledException("Browser tunnel open was cancelled."),
                    sendReset: StreamWire.ResetCode.Cancelled);
            }
        });
        return await stream.Opened.Task.ConfigureAwait(false);
    }

    private bool ReserveBytesLocked(int bytes)
    {
        if (bytes <= 0) return true;
        if (_attachmentBytes + bytes > _cfg.MaxAttachmentBufferedBytes) return false;
        _attachmentBytes += bytes;
        return true;
    }

    private void ReleaseBytesLocked(int bytes)
    {
        if (bytes <= 0) return;
        _attachmentBytes = Math.Max(0, _attachmentBytes - bytes);
    }

    private void CleanupStreamLocked(
        ClientStream stream,
        Exception? error = null,
        bool normalClose = false,
        int? sendReset = null,
        string? resetReason = null)
    {
        if (stream.Status == "closed") return;
        var wasOpening = stream.Status == "opening";
        stream.Status = "closed";
        _streams.Remove(stream.Id);
        if (wasOpening) _pendingConnects = Math.Max(0, _pendingConnects - 1);
        if (stream.OutboundBytes > 0)
        {
            ReleaseBytesLocked(stream.OutboundBytes);
            stream.OutboundBytes = 0;
        }
        if (stream.InboundBytes > 0)
        {
            ReleaseBytesLocked(stream.InboundBytes);
            stream.InboundBytes = 0;
        }
        stream.OutboundChunks.Clear();
        stream.OutboundOffset = 0;
        stream.InboundChunks.Clear();

        var writeResume = stream.WriteResume;
        stream.WriteResume = null;
        var finalCallback = stream.FinalCallback;
        stream.FinalCallback = null;

        if (sendReset.HasValue && !_closed)
        {
            _writer.EnqueueControl(new StreamWire.ResetFrame(stream.Id, sendReset.Value, resetReason ?? ""));
        }
        var streamError = error ?? new IOException("Browser tunnel stream closed.");
        if (wasOpening) stream.Opened.TrySetException(streamError);
        var duplex = stream.Duplex;
        stream.Duplex = null;
        duplex?.MarkClosed();
        if (normalClose)
        {
            duplex?.CompleteInbound();
            writeResume?.TrySetException(streamError);
            finalCallback?.TrySetException(streamError);
            return;
        }
        duplex?.Fail(streamError);
        writeResume?.TrySetException(streamError);
        finalCallback?.TrySetException(streamError);
    }

    private void MaybeFinishStreamLocked(ClientStream stream)
    {
        if (stream.Status == "open" && stream.InboundFinReceived && stream.InboundBytes == 0 && stream.OutboundFinSent)
        {
            stream.Status = "closed";
            _streams.Remove(stream.Id);
        }
    }

    private void DrainInboundLocked(ClientStream stream)
    {
        while (stream.InboundChunks.Count > 0)
        {
            var chunk = stream.InboundChunks.Dequeue();
            stream.InboundBytes -= chunk.Length;
            ReleaseBytesLocked(chunk.Length);
            var delta = stream.Credit.Consume(chunk.Length, stream.InboundFinReceived);
            if (delta.HasValue)
            {
                stream.RecvWindow += delta.Value;
                _writer.EnqueueControl(new StreamWire.WindowUpdateFrame(stream.Id, delta.Value));
            }
            stream.Duplex?.PushInbound(chunk);
        }
        if (stream.InboundFinReceived)
        {
            stream.Duplex?.CompleteInbound();
            MaybeFinishStreamLocked(stream);
        }
    }

    private Task WriteToStreamAsync(ClientStream stream, byte[] data, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_closed || stream.Status != "open") throw new IOException(_closeReason);
            if (data.Length == 0) return Task.CompletedTask;
            if (!ReserveBytesLocked(data.Length))
            {
                var error = new IOException("Browser tunnel attachment buffer limit exceeded.");
                CleanupStreamLocked(stream, error, sendReset: StreamWire.ResetCode.LimitExceeded);
                throw error;
            }
            var copy = (byte[])data.Clone();
            stream.OutboundChunks.Enqueue(copy);
            stream.OutboundBytes += copy.Length;
            TaskCompletionSource? resume = null;
            if (stream.OutboundBytes >= _cfg.StreamOutboundHighWaterBytes)
            {
                resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                stream.WriteResume = resume;
            }
            // MarkWritable can synchronously pump frames and clear WriteResume, so capture the
            // completion source before calling it.
            _writer.MarkWritable(stream);
            return resume is not null ? AwaitResumeAsync(stream, resume, ct) : Task.CompletedTask;
        }
    }

    private Task FinishStreamWriteAsync(ClientStream stream, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_closed || stream.Status != "open") throw new IOException(_closeReason);
            stream.OutboundFinPending = true;
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            stream.FinalCallback = resume;
            // MarkWritable can synchronously send FIN and clear FinalCallback, so capture resume first.
            _writer.MarkWritable(stream);
            return AwaitResumeAsync(stream, resume, ct);
        }
    }

    private async Task AwaitResumeAsync(ClientStream stream, TaskCompletionSource resume, CancellationToken ct)
    {
        if (!ct.CanBeCanceled)
        {
            await resume.Task.ConfigureAwait(false);
            return;
        }
        using var registration = ct.Register(() => resume.TrySetCanceled(ct));
        try { await resume.Task.ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            lock (_gate)
            {
                if (stream.Status != "closed")
                    CleanupStreamLocked(stream, new OperationCanceledException("Browser tunnel write cancelled."),
                        sendReset: StreamWire.ResetCode.Cancelled);
            }
            throw;
        }
    }

    private void CancelStream(ClientStream stream)
    {
        lock (_gate)
        {
            if (stream.Status == "closed") return;
            var clean = stream.InboundFinReceived && stream.InboundBytes == 0 && stream.OutboundFinSent;
            CleanupStreamLocked(stream, new IOException("Browser tunnel stream cancelled."),
                sendReset: clean ? null : StreamWire.ResetCode.Cancelled);
        }
    }

    private void ProtocolFail(string reason)
    {
        lock (_gate)
        {
            if (_closed) return;
            _writer.EnqueueControl(new StreamWire.GoAwayFrame(StreamWire.ResetCode.ProtocolError, reason));
        }
        Shutdown(1002, reason, true);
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
            ProtocolFail("Server sent text frame on binary browser stream tunnel.");
            return;
        }
        StreamWire.Frame frame;
        try { frame = StreamWire.DecodeFrame(raw); }
        catch (Exception ex) { ProtocolFail(ex.Message); return; }

        switch (frame)
        {
            case StreamWire.OpenedFrame opened: HandleOpened(opened); return;
            case StreamWire.DataFrame data: HandleData(data); return;
            case StreamWire.WindowUpdateFrame window: HandleWindowUpdate(window); return;
            case StreamWire.FinFrame fin: HandleFin(fin); return;
            case StreamWire.ResetFrame reset: HandleReset(reset); return;
            case StreamWire.PingFrame ping: _writer.EnqueueControl(new StreamWire.PongFrame(ping.Token)); return;
            case StreamWire.PongFrame: return;
            case StreamWire.GoAwayFrame goaway:
            {
                var code = goaway.Reason == "replaced"
                    ? BrowserTunnelHost.CloseAttachmentReplaced
                    : BrowserTunnelHost.CloseAttachmentClosed;
                Shutdown(code, string.IsNullOrEmpty(goaway.Reason) ? "Browser tunnel closed by server." : goaway.Reason, false);
                return;
            }
            case StreamWire.OpenFrame: ProtocolFail("Server may not send OPEN frames."); return;
        }
    }

    private void HandleOpened(StreamWire.OpenedFrame frame)
    {
        lock (_gate)
        {
            if (_closed) return;
            var stream = _streams.GetValueOrDefault(frame.StreamID);
            if (stream is null || stream.Status != "opening") return;
            _pendingConnects = Math.Max(0, _pendingConnects - 1);
            stream.Status = "open";
            stream.SendWindow = frame.InitialWindow;
            var duplex = new MuxDuplex(
                (data, ct) => WriteToStreamAsync(stream, data, ct),
                ct => FinishStreamWriteAsync(stream, ct),
                () => CancelStream(stream)) { StreamID = stream.Id };
            stream.Duplex = duplex;
            stream.Opened.TrySetResult(duplex);
        }
    }

    private void HandleData(StreamWire.DataFrame frame)
    {
        lock (_gate)
        {
            if (_closed) return;
            var stream = _streams.GetValueOrDefault(frame.StreamID);
            if (stream is null || stream.Status != "open" || stream.Duplex is null) return;
            if (stream.InboundFinReceived)
            {
                CleanupStreamLocked(stream, new IOException("Server sent DATA after FIN."),
                    sendReset: StreamWire.ResetCode.ProtocolError);
                return;
            }
            var len = frame.Data.Length;
            if (len > stream.RecvWindow)
            {
                CleanupStreamLocked(stream, new IOException("Server exceeded stream receive window."),
                    sendReset: StreamWire.ResetCode.ProtocolError);
                return;
            }
            if (!ReserveBytesLocked(len))
            {
                CleanupStreamLocked(stream, new IOException("Attachment receive buffer exceeded."),
                    sendReset: StreamWire.ResetCode.LimitExceeded);
                return;
            }
            stream.RecvWindow -= len;
            stream.InboundChunks.Enqueue(frame.Data);
            stream.InboundBytes += len;
            DrainInboundLocked(stream);
        }
    }

    private void HandleWindowUpdate(StreamWire.WindowUpdateFrame frame)
    {
        lock (_gate)
        {
            if (_closed) return;
            var stream = _streams.GetValueOrDefault(frame.StreamID);
            if (stream is null || stream.Status != "open") return;
            if (StreamMuxAlgorithms.WouldOverflowSendWindow(stream.SendWindow, frame.Delta))
            {
                CleanupStreamLocked(stream, new IOException("Server sent overflowing WINDOW_UPDATE."),
                    sendReset: StreamWire.ResetCode.ProtocolError);
                return;
            }
            stream.SendWindow += frame.Delta;
            _writer.MarkWritable(stream);
        }
    }

    private void HandleFin(StreamWire.FinFrame frame)
    {
        lock (_gate)
        {
            if (_closed) return;
            var stream = _streams.GetValueOrDefault(frame.StreamID);
            if (stream is null || stream.Status != "open" || stream.Duplex is null) return;
            stream.InboundFinReceived = true;
            DrainInboundLocked(stream);
        }
    }

    private void HandleReset(StreamWire.ResetFrame frame)
    {
        lock (_gate)
        {
            if (_closed) return;
            var stream = _streams.GetValueOrDefault(frame.StreamID);
            if (stream is null) return;
            var message = string.IsNullOrEmpty(frame.Reason)
                ? ResetCodeMessage(frame.Code) : frame.Reason;
            CleanupStreamLocked(stream, new IOException(message));
        }
    }

    private static string ResetCodeMessage(int code) => code switch
    {
        StreamWire.ResetCode.Cancelled => "Browser tunnel stream was cancelled.",
        StreamWire.ResetCode.ConnectFailed => "Browser tunnel could not connect to the target.",
        StreamWire.ResetCode.PolicyDenied => "Browser tunnel target was denied by egress policy.",
        StreamWire.ResetCode.LimitExceeded => "Browser tunnel stream limit exceeded.",
        StreamWire.ResetCode.ProtocolError => "Browser tunnel protocol error.",
        StreamWire.ResetCode.AttachmentClosed => "Browser attachment is closed.",
        _ => "Browser tunnel stream failed.",
    };

    private void Shutdown(int code, string reason, bool terminate, bool normalClose = false)
    {
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            _closeReason = string.IsNullOrEmpty(reason) ? "Browser tunnel disconnected." : reason;
            _heartbeat.Stop();
            _offMessage?.Dispose();
            _offClose?.Dispose();
            _offError?.Dispose();
            var err = new IOException(_closeReason);
            foreach (var stream in _streams.Values.ToArray())
                CleanupStreamLocked(stream, err, normalClose);
            _writer.Close();
        }
        try
        {
            if (terminate) _socket.Terminate();
            else if (_socket.ReadyState == StreamFrameScheduler.WsOpen) _socket.Close(code, ServerMux.Truncate(reason, 120));
        }
        catch { }
        _closedTcs.TrySetResult(new MuxCloseInfo(code, _closeReason,
            code == BrowserTunnelHost.CloseAttachmentReplaced || reason == "replaced"));
    }

    internal sealed class ClientStream(int id, StreamMuxConfig.Resolved cfg, ClientMux owner) : IWritableMuxStream
    {
        public int Id { get; } = id;
        public string Status { get; set; } = "opening";
        public TaskCompletionSource<MuxDuplex> Opened { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public MuxDuplex? Duplex { get; set; }
        public int SendWindow { get; set; }
        public int RecvWindow { get; set; } = cfg.StreamWindowBytes;
        public StreamMuxAlgorithms.CreditAccumulator Credit { get; } = new(cfg.CreditBatchBytes);
        public Queue<byte[]> InboundChunks { get; } = new();
        public int InboundBytes { get; set; }
        public bool InboundFinReceived { get; set; }
        public Queue<byte[]> OutboundChunks { get; } = new();
        public int OutboundOffset { get; set; }
        public int OutboundBytes { get; set; }
        public bool OutboundFinPending { get; set; }
        public bool OutboundFinSent { get; set; }
        public TaskCompletionSource? WriteResume { get; set; }
        public TaskCompletionSource? FinalCallback { get; set; }
        public bool InRoundRobin { get; set; }

        public bool HasWritableOutput()
        {
            if (Status != "open") return false;
            if (OutboundBytes > 0 && SendWindow > 0) return true;
            return OutboundBytes == 0 && OutboundFinPending && !OutboundFinSent;
        }

        public byte[]? NextOutboundFrame()
        {
            if (Status != "open") return null;
            if (OutboundBytes > 0 && SendWindow > 0)
            {
                var maxTake = Math.Min(cfg.FrameChunkBytes, SendWindow);
                var (bytes, nextOffset) = StreamMuxAlgorithms.TakeChunk(OutboundChunks, OutboundOffset, maxTake);
                OutboundOffset = nextOffset;
                OutboundBytes -= bytes.Length;
                SendWindow -= bytes.Length;
                owner.ReleaseBytesLocked(bytes.Length);
                if (WriteResume is not null && OutboundBytes <= cfg.StreamOutboundLowWaterBytes)
                {
                    var resume = WriteResume;
                    WriteResume = null;
                    resume.TrySetResult();
                }
                return StreamWire.EncodeFrame(new StreamWire.DataFrame(Id, bytes));
            }
            if (OutboundBytes == 0 && OutboundFinPending && !OutboundFinSent)
            {
                OutboundFinSent = true;
                var cb = FinalCallback;
                FinalCallback = null;
                var encoded = StreamWire.EncodeFrame(new StreamWire.FinFrame(Id));
                cb?.TrySetResult();
                owner.MaybeFinishStreamLocked(this);
                return encoded;
            }
            return null;
        }
    }
}
