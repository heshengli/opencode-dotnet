using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenCodeNet.Persistence;

namespace OpenCodeNet.Core.Projects;

public sealed record ProjectVcs(string Type, string Store);
public sealed record ProjectIcon(string? Url = null, string? Override = null, string? Color = null);
public sealed record ProjectTime(long Created, long Updated, long Active, long? Archived = null);
public sealed record ProjectInfo(
    string Id, string Canonical, string? Vcs, string? Name, ProjectIcon? Icon,
    string? Commands, ProjectTime Time, IReadOnlyList<string> Sandboxes);
public sealed record ResolvedProject(
    string Id, string Directory, string Canonical, ProjectVcs? Vcs, string? Previous = null);
public sealed record ProjectUpdateInput(
    string ProjectID, string? Canonical = null, string? Name = null,
    ProjectIcon? Icon = null, string? StartCommand = null);

/// <summary>
/// 对齐 origin/dev packages/core/src/project.ts + project/sql.ts：
/// 项目身份解析（git remote / cached / rootCommit / directoryID）、持久化、列表、更新、激活与 sweep。
/// </summary>
public sealed class ProjectService
{
    public const long ActivateIntervalMs = 60_000;
    public const long SweepIntervalMs = 3_600_000;

    private readonly StructuredDatabase _db;
    private readonly Action<ProjectInfo>? _onUpdated;
    private readonly string _scratchRoot;
    private readonly Dictionary<string, (string Id, string Canonical, string? Vcs, string? RootCommit)> _gitCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _activated = new(StringComparer.Ordinal);
    private long _lastSweep;
    private readonly object _gate = new();

    public ProjectService(StructuredDatabase db, string? dataRoot = null, Action<ProjectInfo>? onUpdated = null)
    {
        _db = db;
        _onUpdated = onUpdated;
        _scratchRoot = Path.GetFullPath(Path.Combine(dataRoot ?? Path.Combine(db.WorkspaceRoot, ".opencode-net"), "scratch"));
    }

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    /// <summary>对齐 Hash.fast("directory:" + dir) 的稳定内容寻址 ID。</summary>
    public static string DirectoryId(string directory)
    {
        var full = Path.GetFullPath(directory);
        var root = Path.GetPathRoot(full);
        if (root is not null && full.Length > root.Length) full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes("directory:" + full));
        return Convert.ToHexString(bytes, 0, 8).ToLowerInvariant();
    }

    public static string RemoteId(string url)
    {
        var normalized = NormalizeRemote(url);
        if (normalized is null) return null!;
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes("git-remote:" + normalized));
        return Convert.ToHexString(bytes, 0, 8).ToLowerInvariant();
    }

    private static string? NormalizeRemote(string input)
    {
        var value = input.Trim();
        if (value.Length == 0) return null;
        string host;
        string path;
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri))
        {
            if (uri.Scheme == "file") return null;
            host = uri.Host;
            path = uri.AbsolutePath;
        }
        else
        {
            var scp = System.Text.RegularExpressions.Regex.Match(value, @"^([^@/:]+@)?([^/:]+):(.+)$");
            if (!scp.Success) return null;
            host = scp.Groups[2].Value;
            path = scp.Groups[3].Value;
        }
        var pathname = path.TrimStart('/');
        if (pathname.EndsWith(".git", StringComparison.Ordinal)) pathname = pathname[..^4];
        pathname = pathname.TrimEnd('/');
        return string.IsNullOrEmpty(host) || string.IsNullOrEmpty(pathname) ? null : $"{host.ToLowerInvariant()}/{pathname}";
    }

    /// <summary>纯文件系统向上查找 VCS 标记；权限检查不执行 VCS 命令。</summary>
    public static string? Root(string input, IReadOnlyList<string>? markers = null)
    {
        var targets = markers ?? [".git", ".hg"];
        var current = Path.GetFullPath(input);
        while (true)
        {
            foreach (var marker in targets)
                if (File.Exists(Path.Combine(current, marker)) || Directory.Exists(Path.Combine(current, marker)))
                    return current;
            var parent = Path.GetDirectoryName(current);
            if (parent is null || parent == current) return null;
            current = parent;
        }
    }

    private static string? Git(string cwd, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo("git")
            {
                WorkingDirectory = cwd,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var arg in args) psi.ArgumentList.Add(arg);
            using var proc = Process.Start(psi);
            if (proc is null) return null;
            var output = proc.StandardOutput.ReadToEnd();
            if (!proc.WaitForExit(3000)) { proc.Kill(); return null; }
            return proc.ExitCode == 0 ? output.Trim() : null;
        }
        catch { return null; }
    }

    private static string? CachedId(string dir)
    {
        var path = Path.Combine(dir, "opencode");
        if (!File.Exists(path)) return null;
        try
        {
            var value = File.ReadAllText(path).Trim();
            return value.Length > 0 && !value.Any(c => c < 0x20 || c == 0x7f) ? value : null;
        }
        catch { return null; }
    }

    private static ProjectInfo FromRow(ProjectRecord row)
    {
        var icon = !string.IsNullOrEmpty(row.IconUrl) || !string.IsNullOrEmpty(row.IconUrlOverride) ||
                   !string.IsNullOrEmpty(row.IconColor)
            ? new ProjectIcon(row.IconUrl, row.IconUrlOverride, row.IconColor) : null;
        List<string> sandboxes;
        try { sandboxes = JsonSerializer.Deserialize<List<string>>(row.Sandboxes) ?? []; }
        catch (JsonException) { sandboxes = []; }
        return new ProjectInfo(row.Id, row.Worktree, row.Vcs, row.Name, icon, row.Commands,
            new ProjectTime(row.TimeCreated, row.TimeUpdated, row.TimeActive, row.TimeArchived), sandboxes);
    }

    private void Publish(ProjectInfo info)
    {
        if (_onUpdated is null) return;
        try { _onUpdated(info); } catch { /* 忽略订阅者异常 */ }
    }

    public void Upsert(ResolvedProject project, bool local = true)
    {
        // 对齐 project/sql.ts upsertProject：仅插入新行或在 VCS 变化时更新 vcs，不触碰其它元数据。
        _db.UpsertProjectDiscovered(project.Id, project.Canonical, local ? project.Vcs?.Type : null);
        ProjectRecord? changed = null;
        if (_db.GetProject(project.Id) is { TimeArchived: not null })
        {
            _db.ArchiveProject(project.Id, null);
            changed = _db.GetProject(project.Id);
        }
        // 克隆共享项目 ID；仅在旧 canonical 已不存在时替换。
        var previous = local ? _db.GetProject(project.Id) : null;
        if (local && previous is not null && previous.Worktree != project.Canonical &&
            !Directory.Exists(previous.Worktree))
        {
            _db.Run("UPDATE project SET worktree=$w WHERE id=$id",
                ("$w", project.Canonical), ("$id", project.Id));
            changed = _db.GetProject(project.Id);
        }
        if (project.Vcs is not null)
            _db.AddWorktree(project.Id, project.Canonical);
        if (project.Directory != project.Canonical)
            _db.AddWorktree(project.Id, project.Directory,
                project.Vcs?.Type == "git" ? "git" : null);
        if (changed is not null) Publish(FromRow(changed));
    }

    public ResolvedProject Resolve(string input, bool persist = true, bool local = true)
    {
        var directory = Path.GetFullPath(input);
        ResolvedProject resolved;
        if (!local)
        {
            resolved = new ResolvedProject(DirectoryId(directory), directory, directory, null);
        }
        else if (Path.GetDirectoryName(directory) == _scratchRoot &&
                 Guid.TryParse(Path.GetFileName(directory), out _))
        {
            resolved = new ResolvedProject("scratch-" + Path.GetFileName(directory), directory, directory, null);
        }
        else
        {
            var marker = Root(directory);
            if (marker is not null && Path.GetFileName(marker) == ".git")
            {
                var dotGit = Path.Combine(marker, ".git");
                var commonDir = Git(marker, "rev-parse", "--git-common-dir") ?? dotGit;
                if (!Path.IsPathRooted(commonDir)) commonDir = Path.GetFullPath(Path.Combine(marker, commonDir));
                var cacheKey = dotGit + "\0" + (Directory.Exists(dotGit) ? Directory.GetLastWriteTimeUtc(dotGit).Ticks : 0);
                (string Id, string Canonical, string? Vcs, string? RootCommit) discovered;
                lock (_gate)
                {
                    if (!_gitCache.TryGetValue(cacheKey, out discovered))
                    {
                        var remote = Git(marker, "remote", "get-url", "origin");
                        var remoteId = remote is not null ? NormalizeRemote(remote) : null;
                        var rootCommit = Git(marker, "rev-list", "--max-parents=0", "HEAD")?.Split('\n')[0].Trim();
                        var cached = CachedId(commonDir);
                        var top = Git(marker, "rev-parse", "--show-toplevel") ?? marker;
                        var id = remoteId is not null ? RemoteId(remoteId)
                            : cached is not null ? cached
                            : !string.IsNullOrEmpty(rootCommit) ? rootCommit
                            : DirectoryId(Path.GetFullPath(top));
                        discovered = (id, Path.GetFullPath(top), "git", rootCommit);
                        _gitCache[cacheKey] = discovered;
                    }
                }
                resolved = new ResolvedProject(discovered.Id, marker, discovered.Canonical,
                    new ProjectVcs("git", commonDir), CachedId(commonDir));
            }
            else if (marker is not null && Path.GetFileName(marker) == ".hg")
            {
                var dotHg = Path.Combine(marker, ".hg");
                var cached = CachedId(dotHg);
                var id = cached ?? DirectoryId(marker);
                resolved = new ResolvedProject(id, marker, marker, new ProjectVcs("hg", dotHg), cached);
            }
            else
            {
                resolved = new ResolvedProject(DirectoryId(directory), directory, directory, null);
            }
        }
        if (persist) Upsert(resolved, local);
        return resolved;
    }

    public IReadOnlyList<ProjectInfo> List(bool archived = false)
    {
        var rows = _db.ListProjects();
        return rows.Where(r => !r.Id.StartsWith("scratch-", StringComparison.Ordinal))
            .Where(r => archived || r.TimeArchived is null)
            .OrderByDescending(r => r.TimeActive).ThenBy(r => r.Id, StringComparer.Ordinal)
            .Select(FromRow).ToList();
    }

    public ProjectInfo? Update(ProjectUpdateInput input)
    {
        var row = _db.GetProject(input.ProjectID);
        if (row is null || row.Id.StartsWith("scratch-", StringComparison.Ordinal)) return null;
        var now = Now();
        var canonical = input.Canonical ?? row.Worktree;
        var name = input.Name is null ? row.Name : string.IsNullOrEmpty(input.Name) ? null : input.Name;
        var iconOverride = input.Icon?.Override is null ? row.IconUrlOverride
            : string.IsNullOrEmpty(input.Icon.Override) ? null : input.Icon.Override;
        var iconColor = input.Icon?.Color is null ? row.IconColor
            : string.IsNullOrEmpty(input.Icon.Color) ? null : input.Icon.Color;
        var commands = input.StartCommand is null ? row.Commands
            : string.IsNullOrEmpty(input.StartCommand) ? null : JsonSerializer.Serialize(new { start = input.StartCommand });
        _db.UpsertProject(row with
        {
            Worktree = canonical,
            Name = name,
            IconUrlOverride = iconOverride,
            IconColor = iconColor,
            Commands = commands,
            TimeUpdated = now,
        });
        var updated = _db.GetProject(row.Id)!;
        var info = FromRow(updated);
        Publish(info);
        return info;
    }

    /// <summary>记录活跃时间（每分钟至多一次，跳过 scratch，不改 time_updated）。</summary>
    public void Activate(string projectId)
    {
        if (projectId.StartsWith("scratch-", StringComparison.Ordinal)) return;
        var timestamp = Now();
        lock (_gate)
        {
            if (_activated.TryGetValue(projectId, out var last) && timestamp - last < ActivateIntervalMs) return;
            _activated[projectId] = timestamp;
        }
        // 活动不是元数据编辑，保持 time_updated 不变。
        _db.Run("UPDATE project SET time_active=$t WHERE id=$id", ("$t", timestamp), ("$id", projectId));
        var row = _db.GetProject(projectId);
        if (row is not null) Publish(FromRow(row));
    }

    /// <summary>归档已知目录均已不存在的非 scratch 项目（每小时至多一次）。</summary>
    public void Sweep()
    {
        var now = Now();
        lock (_gate)
        {
            if (now - _lastSweep < SweepIntervalMs) return;
            _lastSweep = now;
        }
        var cutoff = now - SweepIntervalMs;
        foreach (var row in _db.ListProjects())
        {
            if (row.Id.StartsWith("scratch-", StringComparison.Ordinal)) continue;
            if (row.TimeActive > cutoff || row.TimeUpdated > cutoff) continue;
            var dirs = _db.ListProjectDirectories(row.Id).Concat(_db.ListWorktrees(row.Id)).Distinct(StringComparer.Ordinal);
            if (dirs.Any(d => Directory.Exists(d))) continue;
            _db.ArchiveProject(row.Id, now);
        }
    }
}
