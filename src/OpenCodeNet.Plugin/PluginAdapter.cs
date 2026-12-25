using System.Text.Json;

namespace OpenCodeNet.Plugin;

/// <summary>An RPC error returned by the host, carrying a typed discriminator and optional data.</summary>
public sealed class ReturnedRpcError(string type, string message, object? data = null) : Exception(message)
{
    public string Type { get; } = type;
    public new object? Data { get; } = data;
}

/// <summary>
/// Port of packages/plugin/src/promise/adapter.ts: the promise-style plugin adapter semantics
/// (async setup, cleanup tracking, stream subscriptions, RPC error mapping and missing-session detection).
/// </summary>
public static class PluginAdapter
{
    public const string MissingSessionTag = "Session.NotFoundError";

    /// <summary>A promise plugin definition (upstream promise/plugin.ts define).</summary>
    public sealed record PromisePlugin(string Id, Func<PluginContext, Func<Task>?> Setup);

    /// <summary>Adapt a promise-style plugin to the host definition, bridging async setup and cleanup.</summary>
    public static PluginDefinition FromPromise(PromisePlugin plugin) =>
        new(plugin.Id, context =>
        {
            var cleanup = plugin.Setup(context);
            if (cleanup is null) return null;
            return () => cleanup().GetAwaiter().GetResult();
        });

    /// <summary>Match the host's Session.NotFoundError discriminant.</summary>
    public static bool IsMissingSession(object? error)
    {
        if (error is null) return false;
        if (error is JsonElement element)
        {
            if (element.ValueKind != JsonValueKind.Object) return false;
            return element.TryGetProperty("_tag", out var tag) &&
                   tag.ValueKind == JsonValueKind.String &&
                   tag.GetString() == MissingSessionTag &&
                   element.TryGetProperty("sessionID", out var id) &&
                   id.ValueKind == JsonValueKind.String &&
                   !string.IsNullOrEmpty(id.GetString());
        }
        if (error is IReadOnlyDictionary<string, object?> map)
            return string.Equals(map.TryGetValue("_tag", out var tag) ? tag as string : null, MissingSessionTag, StringComparison.Ordinal) &&
                   map.TryGetValue("sessionID", out var id) && id is string s && !string.IsNullOrEmpty(s);
        var type = error.GetType();
        var tagProp = type.GetProperty("_tag");
        var idProp = type.GetProperty("sessionID");
        return string.Equals(tagProp?.GetValue(error) as string, MissingSessionTag, StringComparison.Ordinal) &&
               idProp?.GetValue(error) is string sid && !string.IsNullOrEmpty(sid);
    }

    /// <summary>Construct the host RPC error object (upstream HostRpcCallContext.error).</summary>
    public static object HostRpcError(Func<string, string, object?, object?> factory, string type, string message, object? data = null) =>
        factory(type, message, data)!;

    /// <summary>Default JSON-RPC shaped error object for the host call context.</summary>
    public static Dictionary<string, object?> DefaultRpcError(string type, string message, object? data = null)
    {
        var result = new Dictionary<string, object?> { ["type"] = type, ["message"] = message };
        if (data is not null) result["data"] = data;
        return result;
    }

    /// <summary>
    /// Async iterators own separate scopes, so close them when the plugin unloads (upstream makeStreams).
    /// </summary>
    public sealed class StreamSubscriptions : IDisposable
    {
        private readonly object _gate = new();
        private readonly HashSet<Func<Task>> _closers = [];
        private bool _disposed;

        public IRegistration Add(Func<Task> close)
        {
            lock (_gate)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(StreamSubscriptions));
                _closers.Add(close);
            }
            return new HookRegistration(() =>
            {
                lock (_gate) _closers.Remove(close);
            });
        }

        public async Task CloseAllAsync()
        {
            Func<Task>[] snapshot;
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                snapshot = _closers.ToArray();
                _closers.Clear();
            }
            await Task.WhenAll(snapshot.Select(close => close())).ConfigureAwait(false);
        }

        public void Dispose() => CloseAllAsync().GetAwaiter().GetResult();
    }

    /// <summary>Adapt an async sequence into a subscription tracked by the plugin scope, with abort support.</summary>
    public static async IAsyncEnumerable<T> AdaptStream<T>(
        IAsyncEnumerable<T> source,
        StreamSubscriptions subscriptions,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var close = async () =>
        {
            await linked.CancelAsync().ConfigureAwait(false);
        };
        using var registration = subscriptions.Add(close);
        await foreach (var item in source.WithCancellation(linked.Token).ConfigureAwait(false))
            yield return item;
    }
}
