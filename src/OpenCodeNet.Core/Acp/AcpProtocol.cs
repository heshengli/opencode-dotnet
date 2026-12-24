using System.Text.Json;

namespace OpenCodeNet.Core.Acp;

/// <summary>ACP 方法名（对齐 @agentclientprotocol/sdk 与 packages/cli/src/acp/service.ts）。</summary>
public static class AcpMethods
{
    public const string Initialize = "initialize";
    public const string Authenticate = "authenticate";
    public const string NewSession = "session/new";
    public const string LoadSession = "session/load";
    public const string ListSessions = "session/list";
    public const string Prompt = "session/prompt";
    public const string Cancel = "session/cancel";
    public const string ForkSession = "session/fork";
    public const string ResumeSession = "session/resume";
    public const string CloseSession = "session/close";
    public const string DeleteSession = "session/delete";
    public const string SetMode = "session/set_mode";
    public const string SetConfigOption = "session/set_config_option";
    public const string RequestPermission = "session/request_permission";
    public const string SessionUpdate = "session/update";
    public const string ExtNotification = "ext/notification";
}

public static class AcpErrorCodes
{
    public const int ParseError = -32700;
    public const int InvalidRequest = -32600;
    public const int MethodNotFound = -32601;
    public const int InvalidParams = -32602;
    public const int InternalError = -32603;
    public const int ServerUnavailable = -32000;
    public const int SessionNotFound = -32002;
}

public sealed class AcpException(int code, string message, object? errorData = null) : Exception(message)
{
    public int Code { get; } = code;
    public object? ErrorData { get; } = errorData;
}

/// <summary>客户端能力解析（对齐 packages/cli/src/acp/capabilities.ts）。</summary>
public sealed record AcpCapabilities(
    bool ChildSessionUpdates,
    bool FormElicitation,
    bool Compaction)
{
    public const string ChildSessionUpdatesKey = "opencode/child-session-updates";

    public static AcpCapabilities Parse(JsonElement clientCapabilities)
    {
        if (clientCapabilities.ValueKind != JsonValueKind.Object) return new(false, false, false);
        var meta = clientCapabilities.TryGetProperty("_meta", out var m) ? m : default;
        var child = meta.ValueKind == JsonValueKind.Object && meta.TryGetProperty(ChildSessionUpdatesKey, out var c) &&
                    c.ValueKind == JsonValueKind.True;
        var elicitation = clientCapabilities.TryGetProperty("elicitation", out var e) ? e : default;
        var form = elicitation.ValueKind == JsonValueKind.Object && elicitation.TryGetProperty("form", out var f) &&
                   f.ValueKind != JsonValueKind.Null && f.ValueKind != JsonValueKind.Undefined;
        var session = clientCapabilities.TryGetProperty("session", out var s) ? s : default;
        var compaction = session.ValueKind == JsonValueKind.Object && session.TryGetProperty("compaction", out var cp) &&
                         cp.ValueKind != JsonValueKind.Null && cp.ValueKind != JsonValueKind.Undefined;
        return new AcpCapabilities(child, form, compaction);
    }
}

public sealed record AcpPromptPart(string Type, string? Text = null, string? Url = null,
    string? Filename = null, string? Mime = null, bool Synthetic = false, bool Ignored = false);

/// <summary>ACP ContentBlock ↔ PromptPart 转换（对齐 packages/cli/src/acp/content.ts）。</summary>
public static class AcpContent
{
    public static IReadOnlyList<AcpPromptPart> PromptContentToParts(JsonElement content)
    {
        var parts = new List<AcpPromptPart>();
        if (content.ValueKind != JsonValueKind.Array) return parts;
        foreach (var block in content.EnumerateArray())
        {
            if (block.ValueKind != JsonValueKind.Object) continue;
            var type = AcpJson.S(block, "type");
            switch (type)
            {
                case "text":
                {
                    var text = AcpJson.S(block, "text") ?? "";
                    var audience = block.TryGetProperty("annotations", out var a) && a.TryGetProperty("audience", out var au) && au.ValueKind == JsonValueKind.Array
                        ? au.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()).ToArray()
                        : [];
                    if (audience.Length == 1 && audience[0] == "assistant")
                        parts.Add(new AcpPromptPart("text", text, Synthetic: true));
                    else if (audience.Length == 1 && audience[0] == "user")
                        parts.Add(new AcpPromptPart("text", text, Ignored: true));
                    else
                        parts.Add(new AcpPromptPart("text", text));
                    break;
                }
                case "image":
                {
                    var mime = AcpJson.S(block, "mimeType") ?? "application/octet-stream";
                    var data = AcpJson.S(block, "data");
                    var uri = AcpJson.S(block, "uri");
                    var url = !string.IsNullOrEmpty(data) ? $"data:{mime};base64,{data}" : uri;
                    if (!string.IsNullOrEmpty(url))
                        parts.Add(new AcpPromptPart("file", Url: url, Filename: AcpJson.S(block, "name") ?? "image", Mime: mime));
                    break;
                }
                case "resource_link":
                    parts.Add(new AcpPromptPart("file", Url: AcpJson.S(block, "uri"),
                        Filename: AcpJson.S(block, "name"), Mime: AcpJson.S(block, "mimeType")));
                    break;
                case "resource":
                    if (block.TryGetProperty("resource", out var res))
                    {
                        var text = AcpJson.S(res, "text");
                        if (text is not null) parts.Add(new AcpPromptPart("text", text));
                        else if (AcpJson.S(res, "uri") is { } u)
                            parts.Add(new AcpPromptPart("file", Url: u, Filename: AcpJson.S(res, "name"), Mime: AcpJson.S(res, "mimeType")));
                    }
                    break;
            }
        }
        return parts;
    }

    public static string ExtractText(IReadOnlyList<AcpPromptPart> parts) =>
        string.Join("\n", parts.Where(p => p.Type == "text" && !p.Synthetic && !p.Ignored && p.Text is not null)
            .Select(p => p.Text));
}

public static class AcpJson
{
    public static readonly JsonSerializerOptions Opts = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    public static string? S(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;

    public static long? L(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.TryGetInt64(out var l) ? l : null;

    public static JsonElement Prop(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : default;
}
