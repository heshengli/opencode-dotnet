using System.Text.Json;

namespace OpenCodeNet.Core.Providers;

public abstract record VariantSupport
{
    public sealed record Effort(IReadOnlyList<string>? Values = null) : VariantSupport;
    public sealed record Toggle : VariantSupport;
    public sealed record BudgetTokens(int? Min = null, int? Max = null) : VariantSupport;
}

public sealed record ModelVariant(
    string Id,
    IReadOnlyDictionary<string, object?>? Settings = null,
    IReadOnlyDictionary<string, object?>? Body = null);

/// <summary>
/// 依据 models.dev v2 reasoning 描述生成各协议方言的 variants。
/// 对齐 packages/core/src/variant.ts（supports / resolve / API_PROTOCOLS）。
/// </summary>
public static class VariantResolver
{
    public static readonly IReadOnlyList<string> DefaultEfforts = ["low", "medium", "high"];

    public static IReadOnlyList<VariantSupport> Supports(JsonElement reasoning)
    {
        if (reasoning.ValueKind != JsonValueKind.Object) return [];
        if (!reasoning.TryGetProperty("supported", out var sup) || sup.ValueKind != JsonValueKind.True)
            return [];
        var result = new List<VariantSupport>();
        if (reasoning.TryGetProperty("toggle", out var t) && t.ValueKind == JsonValueKind.True)
            result.Add(new VariantSupport.Toggle());
        if (reasoning.TryGetProperty("effort", out var e) && e.ValueKind == JsonValueKind.Array)
        {
            var values = e.EnumerateArray()
                .Where(x => x.ValueKind == JsonValueKind.String)
                .Select(x => x.GetString()!)
                .Where(x => x != "default").ToArray();
            result.Add(new VariantSupport.Effort(values));
        }
        if (reasoning.TryGetProperty("budget", out var b) && b.ValueKind == JsonValueKind.Object)
            result.Add(new VariantSupport.BudgetTokens(
                JsonHelper.I(b, "min"), JsonHelper.I(b, "max")));
        return result;
    }

    public static IReadOnlyList<ModelVariant> Resolve(
        string protocol, JsonElement reasoning, int outputLimit, string? modelId = null)
    {
        var supports = Supports(reasoning);
        if (supports.Count == 0) return [];
        var toggle = supports.Any(s => s is VariantSupport.Toggle)
            ? Protocol(protocol, modelId, new VariantSupport.Toggle(), supports, outputLimit)
            : [];
        var effort = supports.OfType<VariantSupport.Effort>().FirstOrDefault();
        var budget = supports.OfType<VariantSupport.BudgetTokens>().FirstOrDefault();
        var main = effort is not null
            ? Protocol(protocol, modelId, effort, supports, outputLimit)
            : budget is not null
                ? Protocol(protocol, modelId, budget, supports, outputLimit)
                : toggle;
        var all = toggle.Where(v => v.Id == "none").Concat(main).ToArray();
        return all.Where((v, i) => all.Take(i).All(o => o.Id != v.Id)).ToArray();
    }

    /// <summary>从 reasoning.default 解析默认 variant id（effort 字符串或 toggle 布尔）。</summary>
    public static string? DefaultVariant(JsonElement reasoning, IReadOnlyList<ModelVariant> variants)
    {
        if (reasoning.ValueKind != JsonValueKind.Object ||
            !reasoning.TryGetProperty("supported", out var sup) || sup.ValueKind != JsonValueKind.True ||
            !reasoning.TryGetProperty("default", out var def))
            return null;
        string? id = def.ValueKind switch
        {
            JsonValueKind.String when def.TryGetInt32(out _) == false => def.GetString(),
            JsonValueKind.Object => JsonHelper.S(def, "type") switch
            {
                "effort" => JsonHelper.S(def, "value"),
                "toggle" => def.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.True
                    ? "thinking" : "none",
                _ => null,
            },
            _ => null,
        };
        return id is not null && variants.Any(v => v.Id == id) ? id : null;
    }

    private static IReadOnlyList<ModelVariant> Protocol(
        string protocol, string? modelId, VariantSupport support,
        IReadOnlyList<VariantSupport> supports, int outputLimit) => protocol switch
    {
        "chat-completions" or "mistral-chat" => OpenAiChat(support),
        "responses" => OpenAiResponses(support),
        "messages" => AnthropicMessages(support, modelId, outputLimit),
        "generate-content" or "google-images" => Gemini(support, outputLimit),
        "interactions" => GoogleInteractions(support, supports),
        "converse" => BedrockConverse(support, modelId, outputLimit),
        "cohere-chat" => Cohere(support, outputLimit),
        "openrouter" => OpenRouter(support, outputLimit),
        _ => OpenAiChat(support),
    };

    private static ModelVariant V(string id, Dictionary<string, object?>? settings = null,
        Dictionary<string, object?>? body = null) => new(id, settings, body);

    private static Dictionary<string, object?> S(string key, object value) => new() { [key] = value };

    private static Dictionary<string, object?> Thinking(string type, Dictionary<string, object?>? extra = null)
    {
        var t = new Dictionary<string, object?> { ["type"] = type };
        if (extra is not null) foreach (var (k, v) in extra) t[k] = v;
        return new Dictionary<string, object?> { ["thinking"] = t };
    }

    private static Dictionary<string, object?> ThinkingBudget(int tokens) =>
        Thinking("enabled", new Dictionary<string, object?> { ["budgetTokens"] = tokens });

    private static Dictionary<string, object?> ReasoningEffort(string effort) =>
        S("reasoningEffort", effort);

    private static IReadOnlyList<ModelVariant> OpenAiChat(VariantSupport support) =>
        support is VariantSupport.Effort e
            ? (e.Values ?? DefaultEfforts).Select(v => V(v, ReasoningEffort(v))).ToArray()
            : support is VariantSupport.Toggle
                ? [V("none", S("reasoning", S("enabled", false))), V("thinking", S("reasoning", S("enabled", true)))]
                : [];

    private static IReadOnlyList<ModelVariant> OpenAiResponses(VariantSupport support)
    {
        if (support is not VariantSupport.Effort e) return [];
        return (e.Values ?? ["none", "minimal", "low", "medium", "high", "xhigh"]).Select(v =>
            v == "disabled"
                ? V("persistent", new Dictionary<string, object?>
                {
                    ["reasoningEffort"] = "disabled",
                    ["reasoningSummary"] = "auto",
                    ["include"] = new[] { "reasoning.encrypted_content" },
                })
                : V(v, new Dictionary<string, object?>
                {
                    ["reasoningEffort"] = v,
                    ["reasoningSummary"] = "auto",
                    ["include"] = new[] { "reasoning.encrypted_content" },
                })).ToArray();
    }

    private static IReadOnlyList<ModelVariant> AnthropicMessages(
        VariantSupport support, string? modelId, int outputLimit)
    {
        var id = modelId?.ToLowerInvariant() ?? "";
        var manual = id.Contains("claude-3-7") || id.Contains("claude-4-0") || id.Contains("claude-4-5") ||
                     id.Contains("claude-4.0") || id.Contains("claude-4.5");
        var always = id.Contains("fable") || id.Contains("mythos");
        var adaptive = Thinking("adaptive", new Dictionary<string, object?> { ["display"] = "summarized" });
        switch (support)
        {
            case VariantSupport.Effort e when !manual:
            {
                var values = (e.Values ?? ["low", "medium", "high", "xhigh", "max"])
                    .Where(v => !always || v != "none").ToArray();
                return values.Select(v => v == "none"
                    ? V(v, Thinking("disabled"))
                    : V(v, new Dictionary<string, object?>(adaptive) { ["effort"] = v })).ToArray();
            }
            case VariantSupport.Effort:
                return AnthropicMessages(new VariantSupport.BudgetTokens(1024), modelId, outputLimit);
            case VariantSupport.Toggle:
                return always ? [] : [V("none", Thinking("disabled")), V("thinking", adaptive)];
            case VariantSupport.BudgetTokens b:
            {
                var max = Math.Min(b.Max ?? Math.Min(32_000, outputLimit - 1), outputLimit - 1);
                if (max <= 0) return [];
                var high = Math.Min(Math.Max(b.Min ?? 0, (max + 1) / 2), max);
                return [V("high", ThinkingBudget(high)), V("max", ThinkingBudget(max))];
            }
            default:
                return [];
        }
    }

    private static IReadOnlyList<ModelVariant> Gemini(VariantSupport support, int outputLimit)
    {
        switch (support)
        {
            case VariantSupport.Effort e:
                return (e.Values ?? DefaultEfforts).Select(v =>
                    V(v, S("thinkingConfig", new Dictionary<string, object?>
                    {
                        ["includeThoughts"] = true,
                        ["thinkingLevel"] = v,
                    }))).ToArray();
            case VariantSupport.Toggle:
                return
                [
                    V("none", S("thinkingConfig", new Dictionary<string, object?>
                        { ["includeThoughts"] = false, ["thinkingBudget"] = 0 })),
                    V("thinking", S("thinkingConfig", new Dictionary<string, object?>
                        { ["includeThoughts"] = true, ["thinkingBudget"] = -1 })),
                ];
            case VariantSupport.BudgetTokens b:
            {
                var max = Math.Min(b.Max ?? outputLimit - 1, outputLimit - 1);
                if (max <= 0) return [];
                var high = Math.Min(Math.Max(b.Min ?? 0, (max + 1) / 2), max);
                return
                [
                    V("high", S("thinkingConfig", new Dictionary<string, object?>
                        { ["includeThoughts"] = true, ["thinkingBudget"] = high })),
                    V("max", S("thinkingConfig", new Dictionary<string, object?>
                        { ["includeThoughts"] = true, ["thinkingBudget"] = max })),
                ];
            }
            default:
                return [];
        }
    }

    private static IReadOnlyList<ModelVariant> GoogleInteractions(
        VariantSupport support, IReadOnlyList<VariantSupport> supports)
    {
        if (support is VariantSupport.Toggle && supports.All(s => s is VariantSupport.Toggle))
            return
            [
                V("none", S("thinkingLevel", "minimal")),
                V("thinking", new Dictionary<string, object?>
                    { ["thinkingLevel"] = "high", ["thinkingSummaries"] = "auto" }),
            ];
        if (support is not VariantSupport.Effort e) return [];
        return (e.Values ?? DefaultEfforts).Select(v => V(v, new Dictionary<string, object?>
            { ["thinkingLevel"] = v, ["thinkingSummaries"] = "auto" })).ToArray();
    }

    private static IReadOnlyList<ModelVariant> BedrockConverse(
        VariantSupport support, string? modelId, int outputLimit)
    {
        var id = modelId?.ToLowerInvariant() ?? "";
        var claude = id.Contains("anthropic");
        Dictionary<string, object?> Fields(Dictionary<string, object?> fields) =>
            S("body", S("additionalModelRequestFields", fields));
        switch (support)
        {
            case VariantSupport.Effort e:
                return (e.Values ?? DefaultEfforts).Select(v =>
                {
                    Dictionary<string, object?> extra = claude
                        ? new Dictionary<string, object?>
                        {
                            ["thinking"] = new Dictionary<string, object?>
                                { ["type"] = "adaptive", ["display"] = "summarized" },
                            ["output_config"] = S("effort", v),
                        }
                        : id.Contains("openai.gpt-oss")
                            ? S("reasoning_effort", v)
                            : id.Contains("openai.") || id.Contains("xai.")
                                ? S("reasoning", S("effort", v))
                                : S("reasoningConfig", new Dictionary<string, object?>
                                    { ["type"] = "enabled", ["maxReasoningEffort"] = v });
                    return V(v, Fields(extra));
                }).ToArray();
            case VariantSupport.Toggle:
                return claude
                    ? [V("none", Fields(S("thinking", S("type", "disabled")))), V("thinking", Fields(Thinking("adaptive")))]
                    : [V("none", Fields(S("reasoningConfig", S("type", "disabled")))),
                       V("thinking", Fields(S("reasoningConfig", S("type", "enabled"))))];
            case VariantSupport.BudgetTokens b:
            {
                var max = Math.Min(b.Max ?? outputLimit - 1, outputLimit - 1);
                if (max <= 0) return [];
                var high = Math.Min(Math.Max(b.Min ?? 0, (max + 1) / 2), max);
                return
                [
                    V("high", Fields(claude
                        ? Thinking("enabled", new Dictionary<string, object?> { ["budgetTokens"] = high })
                        : S("reasoningConfig", new Dictionary<string, object?>
                            { ["type"] = "enabled", ["budgetTokens"] = high }))),
                    V("max", Fields(claude
                        ? Thinking("enabled", new Dictionary<string, object?> { ["budgetTokens"] = max })
                        : S("reasoningConfig", new Dictionary<string, object?>
                            { ["type"] = "enabled", ["budgetTokens"] = max }))),
                ];
            }
            default:
                return [];
        }
    }

    private static IReadOnlyList<ModelVariant> Cohere(VariantSupport support, int outputLimit) => support switch
    {
        VariantSupport.Effort => [],
        VariantSupport.Toggle =>
        [
            V("none", Thinking("disabled")),
            V("thinking", Thinking("enabled")),
        ],
        VariantSupport.BudgetTokens b =>
        [
            V("high", Thinking("enabled", new Dictionary<string, object?>
                { ["tokenBudget"] = Math.Min(b.Max ?? outputLimit / 2, outputLimit - 1) })),
        ],
        _ => [],
    };

    private static IReadOnlyList<ModelVariant> OpenRouter(VariantSupport support, int outputLimit) => support switch
    {
        VariantSupport.Effort e => (e.Values ?? DefaultEfforts)
            .Select(v => V(v, S("reasoning", S("effort", v)))).ToArray(),
        VariantSupport.Toggle =>
        [
            V("none", S("reasoning", S("enabled", false))),
            V("thinking", S("reasoning", S("enabled", true))),
        ],
        VariantSupport.BudgetTokens b =>
        [
            V("max", S("reasoning", S("max_tokens", Math.Min(b.Max ?? outputLimit - 1, outputLimit - 1)))),
        ],
        _ => [],
    };
}

/// <summary>Core 内部 JSON 读取辅助（对齐 ACP/Providers 的宽松字段解析）。</summary>
public static class JsonHelper
{
    public static JsonElement Prop(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : default;

    public static string? S(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;

    public static int? I(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.TryGetInt32(out var i)
            ? i : null;

    public static double? D(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.TryGetDouble(out var d)
            ? d : null;

    public static bool? B(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) &&
        (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False)
            ? v.GetBoolean() : null;

    public static IReadOnlyList<string> StrArray(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var arr) && arr.ValueKind == JsonValueKind.Array
            ? arr.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String)
                .Select(x => x.GetString()!).ToArray()
            : [];
}
