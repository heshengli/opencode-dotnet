using System.Collections.Concurrent;
using System.Text.Json;
using OpenCodeNet.Core.Agents;
using OpenCodeNet.Core.Permissions;

namespace OpenCodeNet.Core.Acp;

public sealed class AcpSession
{
    public string Id { get; }
    public string Cwd { get; }
    public string Mode { get; set; }
    public string? Title { get; set; }
    public List<(string Role, string Text)> History { get; } = [];

    public AcpSession(string id, string cwd, string mode = "build", string? title = null,
        IEnumerable<(string Role, string Text)>? history = null)
    {
        Id = id;
        Cwd = cwd;
        Mode = mode;
        Title = title;
        if (history is not null) History.AddRange(history);
    }
}

/// <summary>
/// 本地 ACP 代理：把 ACP 会话生命周期对接到 OpenCodeNet 的会话/回复能力，
/// 并以 session/update（agent_message_chunk）流式推送 assistant 文本。
/// 对齐 packages/cli/src/acp/service.ts 的方法集与响应形状。
/// </summary>
public sealed class AcpLocalAgent
{
    private readonly Func<string, string, CancellationToken, Task<string>> _respond;
    private readonly string _version;
    private readonly PermissionService _permissions;
    private readonly AgentKind _kind;
    private readonly ConcurrentDictionary<string, AcpSession> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _cancels = new(StringComparer.Ordinal);

    public AcpLocalAgent(
        Func<string, string, CancellationToken, Task<string>> respond,
        string version = "0.4.37",
        PermissionService? permissions = null,
        AgentKind kind = AgentKind.Build)
    {
        _respond = respond;
        _version = version;
        _permissions = permissions ?? new PermissionService();
        _kind = kind;
    }

    public IReadOnlyCollection<AcpSession> Sessions => _sessions.Values.ToArray();

    public AcpServer CreateServer(IAcpPeer peer) => new((m, p, c, ct) => DispatchAsync(m, p, c, ct));

    public async Task<JsonElement?> DispatchAsync(
        string method, JsonElement @params, IAcpPeer peer, CancellationToken ct = default)
    {
        switch (method)
        {
            case AcpMethods.Initialize:
            {
                var caps = AcpCapabilities.Parse(AcpJson.Prop(@params, "clientCapabilities"));
                ClientCapabilities = caps;
                return JsonSerializer.SerializeToElement(new
                {
                    protocolVersion = 1,
                    agentInfo = new { name = "OpenCodeNet", version = _version },
                    agentCapabilities = new
                    {
                        promptCapabilities = new { image = true, embeddedContext = true, audio = false },
                        sessionCapabilities = new { list = true, resume = true, fork = true },
                        mcpCapabilities = new { http = true, sse = false },
                    },
                    authentication = new
                    {
                        methods = new[] { new { id = "opencode-login", name = "OpenCode login", description = "Sign in to OpenCode" } },
                    },
                }, AcpJson.Opts);
            }

            case AcpMethods.Authenticate:
                return JsonSerializer.SerializeToElement(new { }, AcpJson.Opts);

            case AcpMethods.NewSession:
            {
                var cwd = AcpJson.S(@params, "cwd") ?? Directory.GetCurrentDirectory();
                var id = "ses_" + Guid.NewGuid().ToString("N")[..16];
                _sessions[id] = new AcpSession(id, cwd);
                return JsonSerializer.SerializeToElement(new { sessionId = id }, AcpJson.Opts);
            }

            case AcpMethods.ListSessions:
                return JsonSerializer.SerializeToElement(new
                {
                    sessions = _sessions.Values.Select(s => new { sessionId = s.Id, cwd = s.Cwd, title = s.Title ?? "" }).ToArray(),
                }, AcpJson.Opts);

            case AcpMethods.LoadSession:
            {
                var id = RequireSession(AcpJson.S(@params, "sessionId"));
                foreach (var (role, text) in id.History)
                {
                    await peer.NotifyAsync(AcpMethods.SessionUpdate, new
                    {
                        sessionId = id.Id,
                        update = new
                        {
                            sessionUpdate = role == "user" ? "user_message_chunk" : "agent_message_chunk",
                            content = new { type = "text", text },
                        },
                    }, ct);
                }
                return JsonSerializer.SerializeToElement(new { }, AcpJson.Opts);
            }

            case AcpMethods.Prompt:
                return await PromptAsync(@params, peer, ct);

            case AcpMethods.Cancel:
            {
                var id = RequireSession(AcpJson.S(@params, "sessionId"));
                if (_cancels.TryGetValue(id.Id, out var cts)) cts.Cancel();
                return JsonSerializer.SerializeToElement(new { }, AcpJson.Opts);
            }

            case AcpMethods.SetMode:
            {
                var id = RequireSession(AcpJson.S(@params, "sessionId"));
                var mode = AcpJson.S(@params, "modeId") ?? "build";
                id.Mode = mode;
                return JsonSerializer.SerializeToElement(new { modeId = mode }, AcpJson.Opts);
            }

            case AcpMethods.SetConfigOption:
            {
                RequireSession(AcpJson.S(@params, "sessionId"));
                return JsonSerializer.SerializeToElement(new { }, AcpJson.Opts);
            }

            case AcpMethods.ForkSession:
            {
                var parent = RequireSession(AcpJson.S(@params, "sessionId"));
                var id = "ses_" + Guid.NewGuid().ToString("N")[..16];
                _sessions[id] = new AcpSession(id, parent.Cwd, parent.Mode, parent.Title,
                    parent.History.ToList());
                return JsonSerializer.SerializeToElement(new { sessionId = id }, AcpJson.Opts);
            }

            case AcpMethods.ResumeSession:
            {
                var id = RequireSession(AcpJson.S(@params, "sessionId"));
                return JsonSerializer.SerializeToElement(new { sessionId = id.Id }, AcpJson.Opts);
            }

            case AcpMethods.CloseSession:
            case AcpMethods.DeleteSession:
            {
                var sid = AcpJson.S(@params, "sessionId");
                if (sid is not null) _sessions.TryRemove(sid, out _);
                return JsonSerializer.SerializeToElement(new { }, AcpJson.Opts);
            }

            default:
                throw new AcpException(AcpErrorCodes.MethodNotFound, $"Method not found: {method}");
        }
    }

    public AcpCapabilities ClientCapabilities { get; private set; } = new(false, false, false);

    /// <summary>由 ACP 会话发起 <c>session/request_permission</c> 双向权限询问。</summary>
    public Task<PermissionDecision> RequestPermissionAsync(
        IAcpPeer peer,
        string sessionId,
        string toolCallId,
        string toolName,
        string fingerprint,
        bool isReadOnly,
        IReadOnlyDictionary<string, object?>? input = null,
        string? message = null,
        IReadOnlyList<string>? resources = null,
        string? cwd = null,
        bool canSave = true,
        CancellationToken ct = default)
    {
        var session = RequireSession(sessionId);
        return AcpPermissionBridge.AskAsync(peer, session.Id, _permissions,
            new PermissionRequest(toolName, fingerprint, isReadOnly), _kind,
            toolCallId, input, message, resources, cwd ?? session.Cwd, canSave, ct);
    }

    /// <summary>由 ACP 会话发起 <c>elicitation/create</c> 表单询问；客户端不支持或含凭据时返回 null。</summary>
    public Task<IReadOnlyDictionary<string, object?>?> RequestFormAsync(
        IAcpPeer peer, AcpFormInfo form, CancellationToken ct = default)
    {
        var schema = AcpElicitationBridge.RequestedSchema(form, ClientCapabilities);
        if (schema is null) return Task.FromResult<IReadOnlyDictionary<string, object?>?>(null);
        return AcpElicitationBridge.AskAsync(peer, form, schema, form.SessionId, ct);
    }

    private async Task<JsonElement> PromptAsync(JsonElement @params, IAcpPeer peer, CancellationToken ct)
    {
        var session = RequireSession(AcpJson.S(@params, "sessionId"));
        var parts = AcpContent.PromptContentToParts(AcpJson.Prop(@params, "content"));
        var text = AcpContent.ExtractText(parts);
        session.History.Add(("user", text));

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _cancels[session.Id] = linked;
        string reply;
        try
        {
            reply = await _respond(session.Id, text, linked.Token);
        }
        catch (OperationCanceledException)
        {
            return JsonSerializer.SerializeToElement(new { stopReason = "cancelled" }, AcpJson.Opts);
        }
        finally { _cancels.TryRemove(session.Id, out _); }

        session.History.Add(("assistant", reply));
        await peer.NotifyAsync(AcpMethods.SessionUpdate, new
        {
            sessionId = session.Id,
            update = new
            {
                sessionUpdate = "agent_message_chunk",
                content = new { type = "text", text = reply },
            },
        }, ct);
        return JsonSerializer.SerializeToElement(new { stopReason = "end_turn" }, AcpJson.Opts);
    }

    private AcpSession RequireSession(string? id)
    {
        if (string.IsNullOrEmpty(id) || !_sessions.TryGetValue(id, out var session))
            throw new AcpException(AcpErrorCodes.SessionNotFound, $"Session not found: {id}");
        return session;
    }
}
