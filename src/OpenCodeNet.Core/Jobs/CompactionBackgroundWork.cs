using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OpenCodeNet.Core.Jobs;

/// <summary>
/// 对齐 origin/dev packages/core/src/session/compaction-background.ts 与 subagent-completion.ts：
/// 在写入 checkpoint 时收集会话自身的后台作业，并在 compaction 消息中渲染 &lt;background-work&gt; 块。
/// </summary>
public static partial class CompactionBackgroundWork
{
    public const int Max = 20;
    public const int MaxCommandChars = 200;
    public const string Note =
        "<background-work> lists this session's background jobs that were running when this checkpoint was written; each sends a <background-result> when it finishes.";

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    public static string Clean(string value) => WhitespaceRegex().Replace(value, " ").Trim();

    public static string Truncate(string value, int max)
    {
        // 按 Unicode 码点切分，避免拆开代理对。
        var runes = value.EnumerateRunes().Select(r => r.ToString()).ToArray();
        if (runes.Length <= max) return value;
        return string.Concat(runes.Take(Math.Max(0, max - 1))) + "…";
    }

    /// <summary>对齐 collect：仅本会话的 runningBackground 项，shell 命令清理并截断。</summary>
    public static IReadOnlyList<JobRecovery> Collect(JobService jobs, string sessionId)
    {
        var items = new List<JobRecovery>();
        foreach (var recovery in jobs.RunningBackground())
        {
            if (recovery.Kind == JobKind.Subagent || recovery.SessionID != sessionId) continue;
            items.Add(recovery.Kind == JobKind.Shell
                ? recovery with { Command = Truncate(Clean(recovery.Command ?? ""), MaxCommandChars) }
                : recovery);
            if (items.Count >= Max) break;
        }
        return items;
    }

    public static string Line(JobRecovery item, string owner)
    {
        var location = item.Kind == JobKind.Subagent ? "" :
            item.SessionID is not null && item.SessionID != owner ? $", in {item.SessionID}" : "";
        return item.Kind switch
        {
            JobKind.CodeMode => $"- Code Mode script ({item.JobID}{location})",
            JobKind.Shell => $"- shell ({item.ShellID}{location}): {Clean(item.Command ?? "")}",
            JobKind.Image => $"- image ({item.Model}{location}): {item.Path}",
            JobKind.Video => $"- video ({item.Path}{location})",
            _ => $"- subagent ({item.Agent}, sessionID: {item.ChildSessionID}): {Clean(item.Description ?? "")}",
        };
    }

    public static string Format(string? backgroundJson)
    {
        if (string.IsNullOrWhiteSpace(backgroundJson)) return "";
        IReadOnlyList<JobRecovery> items;
        try
        {
            items = JsonSerializer.Deserialize<List<JobRecovery>>(backgroundJson,
                new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? [];
        }
        catch (JsonException) { return ""; }
        if (items.Count == 0) return "";
        var sb = new StringBuilder("<background-work>");
        foreach (var item in items)
            sb.Append('\n').Append(Line(item, item.OwnerSessionID));
        sb.Append("\n</background-work>");
        return sb.ToString();
    }

    public static string Format(IReadOnlyList<JobRecovery> items) =>
        items.Count == 0 ? "" :
        "<background-work>\n" + string.Join("\n", items.Select(i => Line(i, i.OwnerSessionID))) + "\n</background-work>";
}

/// <summary>
/// 对齐 compaction_jobs：把上下文压缩作为可恢复的后台作业登记在 JobService，
/// 使重启后可发现未完成的压缩任务，并在 checkpoint 期间保持后台作业可见性。
/// </summary>
public sealed class CompactionJobRunner(JobService jobs)
{
    public const string IdPrefix = "compaction:";

    public static string JobId(string sessionId) => IdPrefix + sessionId;

    public JobLiveInfo Enqueue(string sessionId, Func<CancellationToken, Task<string>> summarize, CancellationToken ct = default)
    {
        var id = JobId(sessionId);
        var recovery = new JobRecovery(JobKind.CodeMode, SessionID: sessionId, JobID: id);
        var existing = jobs.Get(id);
        if (existing?.Status == JobStatus.Running) return existing;
        return jobs.Start(new JobStartInput(
            Id: id,
            Type: "compaction",
            Title: "Context compaction",
            Recovery: recovery,
            Background: true,
            Run: summarize));
    }

    public async Task<JobWaitResult> WaitAsync(string sessionId, int? timeoutMs = null, CancellationToken ct = default) =>
        await jobs.WaitAsync(JobId(sessionId), timeoutMs, ct);

    public IReadOnlyList<JobBackground> Pending() =>
        jobs.PendingBackground().Where(j => j.Id.StartsWith(IdPrefix, StringComparison.Ordinal)).ToList();

    public IReadOnlyList<JobRecovery> CollectBackgroundWork(string sessionId) =>
        CompactionBackgroundWork.Collect(jobs, sessionId);
}
