using System.Threading.Channels;
using Xunit;

namespace OpenCodeNet.PluginBrowser.Test;

public class StreamMuxEndToEndTests
{
    private sealed class MemoryTargetSocket : ITargetSocket
    {
        private readonly Channel<byte[]> _data = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
        });
        private byte[]? _carry;
        private int _carryOffset;

        public bool Disposed { get; private set; }
        public bool EndWriteCalled { get; private set; }
        public List<byte[]> ReceivedFromClient { get; } = new();

        public void FeedToClient(byte[] data) => _data.Writer.TryWrite((byte[])data.Clone());
        public void CompleteFeed() => _data.Writer.TryComplete();

        public async Task<int> ReadAsync(byte[] buffer, CancellationToken ct)
        {
            while (true)
            {
                if (_carry is not null)
                {
                    var available = _carry.Length - _carryOffset;
                    var take = Math.Min(available, buffer.Length);
                    Array.Copy(_carry, _carryOffset, buffer, 0, take);
                    _carryOffset += take;
                    if (_carryOffset >= _carry.Length) _carry = null;
                    return take;
                }
                try
                {
                    _carry = await _data.Reader.ReadAsync(ct).ConfigureAwait(false);
                    _carryOffset = 0;
                }
                catch (ChannelClosedException) { return 0; }
            }
        }

        public async Task WriteAsync(byte[] data, CancellationToken ct)
        {
            if (data.Length == 0) return;
            lock (ReceivedFromClient) ReceivedFromClient.Add((byte[])data.Clone());
            await _data.Writer.WriteAsync((byte[])data.Clone(), ct).ConfigureAwait(false);
        }

        public void EndWrite()
        {
            EndWriteCalled = true;
            _data.Writer.TryComplete();
        }

        public void Dispose()
        {
            Disposed = true;
            _data.Writer.TryComplete();
        }
    }

    private static StreamMuxConfig.Options FastOptions(int? maxWsBufferedBytes = null) => new(
        StreamWindowBytes: 128 * 1024,
        CreditBatchBytes: 32 * 1024,
        FrameChunkBytes: 16 * 1024,
        MaxWsBufferedBytes: maxWsBufferedBytes ?? 32 * 1024,
        HeartbeatIntervalMs: 0,
        HeartbeatTimeoutMs: 60_000);

    private static async Task<byte[]?> ReadAllAsync(MuxDuplex duplex, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        while (true)
        {
            var chunk = await duplex.ReadAsync(ct).ConfigureAwait(false);
            if (chunk is null) return ms.ToArray();
            ms.Write(chunk);
        }
    }

    [Fact]
    public async Task Transfers1MiBWithBoundedWindowAndCleanHalfClose()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var pair = new InMemoryTransportPair();
        var target = new MemoryTargetSocket();
        var server = new ServerMux(pair.Server, new ServerMuxOptions
        {
            Config = FastOptions(),
            Connect = (_, _) => Task.FromResult<ITargetSocket>(target),
        });
        var client = new ClientMux(pair.Client, FastOptions());

        var duplex = await client.OpenStreamAsync(new TunnelTarget("127.0.0.1", 10001), cts.Token);
        var payload = new byte[1024 * 1024];
        new Random(42).NextBytes(payload);

        var readTask = ReadAllAsync(duplex, cts.Token);
        for (var offset = 0; offset < payload.Length; offset += 16 * 1024)
            await duplex.WriteAsync(payload[offset..Math.Min(payload.Length, offset + 16 * 1024)], cts.Token);
        await duplex.CompleteWriteAsync(cts.Token);

        var echoed = await readTask;
        Assert.Equal(payload, echoed);
        Assert.True(target.EndWriteCalled);
        Assert.Equal(0, client.ActiveStreams);
        Assert.Equal(0, server.ActiveStreams);
    }

    [Fact]
    public async Task CancellingClientStreamSendsResetAndDestroysTarget()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var pair = new InMemoryTransportPair();
        var target = new MemoryTargetSocket();
        var server = new ServerMux(pair.Server, new ServerMuxOptions
        {
            Config = FastOptions(),
            Connect = (_, _) => Task.FromResult<ITargetSocket>(target),
        });
        var client = new ClientMux(pair.Client, FastOptions());

        var duplex = await client.OpenStreamAsync(new TunnelTarget("127.0.0.1", 10002), cts.Token);
        await duplex.WriteAsync(new byte[] { 1, 2, 3 }, cts.Token);
        var echoed = await duplex.ReadAsync(cts.Token);
        Assert.Equal(new byte[] { 1, 2, 3 }, echoed);

        duplex.Cancel();
        await WaitUntilAsync(() => target.Disposed && client.ActiveStreams == 0 && server.ActiveStreams == 0, cts.Token);
        Assert.True(target.Disposed);
        Assert.Contains(pair.ClientRaw.SentFrames, f => f is StreamWire.ResetFrame);
    }

    [Fact]
    public async Task TextFrameTriggersProtocolFailAndShutdownOnBothSides()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var pair = new InMemoryTransportPair();
        var server = new ServerMux(pair.Server, new ServerMuxOptions { Config = FastOptions() });
        var client = new ClientMux(pair.Client, FastOptions());

        pair.ServerRaw.DeliverText();

        var info = await server.Closed.WaitAsync(cts.Token);
        Assert.Equal(1002, info.Code);
        Assert.Contains("Text WebSocket frames", info.Reason);
        await client.Closed.WaitAsync(cts.Token);
    }

    [Fact]
    public async Task PingIsAnsweredWithPongWithoutClosing()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var pair = new InMemoryTransportPair();
        var server = new ServerMux(pair.Server, new ServerMuxOptions { Config = FastOptions() });
        var client = new ClientMux(pair.Client, FastOptions());

        client.Ping();
        await WaitUntilAsync(() => pair.ServerRaw.SentFrames.Any(f => f is StreamWire.PongFrame), cts.Token);
        Assert.Contains(pair.ServerRaw.SentFrames, f => f is StreamWire.PongFrame);
        Assert.False(client.IsClosed);
    }

    [Fact]
    public async Task StalledReaderOnOneStreamDoesNotBlockAnother()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var pair = new InMemoryTransportPair();
        var slowTarget = new MemoryTargetSocket();
        var fastTarget = new MemoryTargetSocket();
        var server = new ServerMux(pair.Server, new ServerMuxOptions
        {
            Config = FastOptions(),
            Connect = (target, _) => Task.FromResult<ITargetSocket>(target.Port == 10001 ? slowTarget : fastTarget),
        });
        var client = new ClientMux(pair.Client, FastOptions());

        var slow = await client.OpenStreamAsync(new TunnelTarget("127.0.0.1", 10001), cts.Token);
        var fast = await client.OpenStreamAsync(new TunnelTarget("127.0.0.1", 10002), cts.Token);

        // Feed both targets, but never read from the slow duplex.
        for (var i = 0; i < 30; i++) slowTarget.FeedToClient(new byte[16 * 1024]);
        fastTarget.FeedToClient(new byte[] { 9, 9, 9, 9 });
        fastTarget.CompleteFeed();

        // Fast stream must finish even though slow stream's inbound channel is never drained.
        // The slow target will eventually hit the credit window and stop, but fast gets its bytes.
        var fastBytes = await ReadAllAsync(fast, cts.Token);
        Assert.Equal(new byte[] { 9, 9, 9, 9 }, fastBytes);
    }

    [Fact]
    public async Task ServerGoAwayClosesClientWithReplacedFlag()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var pair = new InMemoryTransportPair();
        var server = new ServerMux(pair.Server, new ServerMuxOptions { Config = FastOptions() });
        var client = new ClientMux(pair.Client, FastOptions());

        server.Close(BrowserTunnelHost.CloseAttachmentReplaced, "replaced");
        var info = await client.Closed.WaitAsync(cts.Token);
        Assert.True(info.Replaced);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct)
    {
        while (!condition())
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(5, ct).ConfigureAwait(false);
        }
    }
}
