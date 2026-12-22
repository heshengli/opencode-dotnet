using System.Text.Json;

namespace OpenCodeNet.Core.Loop;

/// <summary>结构化轨迹写入器。用接口隔离，便于测试或换到内存/OTel 实现。</summary>
public interface ITrajectoryRecorder
{
    Task WriteAsync(string type, object payload, CancellationToken cancellationToken = default);
}

/// <summary>把轨迹写成 JSONL，每行一个事件，便于 grep / jq / Python 分析。</summary>
public sealed class JsonlTrajectoryRecorder : ITrajectoryRecorder
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);
    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public JsonlTrajectoryRecorder(string path)
    {
        _path = path;
        var dir = System.IO.Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
    }

    public string Path => _path;

    public async Task WriteAsync(string type, object payload, CancellationToken cancellationToken = default)
    {
        var entry = new
        {
            at = DateTimeOffset.UtcNow,
            type,
            payload,
        };
        var line = JsonSerializer.Serialize(entry, JsonOpts) + "\n";

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await File.AppendAllTextAsync(_path, line, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }
}
