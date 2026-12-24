using System.Text.Json;
using OpenCodeNet.Core.Projects;
using OpenCodeNet.Core.Spaces;
using OpenCodeNet.Core.Vcs;
using OpenCodeNet.Persistence;

namespace OpenCodeNet.Cli.Commands;

/// <summary>
/// CLI `space` / `project` / `vcs` 命令：对齐 origin/dev 的 Space / Project / VCS 管理面。
/// 返回 -1 表示子命令不属于本处理器。
/// </summary>
public static class SpaceProjectVcsCommand
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    public static async Task<int> ExecuteAsync(
        string subcommand, string[] args, string workspace, TextWriter stdout, TextWriter stderr,
        CancellationToken ct = default)
    {
        if (subcommand is not ("space" or "project" or "vcs")) return -1;
        if (args.Length == 0 || args[0] is "help" or "-h" or "--help")
        {
            PrintUsage(subcommand, stderr);
            return 1;
        }
        var op = args[0].ToLowerInvariant();
        var rest = args[1..];
        var options = ParseOptions(rest);
        using var db = StructuredDatabase.Open(StructuredDatabase.DefaultPath(workspace), workspaceRoot: workspace);

        if (subcommand == "space")
        {
            var store = new SpaceStore(db);
            switch (op)
            {
                case "write":
                {
                    if (rest.Length < 3) { await stderr.WriteLineAsync("usage: space write <space> <key> <value>"); return 1; }
                    var (written, heads) = store.Write([new SpaceChange(rest[0], rest[1], rest[2])]);
                    await stdout.WriteLineAsync(JsonSerializer.Serialize(new { written, heads }, JsonOpts));
                    return 0;
                }
                case "delete":
                {
                    if (rest.Length < 2) { await stderr.WriteLineAsync("usage: space delete <space> <key>"); return 1; }
                    var (written, heads) = store.Write([new SpaceChange(rest[0], rest[1], null)]);
                    await stdout.WriteLineAsync(JsonSerializer.Serialize(new { written, heads }, JsonOpts));
                    return 0;
                }
                case "read":
                {
                    if (rest.Length < 1) { await stderr.WriteLineAsync("usage: space read <space> [--cursor=epoch.rev]"); return 1; }
                    var cursor = options.GetValueOrDefault("cursor");
                    var pos = cursor is null ? null : SpaceStore.ParseCursor(store.Epoch, cursor);
                    SpaceFrom from = pos is null ? new SpaceFrom.Snapshot(0, null)
                        : pos.Value.Until is null ? new SpaceFrom.Delta(pos.Value.Since, true)
                        : new SpaceFrom.Snapshot(pos.Value.Since, pos.Value.Until);
                    var result = store.Read(rest[0], from, int.TryParse(options.GetValueOrDefault("limit"), out var lim) ? lim : 500);
                    await stdout.WriteLineAsync(JsonSerializer.Serialize(result, JsonOpts));
                    return 0;
                }
                case "head":
                {
                    if (rest.Length < 1) { await stderr.WriteLineAsync("usage: space head <space>"); return 1; }
                    await stdout.WriteLineAsync($"{store.Epoch}.{store.Head(rest[0])}");
                    return 0;
                }
                case "sync":
                {
                    if (rest.Length < 1) { await stderr.WriteLineAsync("usage: space sync <space> [--cursor=...]"); return 1; }
                    var pages = store.Sync([(rest[0], options.GetValueOrDefault("cursor"))]);
                    await stdout.WriteLineAsync(JsonSerializer.Serialize(pages, JsonOpts));
                    return 0;
                }
                case "reset":
                    await stdout.WriteLineAsync(store.ResetEpoch());
                    return 0;
                default:
                    await stderr.WriteLineAsync($"unknown space operation: {op}");
                    PrintUsage("space", stderr);
                    return 1;
            }
        }

        if (subcommand == "project")
        {
            var projects = new ProjectService(db, workspace);
            switch (op)
            {
                case "list":
                {
                    var list = projects.List(options.ContainsKey("archived"));
                    await stdout.WriteLineAsync(JsonSerializer.Serialize(list, JsonOpts));
                    return 0;
                }
                case "resolve":
                {
                    if (rest.Length < 1) { await stderr.WriteLineAsync("usage: project resolve <directory>"); return 1; }
                    var resolved = projects.Resolve(rest[0], persist: !options.ContainsKey("no-persist"),
                        local: !options.ContainsKey("remote"));
                    await stdout.WriteLineAsync(JsonSerializer.Serialize(resolved, JsonOpts));
                    return 0;
                }
                case "update":
                {
                    if (rest.Length < 1) { await stderr.WriteLineAsync("usage: project update <id> [--name=...] [--canonical=...]"); return 1; }
                    var updated = projects.Update(new ProjectUpdateInput(rest[0],
                        options.GetValueOrDefault("canonical"), options.GetValueOrDefault("name"),
                        StartCommand: options.GetValueOrDefault("start-command")));
                    if (updated is null) { await stderr.WriteLineAsync($"project not found: {rest[0]}"); return 1; }
                    await stdout.WriteLineAsync(JsonSerializer.Serialize(updated, JsonOpts));
                    return 0;
                }
                case "sweep":
                    projects.Sweep();
                    return 0;
                default:
                    await stderr.WriteLineAsync($"unknown project operation: {op}");
                    PrintUsage("project", stderr);
                    return 1;
            }
        }

        // vcs
        var vcs = new VcsService(VcsDirectory(options, workspace), workspace);
        switch (op)
        {
            case "info":
                await stdout.WriteLineAsync(JsonSerializer.Serialize(vcs.Info(), JsonOpts));
                return 0;
            case "base":
                await stdout.WriteLineAsync(JsonSerializer.Serialize(vcs.Base(), JsonOpts));
                return 0;
            case "status":
                await stdout.WriteLineAsync(JsonSerializer.Serialize(vcs.Status(), JsonOpts));
                return 0;
            case "branches":
            case "branch":
            {
                var limit = int.TryParse(options.GetValueOrDefault("limit"), out var l) ? l : 50;
                await stdout.WriteLineAsync(JsonSerializer.Serialize(vcs.Branches(options.GetValueOrDefault("search"), limit), JsonOpts));
                return 0;
            }
            case "diff":
            {
                var mode = options.GetValueOrDefault("mode") ?? "working";
                var context = int.TryParse(options.GetValueOrDefault("context"), out var c) ? c : (int?)null;
                var diff = vcs.Diff(mode, new VcsDiffOptions(context, options.GetValueOrDefault("base"),
                    options.GetValueOrDefault("untracked")));
                await stdout.WriteLineAsync(JsonSerializer.Serialize(diff, JsonOpts));
                return 0;
            }
            case "init":
                try
                {
                    vcs.Initialize(options.GetValueOrDefault("provider") ?? "git");
                    return 0;
                }
                catch (VcsInitializeException ex)
                {
                    await stderr.WriteLineAsync($"{ex.Kind}: {ex.Message}");
                    return 1;
                }
            default:
                await stderr.WriteLineAsync($"unknown vcs operation: {op}");
                PrintUsage("vcs", stderr);
                return 1;
        }
    }

    private static string VcsDirectory(Dictionary<string, string> options, string workspace)
    {
        var dir = options.GetValueOrDefault("directory");
        return string.IsNullOrWhiteSpace(dir) ? workspace : Path.GetFullPath(dir);
    }

    private static Dictionary<string, string> ParseOptions(string[] args)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var arg in args)
        {
            if (!arg.StartsWith("--", StringComparison.Ordinal)) continue;
            var body = arg[2..];
            var eq = body.IndexOf('=');
            if (eq == -1) result[body] = "true";
            else result[body[..eq]] = body[(eq + 1)..];
        }
        return result;
    }

    private static void PrintUsage(string kind, TextWriter stderr)
    {
        switch (kind)
        {
            case "space":
                stderr.WriteLine("usage: space write <space> <key> <value> | delete <space> <key> | read <space> [--cursor=..] | head <space> | sync <space> | reset");
                break;
            case "project":
                stderr.WriteLine("usage: project list [--archived] | resolve <dir> | update <id> [--name=..] [--canonical=..] | sweep");
                break;
            default:
                stderr.WriteLine("usage: vcs info | base | status | branches [--search=..] [--limit=..] | diff [--mode=working|branch|committed] | init [--provider=git|hg]");
                break;
        }
    }
}
