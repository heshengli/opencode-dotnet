using System.Text;
using System.Text.Json;

namespace OpenCodeNet.Core.Shell;

/// <summary>
/// PTY websocket 传输的纯线协议契约（对齐 origin/dev packages/core/src/pty/protocol.ts）：
/// 出站帧为原始 UTF-8 终端块；一帧 0x00 前缀的 JSON 控制帧携带重放后的绝对游标，便于客户端续传。
/// 该契约与具体 PTY 宿主（ConPTY / openpty）无关，可独立测试与复用。
/// </summary>
public static class PtyProtocol
{
    /// <summary>单帧重放上限，避免一次性传输数 MB 终端缓冲。</summary>
    public const int ReplayChunk = 64 * 1024;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>构造 0x00 前缀的绝对游标控制帧。</summary>
    public static byte[] MetaFrame(long cursor)
    {
        var json = JsonSerializer.Serialize(new { cursor });
        var bytes = Encoding.UTF8.GetBytes(json);
        var frame = new byte[bytes.Length + 1];
        frame[0] = 0x00;
        Buffer.BlockCopy(bytes, 0, frame, 1, bytes.Length);
        return frame;
    }

    /// <summary>从控制帧解析绝对游标；非控制帧或非法负载返回 null。</summary>
    public static long? ParseMetaFrame(ReadOnlyMemory<byte> frame)
    {
        if (frame.Length < 2 || frame.Span[0] != 0x00) return null;
        try
        {
            using var doc = JsonDocument.Parse(frame.Slice(1));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            return doc.RootElement.TryGetProperty("cursor", out var cursor) &&
                   cursor.ValueKind == JsonValueKind.Number &&
                   cursor.TryGetInt64(out var value)
                ? value
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>把重放文本切分为有界帧。</summary>
    public static IReadOnlyList<string> Chunks(string data)
    {
        if (data.Length == 0) return [];
        var count = (data.Length + ReplayChunk - 1) / ReplayChunk;
        var result = new List<string>(count);
        for (var i = 0; i < data.Length; i += ReplayChunk)
            result.Add(data.Substring(i, Math.Min(ReplayChunk, data.Length - i)));
        return result;
    }

    /// <summary>解码客户端输入帧；非法 UTF-8 二进制输入直接丢弃（返回 null）。</summary>
    public static string? DecodeInput(string message) => message;

    public static string? DecodeInput(ReadOnlySpan<byte> bytes)
    {
        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }
}
