using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace OpenCodeNet.Core.Vcs;

public sealed record VcsBranchInfo(string? Current = null, string? Default = null);
public sealed record VcsInfo(string? Provider, VcsBranchInfo Branch);
public sealed record VcsBase(string Name, string Ref, string Source);
public sealed record VcsFileStatus(string File, int Additions, int Deletions, string Status);
public sealed record VcsFileDiff(string File, string Patch, int Additions, int Deletions, string Status, bool? More = null);
public sealed record VcsDiffOptions(int? Context = null, string? Base = null, string? Untracked = null);

public sealed class VcsInitializeException(string kind, string message) : Exception(message)
{
    public string Kind { get; } = kind;
}

/// <summary>
/// 对齐 origin/dev packages/core/src/vcs.ts + plugin/vcs/git.ts + server/handlers/vcs.ts：
/// 提供 info/base/branches/status/diff/initialize 管理面，patch 由 VcsPatch 处理。
/// </summary>
public sealed class VcsService
{
    private readonly string _directory;
    private readonly string _worktree;
    private readonly string? _provider;
    private readonly string? _store;
    private VcsInfo _info = new(null, new VcsBranchInfo());

    public VcsService(string directory, string? worktree = null, string? provider = null, string? store = null)
    {
        _directory = Path.GetFullPath(directory);
        _worktree = Path.GetFullPath(worktree ?? directory);
        _provider = provider;
        _store = store;
        Refresh();
    }

    public static string? Detect(string directory)
    {
        var current = Path.GetFullPath(directory);
        while (true)
        {
            if (Directory.Exists(Path.Combine(current, ".git"))) return "git";
            if (Directory.Exists(Path.Combine(current, ".hg"))) return "hg";
            var parent = Path.GetDirectoryName(current);
            if (parent is null || parent == current) return null;
            current = parent;
        }
    }

    private static string[] SplitArgs(string command)
    {
        var args = new List<string>();
        var cur = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < command.Length; i++)
        {
            var ch = command[i];
            if (ch == '"') { quoted = !quoted; continue; }
            if (ch == '\\' && i + 1 < command.Length && (command[i + 1] == '"' || command[i + 1] == '\\'))
            { cur.Append(command[++i]); continue; }
            if (!quoted && char.IsWhiteSpace(ch))
            {
                if (cur.Length > 0) { args.Add(cur.ToString()); cur.Clear(); }
                continue;
            }
            cur.Append(ch);
        }
        if (cur.Length > 0) args.Add(cur.ToString());
        return [.. args];
    }

    private (int ExitCode, string Output) Run(string args, string? cwd = null, int timeoutMs = 15_000) =>
        Exec("git", SplitArgs(args), cwd ?? _directory, timeoutMs);

    private static (int ExitCode, string Output) RunRaw(string file, string args, string cwd, int timeoutMs = 15_000) =>
        Exec(file, SplitArgs(args), cwd, timeoutMs);

    private static (int ExitCode, string Output) Exec(string file, string[] args, string cwd, int timeoutMs)
    {
        try
        {
            var psi = new ProcessStartInfo(file)
            {
                WorkingDirectory = cwd,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            foreach (var arg in args) psi.ArgumentList.Add(arg);
            using var proc = Process.Start(psi);
            if (proc is null) return (1, "");
            var stdout = proc.StandardOutput.ReadToEnd();
            var stderr = proc.StandardError.ReadToEnd();
            if (!proc.WaitForExit(timeoutMs)) { proc.Kill(); return (1, ""); }
            return (proc.ExitCode, proc.ExitCode == 0 ? stdout : stderr);
        }
        catch { return (1, ""); }
    }

    private static string? SafeRef(string? input) =>
        input is not null && Regex.IsMatch(input, @"^[A-Za-z0-9._/@^~+-]+$") ? input : null;

    private static string[] Lines(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .Select(l => l.TrimEnd('\r')).ToArray();

    private void Refresh()
    {
        var provider = _provider ?? Detect(_worktree);
        if (provider != "git") { _info = new VcsInfo(provider, new VcsBranchInfo()); return; }
        var current = Run("symbolic-ref --quiet --short HEAD").Output.Trim();
        var defaultRef = DefaultBranch();
        _info = new VcsInfo("git", new VcsBranchInfo(
            string.IsNullOrEmpty(current) ? null : current,
            defaultRef?.Name));
    }

    public VcsInfo Info() => _info;

    private string? Branch() => Run("symbolic-ref --quiet --short HEAD").Output.Trim() is { Length: > 0 } b ? b : null;

    private bool HasHead() => Run("rev-parse --verify HEAD").ExitCode == 0;

    private static string? PrimaryRemote(string cwd)
    {
        var remotes = Lines(RunRaw("git", "remote", cwd).Output);
        return remotes.Contains("origin") ? "origin" : remotes.FirstOrDefault();
    }

    private VcsBase? DefaultBranch()
    {
        var remote = PrimaryRemote(_worktree);
        if (remote is not null)
        {
            var head = Run($"symbolic-ref refs/remotes/{remote}/HEAD", _worktree).Output.Trim();
            if (head.StartsWith("refs/remotes/", StringComparison.Ordinal))
            {
                var name = head["refs/remotes/".Length..];
                var prefix = remote + "/";
                if (name.StartsWith(prefix, StringComparison.Ordinal)) name = name[prefix.Length..];
                if (name.Length > 0 && Run($"rev-parse --verify --end-of-options {name}^{{commit}}", _worktree).ExitCode == 0)
                    return new VcsBase(name, name, "default");
            }
        }
        var list = Lines(Run("for-each-ref --format=%(refname:lstrip=2) refs/heads", _worktree).Output);
        if (list.Contains("main")) return new VcsBase("main", "main", "default");
        if (list.Contains("master")) return new VcsBase("master", "master", "default");
        return list.FirstOrDefault() is { } first ? new VcsBase(first, first, "default") : null;
    }

    private VcsBase? NamedRef(string input)
    {
        if (input == "HEAD" || input.EndsWith("/HEAD", StringComparison.Ordinal) ||
            Regex.IsMatch(input, @"[~^:@{}\s]")) return null;
        var refName = Run($"rev-parse --symbolic-full-name --verify --end-of-options {input}", _worktree).Output.Trim();
        if (!Regex.IsMatch(refName, @"^refs/(heads|remotes)/.+$") || refName.EndsWith("/HEAD", StringComparison.Ordinal))
            return null;
        if (Run($"rev-parse --verify --end-of-options {refName}^{{commit}}", _worktree).ExitCode != 0) return null;
        var name = refName.StartsWith("refs/heads/", StringComparison.Ordinal) ? refName["refs/heads/".Length..]
            : Regex.Replace(refName, @"^refs/remotes/[^/]+/", "");
        return new VcsBase(name, refName, "default");
    }

    private static bool IsAncestor(string commit, string reference, string cwd) =>
        Regex.IsMatch(commit, @"^[a-f0-9]{40,64}$") &&
        RunRaw("git", $"merge-base --is-ancestor {commit} {reference}", cwd).ExitCode == 0;

    /// <summary>对齐 VcsGit.base：reflog 创建来源优先，其次默认分支；无合适基线返回 null。</summary>
    public VcsBase? Base()
    {
        if (!HasHead()) return null;
        var current = Branch();
        if (current is null) return null;
        var history = Lines(Run($"reflog show --max-count=256 --format=%H%x00%gs refs/heads/{current}", _worktree).Output);
        var renamed = history.Any(l => l.Contains("\0Branch: renamed ", StringComparison.Ordinal));
        var creation = renamed ? null : history.FirstOrDefault(l => l.Contains("\0branch: Created from ", StringComparison.Ordinal));
        if (creation is not null)
        {
            var sep = creation.IndexOf('\0');
            var commit = creation[..sep];
            var origin = creation[(sep + 1 + "branch: Created from ".Length)..];
            var candidate = NamedRef(origin);
            if (candidate is not null && candidate.Name != current &&
                IsAncestor(commit, "HEAD", _worktree) && IsAncestor(commit, candidate.Ref, _worktree))
                return candidate with { Source = "reflog" };
        }
        var root = DefaultBranch();
        if (root is null || current != root.Name) return null;
        return NamedRef(root.Ref) is { } named ? named with { Name = root.Name, Source = "default" } : null;
    }

    public IReadOnlyList<string> Branches(string? search = null, int? limit = null)
    {
        var needle = search?.Trim().ToLowerInvariant();
        var cap = Math.Clamp(limit ?? 50, 0, 100);
        var output = Run("for-each-ref --sort=refname --sort=-committerdate --format=%(refname:lstrip=2)%00%(symref) refs/heads refs/remotes", _worktree).Output;
        var result = new List<string>();
        foreach (var line in Lines(output))
        {
            var sep = line.IndexOf('\0');
            if (sep == -1) continue;
            var name = line[..sep];
            if (string.IsNullOrEmpty(name) || line.Length > sep + 1) continue;
            if (!string.IsNullOrEmpty(needle) && !name.Contains(needle, StringComparison.OrdinalIgnoreCase)) continue;
            result.Add(name);
            if (result.Count >= cap) break;
        }
        return result;
    }

    public IReadOnlyList<VcsFileStatus> Status()
    {
        if (!Directory.Exists(_worktree)) return [];
        var output = Run("-c core.quotepath=false status --porcelain=v1 -uall --untracked-files=all", _worktree).Output;
        var result = new List<VcsFileStatus>();
        foreach (var line in Lines(output))
        {
            if (line.Length < 4) continue;
            var code = line[..2];
            var file = line[3..].Trim('"');
            string status;
            if (code.Contains('A') || code == "??") status = "added";
            else if (code.Contains('D')) status = "deleted";
            else status = "modified";
            var (add, del) = code == "??" ? (0, 0) : Numstat(file, "HEAD");
            result.Add(new VcsFileStatus(file, add, del, status));
        }
        return result;
    }

    private (int Additions, int Deletions) Numstat(string file, string? refName)
    {
        var args = $"-c core.quotepath=false diff --numstat {refName ?? "HEAD"} -- \"{file}\"";
        var line = Lines(Run(args, _worktree).Output).FirstOrDefault();
        if (line is null) return (0, 0);
        var parts = line.Split('\t');
        if (parts.Length < 3) return (0, 0);
        return (int.TryParse(parts[0], out var a) ? a : 0, int.TryParse(parts[1], out var d) ? d : 0);
    }

    /// <summary>对齐 Vcs.diff(mode, options)：working/branch/committed 与 10MB 总补丁预算。</summary>
    public IReadOnlyList<VcsFileDiff> Diff(string mode = "working", VcsDiffOptions? options = null)
    {
        if (!Directory.Exists(_worktree)) return [];
        options ??= new VcsDiffOptions();
        var context = options.Context ?? VcsPatch.PatchContextLines;
        var refName = mode == "working" ? (HasHead() ? "HEAD" : null) : null;
        string raw;
        if (mode == "working")
        {
            raw = refName is null ? "" : Run($"-c core.quotepath=false diff --no-ext-diff --no-color --no-renames --unified={context} {refName}", _worktree).Output;
        }
        else
        {
            if (!HasHead()) return mode == "committed" ? [] : Diff("working", options);
            var baseRef = SafeRef(options.Base) ?? DefaultBranch()?.Ref;
            var merge = baseRef is null ? null : MergeBase(baseRef);
            if (merge is null) return [];
            var target = mode == "committed" ? "HEAD" : "";
            raw = Run($"-c core.quotepath=false diff --no-ext-diff --no-color --no-renames --unified={context} {merge} {target}", _worktree).Output;
        }

        var parsed = VcsPatch.ChunksByFile(new Patch(raw, false), _ => null);
        var result = new List<VcsFileDiff>();
        var total = 0;
        foreach (var (file, chunk) in parsed)
        {
            var counts = VcsPatch.CountPatch(chunk);
            var status = chunk.Contains("\n--- /dev/null\n", StringComparison.Ordinal) ? "added"
                : chunk.Contains("\n+++ /dev/null\n", StringComparison.Ordinal) ? "deleted" : "modified";
            var bytes = Encoding.UTF8.GetByteCount(chunk);
            var patch = total + bytes > VcsPatch.MaxTotalPatchBytes ? VcsPatch.EmptyPatch(file) : chunk;
            total += bytes;
            result.Add(new VcsFileDiff(file, patch, counts.Additions, counts.Deletions, status));
        }

        // 未跟踪文件按 files/folders 模式补齐 addPatch。
        if (mode != "committed")
        {
            var untracked = options.Untracked ?? "files";
            var extra = UntrackedFiles(untracked);
            foreach (var (file, content) in extra)
            {
                if (parsed.ContainsKey(file)) continue;
                var bytes = content is null ? 0 : Encoding.UTF8.GetByteCount(content);
                var patch = content is null || bytes > VcsPatch.MaxPatchBytes
                    ? VcsPatch.EmptyPatch(file) : VcsPatch.AddPatch(file, content);
                var counts = VcsPatch.CountPatch(patch);
                result.Add(new VcsFileDiff(file, patch, counts.Additions, counts.Deletions, "added"));
            }
        }
        return result;
    }

    private string? MergeBase(string? reference)
    {
        var safe = SafeRef(reference);
        if (safe is null) return null;
        var refCommit = Run($"rev-parse --verify --end-of-options {safe}^{{commit}}", _worktree).Output.Trim();
        if (string.IsNullOrEmpty(refCommit)) return null;
        var line = Run($"merge-base {refCommit} HEAD", _worktree).Output.Trim();
        return string.IsNullOrEmpty(line) ? null : line;
    }

    private IReadOnlyList<(string File, string? Content)> UntrackedFiles(string mode)
    {
        var flag = mode == "folders" ? "--directory" : "--no-empty-directory";
        var output = Run($"-c core.quotepath=false ls-files --others --exclude-standard {flag}", _worktree).Output;
        var list = new List<(string, string?)>();
        foreach (var line in Lines(output))
        {
            var file = line.Trim('"');
            var full = Path.Combine(_worktree, file);
            if (Directory.Exists(full)) { list.Add((file.EndsWith('/') ? file : file + "/", null)); continue; }
            if (!File.Exists(full)) continue;
            try
            {
                var bytes = File.ReadAllBytes(full);
                if (bytes.Length > VcsPatch.MaxPatchBytes) { list.Add((file, null)); continue; }
                list.Add((file, Encoding.UTF8.GetString(bytes)));
            }
            catch { list.Add((file, null)); }
        }
        return list;
    }

    /// <summary>对齐 Vcs.initialize：git init / hg init，含 missing/conflict/unknown/unsupported/failed 判别。</summary>
    public void Initialize(string provider = "git")
    {
        if (provider is not ("git" or "hg")) throw new VcsInitializeException("unknown", "Unknown VCS provider");
        if (!Directory.Exists(_directory)) throw new VcsInitializeException("missing", "Project directory does not exist");
        if (Detect(_directory) is not null) throw new VcsInitializeException("conflict", "Project already has version control");
        var program = provider == "git" ? "git" : "hg";
        var args = provider == "git" ? "init" : "init";
        var result = RunRaw(program, args, _directory);
        if (result.ExitCode != 0) throw new VcsInitializeException("failed", result.Output.Trim());
        Refresh();
    }
}
