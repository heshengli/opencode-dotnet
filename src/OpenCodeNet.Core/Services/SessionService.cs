using OpenCodeNet.Core.Agents;
using OpenCodeNet.Core.Sessions;

namespace OpenCodeNet.Core.Services;

/// <summary>
/// 对应 OpenCode session group 的轻量服务层：
/// list / get / delete / export / import / stats，CLI 与 Desktop 可共用。
/// </summary>
public sealed class SessionService
{
    private readonly SessionStore _store;

    public SessionService(string workspaceRoot) => _store = new SessionStore(workspaceRoot);

    public SessionService(SessionStore store) => _store = store;

    public string DirectoryPath => _store.DirectoryPath;

    public IReadOnlyList<SessionSummary> List(int? take = null)
    {
        var list = _store.List();
        return take is null ? list : list.Take(take.Value).ToList();
    }

    public Task<Session?> GetAsync(string id, CancellationToken cancellationToken = default) =>
        _store.LoadAsync(id, cancellationToken);

    public Task SaveAsync(Session session, CancellationToken cancellationToken = default) =>
        _store.SaveAsync(session, cancellationToken);

    public Session Create(AgentKind kind, string? model) => Session.New(kind, model);

    public bool Delete(string id) => _store.Delete(id);

    public Task<string> ExportAsync(string id, CancellationToken cancellationToken = default) =>
        _store.ExportAsync(id, cancellationToken);

    public Task<Session?> ImportAsync(string json, CancellationToken cancellationToken = default) =>
        _store.ImportAsync(json, cancellationToken);

    public SessionStats Stats()
    {
        var sessions = _store.List();
        var messages = sessions.Sum(s => s.MessageCount);
        return new SessionStats(sessions.Count, messages, sessions.FirstOrDefault()?.UpdatedAt);
    }
}

public sealed record SessionStats(int Sessions, int Messages, DateTimeOffset? LastUpdated);
