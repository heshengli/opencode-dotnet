using System.Collections.Concurrent;
using OpenCodeNet.Persistence;

namespace OpenCodeNet.Core.Jobs;

/// <summary>
/// 对齐 OpenCode origin/dev packages/core/src/job.ts + job/list.ts + session/background.ts：
/// 进程内活跃作业注册表 + SQLite `job` 表持久恢复，覆盖 start/settle/block/background/cancel/
/// rehydrate/consume/hold/subagent-report 全状态机。
/// </summary>
public sealed class JobService : IDisposable
{
    private const int CompletedLimit = 25;
    private readonly object _gate = new();
    private readonly StructuredDatabase _db;
    private readonly Dictionary<string, ActiveJob> _jobs = new(StringComparer.Ordinal);
    private readonly List<Action<JobInfo>> _settledListeners = [];
    private readonly Action<JobInfo>? _onUpdated;
    private int _generations;
    private bool _teardown;

    /// <param name="onUpdated">发布 experimental.job.updated 事件的回调。</param>
    public JobService(StructuredDatabase db, Action<JobInfo>? onUpdated = null)
    {
        _db = db;
        _onUpdated = onUpdated;
    }

    private sealed class ActiveJob
    {
        public required JobLiveInfo Info;
        public required TaskCompletionSource<JobLiveInfo> Done;
        public required TaskCompletionSource<JobLiveInfo> Backgrounded;
        public required TaskCompletionSource<bool> Acknowledged;
        public TaskCompletionSource<bool>? Held;
        public required int Generation;
        public Dictionary<string, int> BlockingSessions = new(StringComparer.Ordinal);
        public bool IsBackgrounded;
        public bool Settling;
        public bool Consumed;
        public bool Reported;
        public bool CancelledByCaller;
        public JobRecovery? Recovery;
        public Func<CancellationToken, Task>? Cancel;
        public CancellationTokenSource Cts = new();
        public Task? Work;
    }

    private static TaskCompletionSource<T> NewTcs<T>() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private static string NewNotificationId() => "msg_" + Guid.NewGuid().ToString("N");

    private void PublishUpdate(JobLiveInfo info, JobRecovery? recovery)
    {
        if (_onUpdated is null || recovery is null) return;
        try
        {
            _onUpdated(ToListing(info, recovery));
        }
        catch { /* 事件订阅者异常不应影响作业状态机 */ }
    }

    private static JobInfo ToListing(JobLiveInfo info, JobRecovery recovery) =>
        JobInfo.FromRecovery(recovery, info.Id, info.Status, info.Title,
            info.StartedAt, info.CompletedAt, info.Progress);

    private static JobLiveInfo Clone(JobLiveInfo info) => info with
    {
        Progress = info.Progress?.Copy(),
        Metadata = info.Metadata is null ? null : new Dictionary<string, object?>(info.Metadata),
    };

    private static string? RecoveryTitle(ActiveJob job, JobRecovery recovery) =>
        job.Info.Title ?? recovery.DisplayTitle(null);

    private void PersistBackground(ActiveJob job)
    {
        if (job.Recovery is null || job.Info.NotificationID is null) return;
        var now = Now();
        _db.UpsertJob(new JobRecord(
            NotificationId: job.Info.NotificationID,
            Id: job.Info.Id,
            SessionId: job.Recovery.OwnerSessionID,
            ChildSessionId: job.Recovery.Kind == JobKind.Subagent ? job.Recovery.ChildSessionID : null,
            Kind: job.Recovery.Kind,
            Title: RecoveryTitle(job, job.Recovery),
            Status: job.Info.Status,
            Output: job.Info.Output,
            Error: job.Info.Error,
            Recovery: job.Recovery.ToJson(),
            TimeCreated: job.Info.StartedAt,
            TimeUpdated: now));
    }

    private void ConsumeLocked(string id, int generation)
    {
        if (!_jobs.TryGetValue(id, out var job) || job.Generation != generation ||
            job.Info.Status == JobStatus.Running || job.Consumed) return;
        job.Consumed = true;
        var consumed = _jobs.Values.Where(j => j.Consumed && j.Info.NotificationID is null).ToList();
        foreach (var old in consumed.Take(Math.Max(0, consumed.Count - CompletedLimit)))
            _jobs.Remove(old.Info.Id);
    }

    private static bool MatchesSession(ActiveJob job, string sessionId)
    {
        if (job.Info.Metadata is not null &&
            job.Info.Metadata.TryGetValue("sessionID", out var meta) && Equals(meta, sessionId)) return true;
        if (job.BlockingSessions.ContainsKey(sessionId)) return true;
        if (job.Recovery is null) return false;
        return job.Recovery.Kind == JobKind.Subagent
            ? job.Recovery.ParentSessionID == sessionId || job.Recovery.ChildSessionID == sessionId
            : job.Recovery.SessionID == sessionId;
    }

    /// <summary>启动作业；同 ID 已有运行且未 settling 的作业则复用（对齐 create 的幂等语义）。</summary>
    public JobLiveInfo Start(JobStartInput input)
    {
        ActiveJob? launched = null;
        JobLiveInfo snapshot;
        lock (_gate)
        {
            if (_jobs.TryGetValue(input.Id, out var existing) &&
                existing.Info.Status == JobStatus.Running && !existing.Settling)
                return Clone(existing.Info);

            var notificationId = input.NotificationID ??
                (input.Background && input.Recovery is not null ? NewNotificationId() : null);
            var job = new ActiveJob
            {
                Info = new JobLiveInfo(input.Id, input.Type, JobStatus.Running, Now(), input.Title,
                    Metadata: input.Metadata, NotificationID: notificationId),
                Done = NewTcs<JobLiveInfo>(),
                Backgrounded = NewTcs<JobLiveInfo>(),
                Acknowledged = NewTcs<bool>(),
                Held = input.Held ? NewTcs<bool>() : null,
                Generation = ++_generations,
                IsBackgrounded = input.Background,
                Recovery = input.Recovery,
                Cancel = input.Cancel,
            };
            _jobs[input.Id] = job;
            // 后台作业在运行前先落库，避免任何 drain 观察到未标记窗口。
            if (job.IsBackgrounded) PersistBackground(job);
            snapshot = Clone(job.Info);
            launched = job;
        }
        if (launched is not null)
        {
            PublishUpdate(snapshot, launched.Recovery);
            if (input.Run is not null)
                launched.Work = Task.Run(async () =>
                {
                    string? output = null;
                    Exception? failure = null;
                    try { output = await input.Run(launched.Cts.Token); }
                    catch (OperationCanceledException) { failure = new OperationCanceledException(); }
                    catch (Exception ex) { failure = ex; }
                    await SettleAsync(launched, output, failure);
                });
        }
        return snapshot;
    }

    /// <summary>从库中恢复一条持久后台作业到活跃注册表（不重写库，对齐 rehydrate）。</summary>
    public JobLiveInfo Rehydrate(JobStartInput input)
    {
        var row = _db.GetJob(input.NotificationID ?? "");
        var startedAt = row?.TimeCreated ?? Now();
        ActiveJob? launched = null;
        JobLiveInfo snapshot;
        lock (_gate)
        {
            if (_jobs.TryGetValue(input.Id, out var existing) &&
                existing.Info.Status == JobStatus.Running && !existing.Settling)
                return Clone(existing.Info);
            var job = new ActiveJob
            {
                Info = new JobLiveInfo(input.Id, input.Type, JobStatus.Running, startedAt, input.Title,
                    Metadata: input.Metadata, NotificationID: input.NotificationID),
                Done = NewTcs<JobLiveInfo>(),
                Backgrounded = NewTcs<JobLiveInfo>(),
                Acknowledged = NewTcs<bool>(),
                Held = input.Held ? NewTcs<bool>() : null,
                Generation = ++_generations,
                IsBackgrounded = true,
                Recovery = input.Recovery ?? JobRecovery.Parse(row?.Recovery),
                Cancel = input.Cancel,
            };
            _jobs[input.Id] = job;
            snapshot = Clone(job.Info);
            launched = job;
        }
        if (launched is not null)
        {
            PublishUpdate(snapshot, launched.Recovery);
            if (input.Run is not null)
                launched.Work = Task.Run(async () =>
                {
                    string? output = null;
                    Exception? failure = null;
                    try { output = await input.Run(launched.Cts.Token); }
                    catch (OperationCanceledException) { failure = new OperationCanceledException(); }
                    catch (Exception ex) { failure = ex; }
                    await SettleAsync(launched, output, failure);
                });
        }
        return snapshot;
    }

    private async Task SettleAsync(ActiveJob active, string? output, Exception? failure)
    {
        // held 作业的成功运行会跨空闲轮次保持打开，等待 hold 释放后才能结算。
        if (failure is null)
        {
            TaskCompletionSource<bool>? held;
            lock (_gate)
                held = _jobs.TryGetValue(active.Info.Id, out var j) && j.Generation == active.Generation
                    ? j.Held : active.Held;
            if (held is not null) await held.Task;
        }

        var completedAt = Now();
        var status = failure is null ? JobStatus.Completed
            : failure is OperationCanceledException ? JobStatus.Cancelled : JobStatus.Error;
        var error = failure is null ? null : failure is OperationCanceledException ? null : failure.Message;

        JobLiveInfo? result = null;
        JobRecovery? recovery;
        lock (_gate)
        {
            if (_teardown && status == JobStatus.Cancelled)
                return;
            var current = _jobs.TryGetValue(active.Info.Id, out var j) && j.Generation == active.Generation ? j : null;
            var target = current ?? active;
            recovery = target.Recovery;
            if (current is not null && current.Info.Status != JobStatus.Running)
            {
                result = Clone(current.Info);
            }
            else
            {
                var next = target.Info with
                {
                    Status = status,
                    CompletedAt = completedAt,
                    Output = output ?? target.Info.Output,
                    Error = error ?? target.Info.Error,
                };
                target.Info = next;
                target.BlockingSessions.Clear();
                result = Clone(next);
                if (current is not null && current.Consumed)
                {
                    _jobs.Remove(target.Info.Id);
                }
                else if (status != JobStatus.Cancelled && !target.Settling && !target.Consumed)
                {
                    PersistBackground(target);
                }
            }
            active.Done.TrySetResult(result);
        }
        if (result is not null)
        {
            PublishUpdate(result, recovery);
            NotifySettledListeners(result, recovery);
        }
    }

    public JobLiveInfo? Get(string id)
    {
        lock (_gate)
            return _jobs.TryGetValue(id, out var job) ? Clone(job.Info) : null;
    }

    public JobLiveInfo? Progress(string id, JobProgress progress)
    {
        var clean = progress.Copy();
        JobLiveInfo? result = null;
        JobRecovery? recovery = null;
        var changed = false;
        lock (_gate)
        {
            if (_jobs.TryGetValue(id, out var job) && job.Info.Status == JobStatus.Running &&
                !JobProgress.Equal(job.Info.Progress, clean))
            {
                job.Info = job.Info with { Progress = clean };
                result = Clone(job.Info);
                recovery = job.Recovery;
                changed = true;
            }
        }
        if (changed) PublishUpdate(result!, recovery);
        return result;
    }

    public async Task<JobWaitResult> WaitAsync(string id, int? timeoutMs = null, CancellationToken ct = default)
    {
        ActiveJob? job;
        lock (_gate) _jobs.TryGetValue(id, out job);
        if (job is null) return new JobWaitResult(null, false);
        JobLiveInfo? info;
        if (job.Info.Status != JobStatus.Running)
        {
            lock (_gate) info = Clone(job.Info);
        }
        else if (timeoutMs is null)
        {
            info = await job.Done.Task.WaitAsync(ct);
        }
        else if (timeoutMs <= 0)
        {
            lock (_gate) info = Clone(job.Info);
            return new JobWaitResult(info, true);
        }
        else
        {
            try { info = await job.Done.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs.Value), ct); }
            catch (TimeoutException)
            {
                lock (_gate) info = Clone(job.Info);
                return new JobWaitResult(info, true);
            }
        }
        if (info is not null && (info.Status == JobStatus.Running || job.Recovery is not null))
        {
            lock (_gate) ConsumeLocked(id, job.Generation);
        }
        return new JobWaitResult(info?.Quiet == true ? null : info, false);
    }

    /// <summary>阻塞等待作业结束或转入后台（对齐 block）。</summary>
    public async Task<JobBlockResult?> BlockAsync(string id, string sessionId, CancellationToken ct = default)
    {
        ActiveJob? job;
        lock (_gate)
        {
            if (!_jobs.TryGetValue(id, out job)) return null;
            if (job.Info.Status != JobStatus.Running)
            {
                var info = Clone(job.Info);
                ConsumeLocked(id, job.Generation);
                return new JobBlockResult("finished", info);
            }
            if (job.IsBackgrounded)
                return new JobBlockResult("backgrounded", Clone(job.Info));
            job.BlockingSessions[sessionId] = job.BlockingSessions.GetValueOrDefault(sessionId) + 1;
        }
        try
        {
            var doneTask = job.Done.Task.ContinueWith(t => new JobBlockResult("finished", t.Result), ct);
            var bgTask = job.Backgrounded.Task.ContinueWith(t => new JobBlockResult("backgrounded", t.Result), ct);
            var winner = await Task.WhenAny(doneTask, bgTask);
            var result = await winner;
            if (result.Type == "finished")
            {
                lock (_gate) ConsumeLocked(id, job.Generation);
            }
            return result;
        }
        finally
        {
            lock (_gate)
            {
                if (_jobs.TryGetValue(id, out var cur) && cur.Generation == job.Generation &&
                    cur.Info.Status == JobStatus.Running && !cur.IsBackgrounded)
                {
                    var count = cur.BlockingSessions.GetValueOrDefault(sessionId);
                    if (count <= 1) cur.BlockingSessions.Remove(sessionId);
                    else cur.BlockingSessions[sessionId] = count - 1;
                }
            }
        }
    }

    private ActiveJob? MarkBackgroundLocked(ActiveJob job)
    {
        if (job.IsBackgrounded) return null;
        job.IsBackgrounded = true;
        job.BlockingSessions.Clear();
        if (job.Recovery is not null && job.Info.NotificationID is null)
            job.Info = job.Info with { NotificationID = NewNotificationId() };
        // 先写库保证无未标记窗口。
        PersistBackground(job);
        return job;
    }

    public JobLiveInfo? Background(string id)
    {
        JobLiveInfo? info = null;
        JobRecovery? recovery = null;
        ActiveJob? bg = null;
        lock (_gate)
        {
            if (!_jobs.TryGetValue(id, out var job) ||
                (job.Info.Status != JobStatus.Running && job.Recovery is null)) return null;
            if (!job.IsBackgrounded)
            {
                MarkBackgroundLocked(job);
                bg = job;
            }
            info = Clone(job.Info);
            recovery = job.Recovery;
        }
        if (bg is not null)
        {
            bg.Backgrounded.TrySetResult(info!);
            PublishUpdate(info!, recovery);
        }
        return info;
    }

    public IReadOnlyList<JobLiveInfo> BackgroundAll(string sessionId, string? type = null)
    {
        var moved = new List<(JobLiveInfo Info, JobRecovery? Recovery)>();
        lock (_gate)
        {
            foreach (var (id, job) in _jobs.ToList())
            {
                if (job.Info.Status != JobStatus.Running || job.IsBackgrounded) continue;
                if (type is not null && job.Info.Type != type) continue;
                if (!job.BlockingSessions.ContainsKey(sessionId)) continue;
                MarkBackgroundLocked(job);
                job.Backgrounded.TrySetResult(Clone(job.Info));
                moved.Add((Clone(job.Info), job.Recovery));
            }
        }
        foreach (var (info, recovery) in moved) PublishUpdate(info, recovery);
        return moved.Select(m => m.Info).ToList();
    }

    private JobLiveInfo? CancelInternal(string id, string mode)
    {
        var quiet = mode == "quiet";
        JobLiveInfo? result = null;
        JobRecovery? recovery = null;
        ActiveJob? active = null;
        lock (_gate)
        {
            if (!_jobs.TryGetValue(id, out var job)) return null;
            if (job.Info.Status != JobStatus.Running) return Clone(job.Info);
            if (quiet && job.Settling) return Clone(job.Info);
            var next = job.Info with
            {
                Status = JobStatus.Cancelled,
                CompletedAt = Now(),
                Quiet = quiet,
            };
            if (quiet && job.Info.NotificationID is not null) DeleteBackgroundRow(job.Info.NotificationID);
            job.Info = next;
            if (mode == "caller" && !job.Settling) PersistBackground(job);
            job.BlockingSessions.Clear();
            job.CancelledByCaller = mode != "teardown";
            active = job;
            recovery = job.Recovery;
            result = Clone(next);
            job.Done.TrySetResult(result);
            ConsumeLocked(id, job.Generation);
            job.Acknowledged.TrySetResult(true);
            job.Held?.TrySetResult(true);
            if (quiet) _jobs.Remove(id);
        }
        PublishUpdate(result!, recovery);
        try { active?.Cancel?.Invoke(active.Cts.Token).GetAwaiter().GetResult(); } catch { /* hook 失败不阻断结算 */ }
        active?.Cts.Cancel();
        if (active is not null && (mode == "quiet" || mode == "teardown"))
            NotifySettledListeners(result!, recovery);
        return result;
    }

    public JobLiveInfo? Cancel(string id, bool quiet = false) => CancelInternal(id, quiet ? "quiet" : "caller");

    public IReadOnlyList<JobLiveInfo> CancelSession(string sessionId, bool quiet = false)
    {
        List<string> ids;
        lock (_gate)
            ids = _jobs.Values.Where(j => j.Info.Status == JobStatus.Running && MatchesSession(j, sessionId))
                .Select(j => j.Info.Id).ToList();
        var results = ids.Select(id => CancelInternal(id, quiet ? "quiet" : "teardown"))
            .Where(r => r is not null).Select(r => r!).ToList();
        _db.DeleteJobsBySession(sessionId);
        lock (_gate)
        {
            foreach (var id in _jobs.Keys.Where(id => _jobs[id] is not null && MatchesSession(_jobs[id], sessionId)).ToList())
                _jobs.Remove(id);
        }
        return results;
    }

    public Action OnSettled(Action<JobInfo> listener)
    {
        lock (_gate) _settledListeners.Add(listener);
        return () => { lock (_gate) _settledListeners.Remove(listener); };
    }

    private void NotifySettledListeners(JobLiveInfo info, JobRecovery? recovery)
    {
        if (recovery is null) return;
        var listed = ToListing(Clone(info), recovery);
        Action<JobInfo>[] listeners;
        lock (_gate) listeners = [.. _settledListeners];
        foreach (var listener in listeners)
        {
            try { listener(listed); }
            catch { /* 忽略监听器异常 */ }
        }
    }

    public IReadOnlyList<JobBackground> PendingBackground()
    {
        var result = new List<JobBackground>();
        foreach (var row in _db.ListJobs())
        {
            var recovery = JobRecovery.Parse(row.Recovery);
            if (recovery is null) continue;
            result.Add(new JobBackground(row.Id, row.NotificationId, recovery, row.Status, row.Output, row.Error));
        }
        return result;
    }

    public IReadOnlyList<JobRecovery> RunningBackground()
    {
        lock (_gate)
            return _jobs.Values.Where(j => j.IsBackgrounded && j.Info.Status == JobStatus.Running &&
                !j.Settling && !j.Consumed && j.Recovery is not null)
                .Select(j => j.Recovery!).ToList();
    }

    public IReadOnlyList<JobUnacknowledged> UnacknowledgedBackground()
    {
        lock (_gate)
            return _jobs.Values.Where(j => j.IsBackgrounded && !j.Consumed && j.Recovery is not null)
                .Select(j => new JobUnacknowledged(j.Info.Id, j.Recovery!)).ToList();
    }

    /// <summary>对齐 JobList.read：库表按 time_created/notification_id 排序，同代取 live 状态，并补未入库的活条目。</summary>
    public IReadOnlyList<JobInfo> BackgroundJobs()
    {
        var rows = _db.ListJobs();
        var items = new List<JobInfo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        ActiveJob[] active;
        lock (_gate) active = [.. _jobs.Values];
        var byId = active.ToDictionary(j => j.Info.Id, StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var recovery = JobRecovery.Parse(row.Recovery);
            if (recovery is null) continue;
            seen.Add(row.NotificationId);
            var live = byId.GetValueOrDefault(row.Id);
            var sameGeneration = live?.Info.NotificationID == row.NotificationId;
            var status = sameGeneration ? live!.Info.Status : row.Status;
            var completed = sameGeneration ? live!.Info.CompletedAt
                : row.Status != JobStatus.Running ? row.TimeUpdated : null;
            items.Add(JobInfo.FromRecovery(recovery, row.Id, status,
                sameGeneration ? live!.Info.Title ?? row.Title : row.Title,
                row.TimeCreated, completed, sameGeneration ? live!.Info.Progress : null));
        }
        foreach (var live in active)
        {
            if (live.Consumed || live.Settling || !live.IsBackgrounded || live.Recovery is null) continue;
            if (live.Info.NotificationID is not null && seen.Contains(live.Info.NotificationID)) continue;
            items.Add(ToListing(live.Info, live.Recovery));
        }
        return items;
    }

    /// <summary>对齐 SessionBackground.list：按 session / kind / status / 后代会话过滤。</summary>
    public IReadOnlyList<JobInfo> List(
        string? sessionID = null,
        string? kind = null,
        string? status = null,
        bool descendants = false,
        IJobSessionLookup? lookup = null)
    {
        var items = BackgroundJobs().Where(item =>
            (kind is null || item.Kind == kind) &&
            (status is null || item.Status == status)).ToList();
        if (sessionID is null) return items;
        if (!descendants) return items.Where(i => i.SessionID == sessionID).ToList();
        return items.Where(i => Descends(lookup, i.SessionID, sessionID)).ToList();
    }

    /// <summary>对齐 SessionBackground.outstanding：会话及其后代仍在运行的后台作业。</summary>
    public IReadOnlyList<JobRecovery> Outstanding(
        IJobSessionLookup lookup,
        string sessionID,
        IReadOnlySet<string>? active = null)
    {
        var items = RunningBackground()
            .Where(r => Descends(lookup, r.OwnerSessionID, sessionID)).ToList();
        if (active is null || active.Count == 0) return items;
        var children = new HashSet<string>(items.Where(i => i.Kind == JobKind.Subagent)
            .Select(i => i.ChildSessionID!).Where(id => id is not null), StringComparer.Ordinal);
        foreach (var activeId in active)
        {
            if (activeId == sessionID || children.Contains(activeId)) continue;
            var tracked = Get(activeId);
            if (tracked?.Status == JobStatus.Cancelled) continue;
            if (!Descends(lookup, activeId, sessionID)) continue;
            var parentId = lookup.ParentId(activeId);
            if (parentId is null) continue;
            items.Add(new JobRecovery(JobKind.Subagent, ParentSessionID: parentId, ChildSessionID: activeId,
                Agent: lookup.Agent(activeId) ?? "subagent", Description: lookup.Title(activeId) ?? "Subagent"));
        }
        return items;
    }

    private static bool Descends(IJobSessionLookup? lookup, string? from, string ancestor)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var current = from;
        while (current is not null && seen.Add(current))
        {
            if (current == ancestor) return true;
            current = lookup?.ParentId(current);
        }
        return false;
    }

    public void Hold(string id, long? afterSeq = null)
    {
        lock (_gate)
        {
            if (!_jobs.TryGetValue(id, out var job) || job.Info.Status != JobStatus.Running) return;
            var recovery = afterSeq is not null && job.Recovery?.Kind == JobKind.Subagent &&
                           job.Recovery.AfterSeq is null
                ? job.Recovery with { AfterSeq = afterSeq }
                : job.Recovery;
            var changed = !Equals(recovery, job.Recovery);
            if (!changed && job.Held is not null) return;
            job.Recovery = recovery;
            job.Held ??= NewTcs<bool>();
            if (changed && job.IsBackgrounded) PersistBackground(job);
        }
    }

    public long? SubagentAfterSeq(string id)
    {
        lock (_gate)
            return _jobs.TryGetValue(id, out var job) && job.Recovery?.Kind == JobKind.Subagent
                ? job.Recovery.AfterSeq : null;
    }

    public Task AwaitHeldAsync(string id, CancellationToken ct = default)
    {
        TaskCompletionSource<bool>? held;
        lock (_gate) held = _jobs.TryGetValue(id, out var job) ? job.Held : null;
        return held is null ? Task.CompletedTask : held.Task.WaitAsync(ct);
    }

    public void Unhold(string id)
    {
        TaskCompletionSource<bool>? held;
        lock (_gate) held = _jobs.TryGetValue(id, out var job) ? job.Held : null;
        held?.TrySetResult(true);
    }

    public (int Generation, bool Running)? CurrentGeneration(string id)
    {
        lock (_gate)
            return _jobs.TryGetValue(id, out var job)
                ? (job.Generation, job.Info.Status == JobStatus.Running && !job.Settling) : null;
    }

    public bool IsCancelled(string id)
    {
        lock (_gate) return _jobs.TryGetValue(id, out var job) && job.CancelledByCaller;
    }

    /// <summary>对齐 prepareSubagentReport：每代最多报告一次，标记 settling。</summary>
    public (string NotificationID, JobRecovery Recovery, long StartedAt)? PrepareSubagentReport(
        string id, int? boundGeneration = null)
    {
        lock (_gate)
        {
            if (!_jobs.TryGetValue(id, out var job) || !job.IsBackgrounded || job.Reported ||
                job.Info.NotificationID is null || job.Recovery?.Kind != JobKind.Subagent) return null;
            var live = job.Info.Status == JobStatus.Running && !job.Settling;
            var cancelled = job.Info.Status == JobStatus.Cancelled &&
                            (boundGeneration is null || job.Generation == boundGeneration);
            if (!live && !cancelled) return null;
            job.Reported = true;
            if (job.Info.Status == JobStatus.Running) job.Settling = true;
            return (job.Info.NotificationID, job.Recovery, job.Info.StartedAt);
        }
    }

    /// <summary>对齐 recordSubagentReport：纯 SQL upsert，在 Bus.publish 提交回调中调用。</summary>
    public void RecordSubagentReport(JobSubagentReport report)
    {
        var now = Now();
        _db.UpsertJob(new JobRecord(
            NotificationId: report.NotificationID,
            Id: report.Recovery.ChildSessionID ?? report.Recovery.SessionID ?? "",
            SessionId: report.Recovery.ParentSessionID ?? report.Recovery.OwnerSessionID,
            ChildSessionId: report.Recovery.ChildSessionID,
            Kind: JobKind.Subagent,
            Title: report.Recovery.Description,
            Status: report.Status,
            Output: report.Output,
            Error: report.Error,
            Recovery: report.Recovery.ToJson(),
            TimeCreated: report.StartedAt ?? now,
            TimeUpdated: now));
    }

    public void DeleteBackgroundRow(string notificationId) => _db.DeleteJob(notificationId);

    /// <summary>对齐 completeBackground：确认通知已消费，删除库行并解除 held/acknowledged。</summary>
    public void CompleteBackground(string notificationId)
    {
        _db.DeleteJob(notificationId);
        lock (_gate)
        {
            var entry = _jobs.Values.FirstOrDefault(j => j.Info.NotificationID == notificationId);
            if (entry is null) return;
            entry.Acknowledged.TrySetResult(true);
            if (entry.Held is not null && entry.Info.Status == JobStatus.Running)
                entry.Held.TrySetResult(true);
            if (entry.Info.Status == JobStatus.Running)
                entry.Consumed = true;
            else
                _jobs.Remove(entry.Info.Id);
        }
    }

    public void Shutdown()
    {
        _teardown = true;
        lock (_gate)
        {
            foreach (var job in _jobs.Values)
                job.Cts.Cancel();
        }
    }

    public void Dispose() => Shutdown();
}
