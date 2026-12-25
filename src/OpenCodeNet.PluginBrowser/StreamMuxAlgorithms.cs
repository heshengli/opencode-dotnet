namespace OpenCodeNet.PluginBrowser;

/// <summary>
/// Pure algorithms factored out of packages/plugin-browser/src/stream-mux.ts:
/// outbound chunk slicing, batched WINDOW_UPDATE credit accounting, and heartbeat clock
/// decisions. None of these perform I/O; all timers and sockets are supplied by the host.
/// </summary>
public static class StreamMuxAlgorithms
{
    /// <summary>
    /// Port of takeChunk(chunks, offset, maxBytes): consume at most maxBytes from the head
    /// chunk, dequeuing it when fully consumed. Returns the slice and the next offset.
    /// </summary>
    public static (byte[] Bytes, int NextOffset) TakeChunk(Queue<byte[]> chunks, int offset, int maxBytes)
    {
        var head = chunks.Peek();
        var available = head.Length - offset;
        if (available <= maxBytes)
        {
            chunks.Dequeue();
            return (offset == 0 ? head : head[offset..], 0);
        }
        return (head[offset..(offset + maxBytes)], offset + maxBytes);
    }

    /// <summary>
    /// Port of the consumedSinceCredit batching in createServerMux / createClientMux.
    /// Accumulates bytes drained by the target socket and emits a WINDOW_UPDATE delta once
    /// the configured batch threshold is reached (never after inbound FIN was received).
    /// </summary>
    public sealed class CreditAccumulator
    {
        private readonly int _batchBytes;
        private int _consumedSinceCredit;

        public CreditAccumulator(int batchBytes) => _batchBytes = Math.Max(1, batchBytes);

        public int Pending => _consumedSinceCredit;

        /// <summary>Returns the credit delta to advertise, or null when no credit is due.</summary>
        public int? Consume(int len, bool inboundFinReceived)
        {
            if (len <= 0) return null;
            _consumedSinceCredit += len;
            if (inboundFinReceived || _consumedSinceCredit < _batchBytes) return null;
            var delta = _consumedSinceCredit;
            _consumedSinceCredit = 0;
            return delta;
        }
    }

    /// <summary>
    /// Port of the send-window overflow guard in handleWindowUpdate:
    /// stream.sendWindow + delta may never exceed MAX_STREAM_WINDOW_BYTES.
    /// </summary>
    public static bool WouldOverflowSendWindow(int sendWindow, int delta)
        => (long)sendWindow + delta > StreamWire.MaxStreamWindowBytes;

    public enum HeartbeatAction
    {
        Idle,
        Ping,
        Timeout,
    }

    /// <summary>
    /// Port of startHeartbeat's clock decision (without the setInterval/setTimeout driver).
    /// Any frame from the peer calls <see cref="Heard"/>, which resets lastHeard.
    /// </summary>
    public sealed class HeartbeatMonitor
    {
        private readonly long _intervalMs;
        private readonly long _timeoutMs;
        private long _lastHeard;
        private long _lastTick;

        public HeartbeatMonitor(long startNow, long intervalMs, long timeoutMs)
        {
            _intervalMs = intervalMs;
            _timeoutMs = timeoutMs;
            _lastHeard = startNow;
            _lastTick = startNow;
        }

        public void Heard(long now) => _lastHeard = now;

        public HeartbeatAction Tick(long now, int socketReadyState)
        {
            if (_intervalMs <= 0) return HeartbeatAction.Idle;
            if (now - _lastTick < _intervalMs) return HeartbeatAction.Idle;
            _lastTick = now;
            if (now - _lastHeard > _timeoutMs) return HeartbeatAction.Timeout;
            if (socketReadyState != StreamFrameScheduler.WsOpen) return HeartbeatAction.Idle;
            return HeartbeatAction.Ping;
        }
    }
}
