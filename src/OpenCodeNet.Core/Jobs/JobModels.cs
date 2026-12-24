using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenCodeNet.Core.Jobs;

/// <summary>对齐 @opencode/schema/job.ts 的 Job.Status。</summary>
public static class JobStatus
{
    public const string Running = "running";
    public const string Completed = "completed";
    public const string Error = "error";
    public const string Cancelled = "cancelled";
}

/// <summary>对齐 @opencode/schema/job.ts 的 Job.Kind。</summary>
public static class JobKind
{
    public const string Shell = "shell";
    public const string Subagent = "subagent";
    public const string Image = "image";
    public const string Video = "video";
    public const string CodeMode = "codemode";
}

/// <summary>对齐 @opencode/schema/job.ts 的 Job.Progress。</summary>
public sealed record JobProgress(
    double? Progress = null,
    double? Total = null,
    string? Message = null,
    string? Phase = null,
    double? EtaSeconds = null,
    IReadOnlyList<string>? Previews = null)
{
    public static bool Equal(JobProgress? a, JobProgress? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;
        if (a.Progress != b.Progress || a.Total != b.Total || a.Message != b.Message ||
            a.Phase != b.Phase || a.EtaSeconds != b.EtaSeconds) return false;
        var pa = a.Previews ?? [];
        var pb = b.Previews ?? [];
        return pa.Count == pb.Count && pa.SequenceEqual(pb);
    }

    public JobProgress Copy() => this with { Previews = Previews is null ? null : [.. Previews] };
}

/// <summary>对齐 @opencode/schema/job.ts 的 Job.Time。</summary>
public sealed record JobTime(long Started, long? Completed = null);

/// <summary>
/// 对齐 @opencode/schema/job.ts 的 Job.Info（tagged union by kind）。
/// 序列化时省略 null 字段，保证与上游 JSON 形状一致。
/// </summary>
public sealed record JobInfo(
    string Kind,
    string Id,
    string SessionID,
    string Status,
    JobTime Time,
    string? Title = null,
    JobProgress? Progress = null,
    string? ShellID = null,
    string? Command = null,
    string? ChildSessionID = null,
    string? Agent = null,
    string? Description = null,
    string? Path = null,
    string? Model = null)
{
    public static JobInfo FromRecovery(
        JobRecovery recovery,
        string id,
        string status,
        string? title,
        long started,
        long? completed,
        JobProgress? progress = null)
    {
        var time = new JobTime(started, completed);
        return recovery.Kind switch
        {
            JobKind.Shell => new JobInfo(JobKind.Shell, id, recovery.SessionID ?? "", status, time, title, progress,
                ShellID: recovery.ShellID, Command: recovery.Command),
            JobKind.Subagent => new JobInfo(JobKind.Subagent, id, recovery.ParentSessionID ?? "", status, time, title, progress,
                ChildSessionID: recovery.ChildSessionID, Agent: recovery.Agent, Description: recovery.Description),
            JobKind.Video => new JobInfo(JobKind.Video, id, recovery.SessionID ?? "", status, time, title, progress,
                Path: recovery.Path),
            JobKind.Image => new JobInfo(JobKind.Image, id, recovery.SessionID ?? "", status, time, title, progress,
                Path: recovery.Path, Model: recovery.Model),
            _ => new JobInfo(JobKind.CodeMode, id, recovery.SessionID ?? "", status, time, title, progress),
        };
    }
}

/// <summary>对齐 packages/core/src/job/recovery.ts 的 Recovery 判别联合。</summary>
public sealed record JobRecovery(
    string Kind,
    string? SessionID = null,
    string? ChildSessionID = null,
    string? ShellID = null,
    string? Command = null,
    string? Path = null,
    string? Model = null,
    string? VideoID = null,
    string? JobID = null,
    string? ParentSessionID = null,
    string? Agent = null,
    string? Description = null,
    long? AfterSeq = null,
    IReadOnlyList<JobRecovery>? Outstanding = null,
    string? Target = null)
{
    public string OwnerSessionID => Kind == JobKind.Subagent ? ParentSessionID ?? SessionID ?? "" : SessionID ?? "";

    public string? DisplayTitle(string? explicitTitle) =>
        explicitTitle ?? Kind switch
        {
            JobKind.Shell => Command,
            JobKind.Subagent => Description,
            JobKind.CodeMode => "Code Mode script",
            _ => Path,
        };

    public static JobRecovery? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var kind = root.TryGetProperty("kind", out var k) ? k.GetString() : null;
            if (kind is not (JobKind.Shell or JobKind.Subagent or JobKind.Image or JobKind.Video or JobKind.CodeMode))
                return null;
            string? Str(string name) => root.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String
                ? p.GetString() : null;
            long? Num(string name) => root.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number
                ? p.GetInt64() : null;
            IReadOnlyList<JobRecovery>? OutstandingList()
            {
                if (!root.TryGetProperty("outstanding", out var arr) || arr.ValueKind != JsonValueKind.Array) return null;
                var list = new List<JobRecovery>();
                foreach (var item in arr.EnumerateArray())
                {
                    var parsed = Parse(item.GetRawText());
                    if (parsed is not null) list.Add(parsed);
                }
                return list;
            }
            return new JobRecovery(
                Kind: kind,
                SessionID: Str("sessionID"),
                ChildSessionID: Str("childSessionID"),
                ShellID: Str("shellID"),
                Command: Str("command"),
                Path: Str("path"),
                Model: Str("model"),
                VideoID: Str("videoID"),
                JobID: Str("jobID"),
                ParentSessionID: Str("parentSessionID"),
                Agent: Str("agent"),
                Description: Str("description"),
                AfterSeq: Num("afterSeq"),
                Outstanding: OutstandingList(),
                Target: root.TryGetProperty("target", out var t) && t.ValueKind != JsonValueKind.Null
                    ? t.GetRawText() : null);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public string ToJson() => JsonSerializer.Serialize(this, JsonOpts);

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}

/// <summary>对齐 packages/core/src/job.ts 的 StartInput。</summary>
public sealed record JobStartInput(
    string Id,
    string Type,
    string? Title = null,
    IReadOnlyDictionary<string, object?>? Metadata = null,
    JobRecovery? Recovery = null,
    string? NotificationID = null,
    bool Background = false,
    bool Held = false,
    Func<CancellationToken, Task<string>>? Run = null,
    Func<CancellationToken, Task>? Cancel = null);

/// <summary>对齐 packages/core/src/job.ts 的 Info（进程内活跃作业信息）。</summary>
public sealed record JobLiveInfo(
    string Id,
    string Type,
    string Status,
    long StartedAt,
    string? Title = null,
    string? Output = null,
    string? Error = null,
    long? CompletedAt = null,
    JobProgress? Progress = null,
    IReadOnlyDictionary<string, object?>? Metadata = null,
    string? NotificationID = null,
    bool Quiet = false);

/// <summary>对齐 packages/core/src/job.ts 的 Background。</summary>
public sealed record JobBackground(
    string Id,
    string NotificationID,
    JobRecovery Recovery,
    string Status,
    string? Output = null,
    string? Error = null);

/// <summary>对齐 packages/core/src/job.ts 的 UnacknowledgedBackground。</summary>
public sealed record JobUnacknowledged(string Id, JobRecovery Recovery);

/// <summary>对齐 packages/core/src/job.ts 的 SubagentOutboxReport。</summary>
public sealed record JobSubagentReport(
    string NotificationID,
    JobRecovery Recovery,
    string Status,
    string? Output = null,
    string? Error = null,
    long? StartedAt = null);

/// <summary>对齐 packages/core/src/job.ts 的 BlockResult。</summary>
public sealed record JobBlockResult(string Type, JobLiveInfo Info);

/// <summary>对齐 packages/core/src/job.ts 的 WaitResult。</summary>
public sealed record JobWaitResult(JobLiveInfo? Info, bool TimedOut);

/// <summary>对齐 packages/core/src/session/background.ts 的 Lookup。</summary>
public interface IJobSessionLookup
{
    string? ParentId(string sessionId);
    string? Agent(string sessionId);
    string? Title(string sessionId);
}

/// <summary>基于 Func 的轻量 Lookup 实现。</summary>
public sealed class FuncJobSessionLookup(
    Func<string, (string? ParentId, string? Agent, string? Title)?> resolve) : IJobSessionLookup
{
    public string? ParentId(string sessionId) => resolve(sessionId)?.ParentId;
    public string? Agent(string sessionId) => resolve(sessionId)?.Agent;
    public string? Title(string sessionId) => resolve(sessionId)?.Title;
}
