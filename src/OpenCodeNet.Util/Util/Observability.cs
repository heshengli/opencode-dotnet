using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OpenCodeNet.Util;

/// <summary>
/// Logging, OTLP resource/header parsing and in-place log compaction
/// (upstream observability.ts, observability/logging.ts, otlp.ts, shared.ts, tracing.ts).
/// </summary>
public static class Observability
{
    public sealed record Options
    {
        public string? Endpoint { get; init; }
        public string? Headers { get; init; }
        public string Client { get; init; } = "opencode";
        public string Version { get; init; } = "unknown";
        public string Channel { get; init; } = "local";
    }

    public sealed record AppInfo(string Client, string Version, string Channel);
    public sealed record ResourceInfo(string ServiceName, string ServiceVersion, IReadOnlyDictionary<string, string> Attributes);

    public const long LogMaxBytes = 50L * 1024 * 1024;
    public const long LogKeepBytes = 25L * 1024 * 1024;
    public const long LogTrimLockStaleMs = 5 * 60 * 1000;
    private const int LogTrimChunk = 64 * 1024;

    private static string? _generatedRunId;

    /// <summary>Lazy stable 8-character run identifier (upstream shared.ts runID).</summary>
    public static string RunId() => _generatedRunId ??= Guid.NewGuid().ToString("N")[..8];

    /// <summary>Parses comma-separated <c>key=value</c> OTLP headers (upstream otlp.ts parseHeaders).</summary>
    public static Dictionary<string, string> ParseHeaders(string? value)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(value)) return result;
        foreach (var entry in value.Split(','))
        {
            var index = entry.IndexOf('=');
            if (index < 1) continue;
            result[entry[..index].Trim()] = entry[(index + 1)..];
        }
        return result;
    }

    /// <summary>Parses <c>OTEL_RESOURCE_ATTRIBUTES</c> with percent-decoding; invalid input yields an empty map.</summary>
    public static Dictionary<string, string> ParseResourceAttributes(string? value = null)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        value ??= Environment.GetEnvironmentVariable("OTEL_RESOURCE_ATTRIBUTES");
        if (string.IsNullOrWhiteSpace(value)) return result;
        try
        {
            foreach (var entry in value.Split(','))
            {
                var index = entry.IndexOf('=');
                if (index < 1) return [];
                result[Uri.UnescapeDataString(entry[..index])] = Uri.UnescapeDataString(entry[(index + 1)..]);
            }
            return result;
        }
        catch (UriFormatException) { return []; }
    }

    public static ResourceInfo Resource(Options? options = null)
    {
        var app = options is null ? new AppInfo("opencode", "unknown", "local")
            : new AppInfo(options.Client, options.Version, options.Channel);
        var attributes = ParseResourceAttributes();
        attributes["deployment.environment.name"] = app.Channel;
        attributes["opencode.client"] = app.Client;
        attributes["opencode.run"] = RunId();
        attributes["service.instance.id"] = RunId();
        return new ResourceInfo("opencode", app.Version, attributes);
    }

    public static string? LogsUrl(string? endpoint) =>
        string.IsNullOrEmpty(endpoint) ? null : $"{endpoint!.TrimEnd('/')}/v1/logs";

    public static string? TracesUrl(string? endpoint) =>
        string.IsNullOrEmpty(endpoint) ? null : $"{endpoint!.TrimEnd('/')}/v1/traces";

    /// <summary>Log file path; local channel files are suffixed by a sanitized channel name.</summary>
    public static string LogFile(bool local = true, string channel = "local", GlobalPathSet? paths = null)
    {
        var logDir = (paths ?? GlobalPaths.Default()).Log;
        if (!local) return Path.Combine(logDir, "opencode.log");
        var safe = Regex.Replace(channel, @"[^a-zA-Z0-9._-]", "-");
        return Path.Combine(logDir, $"opencode-{safe}.log");
    }

    public static string MinimumLogLevel()
    {
        var value = Environment.GetEnvironmentVariable("OPENCODE_LOG_LEVEL")?.ToUpperInvariant();
        return value switch
        {
            "DEBUG" => "Debug",
            "WARN" => "Warn",
            "ERROR" => "Error",
            _ => "Info",
        };
    }

    /// <summary>Structured key=value log line formatter (upstream logging.ts formatter).</summary>
    public static string FormatLine(string level, long timestamp, object? message,
        IReadOnlyDictionary<string, object?>? annotations = null, string? cause = null, string? runId = null)
    {
        var parts = new List<string>
        {
            $"timestamp={timestamp}",
            $"level={level}",
            $"run={runId ?? RunId()}",
        };
        if (message is not null)
        {
            if (message is IReadOnlyDictionary<string, object?> plain) parts.AddRange(Flatten(plain, ""));
            else parts.Add($"message={FormatValue(message)}");
        }
        if (cause is not null) parts.Add($"cause={FormatValue(cause)}");
        if (annotations is not null) parts.AddRange(Flatten(annotations, ""));
        return string.Join(" ", parts);
    }

    private static IEnumerable<string> Flatten(IReadOnlyDictionary<string, object?> input, string prefix,
        HashSet<object>? seen = null)
    {
        seen ??= new HashSet<object>(ReferenceEqualityComparer.Instance);
        if (!seen.Add(input)) return [prefix.Length > 0 ? $"{prefix}=[Circular]" : "[Circular]"];
        if (input.Count == 0 && prefix.Length > 0) return [$"{prefix}={{}}"];
        var result = new List<string>();
        foreach (var (key, value) in input)
        {
            var path = prefix.Length > 0 ? $"{prefix}.{key}" : key;
            if (value is IReadOnlyDictionary<string, object?> nested) result.AddRange(Flatten(nested, path, seen));
            else result.Add($"{path}={FormatValue(value)}");
        }
        return result;
    }

    private static string FormatValue(object? value)
    {
        var text = value switch
        {
            null => "null",
            string s => s,
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => JsonSerializer.Serialize(value),
        };
        return Regex.IsMatch(text, @"^[^\s=""\\]+$") ? text : JsonSerializer.Serialize(text);
    }

    /// <summary>
    /// Compacts a shared append-only log in place (no rename, so other processes keep appending to the same inode).
    /// Uses a <c>*.trim</c> directory lock with stale-break semantics.
    /// </summary>
    public static bool Trim(string target, long? max = null, long? keep = null)
    {
        var maxBytes = max ?? LogMaxBytes;
        var keepBytes = keep ?? LogKeepBytes;
        var lockDir = target + ".trim";
        bool acquired;
        try { Directory.CreateDirectory(lockDir); acquired = true; }
        catch (IOException) { acquired = BreakStaleLock(lockDir); }
        catch (UnauthorizedAccessException) { acquired = false; }
        if (!acquired) return false;

        try
        {
            var info = new FileInfo(target);
            if (!info.Exists || info.Length <= maxBytes) return false;
            var size = info.Length;
            var start = LineStart(target, size - keepBytes);
            using var fs = new FileStream(target, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            fs.Seek(start, SeekOrigin.Begin);
            var buffer = new byte[LogTrimChunk];
            long written = 0;
            int read;
            while ((read = fs.Read(buffer, 0, buffer.Length)) > 0)
            {
                fs.Write(buffer, 0, read);
                written += read;
            }
            fs.SetLength(written);
            return true;
        }
        finally
        {
            try { if (Directory.Exists(lockDir)) Directory.Delete(lockDir, true); }
            catch (IOException) { }
        }
    }

    private static bool BreakStaleLock(string lockDir)
    {
        try
        {
            var modified = Directory.GetLastWriteTimeUtc(lockDir);
            var age = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() -
                      new DateTimeOffset(modified, TimeSpan.Zero).ToUnixTimeMilliseconds();
            if (age < LogTrimLockStaleMs) return false;
            Directory.Delete(lockDir, true);
            return false; // Yield this round; next interval acquires cleanly.
        }
        catch (IOException) { return false; }
    }

    private static long LineStart(string target, long from)
    {
        using var fs = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var cursor = Math.Max(0, from);
        var buffer = new byte[LogTrimChunk];
        while (cursor < fs.Length)
        {
            fs.Seek(cursor, SeekOrigin.Begin);
            var read = fs.Read(buffer, 0, buffer.Length);
            if (read == 0) return cursor;
            var newline = Array.IndexOf(buffer, (byte)'\n', 0, read);
            if (newline != -1) return cursor + newline + 1;
            cursor += read;
        }
        return cursor;
    }
}
