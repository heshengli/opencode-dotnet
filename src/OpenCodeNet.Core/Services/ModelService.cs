namespace OpenCodeNet.Core.Services;

public sealed record ModelInfo(string Id, string Provider, string DisplayName, int? ContextWindow = null);

/// <summary>
/// 对应 OpenCode /api/model 的轻量模型目录：
/// 只收录 CLI/Desktop 都能直接使用的 OpenAI 兼容模型 ID。
/// </summary>
public sealed class ModelService
{
    private static readonly IReadOnlyList<ModelInfo> Models =
    [
        new("gpt-4.1-mini", "openai", "GPT-4.1 Mini", 1_000_000),
        new("gpt-4.1", "openai", "GPT-4.1", 1_000_000),
        new("deepseek-chat", "deepseek", "DeepSeek Chat", 64_000),
        new("deepseek-coder", "deepseek", "DeepSeek Coder", 64_000),
        new("qwen2.5-coder", "dashscope", "Qwen2.5 Coder", 128_000),
        new("glm-4.6", "zhipu", "GLM-4.6", 200_000),
        new("big-pickle", "opencode-free", "Big Pickle", 200_000),
        new("deepseek-v4.1-flash-free", "opencode-free", "DeepSeek V4.1 Flash Free", 200_000),
        new("flint-v1.1-free", "opencode-free", "Flint 1.1 Free", 262_000),
        new("mimo-v2.6-flash-free", "opencode-free", "MiMo-V2.6-Flash Free", 200_000),
    ];

    public IReadOnlyList<ModelInfo> List(string? provider = null) =>
        string.IsNullOrWhiteSpace(provider)
            ? Models
            : Models.Where(m => string.Equals(m.Provider, provider, StringComparison.OrdinalIgnoreCase)).ToList();

    public ModelInfo? Get(string id) =>
        Models.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));
}
