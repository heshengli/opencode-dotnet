using System.Collections.Concurrent;
using System.Diagnostics;

namespace OpenCodeNet.Util;

/// <summary>
/// Typed dependency graph compiler with tags and test replacements (upstream effect/layer-node.ts,
/// effect/app-node.ts, effect-flock.ts). C# has no Effect runtime, so the graph compiles to a
/// deterministic, cycle-checked keyed service registry with async release hooks.
/// </summary>
public static class LayerNode
{
    public const string GlobalTag = "global";
    public const string LocationTag = "location";

    public sealed record Replacement(string TargetKey, object Implementation);

    public sealed class Node
    {
        public string Key { get; }
        public string Tag { get; }
        public IReadOnlyList<string> Deps { get; }
        public Func<IReadOnlyDictionary<string, object?>, object?> Build { get; }
        public Func<object?, Task>? Release { get; }

        public Node(string key, string tag, IReadOnlyList<string> deps,
            Func<IReadOnlyDictionary<string, object?>, object?> build, Func<object?, Task>? release = null)
        {
            Key = key;
            Tag = tag;
            Deps = deps;
            Build = build;
            Release = release;
        }
    }

    public sealed class CompiledGraph : IAsyncDisposable
    {
        private readonly List<Node> _order;
        private readonly Dictionary<string, object?> _services;
        private readonly List<(Func<object?, Task> Release, object? Service)> _releasers;

        internal CompiledGraph(List<Node> order, Dictionary<string, object?> services,
            List<(Func<object?, Task>, object?)> releasers)
        {
            _order = order;
            _services = services;
            _releasers = releasers;
        }

        public IReadOnlyList<string> Order => _order.Select(n => n.Key).ToArray();
        public T Get<T>(string key) => _services.TryGetValue(key, out var value) && value is T typed
            ? typed
            : throw new KeyNotFoundException($"Service '{key}' is not available in the compiled layer graph.");

        public bool TryGet<T>(string key, out T? value)
        {
            if (_services.TryGetValue(key, out var raw) && raw is T typed) { value = typed; return true; }
            value = default;
            return false;
        }

        public async ValueTask DisposeAsync()
        {
            for (var i = _releasers.Count - 1; i >= 0; i--)
            {
                try { await _releasers[i].Release(_releasers[i].Service); }
                catch (Exception) { }
            }
            _services.Clear();
        }
    }

    /// <summary>Creates a global-scope node with a dependency list.</summary>
    public static Node MakeGlobal(string key, IReadOnlyList<string> deps,
        Func<IReadOnlyDictionary<string, object?>, object?> build, Func<object?, Task>? release = null) =>
        new(key, GlobalTag, deps, build, release);

    public static Node MakeLocation(string key, IReadOnlyList<string> deps,
        Func<IReadOnlyDictionary<string, object?>, object?> build, Func<object?, Task>? release = null) =>
        new(key, LocationTag, deps, build, release);

    /// <summary>Compiles nodes in topological order, applying replacements and detecting cycles.</summary>
    public static CompiledGraph Compile(IEnumerable<Node> nodes, IReadOnlyList<Replacement>? replacements = null)
    {
        var replacementsByKey = (replacements ?? []).ToDictionary(r => r.TargetKey, StringComparer.Ordinal);
        var byKey = new Dictionary<string, Node>(StringComparer.Ordinal);
        foreach (var node in nodes)
        {
            if (!byKey.TryAdd(node.Key, node))
                throw new InvalidOperationException($"Duplicate layer node key: '{node.Key}'");
        }
        foreach (var (key, replacement) in replacementsByKey)
        {
            if (!byKey.TryGetValue(key, out var original))
                throw new InvalidOperationException($"Replacement targets unknown layer node: '{key}'");
            var implementation = replacement.Implementation;
            byKey[key] = new Node(key, original.Tag, [], _ => implementation);
        }

        var order = new List<Node>();
        var state = new Dictionary<string, int>(StringComparer.Ordinal); // 0=visiting, 1=done
        void Visit(Node node)
        {
            if (state.TryGetValue(node.Key, out var s))
            {
                if (s == 0) throw new InvalidOperationException($"Cyclic layer dependency involving '{node.Key}'");
                return;
            }
            state[node.Key] = 0;
            foreach (var dep in node.Deps)
                if (byKey.TryGetValue(dep, out var depNode)) Visit(depNode);
            state[node.Key] = 1;
            order.Add(node);
        }
        foreach (var node in byKey.Values) Visit(node);

        var services = new Dictionary<string, object?>(StringComparer.Ordinal);
        var releasers = new List<(Func<object?, Task>, object?)>();
        foreach (var node in order)
        {
            var service = node.Build(services);
            services[node.Key] = service;
            if (node.Release is not null) releasers.Add((node.Release, service));
        }
        return new CompiledGraph(order, services, releasers);
    }
}

/// <summary>Effect-style async mutual exclusion (upstream effect-flock.ts).</summary>
public sealed class AsyncFlock
{
    private readonly SemaphoreSlim _semaphore = new(1, 1);
    public string Key { get; }

    public AsyncFlock(string key) => Key = key;

    public async Task<T> WithLockAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken = default)
    {
        await _semaphore.WaitAsync(cancellationToken);
        try { return await operation(); }
        finally { _semaphore.Release(); }
    }

    public async Task WithLockAsync(Func<Task> operation, CancellationToken cancellationToken = default)
    {
        await _semaphore.WaitAsync(cancellationToken);
        try { await operation(); }
        finally { _semaphore.Release(); }
    }
}

public static class AsyncFlockRegistry
{
    private static readonly ConcurrentDictionary<string, AsyncFlock> Locks = new(StringComparer.Ordinal);
    public static AsyncFlock For(string key) => Locks.GetOrAdd(key, k => new AsyncFlock(k));
}

/// <summary>Process memory/diagnostics snapshot (upstream heap-snapshot.ts, adapted to .NET).</summary>
public static class ProcessDiagnostics
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public sealed record SnapshotResult(string Path, int Pid, long WorkingSetBytes, long PrivateMemoryBytes);

    public static async Task<SnapshotResult> WriteMemorySnapshotAsync(string directory, CancellationToken cancellationToken = default)
    {
        await Gate.WaitAsync(cancellationToken);
        try
        {
            Directory.CreateDirectory(directory);
            var time = DateTimeOffset.UtcNow.ToString("yyyyMMddTHHmmssfffZ");
            var file = Path.Combine(directory, $"heap-{Environment.ProcessId}-{time}.diag");
            var process = Process.GetCurrentProcess();
            var result = new SnapshotResult(file, process.Id, process.WorkingSet64, process.PrivateMemorySize64);
            // On .NET, capturing a full heap dump requires the external `dotnet-dump` tool; we write the
            // owner-only metadata marker here so the file/pid/memory contract holds without a native profiler.
            await File.WriteAllTextAsync(file,
                $"pid={result.Pid}\nworkingSet={result.WorkingSetBytes}\nprivateMemory={result.PrivateMemoryBytes}\n" +
                $"capturedAt={DateTimeOffset.UtcNow:O}\n", cancellationToken);
            if (!OperatingSystem.IsWindows())
            {
                try { File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
                catch (PlatformNotSupportedException) { }
            }
            return result;
        }
        finally { Gate.Release(); }
    }
}
