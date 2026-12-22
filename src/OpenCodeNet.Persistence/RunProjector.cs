using System.Text.Json;

namespace OpenCodeNet.Persistence;

public sealed record SessionRunState(
    string SessionId,
    long LastSeq,
    bool Ringing,
    bool Claimed,
    string? OwnerId,
    DateTimeOffset? LeaseUntil,
    int Pending,
    string Status,
    IReadOnlyList<string> RecentEvents);

public sealed record RunSnapshot(string SessionId, long Seq, string StateJson, DateTimeOffset At);

/// <summary>
/// 把 append-only run_events 投影成 session 运行状态。
/// 对应 OpenCode projector.ts 的教学版：事件是事实，投影是可丢弃的视图。
/// </summary>
public static class RunProjector
{
    public static SessionRunState Project(
        string sessionId,
        IEnumerable<RunEventRecord> events,
        bool upcast = true,
        RunSnapshot? snapshot = null)
    {
        var source = upcast ? RunEventUpcaster.UpcastAll(events) : events;
        var lastSeq = 0L;
        var ringing = false;
        var claimed = false;
        string? owner = null;
        DateTimeOffset? leaseUntil = null;
        var pending = 0;
        var recent = new List<string>();

        if (snapshot is not null)
        {
            var baseState = JsonSerializer.Deserialize<SessionRunState>(snapshot.StateJson)
                ?? throw new JsonException("snapshot state 无效");
            lastSeq = Math.Max(lastSeq, snapshot.Seq);
            ringing = baseState.Ringing;
            claimed = baseState.Claimed;
            owner = baseState.OwnerId;
            leaseUntil = baseState.LeaseUntil;
            pending = baseState.Pending;
            recent = baseState.RecentEvents.ToList();
        }

        foreach (var ev in source.OrderBy(e => e.Seq))
        {
            lastSeq = Math.Max(lastSeq, ev.Seq);
            recent.Add(ev.Type);
            if (recent.Count > 20) recent.RemoveAt(0);

            switch (ev.Type)
            {
                case "run.enqueued":
                    pending++;
                    ringing = true;
                    break;
                case "run.claimed":
                    claimed = true;
                    ringing = false;
                    owner = ReadString(ev.Payload, "ownerId");
                    leaseUntil = ReadDate(ev.Payload, "leaseUntil");
                    break;
                case "run.delivered":
                    pending = Math.Max(0, pending - 1);
                    break;
                case "run.cancelled":
                    pending = 0;
                    claimed = false;
                    ringing = false;
                    owner = null;
                    leaseUntil = null;
                    break;
                case "run.recovered":
                    claimed = false;
                    ringing = true;
                    owner = null;
                    leaseUntil = null;
                    break;
                case "run.idle":
                    claimed = false;
                    ringing = false;
                    owner = null;
                    leaseUntil = null;
                    break;
            }
        }

        var status = claimed ? "running" : ringing ? "ringing" : pending > 0 ? "pending" : "idle";
        return new SessionRunState(sessionId, lastSeq, ringing, claimed, owner, leaseUntil, pending, status, recent);
    }

    private static string? ReadString(string json, string name)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static DateTimeOffset? ReadDate(string json, string name)
    {
        var value = ReadString(json, name);
        return string.IsNullOrWhiteSpace(value) || !DateTimeOffset.TryParse(value, out var parsed) ? null : parsed;
    }
}
