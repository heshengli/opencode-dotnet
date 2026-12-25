using System.Threading.Channels;

namespace OpenCodeNet.PluginBrowser;

/// <summary>
/// Duplex stream handed to callers of ClientMux.OpenStreamAsync. Reads from the inbound channel
/// (null signals EOF), writes through the mux's credit-bounded outbound queue, and supports
/// half-close (CompleteWriteAsync) and cancellation (RESET).
/// </summary>
public sealed class MuxDuplex
{
    private readonly Channel<byte[]> _inbound = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions
    {
        SingleReader = true,
        SingleWriter = true,
    });
    private readonly Func<byte[], CancellationToken, Task> _writeAsync;
    private readonly Func<CancellationToken, Task> _finishWriteAsync;
    private readonly Action _cancel;
    private readonly object _gate = new();
    private Exception? _error;
    private bool _inboundCompleted;
    private bool _writeCompleted;

    public MuxDuplex(
        Func<byte[], CancellationToken, Task> writeAsync,
        Func<CancellationToken, Task> finishWriteAsync,
        Action cancel)
    {
        _writeAsync = writeAsync;
        _finishWriteAsync = finishWriteAsync;
        _cancel = cancel;
    }

    public int StreamID { get; internal set; }
    public bool IsClosed { get; private set; }

    public void PushInbound(byte[] chunk)
    {
        lock (_gate)
        {
            if (_inboundCompleted) return;
            _inbound.Writer.TryWrite(chunk);
        }
    }

    public void CompleteInbound()
    {
        lock (_gate)
        {
            if (_inboundCompleted) return;
            _inboundCompleted = true;
            _inbound.Writer.TryComplete();
        }
    }

    public void Fail(Exception error)
    {
        lock (_gate)
        {
            if (_inboundCompleted) return;
            _error = error;
            _inboundCompleted = true;
            _inbound.Writer.TryComplete(error);
        }
    }

    /// <summary>Returns the next inbound chunk, or null on clean EOF.</summary>
    public async Task<byte[]?> ReadAsync(CancellationToken ct = default)
    {
        try
        {
            return await _inbound.Reader.ReadAsync(ct).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            lock (_gate)
            {
                if (_error is not null) throw new IOException("Browser tunnel stream closed.", _error);
            }
            return null;
        }
    }

    public Task WriteAsync(byte[] data, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (IsClosed || _writeCompleted) throw new IOException("Browser tunnel stream closed.");
        }
        return _writeAsync(data, ct);
    }

    public Task CompleteWriteAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (IsClosed || _writeCompleted) return Task.CompletedTask;
            _writeCompleted = true;
        }
        return _finishWriteAsync(ct);
    }

    /// <summary>Cancels the stream, sending RESET unless both directions already finished.</summary>
    public void Cancel() => _cancel();

    internal void MarkClosed()
    {
        lock (_gate) IsClosed = true;
    }
}
