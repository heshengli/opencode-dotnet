using Xunit;

namespace OpenCodeNet.PluginBrowser.Test;

public class StreamMuxAlgorithmsTests
{
    [Fact]
    public void TakeChunkConsumesHeadAndAdvancesOffset()
    {
        var chunks = new Queue<byte[]>(new[] { new byte[] { 1, 2, 3, 4, 5 }, new byte[] { 6, 7 } });
        var first = StreamMuxAlgorithms.TakeChunk(chunks, 0, 3);
        Assert.Equal(new byte[] { 1, 2, 3 }, first.Bytes);
        Assert.Equal(3, first.NextOffset);
        Assert.Equal(2, chunks.Count);

        var second = StreamMuxAlgorithms.TakeChunk(chunks, 3, 3);
        Assert.Equal(new byte[] { 4, 5 }, second.Bytes);
        Assert.Equal(0, second.NextOffset);
        Assert.Single(chunks);

        var third = StreamMuxAlgorithms.TakeChunk(chunks, 0, 10);
        Assert.Equal(new byte[] { 6, 7 }, third.Bytes);
        Assert.Equal(0, third.NextOffset);
        Assert.Empty(chunks);
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(1, null)]
    [InlineData(2, 2)]
    [InlineData(5, 5)]
    public void CreditAccumulatorEmitsDeltaOnlyAtBatchThreshold(int len, int? expected)
    {
        var acc = new StreamMuxAlgorithms.CreditAccumulator(2);
        Assert.Equal(expected, acc.Consume(len, inboundFinReceived: false));
    }

    [Fact]
    public void CreditAccumulatorBatchesAcrossMultipleConsumesAndStopsAfterFin()
    {
        var acc = new StreamMuxAlgorithms.CreditAccumulator(8);
        Assert.Null(acc.Consume(3, false));
        Assert.Null(acc.Consume(4, false));
        Assert.Equal(8, acc.Consume(1, false));
        Assert.Equal(0, acc.Pending);

        Assert.Null(acc.Consume(5, false));
        Assert.Null(acc.Consume(2, true));
        Assert.Equal(7, acc.Pending);
    }

    [Theory]
    [InlineData(0, 0, false)]
    [InlineData(StreamWire.MaxStreamWindowBytes - 1, 1, false)]
    [InlineData(StreamWire.MaxStreamWindowBytes, 0, false)]
    [InlineData(StreamWire.MaxStreamWindowBytes, 1, true)]
    [InlineData(1024, StreamWire.MaxStreamWindowBytes, true)]
    public void SendWindowOverflowGuardMatchesUpstreamCap(int window, int delta, bool expected)
        => Assert.Equal(expected, StreamMuxAlgorithms.WouldOverflowSendWindow(window, delta));

    [Fact]
    public void HeartbeatPingsOnIntervalAndTimesOutOnSilence()
    {
        var hb = new StreamMuxAlgorithms.HeartbeatMonitor(0, 25_000, 60_000);
        Assert.Equal(StreamMuxAlgorithms.HeartbeatAction.Idle, hb.Tick(10_000, StreamFrameScheduler.WsOpen));
        Assert.Equal(StreamMuxAlgorithms.HeartbeatAction.Ping, hb.Tick(25_000, StreamFrameScheduler.WsOpen));
        Assert.Equal(StreamMuxAlgorithms.HeartbeatAction.Idle, hb.Tick(25_000, 0));
        Assert.Equal(StreamMuxAlgorithms.HeartbeatAction.Timeout, hb.Tick(60_001, StreamFrameScheduler.WsOpen));

        hb.Heard(60_001);
        Assert.Equal(StreamMuxAlgorithms.HeartbeatAction.Ping, hb.Tick(85_001, StreamFrameScheduler.WsOpen));
    }

    [Fact]
    public void HeartbeatDisabledWhenIntervalIsZero()
    {
        var hb = new StreamMuxAlgorithms.HeartbeatMonitor(0, 0, 60_000);
        Assert.Equal(StreamMuxAlgorithms.HeartbeatAction.Idle, hb.Tick(1_000_000, StreamFrameScheduler.WsOpen));
    }
}
