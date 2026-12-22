using System;
using System.Collections.Generic;
using System.Linq;

namespace OpenCodeNet.Desktop;

/// <summary>
/// OpenAI 兼容供应商预设。每个预设只描述连接参数，不引入第三方 SDK：
/// OpenCodeNet 的 IChatModel 仍然是唯一的模型适配面。
/// </summary>
public sealed record ProviderPreset(
    string Id,
    string DisplayName,
    string BaseUrl,
    string ApiKeyEnv,
    string DefaultModel,
    IReadOnlyList<string> Models,
    bool RequiresApiKey);

/// <summary>
/// 热门供应商展示项（对齐 OpenCode desktop providers 页的 popular_row）。
/// </summary>
public sealed record HotProvider(
    string Id,
    string DisplayName,
    string Icon,
    string DescriptionKey,
    bool Recommended,
    string? PresetId);

public static class ProviderCatalog
{
    /// <summary>热门供应商列表，顺序与 OpenCode desktop 一致。</summary>
    public static IReadOnlyList<HotProvider> Popular { get; } =
    [
        new("opencode", "OpenCode", "▣", "hot.opencode", true, "opencode-free"),
        new("codebuddy", "CodeBuddy", "✦", "hot.codebuddy", false, "codebuddy"),
        new("deepseek", "DeepSeek", "◈", "hot.deepseek", false, "deepseek"),
        new("google-ai-ultra", "Google AI Ultra plan", "✦", "hot.googleUltra", false, null),
        new("openai", "OpenAI", "◉", "hot.openai", false, "openai"),
        new("anthropic", "Anthropic", "✳", "hot.anthropic", false, null),
        new("github-copilot", "GitHub Copilot", "◈", "hot.githubCopilot", false, null),
        new("gemini", "Gemini API key", "✦", "hot.gemini", false, null),
        new("openrouter", "OpenRouter", "◎", "hot.openrouter", false, null),
        new("vercel-ai-gateway", "Vercel AI Gateway", "▲", "hot.vercel", false, null),
    ];

    /// <summary>「查看更多提供商」集成目录（对齐 OpenCode desktop 集成弹窗）。</summary>
    public static IReadOnlyList<string> Integrations { get; } =
    [
        "Anthropic", "AWS Bedrock", "Azure OpenAI", "Cerebras", "Cloudflare",
        "CodeBuddy", "Codemod", "Crusoe", "D.Run (China)", "DaoE",
        "Databricks", "Decision Models", "Deep Infra", "DeepSeek", "DevPass (LLM Gateway)",
        "DigitalOcean", "Dinference", "DotHooSH", "Doubleword", "E2BCloud",
        "Echo", "Fireworks", "Google AI Ultra plan", "GitHub Copilot", "Groq",
        "Mistral", "Ollama", "OpenAI", "OpenRouter", "Together AI", "Vercel AI Gateway",
    ];

    public static readonly ProviderPreset Custom = new(
        "custom",
        "自定义 / OpenAI 兼容",
        "https://api.openai.com/v1",
        "OPENAI_API_KEY",
        "gpt-4.1-mini",
        ["gpt-4.1-mini", "gpt-4.1", "custom-model"],
        true);

    public static IReadOnlyList<ProviderPreset> All { get; } =
    [
        new(
            "codebuddy",
            "CodeBuddy",
            "https://copilot.tencent.com/v2",
            "CODEBUDDY_API_KEY",
            "auto",
            ["auto", "Hy4 flash", "DeepSeek V4.1 Flash 1214", "DeepSeek V4.1 Flash"],
            false), // OAuth Bearer token 或 CODEBUDDY_API_KEY；对齐 opencode-codebuddy-oauth 的 /v2 端点
        new(
            "openai",
            "OpenAI",
            "https://api.openai.com/v1",
            "OPENAI_API_KEY",
            "gpt-4.1-mini",
            ["gpt-4.1-mini", "gpt-4.1", "gpt-4o-mini", "o4-mini"],
            true),
        new(
            "deepseek",
            "DeepSeek",
            "https://api.deepseek.com/v1",
            "DEEPSEEK_API_KEY",
            "deepseek-chat",
            ["deepseek-chat", "deepseek-reasoner"],
            true),
        new(
            "qwen",
            "Qwen / 百炼",
            "https://dashscope.aliyuncs.com/compatible-mode/v1",
            "DASHSCOPE_API_KEY",
            "qwen-plus",
            ["qwen-plus", "qwen-max", "qwen2.5-coder-latest", "qwen3-coder-plus"],
            true),
        new(
            "glm",
            "智谱 GLM",
            "https://open.bigmodel.cn/api/paas/v4",
            "ZHIPU_API_KEY",
            "glm-4.5-air",
            ["glm-4.5-air", "glm-4.5", "glm-4-plus"],
            true),
        new(
            "moonshot",
            "Moonshot / Kimi",
            "https://api.moonshot.cn/v1",
            "MOONSHOT_API_KEY",
            "moonshot-v1-8k",
            ["moonshot-v1-8k", "moonshot-v1-32k", "kimi-k2"],
            true),
        new(
            "ollama",
            "Ollama（本地）",
            "http://127.0.0.1:11434/v1",
            "",
            "qwen2.5-coder",
            ["qwen2.5-coder", "llama3.1", "codellama"],
            false),
        new(
            "vllm",
            "vLLM（本地）",
            "http://127.0.0.1:8000/v1",
            "",
            "local-model",
            ["local-model"],
            false),
        new(
            "fake",
            "Fake / 离线演示",
            "http://127.0.0.1:8765/v1",
            "",
            "fake-model",
            ["fake-model"],
            false),
        new(
            "opencode-free",
            "OpenCode Free",
            "https://opencode.ai/inference/openai/v1",
            "OPENCODE_API_KEY",
            "big-pickle",
            [
                "big-pickle",
                "deepseek-v4.1-flash-free",
                "flint-v1.1-free",
                "flint-40b-free",
                "hy4-flash-free",
                "iceman-free",
                "mimo-v2.6-flash-free",
                "nemotron-3.5-lightning-free",
                "nemotron-3.5-super-vl-free",
                "jev-1.13-free",
            ],
            false), // 未登录时以 Bearer "public" 匿名访问零成本模型
        Custom,
    ];

    /// <summary>离线内置的 OpenCode Free 模型目录（对齐 OpenCode PREFERRED_FREE 与 Zen 目录）。</summary>
    public static IReadOnlyList<Services.OpenCodeModelInfo> FreeModels() =>
        Get("opencode-free").Models.Select(id =>
            new Services.OpenCodeModelInfo(id, ModelLabel(id), true, null)).ToList();

    public static IReadOnlyDictionary<string, string> ModelDisplayNames { get; } = new Dictionary<string, string>
    {
        ["big-pickle"] = "Big Pickle",
        ["deepseek-v4.1-flash-free"] = "DeepSeek V4.1 Flash 1214 Free",
        ["flint-v1.1-free"] = "Flint 1.1 Free",
        ["flint-40b-free"] = "Flint 40B Free",
        ["hy4-flash-free"] = "Hy4 flash Free",
        ["iceman-free"] = "Iceman Free",
        ["mimo-v2.6-flash-free"] = "MiMo-V2.6-Flash Free",
        ["nemotron-3.5-lightning-free"] = "Nemotron 3.5 Lightning Free",
        ["nemotron-3.5-super-vl-free"] = "Nemotron 3.5 Super VL Free",
        ["jev-1.13-free"] = "Jev 1.13 Free",
    };

    public static string ModelLabel(string id) =>
        ModelDisplayNames.TryGetValue(id, out var label) ? label : id;

    public static ProviderPreset Get(string? id) =>
        All.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)) ?? Custom;

    public static ProviderPreset Detect(string? baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl)) return Custom;

        foreach (var preset in All)
        {
            if (preset == Custom) continue;
            if (string.Equals(baseUrl.TrimEnd('/'), preset.BaseUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
                return preset;
        }

        if (baseUrl.Contains("copilot.tencent.com", StringComparison.Ordinal) ||
            baseUrl.Contains("codebuddy.cn/v2", StringComparison.Ordinal) ||
            baseUrl.Contains("codebuddy.ai/v2", StringComparison.Ordinal))
            return Get("codebuddy");
        if (baseUrl.Contains("opencode.ai/zen/v1", StringComparison.Ordinal) ||
            baseUrl.Contains("opencode.ai/inference", StringComparison.Ordinal))
            return Get("opencode-free");
        if (baseUrl.Contains("127.0.0.1:8765", StringComparison.Ordinal)) return Get("fake");
        if (baseUrl.Contains("127.0.0.1:11434", StringComparison.Ordinal)) return Get("ollama");
        if (baseUrl.Contains("127.0.0.1:8000", StringComparison.Ordinal)) return Get("vllm");
        return Custom;
    }
}
