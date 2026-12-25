namespace OpenCodeNet.PluginBrowser;

/// <summary>
/// Port of packages/plugin-browser/src/tunnel-host.ts: WebSocket upgrade handoff constants and
/// process-wide global limits for the browser attachment.
/// </summary>
public static class BrowserTunnelHost
{
    public const string StreamCapability = "tunnel.ws.v1";
    public const string BrowserTunnelPath = "/api/experimental/browser/tunnel";
    public const int CloseAttachmentClosed = 4001;
    public const int CloseAttachmentReplaced = 4002;

    public sealed class GlobalLimits
    {
        private readonly object _gate = new();
        private int _streams;
        private int _pendingConnects;
        private long _bufferedBytes;

        public GlobalLimits(int maxStreams = 512, int maxPendingConnects = 128, long maxBufferedBytes = 64L * 1024 * 1024)
        {
            MaxStreams = maxStreams;
            MaxPendingConnects = maxPendingConnects;
            MaxBufferedBytes = maxBufferedBytes;
        }

        public int MaxStreams { get; }
        public int MaxPendingConnects { get; }
        public long MaxBufferedBytes { get; }

        public int Streams { get { lock (_gate) return _streams; } }
        public int PendingConnects { get { lock (_gate) return _pendingConnects; } }
        public long BufferedBytes { get { lock (_gate) return _bufferedBytes; } }

        public bool TryAcquireStream()
        {
            lock (_gate)
            {
                if (_streams >= MaxStreams) return false;
                _streams++;
                return true;
            }
        }

        public void ReleaseStream()
        {
            lock (_gate) _streams = Math.Max(0, _streams - 1);
        }

        public bool TryAcquirePendingConnect()
        {
            lock (_gate)
            {
                if (_pendingConnects >= MaxPendingConnects) return false;
                _pendingConnects++;
                return true;
            }
        }

        public void ReleasePendingConnect()
        {
            lock (_gate) _pendingConnects = Math.Max(0, _pendingConnects - 1);
        }

        public bool TryReserveBytes(long bytes)
        {
            if (bytes <= 0) return true;
            lock (_gate)
            {
                if (_bufferedBytes + bytes > MaxBufferedBytes) return false;
                _bufferedBytes += bytes;
                return true;
            }
        }

        public void ReleaseBytes(long bytes)
        {
            if (bytes <= 0) return;
            lock (_gate) _bufferedBytes = Math.Max(0, _bufferedBytes - bytes);
        }
    }

    public static GlobalLimits CreateGlobalLimits(
        int? maxStreams = null,
        int? maxPendingConnects = null,
        long? maxBufferedBytes = null) =>
        new(maxStreams ?? 512, maxPendingConnects ?? 128, maxBufferedBytes ?? 64L * 1024 * 1024);

    public static readonly GlobalLimits DefaultGlobalLimits = CreateGlobalLimits();
}
