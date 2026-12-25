using Xunit;

namespace OpenCodeNet.PluginBrowser.Test;

public class StreamMuxSchedulerTests
{
    private static StreamWire.PingFrame Ping() => new(new byte[8]);

    private sealed class FakeSocket : IBinarySocket
    {
        public int ReadyState { get; set; } = StreamFrameScheduler.WsOpen;
        public long BufferedAmount { get; set; }
        public bool AutoComplete { get; set; } = true;
        public Exception? ThrowOnSend { get; set; }
        public List<byte[]> Frames { get; } = new();
        public List<Action<Exception?>> Callbacks { get; } = new();

        public void Send(byte[] frame, Action<Exception?> onWritten)
        {
            if (ThrowOnSend is not null) throw ThrowOnSend;
            Frames.Add(frame);
            BufferedAmount += frame.Length;
            Callbacks.Add(onWritten);
            if (!AutoComplete) return;
            BufferedAmount -= frame.Length;
            onWritten(null);
        }

        public void CompleteLast(Exception? error = null)
        {
            var callback = Callbacks[^1];
            Callbacks.RemoveAt(Callbacks.Count - 1);
            BufferedAmount = Math.Max(0, BufferedAmount - Frames[^1].Length);
            callback(error);
        }

        public List<StreamWire.Frame> Decoded() => Frames.Select(StreamWire.DecodeFrame).ToList();
    }

    private sealed class FakeStream : IWritableMuxStream
    {
        private readonly Queue<byte[]> _frames;
        public bool InRoundRobin { get; set; }
        public int StreamID { get; }
        public int Pulled { get; private set; }

        public FakeStream(int streamID, int frameCount, int payloadBytes = 16 * 1024)
        {
            StreamID = streamID;
            _frames = new Queue<byte[]>();
            for (var i = 0; i < frameCount; i++)
                _frames.Enqueue(StreamWire.EncodeFrame(new StreamWire.DataFrame(streamID, new byte[payloadBytes])));
        }

        public bool HasWritableOutput() => _frames.Count > 0;
        public byte[]? NextOutboundFrame()
        {
            if (_frames.Count == 0) return null;
            Pulled++;
            return _frames.Dequeue();
        }
    }

    private static StreamFrameScheduler Create(
        FakeSocket socket,
        List<Exception> errors,
        long maxWsBufferedBytes = 256 * 1024)
        => new(socket, maxWsBufferedBytes, errors.Add);

    [Fact]
    public void ResolveDefaultsMatchUpstreamConstants()
    {
        var c = StreamMuxConfig.Resolve();
        Assert.Equal(1536 * 1024, c.StreamWindowBytes);
        Assert.Equal(256 * 1024, c.CreditBatchBytes);
        Assert.Equal(16 * 1024, c.FrameChunkBytes);
        Assert.Equal(256 * 1024, c.MaxWsBufferedBytes);
        Assert.Equal(128, c.MaxStreams);
        Assert.Equal(32, c.MaxPendingConnects);
        Assert.Equal(8 * 1024 * 1024, c.MaxAttachmentBufferedBytes);
        Assert.Equal(256 * 1024, c.StreamOutboundHighWaterBytes);
        Assert.Equal(128 * 1024, c.StreamOutboundLowWaterBytes);
        Assert.Equal(25_000, c.HeartbeatIntervalMs);
        Assert.Equal(60_000, c.HeartbeatTimeoutMs);
        Assert.Equal(BrowserTunnelHost.DefaultGlobalLimits, c.GlobalLimits);
    }

    [Fact]
    public void ResolveClampsWindowAndDerivesCreditsAndWaterMarks()
    {
        var small = StreamMuxConfig.Resolve(new StreamMuxConfig.Options(StreamWindowBytes: 1_000_000));
        Assert.Equal(1_000_000, small.StreamWindowBytes);
        Assert.Equal(250_000, small.CreditBatchBytes);
        Assert.Equal(256 * 1024, small.StreamOutboundHighWaterBytes);
        Assert.Equal(128 * 1024, small.StreamOutboundLowWaterBytes);

        var huge = StreamMuxConfig.Resolve(new StreamMuxConfig.Options(StreamWindowBytes: 10_000_000));
        Assert.Equal(StreamWire.MaxStreamWindowBytes, huge.StreamWindowBytes);
        Assert.Equal(256 * 1024, huge.CreditBatchBytes);
        Assert.Equal(256 * 1024, huge.StreamOutboundHighWaterBytes);
        Assert.Equal(8 * 1024 * 1024, huge.MaxAttachmentBufferedBytes);
    }

    [Fact]
    public void ResolveEnforcesMinimumsAndExplicitOptions()
    {
        var c = StreamMuxConfig.Resolve(new StreamMuxConfig.Options(
            StreamWindowBytes: 8192,
            CreditBatchBytes: 1_000_000,
            FrameChunkBytes: 500,
            MaxWsBufferedBytes: 100,
            MaxStreams: 0,
            MaxPendingConnects: -1,
            MaxAttachmentBufferedBytes: 100,
            StreamOutboundHighWaterBytes: 100,
            HeartbeatIntervalMs: 0,
            HeartbeatTimeoutMs: 1000));

        Assert.Equal(8192, c.StreamWindowBytes);
        Assert.Equal(8192, c.CreditBatchBytes);
        Assert.Equal(1024, c.FrameChunkBytes);
        Assert.Equal(1024, c.MaxWsBufferedBytes);
        Assert.Equal(1, c.MaxStreams);
        Assert.Equal(1, c.MaxPendingConnects);
        Assert.Equal(8192, c.MaxAttachmentBufferedBytes);
        Assert.Equal(1024, c.StreamOutboundHighWaterBytes);
        Assert.Equal(1024, c.StreamOutboundLowWaterBytes);
        Assert.Equal(0, c.HeartbeatIntervalMs);
        Assert.Equal(1000, c.HeartbeatTimeoutMs);
    }

    [Theory]
    [InlineData(0, 10, 100, 10)]
    [InlineData(500, 10, 100, 100)]
    [InlineData(50, 10, 100, 50)]
    public void ClampHonorsBounds(int value, int min, int max, int expected)
        => Assert.Equal(expected, StreamMuxConfig.Clamp(value, min, max));

    [Fact]
    public void ControlFramesTakePriorityOverPausedData()
    {
        var socket = new FakeSocket { BufferedAmount = 32 * 1024, AutoComplete = false };
        var errors = new List<Exception>();
        var scheduler = Create(socket, errors, 32 * 1024);
        var stream = new FakeStream(1, 1);

        scheduler.MarkWritable(stream);
        Assert.Empty(socket.Frames);

        scheduler.EnqueueControl(Ping());
        Assert.Single(socket.Frames);
        Assert.IsType<StreamWire.PingFrame>(socket.Decoded()[0]);

        socket.BufferedAmount = 0;
        scheduler.Kick();
        var frames = socket.Decoded();
        Assert.Equal(2, frames.Count);
        Assert.IsType<StreamWire.DataFrame>(frames[1]);
        Assert.Empty(errors);
    }

    [Fact]
    public void WritableStreamsAreServedStrictlyRoundRobin()
    {
        // Hold the socket closed while registering both streams so round-robin order depends
        // solely on the scheduler queue, not on eager pumping during the first MarkWritable.
        var socket = new FakeSocket { ReadyState = 0, AutoComplete = false };
        var scheduler = Create(socket, new List<Exception>());
        var a = new FakeStream(1, 3);
        var b = new FakeStream(2, 3);

        scheduler.MarkWritable(a);
        scheduler.MarkWritable(b);
        Assert.Equal(2, scheduler.WritableStreams);

        socket.ReadyState = StreamFrameScheduler.WsOpen;
        scheduler.Kick();

        var ids = socket.Decoded().OfType<StreamWire.DataFrame>().Select(f => f.StreamID).ToArray();
        Assert.Equal([1, 2, 1, 2, 1, 2], ids);
        Assert.Equal(3, a.Pulled);
        Assert.Equal(3, b.Pulled);
    }

    [Fact]
    public void DataPausesAtMaxWsBufferedBytesAndResumesOnWriteCompletion()
    {
        var socket = new FakeSocket { AutoComplete = false };
        var scheduler = Create(socket, new List<Exception>(), 32 * 1024);
        var stream = new FakeStream(1, 8);

        scheduler.MarkWritable(stream);
        Assert.Equal(2, socket.Frames.Count);
        Assert.True(socket.BufferedAmount >= 32 * 1024);
        Assert.True(socket.BufferedAmount < 3 * (16 * 1024 + StreamWire.FrameHeaderBytes));
        Assert.Equal(1, scheduler.WritableStreams);

        socket.CompleteLast();
        Assert.Equal(3, socket.Frames.Count);
        Assert.Equal(3, stream.Pulled);
    }

    [Fact]
    public void ControlFramesStillTransmitUpToTwiceCapToAvoidCreditDeadlock()
    {
        var socket = new FakeSocket { BufferedAmount = 64 * 1024, AutoComplete = false };
        var scheduler = Create(socket, new List<Exception>(), 32 * 1024);

        scheduler.EnqueueControl(Ping());
        scheduler.EnqueueControl(Ping());
        scheduler.EnqueueControl(Ping());

        Assert.Single(socket.Frames);
        Assert.IsType<StreamWire.PingFrame>(socket.Decoded()[0]);
        Assert.Equal(2, scheduler.QueuedControlFrames);
    }

    [Fact]
    public void InFlightSendsAreBoundedByMaxInflightWsSends()
    {
        var socket = new FakeSocket { AutoComplete = false };
        var scheduler = Create(socket, new List<Exception>());

        for (var i = 0; i < 20; i++) scheduler.EnqueueControl(Ping());

        Assert.Equal(StreamFrameScheduler.MaxInflightWsSends, socket.Frames.Count);
        Assert.Equal(StreamFrameScheduler.MaxInflightWsSends, scheduler.InFlightSends);
        Assert.Equal(4, scheduler.QueuedControlFrames);

        socket.CompleteLast();
        Assert.Equal(StreamFrameScheduler.MaxInflightWsSends + 1, socket.Frames.Count);
        Assert.Equal(3, scheduler.QueuedControlFrames);
    }

    [Fact]
    public void WriteErrorIsReportedAndStopsPumping()
    {
        var socket = new FakeSocket { AutoComplete = false };
        var errors = new List<Exception>();
        var scheduler = Create(socket, errors);
        var stream = new FakeStream(1, 4);

        scheduler.MarkWritable(stream);
        Assert.Equal(4, socket.Frames.Count);

        socket.CompleteLast(new InvalidOperationException("socket closed"));
        Assert.Single(errors);
        Assert.Equal("socket closed", errors[0].Message);
        Assert.Equal(3, scheduler.InFlightSends);
        Assert.Equal(4, socket.Frames.Count);
    }

    [Fact]
    public void SendExceptionIsReportedAsWriteError()
    {
        var socket = new FakeSocket { ThrowOnSend = new InvalidOperationException("boom") };
        var errors = new List<Exception>();
        var scheduler = Create(socket, errors);

        scheduler.EnqueueControl(Ping());

        Assert.Empty(socket.Frames);
        Assert.Single(errors);
        Assert.Equal("boom", errors[0].Message);
        Assert.Equal(0, scheduler.InFlightSends);
    }

    [Fact]
    public void ClosedSchedulerDropsQueuesAndIgnoresFurtherWrites()
    {
        var socket = new FakeSocket();
        var scheduler = Create(socket, new List<Exception>());

        scheduler.Close();
        Assert.True(scheduler.Closed);
        scheduler.EnqueueControl(Ping());
        scheduler.EnqueueControlBytes(StreamWire.EncodeFrame(Ping()));
        scheduler.MarkWritable(new FakeStream(1, 1));
        scheduler.Kick();

        Assert.Empty(socket.Frames);
        Assert.Equal(0, scheduler.QueuedControlFrames);
        Assert.Equal(0, scheduler.WritableStreams);
    }

    [Fact]
    public void NonOpenSocketQueuesUntilOpen()
    {
        var socket = new FakeSocket { ReadyState = 0 };
        var scheduler = Create(socket, new List<Exception>());

        scheduler.EnqueueControl(Ping());
        Assert.Empty(socket.Frames);
        Assert.Equal(1, scheduler.QueuedControlFrames);

        socket.ReadyState = StreamFrameScheduler.WsOpen;
        scheduler.Kick();
        Assert.Single(socket.Frames);
        Assert.IsType<StreamWire.PingFrame>(socket.Decoded()[0]);
    }

    [Fact]
    public void MarkWritableIgnoresDuplicatesAndStreamsWithoutOutput()
    {
        var socket = new FakeSocket { AutoComplete = false };
        var scheduler = Create(socket, new List<Exception>());
        var a = new FakeStream(1, 1);
        var empty = new FakeStream(2, 0);

        scheduler.MarkWritable(a);
        scheduler.MarkWritable(a);
        scheduler.MarkWritable(empty);

        Assert.Equal(0, scheduler.WritableStreams);
        Assert.Single(socket.Frames);
    }

    [Fact]
    public void KickDrainsPendingDataAfterBackpressureClears()
    {
        var socket = new FakeSocket { AutoComplete = false };
        var scheduler = Create(socket, new List<Exception>(), 32 * 1024);
        var stream = new FakeStream(1, 4);

        scheduler.MarkWritable(stream);
        Assert.Equal(2, socket.Frames.Count);
        scheduler.Kick();
        Assert.Equal(2, socket.Frames.Count);

        socket.BufferedAmount = 0;
        scheduler.Kick();
        Assert.Equal(4, socket.Frames.Count);
    }
}
