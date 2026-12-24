using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenCodeNet.Core.Infrastructure;

namespace OpenCodeNet.Core.Sessions;

public sealed record InstructionDelta(string Key, string? Hash, string? Text = null);

/// <summary>
/// 对齐 specs/v2/session.md「Instructions Are Value Deltas」：
/// 指令源（built-ins / AGENTS.md / .opencode/instructions / skills）以内容寻址 SHA-256 表示，
/// 变更时产出 delta（hash 或 "removed"），并把当前值存入 instruction_blob 本地存储。
/// </summary>
public sealed class InstructionAssembler
{
    private readonly string _workspaceRoot;
    private readonly BlobStore _blobs;
    private readonly string _statePath;

    public InstructionAssembler(string workspaceRoot)
    {
        _workspaceRoot = workspaceRoot;
        _blobs = new Infrastructure.BlobStore(workspaceRoot);
        _statePath = Path.Combine(workspaceRoot, ".opencode-net", "instruction_state.json");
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
        if (!File.Exists(_statePath)) return [];
        try { return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(_statePath)) ?? []; }
        catch (JsonException) { return []; }
    }

    private void SaveState(Dictionary<string, string> state)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_statePath)!);
        var tmp = _statePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(state));
        File.Move(tmp, _statePath, overwrite: true);
    }

    /// <summary>对比当前源与已存状态，产出 delta 并持久化新值到 instruction_blob。</summary>
    public IReadOnlyList<InstructionDelta> Sync()
    {
        var sources = CollectSources();
        var state = LoadState();
        var deltas = new List<InstructionDelta>();
        foreach (var (key, content) in sources)
        {
            var hash = Hash(content);
            _blobs.PutText(content);
            if (!state.TryGetValue(key, out var old) || old != hash)
                deltas.Add(new InstructionDelta(key, hash, content));
            state[key] = hash;
        }
        foreach (var key in state.Keys.Where(k => !sources.ContainsKey(k)).ToList())
        {
            deltas.Add(new InstructionDelta(key, "removed"));
            state.Remove(key);
        }
        SaveState(state);
        return deltas;
    }

    /// <summary>渲染 epoch 基线（按 source key 排序拼接，稳定可复现）。</summary>
    public string RenderBaseline()
    {
        var sb = new StringBuilder();
        foreach (var (key, content) in CollectSources().OrderBy(x => x.Key, StringComparer.Ordinal))
            sb.AppendLine($"<!-- {key} -->").AppendLine(content.Trim()).AppendLine();
        return sb.ToString().Trim();
    }
}
