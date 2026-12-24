using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenCodeNet.Persistence;

namespace OpenCodeNet.Core.Sessions;

public sealed record InstructionDelta(string Key, string? Hash, string? Text = null);

/// <summary>
/// 对齐 specs/v2/session.md「Instructions Are Value Deltas」：
/// 指令源以内容寻址 SHA-256 表示，变更时产出 delta（hash 或 "removed"），
/// 当前值存入 Drizzle 兼容的结构化表 instruction_state / instruction_blob / instruction_entry。
/// </summary>
public sealed class InstructionAssembler : IDisposable
{
    private const string Owner = "_global_instructions";
    private readonly string _workspaceRoot;
    private readonly StructuredDatabase _db;
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    public InstructionAssembler(string workspaceRoot)
    {
        _workspaceRoot = workspaceRoot;
        _db = StructuredDatabase.Open(StructuredDatabase.DefaultPath(workspaceRoot));
        _db.EnsureGlobalInstructionOwner(workspaceRoot);
        MigrateLegacyStateOnce();
    }

    public StructuredDatabase Database => _db;

    private void MigrateLegacyStateOnce()
    {
        if (_db.GetKv("instruction_state_migrated") == "1") return;
        var legacy = Path.Combine(_workspaceRoot, ".opencode-net", "instruction_state.json");
        if (File.Exists(legacy))
        {
            try
            {
                var state = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(legacy), JsonOpts);
                if (state is not null)
                {
                    var json = JsonSerializer.Serialize(state, JsonOpts);
                    _db.SaveInstructionState(Owner, 0, 0, json, json);
                    foreach (var (key, hash) in state)
                    {
                        _db.UpsertInstructionEntry(Owner, key, hash, false);
                        var blobPath = Path.Combine(_workspaceRoot, ".opencode-net", "blobs", hash);
                        if (File.Exists(blobPath)) _db.PutInstructionBlob(hash, File.ReadAllText(blobPath));
                    }
                }
            }
            catch (JsonException) { /* 跳过损坏状态文件 */ }
        }
        _db.SetKv("instruction_state_migrated", "1");
    }

    /// <summary>收集全部指令源：key → 内容。</summary>
    public IReadOnlyDictionary<string, string> CollectSources()
    {
        var sources = new Dictionary<string, string>(StringComparer.Ordinal);
        var builtin = "你是 OpenCodeNet，一个基于 .NET 的编码 Agent。遵循最小改动、可验证、清晰解释的原则。";
        sources["builtin"] = builtin;

        var agents = Path.Combine(_workspaceRoot, "AGENTS.md");
        if (File.Exists(agents)) sources["AGENTS.md"] = File.ReadAllText(agents);

        foreach (var dir in new[] {
            Path.Combine(_workspaceRoot, ".opencode", "instructions"),
            Path.Combine(_workspaceRoot, ".opencode-net", "instructions") })
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var f in Directory.EnumerateFiles(dir, "*.md").OrderBy(x => x))
                sources[Path.GetRelativePath(_workspaceRoot, f)] = File.ReadAllText(f);
        }
        return sources;
    }

    public static string Hash(string content) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();

    private Dictionary<string, string> LoadState()
    {
        var json = _db.GetInstructionState(Owner)?.CurrentValues;
        if (string.IsNullOrEmpty(json)) return [];
        try { return JsonSerializer.Deserialize<Dictionary<string, string>>(json, JsonOpts) ?? []; }
        catch (JsonException) { return []; }
    }

    private void SaveState(Dictionary<string, string> state)
    {
        var row = _db.GetInstructionState(Owner);
        var json = JsonSerializer.Serialize(state, JsonOpts);
        _db.SaveInstructionState(Owner, row?.EpochStart ?? 0, row?.ThroughSeq ?? 0,
            row?.InitialValues ?? json, json);
    }

    /// <summary>对比当前源与已存状态，产出 delta 并持久化新值到 instruction_blob / instruction_entry。</summary>
    public IReadOnlyList<InstructionDelta> Sync()
    {
        var sources = CollectSources();
        var state = LoadState();
        var deltas = new List<InstructionDelta>();
        foreach (var (key, content) in sources)
        {
            var hash = Hash(content);
            _db.PutInstructionBlob(hash, content);
            _db.UpsertInstructionEntry(Owner, key, hash, false);
            if (!state.TryGetValue(key, out var old) || old != hash)
                deltas.Add(new InstructionDelta(key, hash, content));
            state[key] = hash;
        }
        foreach (var key in state.Keys.Where(k => !sources.ContainsKey(k)).ToList())
        {
            deltas.Add(new InstructionDelta(key, "removed"));
            _db.UpsertInstructionEntry(Owner, key, null, true);
            state.Remove(key);
        }
        SaveState(state);
        return deltas;
    }

    public void Dispose() => _db.Dispose();

    /// <summary>渲染 epoch 基线（按 source key 排序拼接，稳定可复现）。</summary>
    public string RenderBaseline()
    {
        var sb = new StringBuilder();
        foreach (var (key, content) in CollectSources().OrderBy(x => x.Key, StringComparer.Ordinal))
            sb.AppendLine($"<!-- {key} -->").AppendLine(content.Trim()).AppendLine();
        return sb.ToString().Trim();
    }
}
