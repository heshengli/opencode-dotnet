using System.Text.Json.Nodes;

namespace OpenCodeNet.Persistence;

/// <summary>run 事件类型的当前版本号。</summary>
public static class EventVersions
{
    public const int Enqueued = 1;
    public const int Delivered = 2;
    public const int Cancelled = 1;
    public const int Claimed = 2;
    public const int Idle = 2;
    public const int Recovered = 2;
    public const int Archived = 1;
    public const int Compacted = 1;
    public const int Latest = 2;
}

/// <summary>
/// 事件升迁器：把旧版本 payload 升级到当前版本。
/// 对应 OpenCode schema/event 的 version 演进思想，但用轻量注册函数实现。
/// </summary>
public static class RunEventUpcaster
{
    private static readonly Dictionary<(string Type, int Version), Func<JsonObject, JsonObject>> Upcasters = new()
    {
        [("run.delivered", 1)] = payload =>
        {
            payload["ownerId"] = "legacy-v1";
            return payload;
        },
        [("run.claimed", 1)] = payload =>
        {
            payload["ownerId"] = "legacy-v1";
            payload["leaseUntil"] = null;
            return payload;
        },
        [("run.idle", 1)] = payload =>
        {
            payload["ownerId"] = "legacy-v1";
            return payload;
        },
        [("run.recovered", 1)] = payload =>
        {
            payload["ownerId"] = null;
            payload["leaseUntil"] = null;
            return payload;
        },
    };

    public static RunEventRecord Upcast(RunEventRecord ev)
    {
        var version = ev.Version;
        var payload = ev.Payload;

        while (version < EventVersions.Latest)
        {
            if (!Upcasters.TryGetValue((ev.Type, version), out var upcast))
                break;

            var node = JsonNode.Parse(payload) as JsonObject ?? new JsonObject();
            payload = upcast(node).ToJsonString();
            version++;
        }

        return ev with { Version = version, Payload = payload };
    }

    public static IReadOnlyList<RunEventRecord> UpcastAll(IEnumerable<RunEventRecord> events) =>
        events.Select(Upcast).ToList();
}
