namespace OpenCodeNet.Plugin;

/// <summary>
/// Port of Effect Scope / fromPromise registration semantics: hook dispatch, transform registration,
/// cleanup tracking and reverse-order disposal on plugin unload.
/// </summary>
public sealed class PluginScope : IDisposable
{
    private readonly object _gate = new();
    private readonly List<TrackedDisposer> _disposers = [];
    private readonly Dictionary<HookKey, List<HookEntry>> _hooks = [];
    private bool _disposed;

    public IRegistration Track(Action dispose)
    {
        var entry = new TrackedDisposer(dispose);
        lock (_gate)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(PluginScope));
            _disposers.Add(entry);
        }
        return new HookRegistration(() =>
        {
            lock (_gate) _disposers.Remove(entry);
        });
    }

    public IRegistration Register(string name, Func<object?, object?> handler) =>
        Register(new HookKey(name), handler);

    public IRegistration Register(HookKey key, Func<object?, object?> handler)
    {
        var hookEntry = new HookEntry(handler);
        lock (_gate)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(PluginScope));
            if (!_hooks.TryGetValue(key, out var list))
                _hooks[key] = list = [];
            list.Add(hookEntry);
        }
        var tracked = Track(() =>
        {
            lock (_gate)
            {
                if (_hooks.TryGetValue(key, out var list)) list.Remove(hookEntry);
            }
        });
        return new HookRegistration(() =>
        {
            tracked.Dispose();
            lock (_gate)
            {
                if (_hooks.TryGetValue(key, out var list)) list.Remove(hookEntry);
            }
        });
    }

    public IReadOnlyList<object?> Run(HookKey key, object? input = null)
    {
        HookEntry[] snapshot;
        lock (_gate)
        {
            if (!_hooks.TryGetValue(key, out var list)) return Array.Empty<object?>();
            snapshot = list.ToArray();
        }
        var results = new List<object?>(snapshot.Length);
        foreach (var entry in snapshot) results.Add(entry.Handler(input));
        return results;
    }

    public IReadOnlyList<object?> Run(string name, object? input = null) =>
        Run(new HookKey(name), input);

    public void Dispose()
    {
        TrackedDisposer[] snapshot;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            snapshot = _disposers.ToArray();
            _disposers.Clear();
            _hooks.Clear();
        }
        for (var i = snapshot.Length - 1; i >= 0; i--)
            snapshot[i].Action();
    }

    private sealed class TrackedDisposer(Action action)
    {
        public Action Action { get; } = action;
    }

    private sealed record HookEntry(Func<object?, object?> Handler);
}

/// <summary>
/// Loads a promise-style or effect-style plugin definition into the host-owned context scope.
/// </summary>
public static class PluginHostRuntime
{
    public static PluginDefinition Load(PluginDefinition definition, Func<PluginContext> contextFactory)
    {
        var context = contextFactory();
        var scope = context.Scope;
        try
        {
            var cleanup = definition.Setup?.Invoke(context);
            if (cleanup is not null) scope.Track(cleanup);
            definition.Effect?.Invoke(context);
            return definition;
        }
        catch
        {
            scope.Dispose();
            throw;
        }
    }
}
