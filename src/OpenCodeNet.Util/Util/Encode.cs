using System.Security.Cryptography;
using System.Text;

namespace OpenCodeNet.Util;

/// <summary>
/// Portable encoding, hashing and formatting primitives (upstream @opencode/util: encode.ts / base64.ts /
/// hash.ts / duration.ts / uuid.ts / record.ts / abort.ts).
/// </summary>
public static class EncodeUtil
{
    /// <summary>URL-safe base64 (RFC 4648 §5) without padding over UTF-8 text.</summary>
    public static string Base64Encode(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        return Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }

    /// <summary>Decodes URL-safe base64 without padding into UTF-8 text.</summary>
    public static string Base64Decode(string value)
    {
        var normalized = value.Replace('-', '+').Replace('_', '/');
        normalized = normalized.PadRight(normalized.Length + (4 - normalized.Length % 4) % 4, '=');
        return Encoding.UTF8.GetString(Convert.FromBase64String(normalized));
    }

    /// <summary>Standard base64 over raw bytes (upstream base64.ts bytesToBase64).</summary>
    public static string BytesToBase64(byte[] bytes) => Convert.ToBase64String(bytes);

    /// <summary>Decodes standard base64 into raw bytes (upstream base64.ts base64ToBytes).</summary>
    public static byte[] Base64ToBytes(string value) => Convert.FromBase64String(value);

    /// <summary>FNV-1a 32-bit checksum over UTF-16 code units, rendered as lowercase base36.</summary>
    public static string? Checksum(string? content)
    {
        if (string.IsNullOrEmpty(content)) return null;
        unchecked
        {
            uint hash = 0x811c9dc5;
            foreach (var c in content)
            {
                hash ^= c;
                hash *= 0x01000193;
            }
            return ToBase36(hash);
        }
    }

    /// <summary>
    /// Checksum of a whole string, or a length-prefixed sampling of five 4096-char windows for large content
    /// (upstream sampledChecksum, default limit 500,000).
    /// </summary>
    public static string? SampledChecksum(string? content, int limit = 500_000)
    {
        if (string.IsNullOrEmpty(content)) return null;
        if (content.Length <= limit) return Checksum(content);

        const int size = 4096;
        int[] points =
        [
            0,
            (int)Math.Floor(content.Length * 0.25),
            (int)Math.Floor(content.Length * 0.5),
            (int)Math.Floor(content.Length * 0.75),
            content.Length,
        ];
        var parts = points.Select(point =>
        {
            var start = Math.Clamp(point - size / 2, 0, content.Length - size);
            return Checksum(content.Substring(start, size)) ?? "";
        });
        return $"{content.Length}:{string.Join(":", parts)}";
    }

    private static string ToBase36(uint value)
    {
        const string alphabet = "0123456789abcdefghijklmnopqrstuvwxyz";
        if (value == 0) return "0";
        var sb = new StringBuilder();
        while (value > 0)
        {
            sb.Insert(0, alphabet[(int)(value % 36)]);
            value /= 36;
        }
        return sb.ToString();
    }

    /// <summary>Compact elapsed time: 850ms, 12.4s, 3m 5s, 2h 10m, 1d 4h.</summary>
    public static string Duration(long input)
    {
        if (input < 1000) return $"{input}ms";
        if (input < 60_000) return $"{input / 1000.0:F1}s";
        if (input < 3_600_000)
            return $"{input / 60_000}m {input % 60_000 / 1000}s";
        if (input < 86_400_000)
            return $"{input / 3_600_000}h {input % 3_600_000 / 60_000}m";
        return $"{input / 86_400_000}d {input % 86_400_000 / 3_600_000}h";
    }

    /// <summary>Generates a cryptographically random UUID (upstream uuid.ts).</summary>
    public static string Uuid() => Guid.NewGuid().ToString("D");

    /// <summary>Plain-record narrowing: excludes strings, arrays and other sequential collections.</summary>
    public static bool IsRecord(object? value) =>
        value is not null and not string &&
        (value is System.Collections.IDictionary ||
         (value.GetType().IsClass && value is not System.Collections.IEnumerable));

    /// <summary>Shared stable abort reason (upstream abort.ts).</summary>
    public static readonly string AbortReason = "signal is aborted without reason";
}

/// <summary>Hash helpers (upstream hash.ts).</summary>
public static class Hash
{
    public static string Fast(string input) => Hex(SHA1.HashData(Encoding.UTF8.GetBytes(input)));
    public static string Fast(byte[] input) => Hex(SHA1.HashData(input));
    public static string Sha256(string input) => Hex(SHA256.HashData(Encoding.UTF8.GetBytes(input)));
    public static string Sha256(byte[] input) => Hex(SHA256.HashData(input));

    private static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();
}
