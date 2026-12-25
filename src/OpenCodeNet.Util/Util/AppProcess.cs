using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace OpenCodeNet.Util;

/// <summary>
/// Child process runner with byte-capped output capture, timeout, cancellation and process-tree kill
/// (upstream process.ts, cross-spawn-spawner.ts).
/// </summary>
public static class AppProcess
{
    /// <summary>Force-kill delay after graceful kill attempt (upstream RELEASE_FORCE_KILL_AFTER = 3 seconds).</summary>
    public static readonly TimeSpan ReleaseForceKillAfter = TimeSpan.FromSeconds(3);

    public sealed class AppProcessException : Exception
    {
        public string Command { get; }
        public int? ExitCode { get; }
        public string? Stderr { get; }

        public AppProcessException(string command, int? exitCode = null, string? stderr = null, Exception? cause = null)
            : base(BuildMessage(command, exitCode, stderr, cause), cause)
        {
            Command = command;
            ExitCode = exitCode;
            Stderr = stderr;
        }

        private static string BuildMessage(string command, int? exitCode, string? stderr, Exception? cause)
        {
            var detail = !string.IsNullOrWhiteSpace(stderr) ? stderr.Trim()
                : cause is not null ? cause.Message : "";
            var status = exitCode.HasValue ? $" (exit {exitCode.Value})" : "";
            return $"Command failed{status}: {command}{(detail.Length > 0 ? $": {detail}" : "")}";
        }
    }

    public sealed record RunOptions
    {
        public bool CombineOutput { get; init; }
        public int? MaxOutputBytes { get; init; }
        public int? MaxErrorBytes { get; init; }
        public CancellationToken CancellationToken { get; init; }
        public TimeSpan? Timeout { get; init; }
        public string? Stdin { get; init; }
        public string? WorkingDirectory { get; init; }
        public Dictionary<string, string>? Environment { get; init; }
        public IReadOnlyList<int>? OkExitCodes { get; init; }
    }

    public sealed record RunResult(
        string Command,
        int ExitCode,
        byte[]? Output,
        byte[] Stdout,
        byte[] Stderr,
        bool OutputTruncated,
        bool StdoutTruncated,
        bool StderrTruncated)
    {
        public string StdoutText => Encoding.UTF8.GetString(Stdout);
        public string StderrText => Encoding.UTF8.GetString(Stderr);
    }

    public static RunResult RequireSuccess(RunResult result) => RequireExitIn([0])(result);

    public static Func<RunResult, RunResult> RequireExitIn(IReadOnlyList<int> codes) => result =>
        codes.Contains(result.ExitCode)
            ? result
            : throw new AppProcessException(result.Command, result.ExitCode, result.StderrText);

    public static string Describe(string command, IEnumerable<string>? args = null)
    {
        var list = args?.ToArray() ?? [];
        return list.Length == 0 ? command : $"{command} {string.Join(" ", list)}";
    }

    /// <summary>Runs a command, capturing bounded stdout/stderr and honoring timeout/cancellation.</summary>
    public static async Task<RunResult> RunAsync(string command, IEnumerable<string> args, RunOptions? options = null)
    {
        var opts = options ?? new RunOptions();
        var argList = args.ToList();
        var description = Describe(command, argList);
        var startInfo = new ProcessStartInfo
        {
            FileName = command,
            RedirectStandardInput = opts.Stdin is not null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in argList) startInfo.ArgumentList.Add(arg);
        if (opts.WorkingDirectory is not null) startInfo.WorkingDirectory = opts.WorkingDirectory;
        if (opts.Environment is not null)
            foreach (var (k, v) in opts.Environment) startInfo.Environment[k] = v;

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start()) throw new AppProcessException(description, cause: new IOException("Failed to start process"));
        }
        catch (Exception ex) when (ex is not AppProcessException)
        {
            throw new AppProcessException(description, cause: ex);
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(opts.CancellationToken);
        if (opts.Timeout.HasValue) linked.CancelAfter(opts.Timeout.Value);

        var stdoutTask = CollectAsync(process.StandardOutput.BaseStream, opts.CombineOutput ? null : opts.MaxOutputBytes, linked.Token);
        var stderrTask = CollectAsync(process.StandardError.BaseStream, opts.CombineOutput ? null : opts.MaxErrorBytes, linked.Token);
        var exitTask = process.WaitForExitAsync(linked.Token);

        if (opts.Stdin is not null)
        {
            try
            {
                await process.StandardInput.WriteAsync(opts.Stdin.AsMemory(), linked.Token);
                await process.StandardInput.FlushAsync(linked.Token);
            }
            catch (IOException) { }
            process.StandardInput.Close();
        }

        try
        {
            await exitTask;
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            KillTree(process);
            try { await process.WaitForExitAsync(CancellationToken.None).WaitAsync(ReleaseForceKillAfter); }
            catch (TimeoutException) { }
            throw new AppProcessException(description, cause: new TimeoutException("Timed out or aborted"));
        }

        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        if (opts.CombineOutput)
        {
            var capped = Cap(stdout.Buffer, opts.MaxOutputBytes);
            return new RunResult(description, process.ExitCode, capped.Buffer, [], [], capped.Truncated, false, false);
        }
        return new RunResult(description, process.ExitCode, null,
            stdout.Buffer, stderr.Buffer, false, stdout.Truncated, stderr.Truncated);
    }

    /// <summary>Streams non-empty output lines; optionally validates exit codes at the end.</summary>
    public static async IAsyncEnumerable<string> RunStreamAsync(
        string command,
        IEnumerable<string> args,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default,
        bool includeStderr = false,
        IReadOnlyList<int>? okExitCodes = null,
        RunOptions? options = null)
    {
        var opts = (options ?? new RunOptions()) with { CancellationToken = cancellationToken };
        opts.CancellationToken.ThrowIfCancellationRequested();
        var result = await RunAsync(command, args, opts);
        if (okExitCodes is { Count: > 0 } && !okExitCodes.Contains(result.ExitCode))
            throw new AppProcessException(result.Command, result.ExitCode, result.StderrText);

        var text = includeStderr ? result.StdoutText + "\n" + result.StderrText : result.StdoutText;
        foreach (var line in text.Split('\n'))
        {
            var clean = line.TrimEnd('\r');
            if (clean.Length > 0) yield return clean;
        }
    }

    /// <summary>Kills the process and its children (taskkill /T on Windows, negative PGID on Unix).</summary>
    public static void KillTree(Process process)
    {
        if (process.HasExited) return;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var killer = Process.Start(new ProcessStartInfo("taskkill", $"/T /F /PID {process.Id}")
                { UseShellExecute = false, CreateNoWindow = true });
                killer?.WaitForExit(1000);
            }
            else if (NativeKill.TryKillProcessGroup(process.Id))
            {
                return;
            }
            process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) { }
        catch (Win32Exception) { }
    }

    private static async Task<(byte[] Buffer, bool Truncated)> CollectAsync(
        Stream stream, int? maxBytes, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        long total = 0;
        var truncated = false;
        while (true)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken);
            if (read == 0) break;
            if (maxBytes.HasValue)
            {
                var remaining = maxBytes.Value - total;
                if (remaining > 0) buffer.Write(chunk, 0, (int)Math.Min(read, remaining));
                total += read;
                if (total > maxBytes.Value) truncated = true;
            }
            else
            {
                buffer.Write(chunk, 0, read);
                total += read;
            }
        }
        return (buffer.ToArray(), truncated);
    }

    private static (byte[] Buffer, bool Truncated) Cap(byte[] buffer, int? maxBytes)
    {
        if (!maxBytes.HasValue || buffer.Length <= maxBytes.Value) return (buffer, false);
        return (buffer[..maxBytes.Value], true);
    }
}

internal static class NativeKill
{
    [System.Runtime.InteropServices.DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int sig);

    public static bool TryKillProcessGroup(int pid) =>
        !OperatingSystem.IsWindows() && kill(-pid, 9) == 0;
}

/// <summary>Install-once signal subscription registry (upstream process-signal.ts).</summary>
public static class ProcessSignal
{
    private static readonly Dictionary<PosixSignal, HashSet<Action>> Handlers = new();
    private static readonly object Gate = new();

    public static void Install(PosixSignal signal, Action unavailable)
    {
        lock (Gate)
        {
            if (Handlers.ContainsKey(signal)) return;
            var subscribers = new HashSet<Action>();
            Handlers[signal] = subscribers;
            PosixSignalRegistration.Create(signal, _ =>
            {
                if (subscribers.Count == 0) { unavailable(); return; }
                foreach (var sub in subscribers.ToArray()) sub();
            });
        }
    }

    public static Action Subscribe(PosixSignal signal, Action listener)
    {
        lock (Gate)
        {
            if (!Handlers.TryGetValue(signal, out var subscribers))
                return () => { };
            subscribers.Add(listener);
            return () => { lock (Gate) subscribers.Remove(listener); };
        }
    }
}

/// <summary>Tracks pending shutdown work with labels and elapsed time (upstream teardown.ts).</summary>
public static class Teardown
{
    private sealed record Entry(string Label, long Since);
    private static readonly HashSet<Entry> Entries = new();

    public static Action Track(string label)
    {
        var entry = new Entry(label, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        lock (Entries) Entries.Add(entry);
        return () => { lock (Entries) Entries.Remove(entry); };
    }

    public static List<PendingWork> Pending(long? now = null)
    {
        var t = now ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (Entries) return Entries.OrderBy(e => e.Since).Select(e => new PendingWork(e.Label, t - e.Since)).ToList();
    }
}

public sealed record PendingWork(string Label, long Ms);
