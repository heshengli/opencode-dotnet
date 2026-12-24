using System.Collections.Concurrent;
using OpenCodeNet.Core.Tools;

namespace OpenCodeNet.Core.Media;

/// <summary>后台媒体生成任务记录（对齐 origin/dev Job.Info 与完成通知）。</summary>
public sealed record MediaJobRecord(
    string Id,
    string Type,
    string Title,
    string State,
    string Path,
    string Model,
    string? Output = null,
    string? Error = null,
    long StartedAt = 0,
    long? FinishedAt = null)
{
    public string? Notice => State == "running" ? null : MediaModel.Notice(
        Type switch { "generate_image" => "image", "generate_video" => "video", "subagent" => "subagent", _ => "background" },
        Id, State,
        State == "completed" ? Output ?? "" : State == "error" ? Error ?? $"Background job failed for {Path}." : $"Background job for {Path} was cancelled.");
}

/// <summary>
/// 后台媒体 Job 注册表：对齐 origin/dev Job.start / jobs.wait / notifyWhenDone。
/// 工具快速返回 job id，实际生成与落盘在后台进行；可用 WaitAsync 等待完成，
/// 或与 BackgroundWorkRegistry 联动以支持 cancel 工具中断。
/// </summary>
public sealed class MediaJobRegistry
{
    private readonly ConcurrentDictionary<string, Entry> _jobs = new(StringComparer.Ordinal);
    private readonly BackgroundWorkRegistry? _cancelRegistry;

    public MediaJobRegistry(BackgroundWorkRegistry? cancelRegistry = null) => _cancelRegistry = cancelRegistry;

    private sealed class Entry
    {
        public required MediaJobRecord Record;
        public required CancellationTokenSource Cts;
        public required TaskCompletionSource<MediaJobRecord> Done;
    }

    public string Start(
        string id,
        string type,
        string title,
        string path,
        string model,
        Func<CancellationToken, Task<string>> run)
    {
        var cts = new CancellationTokenSource();
        var entry = new Entry
        {
            Record = new MediaJobRecord(id, type, title, "running", path, model, StartedAt: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
            Cts = cts,
            Done = new TaskCompletionSource<MediaJobRecord>(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        _jobs[id] = entry;
        _cancelRegistry?.Register(id, cts);
        _ = Task.Run(async () =>
        {
            try
            {
                var output = await run(cts.Token).ConfigureAwait(false);
                Complete(id, output, null, "completed");
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                Complete(id, null, null, "cancelled");
            }
            catch (Exception ex)
            {
                Complete(id, null, ex.Message, "error");
            }
        }, CancellationToken.None);
        return id;
    }

    private void Complete(string id, string? output, string? error, string state)
    {
        if (!_jobs.TryGetValue(id, out var entry)) return;
        var rec = entry.Record with { State = state, Output = output, Error = error, FinishedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
        entry.Record = rec;
        entry.Done.TrySetResult(rec);
    }

    public MediaJobRecord? Get(string id) => _jobs.TryGetValue(id, out var e) ? e.Record : null;

    public IReadOnlyList<MediaJobRecord> List() =>
        _jobs.Values.Select(e => e.Record).OrderByDescending(r => r.StartedAt).ToArray();

    public Task<MediaJobRecord> WaitAsync(string id, CancellationToken cancellationToken = default)
    {
        if (!_jobs.TryGetValue(id, out var entry))
            throw new KeyNotFoundException($"Unknown media job: {id}");
        return entry.Done.Task.WaitAsync(cancellationToken);
    }

    public bool Cancel(string id)
    {
        if (!_jobs.TryGetValue(id, out var entry)) return false;
        try { entry.Cts.Cancel(); } catch { }
        return true;
    }
}
