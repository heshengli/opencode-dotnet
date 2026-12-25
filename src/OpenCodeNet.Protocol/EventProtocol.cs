using System.Text.Json;

namespace OpenCodeNet.Protocol;

/// <summary>
/// 上游 groups/event.ts 的 V2Event 契约：事件流订阅查询、服务端事件判定与 SSE 事件格式。
/// </summary>
public static class EventProtocol
{
    public const string ServerConnected = "server.connected";
    public const string RpcPrefix = "rpc.";

    /// <summary>上游 V2Event 结构：id/created/type/data + 可选 metadata/location。</summary>
    public sealed record V2Event(
        string Id,
        double Created,
        string Type,
        IReadOnlyDictionary<string, object?> Data,
        IReadOnlyDictionary<string, object?>? Metadata = null,
        string? Location = null);

    /// <summary>上游 EventSubscribeQuery.types：仅推送指定类型 + server.connected；未指定则全量。</summary>
    public sealed record EventSubscribeQuery(IReadOnlyList<string>? Types = null)
    {
        /// <summary>上游 EventSubscribeQuery.types：仅推送指定类型 + server.connected + 全部 rpc.*；未指定则全量。</summary>
        public bool Allows(string eventType) =>
            Types is null || Types.Count == 0 || eventType == ServerConnected ||
            eventType.StartsWith(RpcPrefix, StringComparison.Ordinal) ||
            Types.Contains(eventType, StringComparer.Ordinal);
    }

    /// <summary>上游 isOpenCodeEvent：server.connected、rpc.* 或已注册的 native 事件。</summary>
    public static bool IsOpenCodeEvent(string type, IReadOnlySet<string>? nativeDefinitions = null) =>
        type == ServerConnected ||
        type.StartsWith(RpcPrefix, StringComparison.Ordinal) ||
        (nativeDefinitions?.Contains(type) ?? false);

    /// <summary>序列化为 SSE 的 data 行（不含结尾换行）。</summary>
    public static string ToSseData(V2Event ev) => "data: " + JsonSerializer.Serialize(new
    {
        id = ev.Id,
        created = ev.Created,
        type = ev.Type,
        data = ev.Data,
        metadata = ev.Metadata,
        location = ev.Location,
    });

    /// <summary>从 SSE data 行解析 V2Event；非事件行返回 null。</summary>
    public static V2Event? ParseSseData(string line)
    {
        var payload = line.StartsWith("data:", StringComparison.Ordinal) ? line[5..].Trim() : line.Trim();
        if (payload.Length == 0 || payload == "[DONE]") return null;
        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var id = root.TryGetProperty("id", out var i) ? i.GetString() ?? "" : "";
            var created = root.TryGetProperty("created", out var c) && c.TryGetDouble(out var d) ? d : 0;
            var type = root.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "";
            var data = root.TryGetProperty("data", out var da) && da.ValueKind == JsonValueKind.Object
                ? da.EnumerateObject().ToDictionary(p => p.Name, p => (object?)CloneValue(p.Value), StringComparer.Ordinal)
                : new Dictionary<string, object?>();
            var metadata = root.TryGetProperty("metadata", out var meta) && meta.ValueKind == JsonValueKind.Object
                ? meta.EnumerateObject().ToDictionary(p => p.Name, p => (object?)CloneValue(p.Value), StringComparer.Ordinal)
                : null;
            var location = root.TryGetProperty("location", out var loc) ? loc.GetString() : null;
            return new V2Event(id, created, type, data, metadata, location);
        }
        catch (JsonException) { return null; }
    }

    private static JsonElement CloneValue(JsonElement element) => element.Clone();
}
