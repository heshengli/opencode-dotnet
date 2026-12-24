using System.Text.Json;
using OpenCodeNet.Core.Media;

namespace OpenCodeNet.Core.Tools;

/// <summary>
/// origin/dev 剩余工具面（subagent / mcp-resource / mcp-events / cross-session / opencode / machine）
/// 所需服务的可注入抽象集合。通过 ToolContext.Services 注入 typeof(ParityToolServices)，
/// 未提供时使用安全的本地默认实现，便于测试与 Server 复用。
/// </summary>
public sealed record ParityToolServices(
    ISubagentHost? Subagents = null,
    IMcpResourceHost? McpResources = null,
    ICrossSessionHost? CrossSessions = null,
    ISessionAdminHost? SessionAdmin = null,
    IMachineHost? Machines = null)
{
    public static ParityToolServices? Resolve(IServiceProvider? sp) =>
        sp?.GetService(typeof(ParityToolServices)) as ParityToolServices;
}

/// <summary>子代理定义（对齐 origin/dev Agent.Info 的相关字段）。</summary>
public sealed record SubagentInfo(
    string Id,
    string Name,
    string Description = "",
    bool Primary = false,
    bool Hidden = false,
    string? Model = null);

/// <summary>子代理会话元数据（对齐 origin/dev Session + parentID）。</summary>
public sealed record SubagentSession(
    string Id,
    string ParentId,
    string Agent,
    string? Model = null,
    bool Closed = false,
    string? Description = null);

/// <summary>子代理启动参数。</summary>
public sealed record SubagentLaunch(
    string ParentSessionId,
    string Agent,
    string Description,
    string Prompt,
    string? Model = null,
    string? SessionId = null);

/// <summary>子代理宿主抽象：管理可用 agent、会话层级与后台执行。</summary>
public interface ISubagentHost
{
    int MaxDepth { get; }
    IReadOnlyList<SubagentInfo> Agents { get; }
    int DepthOf(string sessionId);
    Task<SubagentSession?> GetAsync(string sessionId, CancellationToken ct = default);
    Task<SubagentSession> CreateAsync(SubagentLaunch launch, CancellationToken ct = default);
    Task SwitchAsync(string sessionId, string? agent, string? model, CancellationToken ct = default);
    Task<string> ExecuteAsync(SubagentSession child, string prompt, CancellationToken ct);
}

/// <summary>MCP 资源与事件宿主抽象（对齐 origin/dev Mcp.Service）。</summary>
public sealed record McpResourceInfo(string Server, string Uri, string? Name = null, string? Title = null, string? MimeType = null, string? Description = null);
public sealed record McpResourceTemplateInfo(string Server, string UriTemplate, string? Name = null, string? Description = null);
public sealed record McpResourceContent(string Uri, string? MimeType, string? Text = null, string? BlobBase64 = null);
public sealed record McpEventInfo(string Server, string Event, string? Description = null, JsonElement? Args = null, JsonElement? Data = null, bool Push = true);

public interface IMcpResourceHost
{
    IReadOnlyList<string> Servers();
    (IReadOnlyList<McpResourceInfo> Resources, IReadOnlyList<McpResourceTemplateInfo> Templates) Catalog(string? server);
    IReadOnlyList<McpResourceContent>? ReadResource(string server, string uri);
    IReadOnlyList<McpEventInfo>? Events(string server);
}

/// <summary>跨会话工具宿主抽象（对齐 origin/dev cross-session.ts）。</summary>
public sealed record CrossSessionInfo(string Id, string Directory, string? Agent = null, string? Model = null, string? ParentId = null);
public sealed record CrossSessionCreate(
    string FromSessionId,
    string? Title,
    string Directory,
    string? Agent,
    string? Model,
    string? Prompt);

public interface ICrossSessionHost
{
    int MaxDepth { get; }
    bool Local { get; }
    Task<CrossSessionInfo?> GetAsync(string sessionId, CancellationToken ct = default);
    int DepthOf(string sessionId);
    Task<CrossSessionInfo> CreateAsync(CrossSessionCreate request, CancellationToken ct = default);
    Task DeliverAsync(string sessionId, string text, string delivery, string originSessionId, CancellationToken ct = default);
}

/// <summary>opencode 管理面工具宿主抽象（对齐 origin/dev opencode.ts）。</summary>
public sealed record OpenCodeModelEntry(
    string ProviderId,
    string Id,
    string Name,
    long Released,
    IReadOnlyList<string> Variants,
    string? Family = null,
    JsonElement? Cost = null,
    JsonElement? Status = null)
{
    public string Ref => $"{ProviderId}/{Id}";
}

public interface ISessionAdminHost
{
    bool Local { get; }
    string? OwnProviderId { get; }
    IReadOnlyDictionary<string, string> ProviderNames { get; }
    IReadOnlyList<OpenCodeModelEntry> Models(string type = "chat");
    bool Rename(string sessionId, string title, out string error);
    bool Move(string sessionId, string directory, out string error);
    (bool Ok, string? Directory, string? Error) WorktreeCreate(string name);
    (bool Ok, IReadOnlyList<string> Worktrees, string? Error) WorktreeList();
    (bool Ok, string? Error) WorktreeRemove(string directory, bool force);
}

/// <summary>远程机器与端口转发宿主抽象（对齐 origin/dev machine.ts）。</summary>
public sealed record MachineInfo(
    string Id,
    string Status,
    string? Os = null,
    string? Arch = null,
    string? Version = null,
    string? Reason = null);
public sealed record MachinePort(string Machine, int Port);
public sealed record MachineForward(string Id, string From, string To);

public interface IMachineHost
{
    bool Enabled { get; }
    IReadOnlyList<MachineInfo> List();
    Task<(bool Ok, string? Error)> CopyAsync(string from, string to, bool move, CancellationToken ct = default);
    Task<MachineForward> ForwardAsync(MachinePort from, MachinePort to, CancellationToken ct = default);
    bool Unforward(string id);
}

/// <summary>本地安全默认实现：把子代理当作后台任务记录，可注入真实执行器覆盖。</summary>
public sealed class LocalSubagentHost : ISubagentHost
{
    private readonly string _workspace;
    private readonly Func<SubagentLaunch, string, CancellationToken, Task<string>>? _executor;
    private readonly Dictionary<string, SubagentSession> _sessions = new(StringComparer.Ordinal);

    public LocalSubagentHost(string workspace, Func<SubagentLaunch, string, CancellationToken, Task<string>>? executor = null)
    {
        _workspace = workspace;
        _executor = executor;
    }

    public int MaxDepth { get; init; } = 5;

    public IReadOnlyList<SubagentInfo> Agents { get; init; } =
    [
        new("build", "build", "Implement changes and run commands", Primary: true),
        new("plan", "plan", "Investigate and produce a plan", Primary: true),
        new("explore", "explore", "Explore the codebase and report findings"),
        new("general", "general", "General-purpose subagent"),
    ];

    public int DepthOf(string sessionId)
    {
        var depth = 0;
        var cur = sessionId;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (seen.Add(cur))
        {
            var s = GetAsync(cur).GetAwaiter().GetResult();
            if (s is null || string.IsNullOrEmpty(s.ParentId)) return depth;
            depth++;
            if (depth > MaxDepth) return depth;
            cur = s.ParentId;
        }
        return depth;
    }

    public Task<SubagentSession?> GetAsync(string sessionId, CancellationToken ct = default)
    {
        if (_sessions.TryGetValue(sessionId, out var cached)) return Task.FromResult<SubagentSession?>(cached);
        var path = Path.Combine(_workspace, ".opencode-net", "subagent-sessions", sessionId + ".json");
        if (!File.Exists(path)) return Task.FromResult<SubagentSession?>(null);
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var r = doc.RootElement;
            string Str(string k) => r.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
            var s = new SubagentSession(
                Str("id"), Str("parentId"), Str("agent"),
                r.TryGetProperty("model", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null,
                r.TryGetProperty("closed", out var c) && c.ValueKind == JsonValueKind.True,
                r.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null);
            _sessions[s.Id] = s;
            return Task.FromResult<SubagentSession?>(s);
        }
        catch (JsonException) { return Task.FromResult<SubagentSession?>(null); }
    }

    public Task<SubagentSession> CreateAsync(SubagentLaunch launch, CancellationToken ct = default)
    {
        var id = "sub_" + Guid.NewGuid().ToString("N")[..12];
        var session = new SubagentSession(id, launch.ParentSessionId, launch.Agent, launch.Model, false, launch.Description);
        Save(session);
        return Task.FromResult(session);
    }

    public async Task SwitchAsync(string sessionId, string? agent, string? model, CancellationToken ct = default)
    {
        var s = await GetAsync(sessionId, ct);
        if (s is null) return;
        Save(s with { Agent = agent ?? s.Agent, Model = model ?? s.Model });
    }

    public async Task<string> ExecuteAsync(SubagentSession child, string prompt, CancellationToken ct)
    {
        if (_executor is not null)
        {
            var launch = new SubagentLaunch(child.ParentId, child.Agent, child.Description ?? "", prompt, child.Model, child.Id);
            return await _executor(launch, prompt, ct);
        }
        var dir = Path.Combine(_workspace, ".opencode-net", "subagents");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, child.Id + ".json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new
        {
            child.Id, child.ParentId, child.Agent, child.Description, child.Model, prompt,
            createdAt = DateTimeOffset.UtcNow,
        }), ct);
        return $"Subagent {child.Id} ({child.Agent}) recorded task \"{child.Description}\" at {path}.";
    }

    private void Save(SubagentSession s)
    {
        var dir = Path.Combine(_workspace, ".opencode-net", "subagent-sessions");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, s.Id + ".json"), JsonSerializer.Serialize(new
        {
            s.Id, parentId = s.ParentId, s.Agent, s.Model, s.Closed, s.Description,
        }));
        _sessions[s.Id] = s;
    }
}

/// <summary>空 MCP 资源宿主（无连接服务器时返回空目录）。</summary>
public sealed class EmptyMcpResourceHost : IMcpResourceHost
{
    public IReadOnlyList<string> Servers() => [];
    public (IReadOnlyList<McpResourceInfo> Resources, IReadOnlyList<McpResourceTemplateInfo> Templates) Catalog(string? server) => ([], []);
    public IReadOnlyList<McpResourceContent>? ReadResource(string server, string uri) => null;
    public IReadOnlyList<McpEventInfo>? Events(string server) => null;
}

/// <summary>本地默认跨会话宿主：用 SessionStore 管理独立会话与 origin 元数据。</summary>
public sealed class LocalCrossSessionHost : ICrossSessionHost
{
    private readonly Sessions.SessionStore _store;
    public LocalCrossSessionHost(string workspace) => _store = new Sessions.SessionStore(workspace);
    public int MaxDepth { get; init; } = 5;
    public bool Local => true;

    public int DepthOf(string sessionId)
    {
        var depth = 0;
        var cur = sessionId;
        while (depth <= MaxDepth)
        {
            var s = _store.LoadAsync(cur).GetAwaiter().GetResult();
            if (s is null) return depth;
            if (string.IsNullOrEmpty(s.ParentId)) return depth;
            depth++;
            cur = s.ParentId;
        }
        return depth;
    }

    public async Task<CrossSessionInfo?> GetAsync(string sessionId, CancellationToken ct = default)
    {
        var s = await _store.LoadAsync(sessionId, ct);
        if (s is null) return null;
        return new CrossSessionInfo(s.Id, _store.WorkspaceRoot, s.AgentKind.ToString().ToLowerInvariant(), s.Model, s.ParentId);
    }

    public async Task<CrossSessionInfo> CreateAsync(CrossSessionCreate request, CancellationToken ct = default)
    {
        var kind = request.Agent?.Equals("plan", StringComparison.OrdinalIgnoreCase) == true
            ? Agents.AgentKind.Plan : Agents.AgentKind.Build;
        var session = Sessions.Session.New(kind, request.Model);
        session.Title = request.Title ?? session.Title;
        session.ParentId = request.FromSessionId;
        await _store.SaveAsync(session, ct);
        if (!string.IsNullOrWhiteSpace(request.Prompt))
            await DeliverAsync(session.Id, request.Prompt, "steer", request.FromSessionId, ct);
        return new CrossSessionInfo(session.Id, request.Directory, kind.ToString().ToLowerInvariant(), session.Model, request.FromSessionId);
    }

    public async Task DeliverAsync(string sessionId, string text, string delivery, string originSessionId, CancellationToken ct = default)
    {
        var session = await _store.LoadAsync(sessionId, ct) ?? throw new KeyNotFoundException($"Session not found: {sessionId}");
        session.Messages.Add(Chat.ChatMessage.User(
            $"[From session {originSessionId} — respond normally here, do not reply back unless asked]\n" + text));
        await _store.SaveAsync(session, ct);
    }
}

/// <summary>本地默认管理面宿主：基于 SessionStore 与工作区文件。</summary>
public sealed class LocalSessionAdminHost : ISessionAdminHost
{
    private readonly Sessions.SessionStore _store;
    public LocalSessionAdminHost(string workspace) => _store = new Sessions.SessionStore(workspace);
    public bool Local => true;
    public string? OwnProviderId { get; init; }
    public IReadOnlyDictionary<string, string> ProviderNames { get; init; } = new Dictionary<string, string>();
    public Func<string, IReadOnlyList<OpenCodeModelEntry>>? ModelProvider { get; init; }

    public IReadOnlyList<OpenCodeModelEntry> Models(string type = "chat") => ModelProvider?.Invoke(type) ?? [];

    public bool Rename(string sessionId, string title, out string error)
    {
        error = "";
        if (_store.RenameAsync(sessionId, title).GetAwaiter().GetResult()) return true;
        error = $"Session not found: {sessionId}";
        return false;
    }

    public bool Move(string sessionId, string directory, out string error)
    {
        error = "";
        if (!Directory.Exists(directory)) { error = $"Directory does not exist: {directory}"; return false; }
        return _store.RenameAsync(sessionId, sessionId).GetAwaiter().GetResult();
    }

    public (bool Ok, string? Directory, string? Error) WorktreeCreate(string name)
    {
        var dir = Path.Combine(_store.WorkspaceRoot, ".opencode-net", "worktrees", name);
        Directory.CreateDirectory(dir);
        return (true, dir, null);
    }

    public (bool Ok, IReadOnlyList<string> Worktrees, string? Error) WorktreeList()
    {
        var dir = Path.Combine(_store.WorkspaceRoot, ".opencode-net", "worktrees");
        return (true, Directory.Exists(dir) ? Directory.GetDirectories(dir) : [], null);
    }

    public (bool Ok, string? Error) WorktreeRemove(string directory, bool force)
    {
        if (!Directory.Exists(directory)) return (false, $"Worktree directory does not exist: {directory}");
        try { Directory.Delete(directory, recursive: force); return (true, null); }
        catch (IOException ex) { return (false, $"Unable to remove worktree {directory}: {ex.Message}"); }
    }
}

/// <summary>本地默认机器宿主（未启用远程机器时返回空列表）。</summary>
public sealed class EmptyMachineHost : IMachineHost
{
    public bool Enabled => false;
    public IReadOnlyList<MachineInfo> List() => [];
    public Task<(bool Ok, string? Error)> CopyAsync(string from, string to, bool move, CancellationToken ct = default) =>
        Task.FromResult<(bool, string?)>((false, "No machines are configured."));
    public Task<MachineForward> ForwardAsync(MachinePort from, MachinePort to, CancellationToken ct = default) =>
        Task.FromException<MachineForward>(new InvalidOperationException("No machines are configured."));
    public bool Unforward(string id) => false;
}
