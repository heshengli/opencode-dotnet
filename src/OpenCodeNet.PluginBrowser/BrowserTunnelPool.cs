using System.Net.Sockets;

namespace OpenCodeNet.PluginBrowser;

/// <summary>
/// Port of packages/plugin-browser/src/tunnel.ts: one instance belongs to one desktop attachment.
/// Drives BrowserTunnelMachine transitions over real TCP sockets (or an injected connector for
/// deterministic tests) and enforces the egress policy when one is supplied.
/// </summary>
public sealed class BrowserTunnelPool : IDisposable
{
    private readonly object _gate = new();
    private readonly Func<TunnelTarget, CancellationToken, Task<TcpClient>>? _connector;
    private readonly Dictionary<string, TcpClient> _sockets = new(StringComparer.Ordinal);
    private readonly Dictionary<string, NetworkStream> _streams = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Action> _connecting = new(StringComparer.Ordinal);
    private BrowserTunnelMachine.State _state = BrowserTunnelMachine.Initial();

    public BrowserTunnelPool(
        AttachmentPolicy? policy = null,
        Func<TunnelTarget, CancellationToken, Task<TcpClient>>? connector = null)
    {
        _connector = connector;
        Policy = policy;
    }

    public AttachmentPolicy? Policy { get; }
    public BrowserTunnelMachine.State State { get { lock (_gate) return _state; } }
    public int ActiveTunnels { get { lock (_gate) return _sockets.Count; } }

    public async Task<string> OpenAsync(
        TunnelTarget target,
        int timeoutMs = 10_000,
        CancellationToken ct = default)
    {
        string id;
        lock (_gate)
        {
            var rejected = BrowserTunnelMachine.OpenError(_state);
            if (rejected is not null) throw new InvalidOperationException(rejected);
            id = Guid.NewGuid().ToString("N");
            DispatchLocked(new BrowserTunnelMachine.TunnelEvent("open.started", id));
        }

        TcpClient client;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linked.CancelAfter(timeoutMs);
            lock (_gate) _connecting[id] = () => linked.Cancel();
            client = _connector is not null
                ? await _connector(target, linked.Token).ConfigureAwait(false)
                : Policy is not null
                    ? await Policy.ConnectAsync(target, linked.Token, timeoutMs).ConfigureAwait(false)
                    : await ConnectLegacyAsync(target, linked.Token).ConfigureAwait(false);
        }
        catch
        {
            lock (_gate)
            {
                CancelConnectingLocked(id);
                DispatchLocked(new BrowserTunnelMachine.TunnelEvent("open.failed", id));
            }
            throw;
        }

        bool stillOpen;
        lock (_gate)
        {
            CancelConnectingLocked(id);
            _sockets[id] = client;
            DispatchLocked(new BrowserTunnelMachine.TunnelEvent("open.connected", id));
            stillOpen = BrowserTunnelMachine.IsOpen(_state, id);
            if (stillOpen) _streams[id] = client.GetStream();
        }
        if (!stillOpen)
        {
            client.Dispose();
            throw new InvalidOperationException("Browser attachment is closed.");
        }
        return id;
    }

    public async Task<(byte[] Data, bool Eof)> ReadAsync(string id, CancellationToken ct = default)
    {
        NetworkStream stream;
        lock (_gate)
        {
            var rejected = BrowserTunnelMachine.ReadError(_state, id);
            if (rejected is not null) throw new InvalidOperationException(rejected);
            if (!_streams.TryGetValue(id, out stream!))
                throw new InvalidOperationException("Browser tunnel is closed or unknown.");
            DispatchLocked(new BrowserTunnelMachine.TunnelEvent("read.started", id));
        }

        try
        {
            var buffer = new byte[BrowserRpc.TunnelChunkBytes];
            var read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            lock (_gate)
            {
                DispatchLocked(new BrowserTunnelMachine.TunnelEvent(
                    "read.settled", id, Outcome: read > 0 ? "chunk" : "eof"));
            }
            return read > 0 ? (buffer[..read], false) : (Array.Empty<byte>(), true);
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                DispatchLocked(new BrowserTunnelMachine.TunnelEvent("socket.errored", id, Error: ex));
                DispatchLocked(new BrowserTunnelMachine.TunnelEvent(
                    "read.settled", id, Outcome: "error", SocketClosed: true));
            }
            throw;
        }
    }

    public async Task WriteAsync(string id, byte[] data, bool end = false, CancellationToken ct = default)
    {
        TcpClient client;
        NetworkStream stream;
        lock (_gate)
        {
            var rejected = BrowserTunnelMachine.WriteError(_state, id);
            if (rejected is not null) throw new InvalidOperationException(rejected);
            if (!_sockets.TryGetValue(id, out client!) || !_streams.TryGetValue(id, out stream!))
                throw new InvalidOperationException("Browser tunnel is not writable.");
            DispatchLocked(new BrowserTunnelMachine.TunnelEvent("write.started", id));
        }

        try
        {
            if (data.Length > 0) await stream.WriteAsync(data, ct).ConfigureAwait(false);
            if (end)
            {
                await stream.FlushAsync(ct).ConfigureAwait(false);
                client.Client.Shutdown(SocketShutdown.Send);
            }
            lock (_gate)
            {
                DispatchLocked(new BrowserTunnelMachine.TunnelEvent(
                    "write.settled", id, Outcome: "ok", End: end));
            }
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                DispatchLocked(new BrowserTunnelMachine.TunnelEvent("socket.errored", id, Error: ex));
                DispatchLocked(new BrowserTunnelMachine.TunnelEvent(
                    "write.settled", id, Outcome: "interrupted", End: end, SocketClosed: true));
            }
            throw;
        }
    }

    public void Close(string id)
    {
        lock (_gate) DispatchLocked(new BrowserTunnelMachine.TunnelEvent("tunnel.closed", id));
    }

    public void Dispose()
    {
        lock (_gate) DispatchLocked(new BrowserTunnelMachine.TunnelEvent("disposed"));
    }

    private void DispatchLocked(BrowserTunnelMachine.TunnelEvent @event)
    {
        var result = BrowserTunnelMachine.Transition(_state, @event);
        _state = result.State;
        foreach (var effect in result.Effects)
        {
            CancelConnectingLocked(effect.Id);
            _streams.Remove(effect.Id);
            if (_sockets.Remove(effect.Id, out var socket)) socket.Dispose();
        }
    }

    private void CancelConnectingLocked(string id)
    {
        if (!_connecting.Remove(id, out var cancel)) return;
        try { cancel(); }
        catch (ObjectDisposedException) { }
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
}
