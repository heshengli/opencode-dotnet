using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace OpenCodeNet.Plugin;

/// <summary>
/// Port of packages/plugin/src/source.ts: source fingerprint caching and watch tracking so unchanged
/// local graphs are not repeatedly evaluated on filesystem notifications.
/// </summary>
public sealed class PluginSources : IDisposable
{
    private readonly Func<string, CancellationToken, Task> _watch;
    private readonly Func<string, Action<string, bool>, CancellationToken, Task<object?>>? _prepare;
    private readonly Dictionary<string, Source> _sources = new(StringComparer.Ordinal);
    private readonly List<Action> _cleanups = [];
    private readonly List<Task> _watching = [];
    private readonly object _gate = new();

    public PluginSources(
        Func<string, CancellationToken, Task> watch,
        Func<string, Action<string, bool>, CancellationToken, Task<object?>>? prepare = null)
    {
        _watch = watch;
        _prepare = prepare;
    }

    public async Task<(string Version, object? Module)> Read(string entrypoint, CancellationToken ct = default)
    {
        await WaitWatching();
        if (_sources.TryGetValue(entrypoint, out var previous) &&
            previous.Files.All(item => item.Value.Digest == Digest(item.Key, item.Value.Directory)))
            return await previous.Loaded;

        var files = new Dictionary<string, (string Digest, bool Directory)>(StringComparer.Ordinal);
        void Track(string file, bool directory = false)
        {
            if (files.ContainsKey(file)) return;
            files[file] = (Digest(file, directory), directory);
            var pending = _watch(file, ct);
            lock (_gate) _watching.Add(pending);
            _ = pending.ContinueWith(t => { lock (_gate) _watching.Remove(pending); }, TaskScheduler.Default);
            _ = pending.ContinueWith(_ => { }, TaskContinuationOptions.OnlyOnFaulted);
        }

        Track(PluginHost.FileUrlToPath(entrypoint));
        object? preparedModule = null;
        string version;
        if (_prepare is not null)
        {
            var prepared = await _prepare(entrypoint, Track, ct);
            preparedModule = prepared;
            version = Digest(PluginHost.FileUrlToPath(entrypoint), false);
        }
        else
        {
            version = Digest(PluginHost.FileUrlToPath(entrypoint), false);
        }

        var loaded = Task.FromResult((version, preparedModule));
        _sources[entrypoint] = new Source(loaded, files);
        await WaitWatching();
        return await loaded;
    }

    public void AddCleanup(Action cleanup)
    {
        lock (_gate) _cleanups.Add(cleanup);
    }

    public void Dispose()
    {
        foreach (var cleanup in _cleanups.ToArray()) cleanup();
        _cleanups.Clear();
        _sources.Clear();
    }

    private async Task WaitWatching()
    {
        Task[] snapshot;
        lock (_gate) snapshot = _watching.ToArray();
        if (snapshot.Length > 0) await Task.WhenAll(snapshot);
    }

    public static string Digest(string file, bool directory)
    {
        try
        {
            var bytes = directory
                ? Encoding.UTF8.GetBytes(JsonSerializer.Serialize(
                    Directory.GetFileSystemEntries(file).OrderBy(x => x, StringComparer.Ordinal).ToArray()))
                : File.ReadAllBytes(file);
            return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        }
        catch
        {
            return "missing";
        }
    }

    private sealed record Source(
        Task<(string Version, object? Module)> Loaded,
        Dictionary<string, (string Digest, bool Directory)> Files);
}

public static class PluginSourceLocator
{
    public static string? LocalSource(string spec, string directory)
    {
        if (spec.StartsWith("file://", StringComparison.Ordinal)) return spec;
        if (spec.StartsWith("./", StringComparison.Ordinal) ||
            spec.StartsWith("../", StringComparison.Ordinal) ||
            Path.IsPathRooted(spec))
            return PluginHost.PathToFileUrl(Path.GetFullPath(Path.Combine(directory, spec)));
        return null;
    }
}
