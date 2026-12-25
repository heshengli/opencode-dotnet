using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;

namespace OpenCodeNet.PluginBrowser;

/// <summary>
/// Port of packages/plugin-browser/src/stream-wire.ts: binary framing for browser attachment tunnels.
/// 10-byte header: version(1) | type(1) | streamID(4 BE) | payloadLength(4 BE).
/// </summary>
public static partial class StreamWire
{
    public const byte StreamProtocolVersion = 1;
    public const int FrameHeaderBytes = 10;
    public const int FrameDataChunkBytes = 16 * 1024;
    public const int MaxFramePayloadBytes = 64 * 1024;
    public const int MaxWsFrameBytes = MaxFramePayloadBytes + FrameHeaderBytes + 1024;
    public const int DefaultStreamWindowBytes = 1536 * 1024;
    public const int DefaultClientStreamWindowBytes = 512 * 1024;
    public const int MaxStreamWindowBytes = 4 * 1024 * 1024;
    public const int MaxWsBufferedBytes = 256 * 1024;
    public const int MaxAttachmentBufferedBytes = 8 * 1024 * 1024;
    public const int MaxStreamsPerAttachment = 128;
    public const int MaxPendingConnectsPerAttachment = 32;
    public const int MaxHostBytes = 253;
    public const int MaxReasonBytes = 256;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static class FrameType
    {
        public const byte Open = 0x01;
        public const byte Opened = 0x02;
        public const byte Data = 0x03;
        public const byte WindowUpdate = 0x04;
        public const byte Fin = 0x05;
        public const byte Reset = 0x06;
        public const byte Ping = 0x07;
        public const byte Pong = 0x08;
        public const byte GoAway = 0x09;
    }

    public static class ResetCode
    {
        public const int Cancelled = 0x0000;
        public const int ConnectFailed = 0x0001;
        public const int PolicyDenied = 0x0002;
        public const int LimitExceeded = 0x0003;
        public const int ProtocolError = 0x0004;
        public const int AttachmentClosed = 0x0005;
        public const int InternalError = 0x0006;
    }

    public sealed class WireProtocolError(string message) : Exception(message);

    public abstract record Frame;

    public sealed record OpenFrame(int StreamID, string Host, int Port, int InitialWindow) : Frame;
    public sealed record OpenedFrame(int StreamID, int InitialWindow) : Frame;
    public sealed record DataFrame(int StreamID, byte[] Data) : Frame;
    public sealed record WindowUpdateFrame(int StreamID, int Delta) : Frame;
    public sealed record FinFrame(int StreamID) : Frame;
    public sealed record ResetFrame(int StreamID, int Code, string Reason) : Frame;
    public sealed record PingFrame(byte[] Token) : Frame;
    public sealed record PongFrame(byte[] Token) : Frame;
    public sealed record GoAwayFrame(int Code, string Reason) : Frame;

    public static byte[] EncodeFrame(Frame frame)
    {
        switch (frame)
        {
            case OpenFrame open:
            {
                AssertStreamID(open.StreamID);
                AssertPort(open.Port);
                AssertWindow(open.InitialWindow);
                var hostBytes = StrictUtf8.GetBytes(open.Host);
                if (hostBytes.Length < 1 || hostBytes.Length > MaxHostBytes || !HostPattern().IsMatch(open.Host))
                    throw new WireProtocolError($"Invalid OPEN host: {open.Host}");
                var payloadLength = 6 + hostBytes.Length;
                var output = AllocHeader(FrameType.Open, open.StreamID, payloadLength);
                BinaryPrimitives.WriteUInt16BigEndian(output.AsSpan(FrameHeaderBytes), (ushort)open.Port);
                BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(FrameHeaderBytes + 2), (uint)open.InitialWindow);
                hostBytes.CopyTo(output, FrameHeaderBytes + 6);
                return output;
            }
            case OpenedFrame opened:
            {
                AssertStreamID(opened.StreamID);
                AssertWindow(opened.InitialWindow);
                var output = AllocHeader(FrameType.Opened, opened.StreamID, 4);
                BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(FrameHeaderBytes), (uint)opened.InitialWindow);
                return output;
            }
            case DataFrame data:
            {
                AssertStreamID(data.StreamID);
                if (data.Data.Length < 1 || data.Data.Length > MaxFramePayloadBytes)
                    throw new WireProtocolError($"Invalid DATA length: {data.Data.Length}");
                var output = AllocHeader(FrameType.Data, data.StreamID, data.Data.Length);
                data.Data.CopyTo(output, FrameHeaderBytes);
                return output;
            }
            case WindowUpdateFrame window:
            {
                AssertStreamID(window.StreamID);
                AssertWindow(window.Delta);
                var output = AllocHeader(FrameType.WindowUpdate, window.StreamID, 4);
                BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(FrameHeaderBytes), (uint)window.Delta);
                return output;
            }
            case FinFrame fin:
            {
                AssertStreamID(fin.StreamID);
                return AllocHeader(FrameType.Fin, fin.StreamID, 0);
            }
            case ResetFrame reset:
            {
                AssertStreamID(reset.StreamID);
                var reasonBytes = TruncateReason(reset.Reason);
                var output = AllocHeader(FrameType.Reset, reset.StreamID, 2 + reasonBytes.Length);
                BinaryPrimitives.WriteUInt16BigEndian(output.AsSpan(FrameHeaderBytes), (ushort)reset.Code);
                reasonBytes.CopyTo(output, FrameHeaderBytes + 2);
                return output;
            }
            case PingFrame ping:
                return EncodeToken(FrameType.Ping, ping.Token);
            case PongFrame pong:
                return EncodeToken(FrameType.Pong, pong.Token);
            case GoAwayFrame goAway:
            {
                var reasonBytes = TruncateReason(goAway.Reason);
                var output = AllocHeader(FrameType.GoAway, 0, 2 + reasonBytes.Length);
                BinaryPrimitives.WriteUInt16BigEndian(output.AsSpan(FrameHeaderBytes), (ushort)goAway.Code);
                reasonBytes.CopyTo(output, FrameHeaderBytes + 2);
                return output;
            }
            default:
                throw new WireProtocolError($"Unknown frame: {frame?.GetType().Name}");
        }
    }

    public static Frame DecodeFrame(byte[] raw)
    {
        if (raw.Length < FrameHeaderBytes)
            throw new WireProtocolError($"Frame too short: {raw.Length} bytes.");
        var version = raw[0];
        if (version != StreamProtocolVersion)
            throw new WireProtocolError($"Unsupported stream protocol version: {version}.");
        var type = raw[1];
        var streamID = (int)BinaryPrimitives.ReadUInt32BigEndian(raw.AsSpan(2));
        var length = (int)BinaryPrimitives.ReadUInt32BigEndian(raw.AsSpan(6));
        if (length > MaxFramePayloadBytes)
            throw new WireProtocolError($"Frame payload exceeds limit: {length} bytes.");
        if (raw.Length != FrameHeaderBytes + length)
            throw new WireProtocolError(
                $"Frame length mismatch: header declares {length}, actual {raw.Length - FrameHeaderBytes}.");
        var payload = raw.AsSpan(FrameHeaderBytes);

        switch (type)
        {
            case FrameType.Open:
            {
                AssertStreamID(streamID);
                if (length < 7 || length > 6 + MaxHostBytes)
                    throw new WireProtocolError($"Invalid OPEN payload length: {length}.");
                var port = BinaryPrimitives.ReadUInt16BigEndian(payload);
                AssertPort(port);
                var initialWindow = (int)BinaryPrimitives.ReadUInt32BigEndian(payload[2..]);
                AssertWindow(initialWindow);
                var host = DecodeUtf8(payload[6..]);
                if (host.Length < 1 || host.Length > MaxHostBytes || !HostPattern().IsMatch(host))
                    throw new WireProtocolError("Invalid OPEN target host.");
                return new OpenFrame(streamID, host, port, initialWindow);
            }
            case FrameType.Opened:
            {
                AssertStreamID(streamID);
                if (length != 4) throw new WireProtocolError($"Invalid OPENED payload length: {length}.");
                var initialWindow = (int)BinaryPrimitives.ReadUInt32BigEndian(payload);
                AssertWindow(initialWindow);
                return new OpenedFrame(streamID, initialWindow);
            }
            case FrameType.Data:
            {
                AssertStreamID(streamID);
                if (length < 1) throw new WireProtocolError("DATA frame must carry at least 1 byte.");
                return new DataFrame(streamID, payload.ToArray());
            }
            case FrameType.WindowUpdate:
            {
                AssertStreamID(streamID);
                if (length != 4) throw new WireProtocolError($"Invalid WINDOW_UPDATE payload length: {length}.");
                var delta = (int)BinaryPrimitives.ReadUInt32BigEndian(payload);
                AssertWindow(delta);
                return new WindowUpdateFrame(streamID, delta);
            }
            case FrameType.Fin:
            {
                AssertStreamID(streamID);
                if (length != 0) throw new WireProtocolError($"Invalid FIN payload length: {length}.");
                return new FinFrame(streamID);
            }
            case FrameType.Reset:
            {
                AssertStreamID(streamID);
                if (length < 2 || length > 2 + MaxReasonBytes)
                    throw new WireProtocolError($"Invalid RESET payload length: {length}.");
                var code = NormalizeResetCode(BinaryPrimitives.ReadUInt16BigEndian(payload));
                var reason = length > 2 ? DecodeUtf8(payload[2..]) : "";
                return new ResetFrame(streamID, code, reason);
            }
            case FrameType.Ping:
            case FrameType.Pong:
            {
                if (streamID != 0) throw new WireProtocolError("PING/PONG must use streamID 0.");
                if (length != 8) throw new WireProtocolError($"Invalid PING/PONG payload length: {length}.");
                var token = payload.ToArray();
                return type == FrameType.Ping ? new PingFrame(token) : new PongFrame(token);
            }
            case FrameType.GoAway:
            {
                if (streamID != 0) throw new WireProtocolError("GOAWAY must use streamID 0.");
                if (length < 2 || length > 2 + MaxReasonBytes)
                    throw new WireProtocolError($"Invalid GOAWAY payload length: {length}.");
                var code = NormalizeResetCode(BinaryPrimitives.ReadUInt16BigEndian(payload));
                var reason = length > 2 ? DecodeUtf8(payload[2..]) : "";
                return new GoAwayFrame(code, reason);
            }
            default:
                throw new WireProtocolError($"Unknown stream frame type: {type}.");
        }
    }

    private static byte[] EncodeToken(byte type, byte[] token)
    {
        if (token.Length != 8) throw new WireProtocolError("PING/PONG token must be 8 bytes.");
        var output = AllocHeader(type, 0, 8);
        token.CopyTo(output, FrameHeaderBytes);
        return output;
    }

    private static byte[] AllocHeader(byte type, int streamID, int payloadLength)
    {
        var output = new byte[FrameHeaderBytes + payloadLength];
        output[0] = StreamProtocolVersion;
        output[1] = type;
        BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(2), (uint)streamID);
        BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(6), (uint)payloadLength);
        return output;
    }

    private static void AssertStreamID(int streamID)
    {
        if (streamID < 1)
            throw new WireProtocolError($"Invalid streamID: {streamID}.");
    }

    private static void AssertPort(int port)
    {
        if (port < 1 || port > 65_535)
            throw new WireProtocolError($"Invalid port: {port}.");
    }

    private static void AssertWindow(int bytes)
    {
        if (bytes < 1 || bytes > MaxStreamWindowBytes)
            throw new WireProtocolError($"Invalid window/credit size: {bytes}.");
    }

    private static int NormalizeResetCode(int code) => code switch
    {
        ResetCode.Cancelled or ResetCode.ConnectFailed or ResetCode.PolicyDenied or
        ResetCode.LimitExceeded or ResetCode.ProtocolError or ResetCode.AttachmentClosed or
        ResetCode.InternalError => code,
        _ => ResetCode.InternalError,
    };

    private static string DecodeUtf8(ReadOnlySpan<byte> bytes)
    {
        try { return StrictUtf8.GetString(bytes); }
        catch (DecoderFallbackException) { throw new WireProtocolError("Frame contains invalid UTF-8."); }
    }

    private static byte[] TruncateReason(string reason)
    {
        var bytes = StrictUtf8.GetBytes(reason);
        return bytes.Length <= MaxReasonBytes ? bytes : bytes[..MaxReasonBytes];
    }

    [GeneratedRegex(@"^[a-zA-Z0-9._:%-]+$")]
    private static partial Regex HostPattern();
}
