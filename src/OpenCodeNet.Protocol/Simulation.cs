using System.Text.Json;
using System.Text.RegularExpressions;

namespace OpenCodeNet.Protocol;

/// <summary>上游 @opencode/protocol simulation.ts 的 JSON-RPC 2.0 / 握手 / 前端与后端 RPC 契约。</summary>
public static partial class Simulation
{
    public const string JsonRpcVersion = "2.0";
    public const int ProtocolVersion = 1;
    public const string DefaultSurface = "terminal";
    public const string HandshakeMethod = "simulation.handshake";

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_-]{0,63}$")]
    private static partial Regex ProviderSafeName();

    public sealed record Identity(string Name, string Version);

    public sealed record JsonRpcRequest(string Method, object? Id = null, JsonElement? Params = null, string Jsonrpc = JsonRpcVersion);

    public sealed record JsonRpcError(int Code, string Message, JsonElement? Data = null);

    public sealed record JsonRpcResponse(object? Id, JsonElement? Result = null, JsonRpcError? Error = null, string Jsonrpc = JsonRpcVersion)
    {
        public bool IsSuccess => Error is null;
    }

    /// <summary>构造成功响应；通知（id 未指定）返回 null（上游 JsonRpc.success）。</summary>
    public static JsonRpcResponse? Success(object? id, object? result)
    {
        if (id is null) return null;
        JsonElement encoded;
        try { encoded = JsonSerializer.SerializeToElement(result); }
        catch (Exception) { return null; }
        return new JsonRpcResponse(id, encoded);
    }

    /// <summary>构造失败响应；code=-32000，无 id 时用 null（上游 JsonRpc.failure）。</summary>
    public static JsonRpcResponse Failure(object? id, Exception error) =>
        new(id ?? null, Error: new JsonRpcError(-32000, error.Message));

    public static JsonRpcResponse Failure(object? id, string message) =>
        new(id ?? null, Error: new JsonRpcError(-32000, message));

    /// <summary>解析 JSON-RPC 请求；非法版本、缺 method 或 id 类型不符返回 null。</summary>
    public static JsonRpcRequest? DecodeRequest(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("jsonrpc", out var v) || v.GetString() != JsonRpcVersion) return null;
            if (!root.TryGetProperty("method", out var m) || m.ValueKind != JsonValueKind.String) return null;
            object? id = null;
            if (root.TryGetProperty("id", out var idElem))
            {
                if (idElem.ValueKind == JsonValueKind.String) id = idElem.GetString();
                else if (idElem.ValueKind == JsonValueKind.Number && idElem.TryGetInt64(out var n)) id = n;
                else if (idElem.ValueKind != JsonValueKind.Null) return null;
            }
            JsonElement? prms = root.TryGetProperty("params", out var p) ? p.Clone() : null;
            return new JsonRpcRequest(m.GetString()!, id, prms);
        }
        catch (JsonException) { return null; }
    }

    /// <summary>握手参数校验（offeredVersions 非空且唯一；required/optional capabilities 唯一；client 角色合法）。</summary>
    public sealed record HandshakeParams(
        Identity Client,
        string ExpectedRole,
        IReadOnlyList<int> OfferedVersions,
        IReadOnlyList<string> RequiredCapabilities,
        IReadOnlyList<string> OptionalCapabilities)
    {
        public static bool IsValidRole(string role) => role is "ui" or "backend";

        public bool IsValid =>
            !string.IsNullOrWhiteSpace(Client.Name) && !string.IsNullOrWhiteSpace(Client.Version) &&
            IsValidRole(ExpectedRole) &&
            OfferedVersions.Count > 0 && OfferedVersions.All(v => v > 0) &&
            OfferedVersions.Distinct().Count() == OfferedVersions.Count &&
            RequiredCapabilities.All(c => !string.IsNullOrWhiteSpace(c)) &&
            RequiredCapabilities.Distinct().Count() == RequiredCapabilities.Count &&
            OptionalCapabilities.All(c => !string.IsNullOrWhiteSpace(c)) &&
            OptionalCapabilities.Distinct().Count() == OptionalCapabilities.Count;
    }

    public sealed record HandshakeResponse(
        int ProtocolVersion,
        string Role,
        Identity Server,
        IReadOnlyList<string> Capabilities,
        string? Surface = null);

    public sealed record DispatchAction(string Role, Identity Server, IReadOnlyList<string> Capabilities, string? Surface = null);

    public sealed class HandshakeException : Exception
    {
        public string Tag { get; }
        public HandshakeException(string tag, string message) : base(message) => Tag = tag;
    }

    /// <summary>上游 Handshake.dispatch：角色/版本/必需能力三阶段校验，失败返回带标签错误。</summary>
    public static HandshakeResponse Dispatch(DispatchAction action, HandshakeParams parameters)
    {
        if (parameters.ExpectedRole != action.Role)
            throw new HandshakeException("SimulationHandshake.RoleMismatchError",
                $"Expected simulation endpoint role {parameters.ExpectedRole}, received {action.Role}");
        if (!parameters.OfferedVersions.Contains(ProtocolVersion))
            throw new HandshakeException("SimulationHandshake.UnsupportedProtocolError",
                "No mutually supported simulation protocol version");
        var installed = new HashSet<string>(action.Capabilities, StringComparer.Ordinal);
        var missing = parameters.RequiredCapabilities.Where(c => !installed.Contains(c)).ToArray();
        if (missing.Length > 0)
            throw new HandshakeException("SimulationHandshake.MissingCapabilityError",
                $"Simulation endpoint is missing required capabilities: {string.Join(", ", missing)}");
        return new HandshakeResponse(ProtocolVersion, action.Role, action.Server, installed.ToArray(), action.Surface);
    }

    /// <summary>上游 Handshake.surfaceOf：缺省 surface 视为 terminal。</summary>
    public static string SurfaceOf(string? surface) => string.IsNullOrEmpty(surface) ? DefaultSurface : surface;

    /// <summary>上游 Frontend.Capabilities（12 项 UI 核心能力）。</summary>
    public static IReadOnlyList<string> FrontendCapabilities { get; } =
    [
        "ui.type", "ui.press", "ui.enter", "ui.arrow", "ui.focus", "ui.click",
        "ui.click.semantic", "ui.mouse", "ui.resize", "ui.matches", "ui.state", "ui.snapshot",
    ];

    /// <summary>上游 Backend.Capabilities（13 项 LLM/工具后端能力）。</summary>
    public static IReadOnlyList<string> BackendCapabilities { get; } =
    [
        "llm.attach", "llm.chunk", "llm.finish", "llm.disconnect", "llm.pending", "llm.request",
        "llm.tool-input-delta", "tool.attach", "tool.update", "tool.finish", "tool.fail",
        "tool.invocation", "tool.cancel",
    ];

    /// <summary>上游 Terminal.Capabilities。</summary>
    public static IReadOnlyList<string> TerminalCapabilities { get; } =
        ["ui.capture", "ui.recording.finish", "ui.recording.pointer"];

    /// <summary>上游 Image.Capabilities。</summary>
    public static IReadOnlyList<string> ImageCapabilities { get; } =
        ["ui.captureImage", "ui.recording.finish"];

    /// <summary>上游 UiRpcs 方法集合。</summary>
    public static IReadOnlyList<string> UiRpcMethods { get; } =
    [
        HandshakeMethod, "ui.state", "ui.snapshot", "ui.matches", "ui.type", "ui.press",
        "ui.enter", "ui.arrow", "ui.focus", "ui.click", "ui.mouse", "ui.resize",
    ];

    /// <summary>上游 BackendRpcs 方法集合。</summary>
    public static IReadOnlyList<string> BackendRpcMethods { get; } =
    [
        HandshakeMethod, "llm.attach", "llm.pending", "llm.chunk", "llm.finish", "llm.disconnect",
        "tool.attach", "tool.update", "tool.finish", "tool.fail",
    ];

    /// <summary>上游 Backend.FinishReason。</summary>
    public static readonly HashSet<string> FinishReasons = new(StringComparer.Ordinal)
        { "stop", "tool-calls", "length", "content-filter" };

    public sealed record ToolRegistration(
        string Name,
        string Description,
        IReadOnlyDictionary<string, object?> InputSchema,
        string? Namespace = null,
        bool? Codemode = null)
    {
        public bool IsProviderSafeName => ProviderSafeName().IsMatch(Name);
        public bool IsProviderSafeNamespace =>
            Namespace is null || Namespace.Split('.').All(s => ProviderSafeName().IsMatch(s));
        public string ExposedName => Namespace is null ? Name : $"{Namespace.Replace(".", "_")}_{Name}";
    }

    /// <summary>上游 Backend.ToolAttachParams 校验：暴露名唯一、provider-safe、禁止直接注册 "execute"。</summary>
    public static string? ValidateToolAttach(IReadOnlyList<ToolRegistration> tools)
    {
        var names = tools.Select(t => t.ExposedName).ToArray();
        if (tools.Any(t => !t.IsProviderSafeName || !t.IsProviderSafeNamespace ||
                           !ProviderSafeName().IsMatch(t.ExposedName)))
            return "simulated tool names including namespaces must be provider-safe";
        if (names.Distinct(StringComparer.Ordinal).Count() != names.Length)
            return "simulated tool registrations must have unique exposed names";
        if (tools.Any(t => t.Name == "execute" && t.Namespace is null && t.Codemode == false))
            return "direct simulated tool name \"execute\" is reserved";
        return null;
    }

    public sealed record SemanticNode(string Id, int Element, string? Parent = null);

    /// <summary>上游 Frontend.SemanticSnapshot 校验：id/element 唯一、parent 指向已有节点、层级无环。</summary>
    public static string? ValidateSemanticSnapshot(IReadOnlyList<SemanticNode> nodes)
    {
        var ids = nodes.Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        if (ids.Count != nodes.Count) return "semantic node ids must be unique";
        if (nodes.Select(n => n.Element).Distinct().Count() != nodes.Count)
            return "semantic node elements must be unique";
        if (nodes.Any(n => n.Parent is not null && !ids.Contains(n.Parent)))
            return "semantic node parents must reference another node";
        var parents = nodes.ToDictionary(n => n.Id, n => n.Parent, StringComparer.Ordinal);
        foreach (var node in nodes)
        {
            var visited = new HashSet<string>(StringComparer.Ordinal);
            string? current = node.Id;
            while (current is not null)
            {
                if (!visited.Add(current)) return "semantic node hierarchy must be acyclic";
                parents.TryGetValue(current, out current);
            }
        }
        return null;
    }
}
