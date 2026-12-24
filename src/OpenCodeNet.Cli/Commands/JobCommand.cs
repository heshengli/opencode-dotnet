using System.Text.Json;
using OpenCodeNet.Core.Jobs;
using OpenCodeNet.Persistence;

namespace OpenCodeNet.Cli.Commands;

/// <summary>
/// CLI `job` 命令：对齐 packages/protocol/src/groups/job.ts 的实验性后台作业管理面。
/// 用法：
///   job list [--session=id] [--kind=shell|subagent|image|video|codemode] [--status=running|completed|error|cancelled] [--json]
///   job cancel &lt;id&gt; [--quiet]
///   job rehydrate &lt;notification-id&gt;
///   job compact &lt;session-id&gt; [--wait]
/// </summary>
public static class JobCommand
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    public static async Task<int> ExecuteAsync(
        string[] args, string workspace, TextWriter stdout, TextWriter stderr, CancellationToken ct = default)
    {
        if (args.Length == 0)
        {
            PrintUsage(stderr);
            return 1;
        }
        var sub = args[0].ToLowerInvariant();
        var options = ParseOptions(args[1..]);
        using var db = StructuredDatabase.Open(StructuredDatabase.DefaultPath(workspace));
        using var jobs = new JobService(db);
        var lookup = new FuncJobSessionLookup(id => db.GetSession(id) is { } row
            ? (row.ParentId, row.Agent, row.Title) : null);

        switch (sub)
        {
            case "list":
            {
                var session = options.GetValueOrDefault("session");
                var kind = options.GetValueOrDefault("kind");
                var status = options.GetValueOrDefault("status");
                var descendants = options.ContainsKey("descendants");
                var list = jobs.List(session, kind, status, descendants, lookup);
                if (options.ContainsKey("json"))
                {
                    await stdout.WriteLineAsync(JsonSerializer.Serialize(list, JsonOpts));
                }
                else
                {
                    if (list.Count == 0) await stdout.WriteLineAsync("(no background jobs)");
                    foreach (var item in list)
                        await stdout.WriteLineAsync($"{item.Id}\t{item.Kind}\t{item.Status}\t{item.SessionID}\t{item.Title ?? ""}");
                }
                return 0;
            }
            case "cancel":
            {
                if (args.Length < 2)
                {
                    await stderr.WriteLineAsync("usage: job cancel <id> [--quiet]");
                    return 1;
                }
                // CLI 是短生命周期进程：活跃表里没有时，从持久行恢复一个占位实例再取消。
                if (jobs.Get(args[1]) is null)
                {
                    var row = db.ListJobs().FirstOrDefault(r => r.Id == args[1] && r.Status == JobStatus.Running);
                    var recovery = row is null ? null : JobRecovery.Parse(row.Recovery);
                    if (row is not null && recovery is not null)
                        jobs.Rehydrate(new JobStartInput(row.Id, row.Kind, row.Title,
                            Recovery: recovery, NotificationID: row.NotificationId, Background: true));
                }
                var info = jobs.Cancel(args[1], options.ContainsKey("quiet"));
                if (info is null)
                {
                    await stderr.WriteLineAsync($"job not found: {args[1]}");
                    return 1;
                }
                await stdout.WriteLineAsync($"cancelled: {info.Id} ({info.Status})");
                return 0;
            }
            case "rehydrate":
            {
                if (args.Length < 2)
                {
                    await stderr.WriteLineAsync("usage: job rehydrate <notification-id>");
                    return 1;
                }
                var row = db.GetJob(args[1]);
                if (row is null)
                {
                    await stderr.WriteLineAsync($"job row not found: {args[1]}");
                    return 1;
                }
                var recovery = JobRecovery.Parse(row.Recovery);
                if (recovery is null)
                {
                    await stderr.WriteLineAsync($"invalid recovery payload: {args[1]}");
                    return 1;
                }
                var restored = jobs.Rehydrate(new JobStartInput(
                    Id: row.Id, Type: row.Kind, Title: row.Title, Recovery: recovery,
                    NotificationID: row.NotificationId, Background: true, Held: options.ContainsKey("held")));
                await stdout.WriteLineAsync($"rehydrated: {restored.Id} ({restored.NotificationID})");
                return 0;
            }
            case "compact":
            {
                if (args.Length < 2)
                {
                    await stderr.WriteLineAsync("usage: job compact <session-id> [--wait]");
                    return 1;
                }
                var runner = new CompactionJobRunner(jobs);
                var info = runner.Enqueue(args[1], _ => Task.FromResult("compaction scheduled"), ct);
                await stdout.WriteLineAsync($"compaction job: {info.Id} ({info.Status})");
                if (options.ContainsKey("wait"))
                {
                    var result = await runner.WaitAsync(args[1], null, ct);
                    await stdout.WriteLineAsync($"result: {result.Info?.Status ?? "unknown"}");
                }
                return 0;
            }
            default:
                PrintUsage(stderr);
                return 1;
        }
    }

    private static Dictionary<string, string> ParseOptions(string[] args)
    {
        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var arg in args)
        {
            if (!arg.StartsWith("--", StringComparison.Ordinal)) continue;
            var body = arg[2..];
            var eq = body.IndexOf('=');
            options[eq >= 0 ? body[..eq] : body] = eq >= 0 ? body[(eq + 1)..] : "true";
        }
        return options;
    }

    private static void PrintUsage(TextWriter stderr) => stderr.WriteLine("""
        usage: job <list|cancel|rehydrate|compact> [options]
          job list [--session=id] [--kind=...] [--status=...] [--descendants] [--json]
          job cancel <id> [--quiet]
          job rehydrate <notification-id> [--held]
          job compact <session-id> [--wait]
        """);
}
