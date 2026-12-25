using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenCodeNet.Protocol;

/// <summary>
/// 上游 @opencode/protocol errors.ts 的 43 个带标签领域错误及相关 HTTP 状态码。
/// 错误在 JSON 中以 <c>_tag</c> 区分，字段保持上游 camelCase 命名。
/// </summary>
public sealed record ProtocolErrorDefinition(string Tag, int HttpStatus, IReadOnlyList<string> Fields);

public sealed class ProtocolError : Exception
{
    public string Tag { get; }
    public int HttpStatus { get; }
    public IReadOnlyDictionary<string, object?> Details { get; }

    public ProtocolError(string tag, int httpStatus, string message, IReadOnlyDictionary<string, object?>? details = null)
        : base(message)
    {
        Tag = tag;
        HttpStatus = httpStatus;
        Details = details ?? new Dictionary<string, object?>();
    }

    public string ToJson()
    {
        var payload = new Dictionary<string, object?>(Details, StringComparer.Ordinal) { ["_tag"] = Tag, ["message"] = Message };
        return JsonSerializer.Serialize(payload);
    }

    public static ProtocolError FromJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var tag = root.TryGetProperty("_tag", out var t) ? t.GetString() ?? "UnknownError" : "UnknownError";
        var message = root.TryGetProperty("message", out var m) ? m.GetString() ?? tag : tag;
        var def = ProtocolErrorCatalog.ByTag(tag);
        var details = new Dictionary<string, object?>();
        foreach (var prop in root.EnumerateObject())
            if (prop.Name is not ("_tag" or "message"))
                details[prop.Name] = prop.Value.ValueKind switch
                {
                    JsonValueKind.String => prop.Value.GetString(),
                    JsonValueKind.Number when prop.Value.TryGetInt64(out var n) => n,
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    JsonValueKind.Null => null,
                    _ => prop.Value.GetRawText(),
                };
        return new ProtocolError(tag, def?.HttpStatus ?? 500, message, details);
    }

    public static ProtocolError Create(string tag, string message, IReadOnlyDictionary<string, object?>? details = null)
    {
        var def = ProtocolErrorCatalog.ByTag(tag) ?? throw new ArgumentException($"Unknown protocol error tag: {tag}", nameof(tag));
        return new ProtocolError(tag, def.HttpStatus, message, details);
    }
}

public static class ProtocolErrorCatalog
{
    public const string SimulationRequestTag = "SimulationRequestError";
    public static IReadOnlyList<ProtocolErrorDefinition> All { get; } =
    [
        new("LocationNotFoundError", 404, ["location"]),
        new("InvalidRequestError", 400, ["message", "kind", "field"]),
        new("RpcError", 400, ["type", "message", "data"]),
        new("RpcInternalError", 500, ["type", "message", "data"]),
        new("UnauthorizedError", 401, ["message"]),
        new("ConflictError", 409, ["message", "resource"]),
        new("SessionBusyError", 409, ["sessionID", "message"]),
        new("ServiceUnavailableError", 503, ["message", "service"]),
        new("UnknownError", 500, ["message", "ref"]),
        new("ProviderNotFoundError", 404, ["providerID", "message"]),
        new("IntegrationNotFoundError", 404, ["integrationID", "message"]),
        new("IntegrationAttemptNotFoundError", 404, ["integrationID", "attemptID", "message"]),
        new("IntegrationMethodNotFoundError", 404, ["integrationID", "methodID", "message"]),
        new("ProjectNotFoundError", 404, ["projectID", "message"]),
        new("FileNotFoundError", 404, ["path", "message"]),
        new("PluginNotFoundError", 404, ["pluginID", "message"]),
        new("AgentNotFoundError", 404, ["agentID", "message"]),
        new("SessionNotFoundError", 404, ["sessionID", "message"]),
        new("MessageNotFoundError", 404, ["sessionID", "messageID", "message"]),
        new("SkillNotFoundError", 404, ["skill", "message"]),
        new("SkillLoadError", 502, ["skill", "message"]),
        new("McpServerNotFoundError", 404, ["server", "message"]),
        new("CommandNotFoundError", 404, ["command", "message"]),
        new("CommandExecutionError", 500, ["command", "message"]),
        new("InvalidCursorError", 400, ["message"]),
        new("PermissionNotFoundError", 404, ["requestID", "message"]),
        new("PermissionSavedNotFoundError", 404, ["id", "message"]),
        new("FormNotFoundError", 404, ["id", "message"]),
        new("FormAlreadySettledError", 409, ["id", "message"]),
        new("FormInvalidAnswerError", 400, ["id", "message"]),
        new("ForbiddenError", 403, ["message"]),
        new("PtyNotFoundError", 404, ["ptyID", "message"]),
        new("PtyFeatureUnsupportedError", 501, ["feature", "message"]),
        new("ShellNotFoundError", 404, ["id", "message"]),
        new("ModelNotFoundError", 404, ["providerID", "modelID", "message"]),
        new("UnsupportedModelError", 422, ["providerID", "modelID", "capability", "message"]),
        new("ProviderRequestError", 502, ["providerID", "reason", "message", "status", "retryAfterMs"]),
        new("AutomationNotFoundError", 404, ["automationID", "message"]),
        new("VideoNotFoundError", 404, ["videoID", "message"]),
        new("BlobNotFoundError", 404, ["blobID", "message"]),
        new("ArtifactNotFoundError", 404, ["artifactID", "message"]),
        new("MachineNotFoundError", 404, ["machine", "message"]),
        new("PushDeviceNotFoundError", 404, ["deviceID", "message"]),
        // 组本地 TaggedError（groups/vcs.ts、groups/worktree.ts、@opencode/schema/instruction-entry.ts）
        new("VcsInitNotSupportedError", 501, ["providerID", "message"]),
        new("WorktreeError", 400, ["name", "data"]),
        new("InstructionEntryValueTooLargeError", 413, ["actualBytes", "maxBytes", "message"]),
        new("SimulationRequestError", 500, ["method", "code", "message", "data"]),
    ];

    private static readonly Dictionary<string, ProtocolErrorDefinition> ByTagName =
        All.ToDictionary(d => d.Tag, StringComparer.Ordinal);

    public static ProtocolErrorDefinition? ByTag(string tag) =>
        ByTagName.TryGetValue(tag, out var definition) ? definition : null;

    public static IReadOnlyList<ProtocolErrorDefinition> ByStatus(int status) =>
        All.Where(d => d.HttpStatus == status).ToArray();
}

