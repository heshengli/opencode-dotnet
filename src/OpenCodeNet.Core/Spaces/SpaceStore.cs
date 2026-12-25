using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using OpenCodeNet.Persistence;

namespace OpenCodeNet.Core.Spaces;

public sealed record SpaceChange(string Space, string Key, string? Value);
public sealed record SpaceEntry(string Key, string? Value, long Revision);
public sealed record SpaceWriteHead(string Space, long Revision, string Cursor);
public sealed record SpacePage(
    string Type, string Space, string Epoch, long Revision,
    IReadOnlyList<SpaceEntry> Entries, IReadOnlyList<string> Deleted,
    string Cursor, string? Next = null);
public sealed record SpaceReadResult(long Head, bool Continued, IReadOnlyList<SpaceEntry> Rows);
public sealed record SpaceEvent(string Type, string Space, string Key, string? Value, long Revision);

/// <summary>对齐 packages/core/src/space.ts 的 From。</summary>
public abstract record SpaceFrom
{
    public sealed record Delta(long Since, bool Full) : SpaceFrom;
    public sealed record Snapshot(long Since, long? Until) : SpaceFrom;
}

/// <summary>
/// 对齐 origin/dev core/space.ts + server/space-store.ts：
/// 客户端命名空间状态（revision/floor/epoch/tombstone/delta+snapshot 同步/流订阅）。
/// </summary>
public sealed partial class SpaceStore
{
    private const string Meta = "";
    public const int MaxValueBytes = 1024 * 1024;
    public const int MaxChanges = 1024;
    public const int MaxSpaces = 100;
    public const int BatchSize = 500;
    public const int PurgeInterval = 64;
    public const int TombstoneLimit = 10_000;

    private readonly object _gate = new();
    private readonly StructuredDatabase _db;
    private readonly List<Action<SpaceEvent>> _listeners = [];
    private readonly Dictionary<string, AttachedStream> _streams = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _deletes = new(StringComparer.Ordinal);
    private string _epoch;

    [GeneratedRegex(@"^[A-Za-z0-9._-]{1,128}$")]
    private static partial Regex NamePattern();

    public SpaceStore(StructuredDatabase db)
    {
        _db = db;
        _epoch = ReadOrCreateEpoch();
    }

    public string Epoch { get { lock (_gate) return _epoch; } }

    private string ReadOrCreateEpoch()
    {
        var existing = _db.Scalar<string?>(
            "SELECT value FROM space WHERE space=$m AND key='epoch'", ("$m", Meta));
        if (!string.IsNullOrEmpty(existing)) return existing;
        var fresh = Guid.NewGuid().ToString();
        _db.Run("INSERT OR IGNORE INTO space (space, key, value, revision) VALUES ($m, 'epoch', $v, 0)",
            ("$m", Meta), ("$v", fresh));
        return _db.Scalar<string>("SELECT value FROM space WHERE space=$m AND key='epoch'", ("$m", Meta)) ?? fresh;
    }

    public string ResetEpoch()
    {
        lock (_gate)
        {
            _epoch = Guid.NewGuid().ToString();
            _db.Run("""
                INSERT INTO space (space, key, value, revision) VALUES ($m, 'epoch', $v, 0)
                ON CONFLICT(space, key) DO UPDATE SET value=$v
                """, ("$m", Meta), ("$v", _epoch));
            return _epoch;
        }
    }

    public static void ValidateName(string space)
    {
        if (!NamePattern().IsMatch(space))
            throw new ArgumentException("Invalid space name", nameof(space));
    }

    public static void ValidateKey(string key)
    {
        if (string.IsNullOrEmpty(key) || Encoding.UTF8.GetByteCount(key) > 1024)
            throw new ArgumentException("Invalid space key", nameof(key));
    }

    private static long ComputeNext(StructuredDatabase db, string space) =>
        db.Scalar<long>("SELECT coalesce(max(revision), 0) + 1 FROM space WHERE space=$s", ("$s", space));

    private static long? Set(StructuredDatabase db, string space, string key, string value)
    {
        var revision = ComputeNext(db, space);
        db.Run("""
            INSERT INTO space (space, key, value, revision) VALUES ($s, $k, $v, $r)
            ON CONFLICT(space, key) DO UPDATE SET value=$v, revision=$r
            """, ("$s", space), ("$k", key), ("$v", value), ("$r", revision));
        return revision;
    }

    private static long? Remove(StructuredDatabase db, string space, string key)
    {
        var revision = ComputeNext(db, space);
        var affected = db.Run("""
            UPDATE space SET value=NULL, revision=$r
            WHERE space=$s AND key=$k AND value IS NOT NULL
            """, ("$r", revision), ("$s", space), ("$k", key));
        return affected > 0 ? revision : null;
    }

    public long Head(string space) =>
        _db.Scalar<long>("SELECT coalesce(max(revision), 0) FROM space WHERE space=$s", ("$s", space));

    public long Floor(string space) =>
        _db.Scalar<string?>("SELECT value FROM space WHERE space=$m AND key=$k",
            ("$m", Meta), ("$k", "floor:" + space)) is { } v && long.TryParse(v, out var n) ? n : 0;

    public void Purge(string space, int limit = TombstoneLimit) => _db.InTransaction<object?>(() =>
    {
        var tombstones = "space=$s AND value IS NULL";
        var stored = _db.Scalar<long>("SELECT count(*) FROM space WHERE " + tombstones, ("$s", space));
        if (stored > limit)
        {
            var purged = _db.Scalar<long?>($"""
                SELECT revision FROM space WHERE {tombstones}
                ORDER BY revision LIMIT 1 OFFSET {stored - limit - 1}
                """, ("$s", space));
            if (purged is not null)
            {
                _db.Run("DELETE FROM space WHERE " + tombstones + " AND revision <= $r",
                    ("$s", space), ("$r", purged.Value));
                _db.Run("""
                    INSERT INTO space (space, key, value, revision) VALUES ($m, $k, $v, 0)
                    ON CONFLICT(space, key) DO UPDATE SET value=$v
                    """, ("$m", Meta), ("$k", "floor:" + space), ("$v", purged.Value.ToString()));
            }
        }
        return null;
    });

    /// <summary>
    /// 事务内按请求顺序应用变更；字符串设置、null 删除；返回实际写入与每个空间（按首次出现顺序）的 head。
    /// </summary>
    public (IReadOnlyList<SpaceEntry> Written, IReadOnlyList<SpaceWriteHead> Heads) Write(
        IReadOnlyList<SpaceChange> changes)
    {
        if (changes.Count == 0 || changes.Count > MaxChanges)
            throw new ArgumentException($"Changes must be between 1 and {MaxChanges}");
        var bytes = changes.Sum(c => c.Value is null ? 0 : Encoding.UTF8.GetByteCount(c.Value));
        if (bytes > MaxValueBytes)
            throw new ArgumentException("Values exceed 1 MiB of UTF-8 in total");
        foreach (var c in changes) { ValidateName(c.Space); ValidateKey(c.Key); }

        List<(string Space, SpaceEntry Entry)> writtenRows;
        List<SpaceWriteHead> heads;
        Action<SpaceEvent>[] listeners;
        lock (_gate)
        {
            var committed = _db.InTransaction(() =>
            {
                var rows = new List<(string Space, SpaceEntry Entry)>();
                foreach (var c in changes)
                {
                    var revision = c.Value is null ? Remove(_db, c.Space, c.Key) : Set(_db, c.Space, c.Key, c.Value);
                    if (revision is not null) rows.Add((c.Space, new SpaceEntry(c.Key, c.Value, revision.Value)));
                }
                // 按空间首次出现顺序返回其写入后的 head。
                var resultHeads = new List<SpaceWriteHead>();
                var order = new List<string>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var c in changes) if (seen.Add(c.Space)) order.Add(c.Space);
                foreach (var space in order)
                {
                    var rev = rows.Where(w => w.Space == space).Select(w => w.Entry.Revision).DefaultIfEmpty(0).Max();
                    if (rev == 0) rev = Head(space);
                    resultHeads.Add(new SpaceWriteHead(space, rev, $"{_epoch}.{rev}"));
                }
                return (rows, resultHeads);
            });
            writtenRows = committed.rows;
            heads = committed.resultHeads;

            foreach (var row in writtenRows.Where(w => w.Entry.Value is null).GroupBy(w => w.Space))
            {
                var since = (_deletes.TryGetValue(row.Key, out var prior) ? prior : PurgeInterval - 1) + row.Count();
                if (since >= PurgeInterval)
                {
                    try { Purge(row.Key); _deletes[row.Key] = 0; }
                    catch { /* purge 失败不得阻断监听器 */ }
                }
                else _deletes[row.Key] = since;
            }

            listeners = [.. _listeners];
            foreach (var (space, entry) in writtenRows)
            {
                var ev = new SpaceEvent(entry.Value is null ? "experimental.space.deleted" : "experimental.space.updated",
                    space, entry.Key, entry.Value, entry.Revision);
                foreach (var listener in listeners)
                {
                    try { listener(ev); } catch { /* 忽略监听器异常 */ }
                }
                foreach (var stream in _streams.Values.ToArray()) Deliver(stream, ev);
            }
        }
        return (writtenRows.Select(w => w.Entry).ToList(), heads);
    }

    /// <summary>对齐 SpaceRows.read：单快照语义的 head/continued/rows。</summary>
    public SpaceReadResult Read(string space, SpaceFrom from, int limit)
    {
        var head = Head(space);
        var floor = Floor(space);
        var continued = from switch
        {
            SpaceFrom.Delta d => head >= d.Since && floor <= d.Since,
            SpaceFrom.Snapshot snap => snap.Until is null || head >= snap.Until.Value,
            _ => false,
        };
        var rows = _db.QueryAll(
            "SELECT key, value, revision FROM space WHERE space=$s ORDER BY revision",
            r => new SpaceEntry(r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), r.GetInt64(2)),
            ("$s", space));

        IEnumerable<SpaceEntry> selection;
        if (from is SpaceFrom.Snapshot s)
        {
            var since = continued ? s.Since : 0;
            var until = continued ? (s.Until ?? head) : head;
            selection = rows.Where(r => r.Value is not null && r.Revision > since && r.Revision <= until);
        }
        else if (from is SpaceFrom.Delta d)
        {
            if (continued)
                selection = rows.Where(r => r.Revision > d.Since);
            else if (d.Full)
                selection = rows.Where(r => r.Revision > head || (r.Value is not null && r.Revision <= head));
            else
                selection = rows.Where(r => r.Revision > head);
        }
        else selection = [];

        return new SpaceReadResult(head, continued, selection.Take(limit).ToList());
    }

    public static (long Since, long? Until)? ParseCursor(string epoch, string? cursor)
    {
        if (cursor is null || !cursor.StartsWith(epoch + ".", StringComparison.Ordinal)) return null;
        var parts = cursor[(epoch.Length + 1)..].Split('.');
        if (parts.Length is < 1 or > 2 || !parts.All(p => Regex.IsMatch(p, @"^\d+$") && long.TryParse(p, out _))) return null;
        return (long.Parse(parts[0]), parts.Length == 2 ? long.Parse(parts[1]) : null);
    }

    private SpacePage Page(string space, string? cursor, int limit)
    {
        var position = cursor is null ? null : ParseCursor(_epoch, cursor);
        SpaceFrom from = position is null ? new SpaceFrom.Snapshot(0, null)
            : position.Value.Until is not null
                ? position.Value.Since > position.Value.Until.Value
                    ? new SpaceFrom.Snapshot(0, null)
                    : new SpaceFrom.Snapshot(position.Value.Since, position.Value.Until)
                : new SpaceFrom.Delta(position.Value.Since, true);
        var read = Read(space, from, limit + 1);
        var more = read.Rows.Count > limit;
        var kept = read.Rows.Take(limit).ToList();

        if (read.Continued && from is SpaceFrom.Delta d)
        {
            var revision = kept.Count > 0 ? kept[^1].Revision : d.Since;
            var cur = $"{_epoch}.{revision}";
            return new SpacePage("delta", space, _epoch, revision, Entries(kept), Deleted(kept), cur,
                more ? cur : null);
        }
        var since = read.Continued && from is SpaceFrom.Snapshot sf ? sf.Since : 0;
        var until = read.Continued && from is SpaceFrom.Snapshot snapshot && snapshot.Until is not null
            ? snapshot.Until.Value : read.Head;
        var rev = more ? (kept.Count > 0 ? kept[^1].Revision : since) : until;
        var cursorOut = $"{_epoch}.{rev}";
        var next = more ? $"{_epoch}.{rev}.{until}" : read.Head > until ? $"{_epoch}.{until}" : null;
        return new SpacePage("snapshot", space, _epoch, rev, Entries(kept), [], cursorOut, next);
    }

    private static List<SpaceEntry> Entries(IEnumerable<SpaceEntry> rows) =>
        rows.Where(r => r.Value is not null).Select(r => r with { Value = r.Value! }).ToList();

    private static List<string> Deleted(IEnumerable<SpaceEntry> rows) =>
        rows.Where(r => r.Value is null).Select(r => r.Key).ToList();

    public IReadOnlyList<SpacePage> Sync(IReadOnlyList<(string Space, string? Cursor)> spaces)
    {
        if (spaces.Count == 0 || spaces.Count > MaxSpaces)
            throw new ArgumentException($"Spaces must be between 1 and {MaxSpaces}");
        if (spaces.Select(s => s.Space).Distinct(StringComparer.Ordinal).Count() != spaces.Count)
            throw new ArgumentException("Each space may appear only once");
        var pages = new List<SpacePage>();
        var budget = BatchSize;
        lock (_gate)
        {
            foreach (var (space, cursor) in spaces)
            {
                if (budget == 0) break;
                var next = Page(space, cursor, budget);
                budget -= next.Entries.Count + next.Deleted.Count;
                pages.Add(next);
            }
        }
        return pages;
    }

    private sealed class Subscription
    {
        public long Covered;
        public List<SpaceEvent>? Pending = [];
    }

    private sealed class AttachedStream
    {
        public required Action<SpaceEvent> Send;
        public Dictionary<string, Subscription> Spaces = new(StringComparer.Ordinal);
    }

    private void Deliver(AttachedStream stream, SpaceEvent ev)
    {
        if (!stream.Spaces.TryGetValue(ev.Space, out var subscription)) return;
        if (subscription.Pending is not null)
        {
            subscription.Pending.Add(ev);
            return;
        }
        if (ev.Revision > subscription.Covered) SafeSend(stream.Send, ev);
    }

    private static void SafeSend(Action<SpaceEvent> send, SpaceEvent ev)
    {
        try { send(ev); } catch { /* 忽略单流发送异常 */ }
    }

    private static SpaceEvent Resync(string space) => new("experimental.space.resync", space, "", null, 0);

    public void Attach(string stream, Action<SpaceEvent> send)
    {
        lock (_gate) _streams[stream] = new AttachedStream { Send = send };
    }

    public void Detach(string stream)
    {
        lock (_gate) _streams.Remove(stream);
    }

    public bool Subscribe(string stream, IReadOnlyList<(string Space, string? Cursor)> spaces)
    {
        if (spaces.Count == 0 || spaces.Count > MaxSpaces)
            throw new ArgumentException($"Spaces must be between 1 and {MaxSpaces}");
        if (spaces.Select(s => s.Space).Distinct(StringComparer.Ordinal).Count() != spaces.Count)
            throw new ArgumentException("Each space may appear only once");
        lock (_gate)
        {
            if (!_streams.TryGetValue(stream, out var attached)) return false;
            var created = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var subs = spaces.Select(s =>
            {
                var sub = new Subscription();
                attached.Spaces[s.Space] = sub;
                return (s.Space, s.Cursor, Sub: sub);
            }).ToList();
            var budget = BatchSize;
            foreach (var (space, cursor, sub) in subs)
            {
                var position = ParseCursor(_epoch, cursor);
                var events = new List<SpaceEvent>();
                var covered = 0L;
                if (budget > 0 && position is not null && position.Value.Until is null)
                {
                    var read = Read(space, new SpaceFrom.Delta(position.Value.Since, false), budget + 1);
                    if (read.Continued && read.Rows.Count <= budget)
                    {
                        covered = read.Rows.Count > 0 ? read.Rows[^1].Revision : position.Value.Since;
                        foreach (var row in read.Rows)
                            events.Add(new SpaceEvent(
                                row.Value is null ? "experimental.space.deleted" : "experimental.space.updated",
                                space, row.Key, row.Value, row.Revision));
                    }
                    else events.Add(Resync(space));
                }
                else events.Add(Resync(space));
                budget = Math.Max(0, budget - events.Count);
                if (sub.Pending is null) continue;
                sub.Covered = covered;
                foreach (var ev in events)
                    if (attached.Spaces.GetValueOrDefault(space) == sub) SafeSend(attached.Send, ev);
                while (sub.Pending.Count > 0 && attached.Spaces.GetValueOrDefault(space) == sub)
                {
                    var ev = sub.Pending[0];
                    sub.Pending.RemoveAt(0);
                    if (ev.Revision > sub.Covered) SafeSend(attached.Send, ev);
                }
                if (sub.Pending is not null && attached.Spaces.GetValueOrDefault(space) == sub)
                    sub.Pending = null;
            }
            return true;
        }
    }

    public bool Unsubscribe(string stream, IReadOnlyList<string> spaces)
    {
        if (spaces.Count == 0 || spaces.Count > MaxSpaces)
            throw new ArgumentException($"Spaces must be between 1 and {MaxSpaces}");
        if (spaces.Distinct(StringComparer.Ordinal).Count() != spaces.Count)
            throw new ArgumentException("Each space may appear only once");
        lock (_gate)
        {
            if (!_streams.TryGetValue(stream, out var attached)) return false;
            foreach (var space in spaces) attached.Spaces.Remove(space);
            return true;
        }
    }

    public Action Listen(Action<SpaceEvent> listener)
    {
        lock (_gate) _listeners.Add(listener);
        return () => { lock (_gate) _listeners.Remove(listener); };
    }
}
