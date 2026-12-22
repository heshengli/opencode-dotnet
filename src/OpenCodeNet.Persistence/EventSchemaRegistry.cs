using System.Text.Json.Nodes;

namespace OpenCodeNet.Persistence;

public sealed record EventSchemaDescriptor(
    string Type,
    int Version,
    string Description,
    IReadOnlyList<string> RequiredFields,
    int? UpcastToVersion = null);

public sealed record EventValidationResult(bool IsValid, IReadOnlyList<string> Errors)
{
    public static EventValidationResult Ok() => new(true, []);
    public static EventValidationResult Fail(string error) => new(false, [error]);
}

/// <summary>
/// run 事件 schema 注册表：集中登记类型、版本、必填字段与升迁目标。
/// 对应 OpenCode schema/event-manifest 的教学版。
/// </summary>
public static class EventSchemaRegistry
{
    private static readonly IReadOnlyList<EventSchemaDescriptor> Descriptors =
    [
        new("run.enqueued", 1, "输入进入 inbox", ["Id", "Delivery", "Text"]),
        new("run.delivered", 1, "请求已完成（旧版）", ["requestId"], 2),
        new("run.delivered", 2, "请求已由某 owner 完成", ["requestId", "ownerId"]),
        new("run.cancelled", 1, "session 取消", []),
        new("run.claimed", 1, "旧版认领，无 owner 信息", [], 2),
        new("run.claimed", 2, "带 owner 与租约的认领", ["ownerId", "leaseUntil"]),
        new("run.idle", 1, "旧版空闲，无 owner 信息", [], 2),
        new("run.idle", 2, "指定 owner 释放租约", ["ownerId"]),
        new("run.recovered", 1, "旧版崩溃恢复", [], 2),
        new("run.recovered", 2, "崩溃恢复并清空 owner/lease", []),
        new("run.archived", 1, "旧事件已归档", ["cutoff", "archived"]),
        new("run.compacted", 1, "归档事件已快照压缩", ["cutoff", "status"]),
    ];

    public static IReadOnlyList<EventSchemaDescriptor> All => Descriptors;

    public static EventSchemaDescriptor? Get(string type, int version) =>
        Descriptors.FirstOrDefault(d => d.Type == type && d.Version == version);

    public static EventSchemaDescriptor? Current(string type) =>
        Descriptors.Where(d => d.Type == type).OrderByDescending(d => d.Version).FirstOrDefault();

    public static bool CanRead(string type, int version)
    {
        var descriptor = Get(type, version);
        if (descriptor is null) return false;
        var current = Current(type);
        return current is not null && version <= current.Version;
    }

    public static EventValidationResult Validate(RunEventRecord ev, bool upcast = true)
    {
        var record = upcast ? RunEventUpcaster.Upcast(ev) : ev;
        var descriptor = Get(record.Type, record.Version);
        if (descriptor is null)
            return EventValidationResult.Fail($"未知事件 schema: {record.Type} v{record.Version}");

        if (JsonNode.Parse(record.Payload) is not JsonObject payload)
            return EventValidationResult.Fail("payload 不是 JSON object");

        var errors = new List<string>();
        foreach (var field in descriptor.RequiredFields)
        {
            if (!payload.TryGetPropertyValue(field, out var value) || value is null)
                errors.Add($"缺少必填字段: {field}");
        }
        return errors.Count == 0 ? EventValidationResult.Ok() : new EventValidationResult(false, errors);
    }
}
