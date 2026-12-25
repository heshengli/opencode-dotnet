using System.Text;
using OpenCodeNet.Core.Shell;

namespace OpenCodeNet.Tests;

/// <summary>T4：PTY websocket 纯线协议契约（对齐上游 pty/info-schema 与 pty/protocol）。</summary>
public sealed class PtyProtocolTests
{
    [Fact]
    public void DecodeInput_AcceptsText_AndValidUtf8_AndDropsInvalidBytes()
    {
        Assert.Equal("ready", PtyProtocol.DecodeInput("ready"));
        Assert.Equal("hello", PtyProtocol.DecodeInput(Encoding.UTF8.GetBytes("hello")));
        Assert.Null(PtyProtocol.DecodeInput(new byte[] { 0xff, 0xfe, 0xfd }));
        Assert.Equal("", PtyProtocol.DecodeInput(ReadOnlySpan<byte>.Empty));
    }

    [Fact]
    public void MetaFrame_IsZeroPrefixedJson_AndRoundTripsCursor()
    {
        var frame = PtyProtocol.MetaFrame(42);
        Assert.Equal(0x00, frame[0]);
        Assert.Equal("{\"cursor\":42}", Encoding.UTF8.GetString(frame, 1, frame.Length - 1));
        Assert.Equal(42, PtyProtocol.ParseMetaFrame(frame));
        Assert.Null(PtyProtocol.ParseMetaFrame(Encoding.UTF8.GetBytes("hello")));
        Assert.Null(PtyProtocol.ParseMetaFrame(new byte[] { 0x00 }));
    }

    [Fact]
    public void Chunks_SplitsReplayIntoBoundedFrames()
    {
        Assert.Empty(PtyProtocol.Chunks(""));
        Assert.Equal(["abc"], PtyProtocol.Chunks("abc"));

        var big = new string('x', PtyProtocol.ReplayChunk + 1);
        var frames = PtyProtocol.Chunks(big);
        Assert.Equal(2, frames.Count);
        Assert.Equal(PtyProtocol.ReplayChunk, frames[0].Length);
        Assert.Equal(1, frames[1].Length);
        Assert.Equal(big, string.Concat(frames));
    }
}
