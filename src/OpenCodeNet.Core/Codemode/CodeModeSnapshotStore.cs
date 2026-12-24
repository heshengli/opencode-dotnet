using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using OpenCodeNet.Persistence;

namespace OpenCodeNet.Core.Codemode;

/// <summary>一条已保存的 Code Mode REPL 快照元数据（对齐 codemode_repl_session）。</summary>
public sealed record CodeModeSnapshotRecord(
    string SessionId,
    long VisibleSeq,
    int Bytes,
    string? ModeKey,
    string? Build,
    long TimeUpdated);

/// <summary>
/// Code Mode 挂起快照的持久化存储（对齐 @opencode/core CodeModeRepl 与 codemode_repl_* 三表）：
/// - codemode_repl_session 保存每个会话最新一条空闲/挂起的 REPL 根快照；
/// - codemode_repl_blob 以「未压缩字节的 SHA-256」为键保存压缩内容寻址块；
/// - codemode_repl_blob_ref 维护会话与块的引用关系，支持 fork 时零拷贝共享并回收孤儿块。
/// </summary>
public sealed class CodeModeSnapshotStore
{
    private readonly StructuredDatabase _db;
    private readonly string _modeKey;

    public CodeModeSnapshotStore(StructuredDatabase db, string? modeKey = null)
    {
        _db = db;
        _modeKey = modeKey ?? "full:plain";
    }

    public string ModeKey => _modeKey;
    public string BuildFingerprint => CodeModeSnapshot.BuildFingerprint();

    /// <summary>保存一次挂起快照，覆盖该会话的最新根快照；返回内容寻址哈希。</summary>
    public string Save(string sessionId, CodeModeSnapshot state, long visibleSeq = 0, string? modeKey = null)
    {
        _db.EnsureSession(sessionId);
        var raw = state.ToBytes();
        var hash = Sha256(raw);
        var compressed = Compress(raw);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var mode = modeKey ?? _modeKey;
        var metadata = JsonSerializer.Serialize(new { mode, build = state.Version });

        PutBlob(raw, hash, compressed);
        _db.Run("""
            INSERT INTO codemode_repl_session (session_id, visible_seq, root_blob, bytes, metadata, time_updated)
            VALUES ($sid, $seq, $root, $bytes, $meta, $now)
            ON CONFLICT(session_id) DO UPDATE SET
              visible_seq = MAX(codemode_repl_session.visible_seq, excluded.visible_seq),
              root_blob = excluded.root_blob,
              bytes = excluded.bytes,
              metadata = excluded.metadata,
              time_updated = excluded.time_updated
            """,
            ("$sid", sessionId), ("$seq", visibleSeq), ("$root", compressed),
            ("$bytes", raw.Length), ("$meta", metadata), ("$now", now));
        _db.Run("INSERT OR IGNORE INTO codemode_repl_blob_ref (session_id, hash) VALUES ($sid, $hash)",
            ("$sid", sessionId), ("$hash", hash));
        return hash;
    }

    /// <summary>读取并反序列化会话的最新挂起快照；无记录、损坏或构建不匹配时返回 null。</summary>
    public CodeModeSnapshot? Load(string sessionId)
    {
        var raw = LoadRoot(sessionId);
        return raw is null ? null : CodeModeSnapshot.FromBytes(raw);
    }

    /// <summary>读取会话最新根快照的原始未压缩字节（含哈希校验）。</summary>
    public byte[]? LoadRoot(string sessionId)
    {
        var compressed = _db.QueryOne(
            "SELECT root_blob FROM codemode_repl_session WHERE session_id=$sid",
            r => (byte[])r["root_blob"], ("$sid", sessionId));
        return compressed is null ? null : DecompressVerified(compressed);
    }

    /// <summary>读取一条会话快照的元数据。</summary>
    public CodeModeSnapshotRecord? Get(string sessionId) => _db.QueryOne(
        "SELECT session_id, visible_seq, bytes, metadata, time_updated FROM codemode_repl_session WHERE session_id=$sid",
        ReadRecord, ("$sid", sessionId));

    /// <summary>列举所有已保存的会话快照（按更新时间倒序）。</summary>
    public IReadOnlyList<CodeModeSnapshotRecord> List() => _db.QueryAll(
        "SELECT session_id, visible_seq, bytes, metadata, time_updated FROM codemode_repl_session ORDER BY time_updated DESC",
        ReadRecord);

    /// <summary>只读检查：给定构建与模式下该会话是否没有可恢复的 REPL 状态。</summary>
    public bool IsEmpty(string sessionId, string? expectedModeKey = null, string? build = null)
    {
        var row = Get(sessionId);
        if (row is null) return true;
        var mode = expectedModeKey ?? _modeKey;
        var expectedBuild = build ?? BuildFingerprint;
        return row.ModeKey != mode || row.Build != expectedBuild;
    }

    /// <summary>删除会话的持久化 REPL 状态并回收仅由该会话引用的孤儿块。</summary>
    public void Release(string sessionId)
    {
        _db.Run("DELETE FROM codemode_repl_session WHERE session_id=$sid", ("$sid", sessionId));
        var released = _db.QueryAll(
            "SELECT hash FROM codemode_repl_blob_ref WHERE session_id=$sid",
            r => r.GetString(0), ("$sid", sessionId));
        _db.Run("DELETE FROM codemode_repl_blob_ref WHERE session_id=$sid", ("$sid", sessionId));
        DeleteOrphans(released);
    }

    /// <summary>若会话最新可见序号不小于 seq，则删除其持久化状态（用于 revert）。</summary>
    public void ReleaseFrom(string sessionId, long seq)
    {
        var row = Get(sessionId);
        if (row is null || row.VisibleSeq < seq) return;
        Release(sessionId);
    }

    /// <summary>把源会话的快照与块引用零拷贝共享给目标会话（fork）。</summary>
    public void Fork(string sourceId, string targetId, long? throughSeq = null)
    {
        if (sourceId == targetId) return;
        var row = _db.QueryOne(
            "SELECT session_id, visible_seq, bytes, metadata, time_updated FROM codemode_repl_session WHERE session_id=$sid",
            ReadRecord, ("$sid", sourceId));
        if (row is null || (throughSeq is long t && row.VisibleSeq > t)) return;
        var rawBlob = _db.QueryOne(
            "SELECT root_blob FROM codemode_repl_session WHERE session_id=$sid",
            r => (byte[])r["root_blob"], ("$sid", sourceId));
        if (rawBlob is null) return;
        _db.EnsureSession(targetId);
        _db.Run("""
            INSERT INTO codemode_repl_session (session_id, visible_seq, root_blob, bytes, metadata, time_updated)
            VALUES ($sid, $seq, $root, $bytes, $meta, $now)
            ON CONFLICT(session_id) DO UPDATE SET
              visible_seq = excluded.visible_seq,
              root_blob = excluded.root_blob,
              bytes = excluded.bytes,
              metadata = excluded.metadata,
              time_updated = excluded.time_updated
            """,
            ("$sid", targetId), ("$seq", row.VisibleSeq), ("$root", rawBlob),
            ("$bytes", row.Bytes), ("$meta", MetadataJson(row.ModeKey, row.Build)), ("$now", row.TimeUpdated));
        _db.Run("""
            INSERT OR IGNORE INTO codemode_repl_blob_ref (session_id, hash)
            SELECT $target, hash FROM codemode_repl_blob_ref WHERE session_id=$source
            """, ("$target", targetId), ("$source", sourceId));
    }

    /// <summary>写入内容寻址块；已存在则忽略，返回未压缩字节的 SHA-256。</summary>
    public string PutBlob(byte[] raw)
    {
        var hash = Sha256(raw);
        PutBlob(raw, hash, Compress(raw));
        return hash;
    }

    /// <summary>按哈希读取并校验内容寻址块；不存在或校验失败返回 null。</summary>
    public byte[]? GetBlob(string hash)
    {
        var compressed = _db.QueryOne(
            "SELECT data FROM codemode_repl_blob WHERE hash=$hash",
            r => (byte[])r["data"], ("$hash", hash));
        if (compressed is null) return null;
        try { return DecompressVerified(compressed, hash); }
        catch (InvalidDataException) { return null; }
    }

    private void PutBlob(byte[] raw, string hash, byte[] compressed)
    {
        _db.Run("INSERT OR IGNORE INTO codemode_repl_blob (hash, bytes, data) VALUES ($hash, $bytes, $data)",
            ("$hash", hash), ("$bytes", raw.Length), ("$data", compressed));
    }

    private void DeleteOrphans(IReadOnlyList<string> candidates)
    {
        foreach (var hash in candidates.Distinct(StringComparer.Ordinal))
            _db.Run("""
                DELETE FROM codemode_repl_blob
                WHERE hash=$hash AND NOT EXISTS (
                  SELECT 1 FROM codemode_repl_blob_ref WHERE hash=$hash)
                """, ("$hash", hash));
    }

    private static CodeModeSnapshotRecord ReadRecord(SqliteDataReader r)
    {
        var sid = r.GetString(0);
        var seq = r.GetInt64(1);
        var bytes = r.GetInt32(2);
        string? mode = null, build = null;
        if (!r.IsDBNull(3))
        {
            try
            {
                using var doc = JsonDocument.Parse(r.GetString(3));
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    if (doc.RootElement.TryGetProperty("mode", out var m) && m.ValueKind == JsonValueKind.String)
                        mode = m.GetString();
                    if (doc.RootElement.TryGetProperty("build", out var b) && b.ValueKind == JsonValueKind.String)
                        build = b.GetString();
                }
            }
            catch (JsonException) { /* 元数据损坏时按空处理 */ }
        }
        return new CodeModeSnapshotRecord(sid, seq, bytes, mode, build, r.GetInt64(4));
    }

    private static string MetadataJson(string? mode, string? build) =>
        JsonSerializer.Serialize(new { mode, build });

    private static string Sha256(byte[] raw) =>
        Convert.ToHexString(SHA256.HashData(raw)).ToLowerInvariant();

    private static byte[] Compress(byte[] raw)
    {
        using var ms = new MemoryStream();
        using (var deflate = new DeflateStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            deflate.Write(raw, 0, raw.Length);
        return ms.ToArray();
    }

    private static byte[] DecompressVerified(byte[] compressed, string? expectedHash = null)
    {
        using var input = new MemoryStream(compressed);
        using var deflate = new DeflateStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        deflate.CopyTo(output);
        var raw = output.ToArray();
        if (expectedHash is not null && Sha256(raw) != expectedHash)
            throw new InvalidDataException("REPL blob hash mismatch: " + expectedHash);
        return raw;
    }
}
