using System.Diagnostics;
using System.Text.Json;

namespace OpenCodeNet.Util;

/// <summary>
/// Cross-process directory-based file lock with heartbeat, stale recovery and breaker arbitration
/// (upstream flock.ts).
/// </summary>
public static class FileLock
{
    public sealed record FlockGlobal(string State);
    public sealed record WaitEvent(string Key, int Attempt, int Delay, long Waited);
    public sealed record Options
    {
        public string? Dir { get; init; }
        public CancellationToken CancellationToken { get; init; }
        public int StaleMs { get; init; } = 60_000;
        public int TimeoutMs { get; init; } = 5 * 60_000;
        public int BaseDelayMs { get; init; } = 100;
        public int MaxDelayMs { get; init; } = 2_000;
        public Action<WaitEvent>? OnWait { get; init; }
    }

    /// <summary>Acquired lease; release checks metadata token to avoid deleting a re-acquired lock.</summary>
    public sealed class Lease : IAsyncDisposable
    {
        private readonly string _lockDir;
        private readonly string _token;
        private readonly CancellationTokenSource _heartbeat = new();
        private readonly Task? _heartbeatTask;
        private int _released;

        internal Lease(string lockDir, string token, int intervalMs)
        {
            _lockDir = lockDir;
            _token = token;
            _heartbeatTask = Task.Run(async () =>
            {
                var heartbeatPath = Path.Combine(lockDir, "heartbeat");
                while (!_heartbeat.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(intervalMs, _heartbeat.Token);
                        if (File.Exists(heartbeatPath)) File.SetLastWriteTimeUtc(heartbeatPath, DateTime.UtcNow);
                    }
                    catch (OperationCanceledException) { break; }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            });
        }

        public async Task ReleaseAsync()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0) return;
            await _heartbeat.CancelAsync();
            try { if (_heartbeatTask is not null) await _heartbeatTask; }
            catch (OperationCanceledException) { }

            var metaPath = Path.Combine(_lockDir, "meta.json");
            string raw;
            try { raw = await File.ReadAllTextAsync(metaPath); }
            catch (FileNotFoundException) { throw new InvalidOperationException("Refusing to release: lock is compromised (metadata missing)."); }
            catch (DirectoryNotFoundException) { throw new InvalidOperationException("Refusing to release: lock is compromised (metadata missing)."); }
            catch (JsonException) { throw new InvalidOperationException("Refusing to release: lock is compromised (metadata invalid)."); }

            string? token;
            try
            {
                using var doc = JsonDocument.Parse(raw);
                token = doc.RootElement.TryGetProperty("token", out var t) && t.ValueKind == JsonValueKind.String
                    ? t.GetString() : null;
            }
            catch (JsonException) { throw new InvalidOperationException("Refusing to release: lock is compromised (metadata invalid)."); }

            if (token != _token)
                throw new InvalidOperationException("Refusing to release: lock token mismatch (not the owner).");

            if (Directory.Exists(_lockDir)) Directory.Delete(_lockDir, true);
        }

        public ValueTask DisposeAsync() => new(ReleaseAsync());
    }

    private static FlockGlobal? _global;

    public static void SetGlobal(FlockGlobal global) => _global = global;

    private static string Root() =>
        _global?.State is not null
            ? Path.Combine(_global.State, "locks")
            : throw new InvalidOperationException("Flock global not set");

    private static long Wall() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private static long Mono() => Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency;

    private static DateTime? Stats(string file)
    {
        try { return File.GetLastWriteTimeUtc(file); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private static bool IsStale(string lockDir, string heartbeatPath, string metaPath, int staleMs)
    {
        var now = Wall();
        var heartbeat = Stats(heartbeatPath);
        if (heartbeat.HasValue) return now - new DateTimeOffset(heartbeat.Value, TimeSpan.Zero).ToUnixTimeMilliseconds() > staleMs;
        var meta = Stats(metaPath);
        if (meta.HasValue) return now - new DateTimeOffset(meta.Value, TimeSpan.Zero).ToUnixTimeMilliseconds() > staleMs;
        var dir = Stats(lockDir);
        if (!dir.HasValue) return false;
        return now - new DateTimeOffset(dir.Value, TimeSpan.Zero).ToUnixTimeMilliseconds() > staleMs;
    }

    private static void MakeLockDir(string lockDir, int attempt = 0)
    {
        try { Directory.CreateDirectory(lockDir); }
        catch (IOException) when (OperatingSystem.IsWindows() && attempt < 8)
        {
            Thread.Sleep(10 * (1 << attempt));
            MakeLockDir(lockDir, attempt + 1);
        }
    }

    private static Lease? TryAcquireLockDir(string lockDir, Options opts)
    {
        var token = Guid.NewGuid().ToString("D");
        var metaPath = Path.Combine(lockDir, "meta.json");
        var heartbeatPath = Path.Combine(lockDir, "heartbeat");
        Directory.CreateDirectory(lockDir);

        // The atomic EEXIST primitive is `heartbeat` opened with FileMode.CreateNew (wx semantics),
        // since .NET's Directory.CreateDirectory is idempotent rather than failing on an existing dir.
        bool acquired;
        try
        {
            using var _ = new FileStream(heartbeatPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            acquired = true;
        }
        catch (IOException) { acquired = false; }
        catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows()) { acquired = false; }

        if (!acquired)
        {
            if (!IsStale(lockDir, heartbeatPath, metaPath, opts.StaleMs)) return null;

            var breakerPath = lockDir + ".breaker";
            bool breakerClaimed;
            try
            {
                using var _ = new FileStream(breakerPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                breakerClaimed = true;
            }
            catch (IOException)
            {
                var breaker = Stats(breakerPath);
                if (breaker.HasValue && Wall() - new DateTimeOffset(breaker.Value, TimeSpan.Zero).ToUnixTimeMilliseconds() > opts.StaleMs)
                    TryDeleteFile(breakerPath);
                return null;
            }
            catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows()) { return null; }

            if (!breakerClaimed) return null;
            try
            {
                if (!IsStale(lockDir, heartbeatPath, metaPath, opts.StaleMs)) return null;
                TryDeleteDir(lockDir);
                Directory.CreateDirectory(lockDir);
                using var _ = new FileStream(heartbeatPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            }
            catch (IOException) { return null; }
            finally { TryDeleteFile(breakerPath); }
        }

        // Compromise check: meta.json must not already exist when we take ownership.
        var payload = new { token, pid = Environment.ProcessId, hostname = Environment.MachineName,
            createdAt = DateTimeOffset.UtcNow.ToString("O") };
        try
        {
            File.WriteAllText(metaPath, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (IOException)
        {
            TryDeleteDir(lockDir);
            throw new InvalidOperationException("Lock acquired but meta.json already existed (possible compromise).");
        }

        return new Lease(lockDir, token, Math.Max(100, opts.StaleMs / 3));
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void TryDeleteDir(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public static async Task<Lease> AcquireAsync(string key, Options? input = null)
    {
        var opts = input ?? new Options();
        opts.CancellationToken.ThrowIfCancellationRequested();
        var dir = opts.Dir ?? Root();
        Directory.CreateDirectory(dir);
        var lockDir = Path.Combine(dir, Hash.Fast(key) + ".lock");

        var stop = Mono() + opts.TimeoutMs;
        var attempt = 0;
        long waited = 0;
        var delay = opts.BaseDelayMs;
        while (true)
        {
            opts.CancellationToken.ThrowIfCancellationRequested();
            var lease = TryAcquireLockDir(lockDir, opts);
            if (lease is not null) return lease;
            if (Mono() > stop) throw new TimeoutException($"Timed out waiting for lock: {key}");
            attempt++;
            var ms = RetryUtil.Jitter(delay);
            opts.OnWait?.Invoke(new WaitEvent(key, attempt, ms, waited));
            await Task.Delay(ms, opts.CancellationToken);
            waited += ms;
            delay = Math.Min(opts.MaxDelayMs, (int)Math.Floor(delay * 1.7));
        }
    }

    public static async Task<T> WithLockAsync<T>(string key, Func<Task<T>> fn, Options? input = null)
    {
        await using var _ = await AcquireAsync(key, input);
        input?.CancellationToken.ThrowIfCancellationRequested();
        return await fn();
    }

    public static async Task WithLockAsync(string key, Func<Task> fn, Options? input = null)
    {
        await using var _ = await AcquireAsync(key, input);
        input?.CancellationToken.ThrowIfCancellationRequested();
        await fn();
    }
}
