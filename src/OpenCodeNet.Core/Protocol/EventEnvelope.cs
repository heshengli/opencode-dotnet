namespace OpenCodeNet.Core.Protocol;

public enum EventDurability
{
    Ephemeral,
    Durable,
}

/// <summary>
/// 对齐 OpenCode schema/event 的最小事件信封：
/// 持久事件带 aggregateID / seq / version，便于重放与版本演进。
/// </summary>
public sealed record EventEnvelope(
    string Type,
    object Payload,
    DateTimeOffset At,
    EventDurability Durability = EventDurability.Ephemeral,
    string? AggregateId = null,
    long? Seq = null,
    int Version = 1)
{
    public static EventEnvelope Ephemeral(string type, object payload) =>
        new(type, payload, DateTimeOffset.UtcNow, EventDurability.Ephemeral);

    public static EventEnvelope Durable(string type, object payload, string aggregateId, long seq, int version = 1) =>
        new(type, payload, DateTimeOffset.UtcNow, EventDurability.Durable, aggregateId, seq, version);
}

/// <summary>事件总目录的 Lite 版：登记 Core 已经发出的事件类型。</summary>
public static class EventCatalog
{
    public const string ServerConnected = "server.connected";
    public const string StepStarted = "step.started";
    public const string AssistantDelta = "assistant.delta";
    public const string AssistantMessage = "assistant.message";
    public const string ToolCallStarted = "tool.call.started";
    public const string ToolCallFinished = "tool.call.finished";
    public const string ContextCompacted = "context.compacted";
    public const string PermissionAsked = "permission.asked";
    public const string PermissionReplied = "permission.replied";

    private static readonly HashSet<string> Known = new(StringComparer.Ordinal)
    {
        ServerConnected, StepStarted, AssistantDelta, AssistantMessage,
        ToolCallStarted, ToolCallFinished, ContextCompacted,
        PermissionAsked, PermissionReplied,
    };

    public static bool IsKnown(string type) => Known.Contains(type);
}
