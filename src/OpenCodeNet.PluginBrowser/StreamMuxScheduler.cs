namespace OpenCodeNet.PluginBrowser;

/// <summary>
/// Port of the configuration resolver and single-writer frame scheduler in
/// packages/plugin-browser/src/stream-mux.ts. The socket and stream sides are injected so the
/// scheduling and back-pressure semantics can be tested without a WebSocket or TCP connection.
/// </summary>
public static class StreamMuxConfig
{
    public sealed record Options(
        int? StreamWindowBytes = null,
        int? CreditBatchBytes = null,
        int? FrameChunkBytes = null,
        int? MaxWsBufferedBytes = null,
        int? MaxStreams = null,
        int? MaxPendingConnects = null,
        int? MaxAttachmentBufferedBytes = null,
        int? StreamOutboundHighWaterBytes = null,
        int? HeartbeatIntervalMs = null,
        int? HeartbeatTimeoutMs = null,
        BrowserTunnelHost.GlobalLimits? GlobalLimits = null);

    public sealed record Resolved(
        int StreamWindowBytes,
        int CreditBatchBytes,
        int FrameChunkBytes,
        int MaxWsBufferedBytes,
        int MaxStreams,
        int MaxPendingConnects,
        int MaxAttachmentBufferedBytes,
        int StreamOutboundHighWaterBytes,
        int StreamOutboundLowWaterBytes,
        int HeartbeatIntervalMs,
        int HeartbeatTimeoutMs,
        BrowserTunnelHost.GlobalLimits GlobalLimits);

    public const int DefaultHeartbeatIntervalMs = 25_000;
    public const int DefaultHeartbeatTimeoutMs = 60_000;

    public static Resolved Resolve(Options? options = null)
    {
        options ??= new Options();
        var streamWindowBytes = Clamp(
            options.StreamWindowBytes ?? StreamWire.DefaultStreamWindowBytes,
            4096,
            StreamWire.MaxStreamWindowBytes);
        var creditBatchBytes = Math.Max(1,
            Math.Min(options.CreditBatchBytes ?? Math.Min(256 * 1024, streamWindowBytes / 4), streamWindowBytes));
        var frameChunkBytes = Clamp(
            options.FrameChunkBytes ?? StreamWire.FrameDataChunkBytes,
            1024,
            StreamWire.MaxFramePayloadBytes);
        var maxWsBufferedBytes = Math.Max(frameChunkBytes, options.MaxWsBufferedBytes ?? StreamWire.MaxWsBufferedBytes);
        var maxStreams = Math.Max(1, options.MaxStreams ?? StreamWire.MaxStreamsPerAttachment);
        var maxPendingConnects = Math.Max(1, options.MaxPendingConnects ?? StreamWire.MaxPendingConnectsPerAttachment);
        var maxAttachmentBufferedBytes = Math.Max(
            streamWindowBytes,
            options.MaxAttachmentBufferedBytes ?? StreamWire.MaxAttachmentBufferedBytes);
        var streamOutboundHighWaterBytes = Math.Max(
            frameChunkBytes,
            options.StreamOutboundHighWaterBytes ?? Math.Min(256 * 1024, streamWindowBytes));
        var streamOutboundLowWaterBytes = Math.Max(frameChunkBytes, streamOutboundHighWaterBytes / 2);
        return new Resolved(
            streamWindowBytes,
            creditBatchBytes,
            frameChunkBytes,
            maxWsBufferedBytes,
            maxStreams,
            maxPendingConnects,
            maxAttachmentBufferedBytes,
            streamOutboundHighWaterBytes,
            streamOutboundLowWaterBytes,
            options.HeartbeatIntervalMs ?? DefaultHeartbeatIntervalMs,
            options.HeartbeatTimeoutMs ?? DefaultHeartbeatTimeoutMs,
            options.GlobalLimits ?? BrowserTunnelHost.DefaultGlobalLimits);
    }

    public static int Clamp(int value, int min, int max) => Math.Min(max, Math.Max(min, value));
}

/// <summary>Minimal binary transport handed to the frame scheduler (upstream BinarySocket).</summary>
public interface IBinarySocket
{
    int ReadyState { get; }
    long BufferedAmount { get; }
    void Send(byte[] frame, Action<Exception?> onWritten);
}

/// <summary>A stream with a bounded outbound DATA frame source.</summary>
public interface IWritableMuxStream
{
    bool InRoundRobin { get; set; }
    bool HasWritableOutput();
    byte[]? NextOutboundFrame();
}

/// <summary>
/// Single-writer frame scheduler:
/// - Always drains priority control frames first (WINDOW_UPDATE, RESET, PING, PONG, GOAWAY).
/// - Serves writable streams strictly round-robin, one bounded DATA frame per turn.
/// - Never pushes DATA frames once bufferedAmount &gt;= maxWsBufferedBytes, so a bulk download
///   cannot bury interactive control traffic inside the WebSocket send buffer.
/// </summary>
public sealed class StreamFrameScheduler
{
    public const int WsOpen = 1;
    public const int MaxInflightWsSends = 16;
    public const int DrainRetryMs = 4;

    private readonly IBinarySocket _socket;
    private readonly long _maxWsBufferedBytes;
    private readonly Action<Exception> _onWriteError;
    private readonly object _gate;
    private readonly Queue<byte[]> _controlQueue = new();
    private readonly LinkedList<IWritableMuxStream> _roundRobin = new();
    private int _inFlightSends;
    private bool _pumping;
    private bool _closed;

    public StreamFrameScheduler(IBinarySocket socket, long maxWsBufferedBytes, Action<Exception> onWriteError)
        : this(socket, maxWsBufferedBytes, onWriteError, new object()) { }

    /// <summary>Shares a gate with the owning mux so scheduler and stream state never deadlock.</summary>
    public StreamFrameScheduler(IBinarySocket socket, long maxWsBufferedBytes, Action<Exception> onWriteError, object gate)
    {
        _socket = socket;
        _maxWsBufferedBytes = Math.Max(1, maxWsBufferedBytes);
        _onWriteError = onWriteError;
        _gate = gate;
    }

    public bool Closed { get { lock (_gate) return _closed; } }
    public int InFlightSends { get { lock (_gate) return _inFlightSends; } }
    public int QueuedControlFrames { get { lock (_gate) return _controlQueue.Count; } }
    public int WritableStreams { get { lock (_gate) return _roundRobin.Count; } }

    public void EnqueueControl(StreamWire.Frame frame)
    {
        lock (_gate)
        {
            if (_closed) return;
            _controlQueue.Enqueue(StreamWire.EncodeFrame(frame));
            PumpLocked();
        }
    }

    public void EnqueueControlBytes(byte[] encodedFrame)
    {
        lock (_gate)
        {
            if (_closed) return;
            _controlQueue.Enqueue(encodedFrame);
            PumpLocked();
        }
    }

    public void MarkWritable(IWritableMuxStream stream)
    {
        lock (_gate)
        {
            if (_closed || stream.InRoundRobin || !stream.HasWritableOutput()) return;
            stream.InRoundRobin = true;
            _roundRobin.AddLast(stream);
            PumpLocked();
        }
    }

    public void Kick()
    {
        lock (_gate) PumpLocked();
    }

    public void Close()
    {
        lock (_gate)
        {
            _closed = true;
            _controlQueue.Clear();
            _roundRobin.Clear();
        }
    }

    private void Pump()
    {
        lock (_gate) PumpLocked();
    }

    private void PumpLocked()
    {
        if (_closed || _pumping || _socket.ReadyState != WsOpen) return;
        _pumping = true;
        try
        {
            while (!_closed && _socket.ReadyState == WsOpen && _inFlightSends < MaxInflightWsSends)
            {
                var buffered = _socket.BufferedAmount;
                // Priority control frames may still transmit up to 2x cap so neither side can
                // deadlock waiting for credits while DATA is paused.
                if (_controlQueue.Count > 0 && (_inFlightSends == 0 || buffered < _maxWsBufferedBytes * 2))
                {
                    SendOneLocked(_controlQueue.Dequeue());
                    continue;
                }
                if (buffered >= _maxWsBufferedBytes) return;
                if (_roundRobin.Count == 0) return;
                var node = _roundRobin.First!;
                _roundRobin.RemoveFirst();
                var stream = node.Value;
                stream.InRoundRobin = false;
                var frame = stream.NextOutboundFrame();
                if (stream.HasWritableOutput() && !stream.InRoundRobin)
                {
                    stream.InRoundRobin = true;
                    _roundRobin.AddLast(stream);
                }
                if (frame is not null) SendOneLocked(frame);
            }
        }
        finally
        {
            _pumping = false;
        }
    }

    private void SendOneLocked(byte[] frame)
    {
        _inFlightSends++;
        try
        {
            _socket.Send(frame, error =>
            {
                lock (_gate)
                {
                    _inFlightSends = Math.Max(0, _inFlightSends - 1);
                    if (error is not null && !_closed)
                    {
                        _onWriteError(error);
                        return;
                    }
                    PumpLocked();
                }
            });
        }
        catch (Exception ex)
        {
            _inFlightSends = Math.Max(0, _inFlightSends - 1);
            _onWriteError(ex);
        }
    }
}
