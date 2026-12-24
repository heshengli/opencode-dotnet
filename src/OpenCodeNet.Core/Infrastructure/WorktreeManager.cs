using System.Diagnostics;
using System.Text;

namespace OpenCodeNet.Core.Infrastructure;

public sealed record WorktreeEntry(string Directory, string Type); // "root" | "worktree"
public sealed record WorktreeResult(bool Success, string Message, string? Directory = null);

/// <summary>
/// 对齐 origin/dev packages/core/src/worktree/git.ts：Git worktree 创建/列出/移除。
/// </summary>
public sealed class WorktreeManager
{
    private readonly string _workspaceRoot;
    public WorktreeManager(string workspaceRoot) => _workspaceRoot = workspaceRoot;

    public string? DiscoverRepo(string? directory = null)
    {
        var r = RunGit("rev-parse --show-toplevel", directory ?? _workspaceRoot);
        return r.Success ? r.Output.Trim() : null;
    }

    /// <summary>在指定目录创建一个基于分支（或新分支）的 worktree。</summary>
    public WorktreeResult Create(string directory, string? branch = null, string? sourceDirectory = null)
    {
        var repo = DiscoverRepo(sourceDirectory);
        if (repo is null) return new WorktreeResult(false, "当前目录不是 Git 仓库");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(directory))!);
        var args = new StringBuilder("worktree add ");
        if (!string.IsNullOrWhiteSpace(branch)) args.Append("-b ").Append(ShellQuote(branch)).Append(' ');
        else args.Append("--detach ");
        args.Append(ShellQuote(directory));
        if (!string.IsNullOrWhiteSpace(branch)) args.Append(' ').Append(ShellQuote("HEAD"));
        var r = RunGit(args.ToString(), repo);
        return r.Success
            ? new WorktreeResult(true, "已创建 worktree", Path.GetFullPath(directory))
            : new WorktreeResult(false, r.Output.Trim());
    }

    public IReadOnlyList<WorktreeEntry> List(string? directory = null)
    {
        var repo = DiscoverRepo(directory);
        if (repo is null) return [];
        var r = RunGit("worktree list --porcelain", repo);
        if (!r.Success) return [];
        var entries = new List<WorktreeEntry>();
        var current = "";
        foreach (var raw in r.Output.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.StartsWith("worktree "))
            {
                if (current.Length > 0) entries.Add(new WorktreeEntry(current, entries.Count == 0 ? "root" : "worktree"));
                current = line["worktree ".Length..];
            }
        }
        if (current.Length > 0) entries.Add(new WorktreeEntry(current, entries.Count == 0 ? "root" : "worktree"));
        return entries;
    }

    public WorktreeResult Remove(string directory, bool force = false)
    {
        var repo = DiscoverRepo(directory) ?? DiscoverRepo();
        if (repo is null) return new WorktreeResult(false, "当前目录不是 Git 仓库");
        var r = RunGit($"worktree remove {(force ? "--force " : "")}{ShellQuote(directory)}", repo);
        return new WorktreeResult(r.Success, r.Success ? "已移除 worktree" : r.Output.Trim());
    }

    private static string ShellQuote(string s) => "\"" + s.Replace("\"", "\\\"") + "\"";

    private static (bool Success, string Output) RunGit(string arguments, string workingDirectory)
    {
        try
        {
            var psi = new ProcessStartInfo("git", arguments)
            {
                WorkingDirectory = workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi);
            if (p is null) return (false, "无法启动 git");
            var stdout = p.StandardOutput.ReadToEnd();
            var stderr = p.StandardError.ReadToEnd();
            p.WaitForExit(30000);
            return (p.ExitCode == 0, p.ExitCode == 0 ? stdout : string.IsNullOrWhiteSpace(stderr) ? stdout : stderr);
        }
        catch (Exception ex) { return (false, ex.Message); }
    }
}
