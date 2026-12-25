namespace OpenCodeNet.Util;

/// <summary>Options for <see cref="RetryUtil.RetryAsync"/> (upstream retry.ts).</summary>
public sealed record RetryOptions
{
    public int Attempts { get; init; } = 3;
    public int DelayMs { get; init; } = 500;
    public double Factor { get; init; } = 2;
    public int MaxDelayMs { get; init; } = 10_000;
    public Func<Exception, bool>? RetryIf { get; init; }
}

/// <summary>Exponential-backoff retry with transient network error detection (upstream retry.ts).</summary>
public static class RetryUtil
{
    private static readonly string[] TransientMessages =
    [
        "load failed",
        "network connection was lost",
        "network request failed",
        "failed to fetch",
        "econnreset",
        "econnrefused",
        "epipe",
        "etimedout",
        "socket hang up",
    ];

    /// <summary>Walks the exception inner chain (up to depth 5) for transient network signals.</summary>
    public static bool IsTransientError(Exception? error, int depth = 0)
    {
        if (error is null) return false;
        var code = "";
        if (error is System.Net.Http.HttpRequestException ||
            error.GetType().GetProperty("ErrorCode")?.GetValue(error) is string s)
        {
            code = error.GetType().GetProperty("ErrorCode")?.GetValue(error) as string ?? "";
        }
        var message = $"{error.Message} {code}".ToLowerInvariant();
        if (TransientMessages.Any(message.Contains)) return true;
        return depth < 5 && IsTransientError(error.InnerException, depth + 1);
    }

    public static async Task<T> RetryAsync<T>(Func<Task<T>> operation, RetryOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var opts = options ?? new RetryOptions();
        var retryIf = opts.RetryIf ?? (Func<Exception, bool>)(ex => IsTransientError(ex));
        Exception? lastError = null;

        for (var attempt = 0; attempt < opts.Attempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return await operation();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lastError = ex;
                if (attempt == opts.Attempts - 1 || !retryIf(ex)) throw;
                var delay = Math.Min(opts.DelayMs * Math.Pow(opts.Factor, attempt), opts.MaxDelayMs);
                await Task.Delay((int)delay, cancellationToken);
            }
        }
        throw lastError!;
    }

    /// <summary>Jitter applied to a lock wait delay: ±30% of ms, clamped at 0 (upstream flock.ts).</summary>
    public static int Jitter(int ms)
    {
        var j = (int)Math.Floor(ms * 0.3);
        var d = Random.Shared.Next(-j, j + 1);
        return Math.Max(0, ms + d);
    }
}
