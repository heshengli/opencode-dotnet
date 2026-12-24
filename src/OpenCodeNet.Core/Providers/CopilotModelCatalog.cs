using System.Text.Json;
using System.Text.RegularExpressions;

namespace OpenCodeNet.Core.Providers;

public sealed record CopilotRemoteLimits(
    int? MaxContextWindowTokens,
    int? MaxPromptTokens,
    int? MaxOutputTokens,
    IReadOnlyList<string>? VisionMediaTypes = null);

public sealed record CopilotRemoteSupports(
    bool? Streaming,
    bool? ToolCalls,
    bool? Vision,
    bool? StructuredOutputs,
    bool? AdaptiveThinking,
    int? MaxThinkingBudget,
    int? MinThinkingBudget,
    IReadOnlyList<string>? ReasoningEffort);

public sealed record CopilotRemoteCapabilities(
    string? Type,
    string Family,
    CopilotRemoteLimits? Limits,
    CopilotRemoteSupports Supports);

public sealed record CopilotRemoteBilling(
    double? AutoDiscount,
    int? BatchSize,
    double? InputPrice,
    double? OutputPrice,
    double? CacheReadPrice,
    double? CachePrice);

public sealed record CopilotRemoteModel(
    string Id, string Name, string Version, bool ModelPickerEnabled,
    bool Auto, bool IsChatFallback, string? PolicyState,
    IReadOnlyList<string>? SupportedEndpoints,
    CopilotRemoteCapabilities Capabilities,
    CopilotRemoteBilling? Billing);

public sealed record CopilotRoute(string Endpoint, string Package, string BaseUrl);

/// <summary>
/// GitHub Copilot /models、/meta、/auto 解析与模型派生。
/// 对齐 packages/core/src/github-copilot/models.ts 与 github-copilot.ts 的变体、路由与 Auto 层。
/// </summary>
public static class CopilotModelCatalog
{
    public const string AutoModelId = "auto";
    public static readonly IReadOnlyList<string> StandardTiers = ["efficiency", "balance", "intelligence"];

    private static readonly Dictionary<string, string> Packages = new(StringComparer.Ordinal)
    {
        ["messages"] = "@opencode/ai/providers/anthropic",
        ["responses"] = "@opencode/ai/providers/openai-compatible-responses",
        ["chat"] = "@opencode/ai/providers/openai-compatible",
        ["images"] = "@opencode/ai/providers/openai-compatible/images",
    };

    private static readonly Regex GptVersion = new(@"^gpt-(\d+)", RegexOptions.Compiled);

    public static IReadOnlyDictionary<string, CopilotRemoteModel> Parse(JsonElement response)
    {
        var result = new Dictionary<string, CopilotRemoteModel>(StringComparer.Ordinal);
        if (!response.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            return result;
        foreach (var item in data.EnumerateArray())
        {
            var model = DecodeRemote(item);
            if (model is not null && Usable(model)) result[model.Id] = model;
        }
        return result;
    }

    public static CopilotRemoteModel? DecodeRemote(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) return null;
        var id = S(item, "id");
        var name = S(item, "name");
        var version = S(item, "version");
        if (id is null || name is null || version is null) return null;
        var caps = Prop(item, "capabilities");
        if (caps.ValueKind != JsonValueKind.Object) return null;
        var family = S(caps, "family");
        var supports = Prop(caps, "supports");
        if (family is null || supports.ValueKind != JsonValueKind.Object) return null;

        var limits = Prop(caps, "limits");
        CopilotRemoteLimits? limitObj = limits.ValueKind == JsonValueKind.Object
            ? new CopilotRemoteLimits(
                I(limits, "max_context_window_tokens"), I(limits, "max_prompt_tokens"),
                I(limits, "max_output_tokens"),
                StrArray(Prop(limits, "vision"), "supported_media_types"))
            : null;

        var supportsObj = new CopilotRemoteSupports(
            B(supports, "streaming"), B(supports, "tool_calls"), B(supports, "vision"),
            B(supports, "structured_outputs"), B(supports, "adaptive_thinking"),
            I(supports, "max_thinking_budget"), I(supports, "min_thinking_budget"),
            StrArray(supports, "reasoning_effort"));

        CopilotRemoteBilling? billing = null;
        var billingEl = Prop(item, "billing");
        if (billingEl.ValueKind == JsonValueKind.Object)
        {
            var prices = Prop(billingEl, "token_prices");
            var def = Prop(prices, "default");
            billing = new CopilotRemoteBilling(
                D(billingEl, "auto_discount"), I(prices, "batch_size"),
                D(def, "input_price"), D(def, "output_price"),
                D(def, "cache_read_price") ?? D(def, "cache_price"), D(def, "cache_price"));
        }

        var policy = Prop(item, "policy");
        return new CopilotRemoteModel(
            id, name, version,
            B(item, "model_picker_enabled", true) == true,
            B(item, "auto", false) == true,
            B(item, "is_chat_fallback", false) == true,
            S(policy, "state"),
            StrArray(item, "supported_endpoints"),
            new CopilotRemoteCapabilities(S(caps, "type"), family, limitObj, supportsObj),
            billing);
    }

    public static bool IsChat(CopilotRemoteModel model) => model.Capabilities.Type != "image";

    public static bool UsableChat(CopilotRemoteModel model) =>
        model.PolicyState != "disabled" &&
        IsChat(model) &&
        model.Capabilities.Limits?.MaxOutputTokens is not null &&
        model.Capabilities.Limits.MaxPromptTokens is not null &&
        model.Capabilities.Supports.ToolCalls is not null;

    public static bool UsableImage(CopilotRemoteModel model) =>
        model.PolicyState != "disabled" &&
        model.Capabilities.Type == "image" &&
        model.SupportedEndpoints is not null &&
        model.SupportedEndpoints.Contains("/v1/images/generations");

    public static bool Usable(CopilotRemoteModel model) => UsableChat(model) || UsableImage(model);

    public static CopilotRoute RouteFor(string modelId, string? advertised, string root)
    {
        var selected = advertised ?? FallbackEndpoint(modelId);
        var package = Packages.TryGetValue(selected, out var p) ? p : Packages["chat"];
        var baseUrl = selected is "messages" or "images" ? root.TrimEnd('/') + "/v1" : root.TrimEnd('/');
        return new CopilotRoute(selected, package, baseUrl);
    }

    public static string? Endpoint(IReadOnlyList<string>? supported)
    {
        if (supported is null) return null;
        if (supported.Contains("/v1/messages")) return "messages";
        if (supported.Contains("/responses")) return "responses";
        if (supported.Contains("/chat/completions")) return "chat";
        return null;
    }

    public static string FallbackEndpoint(string modelId)
    {
        var match = GptVersion.Match(modelId);
        if (match.Success && int.TryParse(match.Groups[1].Value, out var major) &&
            major >= 5 && !modelId.StartsWith("gpt-5-mini", StringComparison.Ordinal))
            return "responses";
        if (modelId.StartsWith("grok-", StringComparison.Ordinal) ||
            modelId.StartsWith("mai-code-", StringComparison.Ordinal))
            return "responses";
        return "chat";
    }

    public static IReadOnlyList<CopilotModelVariant> Variants(CopilotRemoteModel remote, bool messages)
    {
        var supports = remote.Capabilities.Supports;
        var efforts = supports.ReasoningEffort ?? [];
        if (!messages && efforts.Count > 0)
            return efforts.Select(e => new CopilotModelVariant(
                e == "disabled" ? "persistent" : e,
                new Dictionary<string, object?>
                {
                    ["reasoningEffort"] = e,
                    ["reasoningSummary"] = "auto",
                    ["include"] = new[] { "reasoning.encrypted_content" },
                })).ToArray();

        if (efforts.Count > 0 && supports.AdaptiveThinking == true)
            return efforts.Select(e => new CopilotModelVariant(e,
                new Dictionary<string, object?>
                {
                    ["thinking"] = new Dictionary<string, object?> { ["type"] = "adaptive", ["display"] = "summarized" },
                    ["effort"] = e,
                })).ToArray();

        var max = supports.MaxThinkingBudget;
        if (max is null) return [];
        Dictionary<string, object?>? Budget(int tokens) => messages
            ? new Dictionary<string, object?>
            {
                ["thinking"] = new Dictionary<string, object?> { ["type"] = "enabled", ["budgetTokens"] = tokens },
            }
            : null;
        return
        [
            new CopilotModelVariant("max", Budget(max.Value - 1)),
            new CopilotModelVariant("high", Budget(max.Value / 2)),
        ];
    }

    private static CopilotModelVariant PersistentVariant() => new("persistent",
        new Dictionary<string, object?>
        {
            ["reasoningEffort"] = "disabled",
            ["reasoningSummary"] = "auto",
            ["include"] = new[] { "reasoning.encrypted_content" },
        });

    public static CopilotModelInfo Build(
        string id, CopilotRemoteModel remote, string baseUrl, CopilotModelInfo? previous = null)
    {
        var prices = remote.Billing;
        var usdPerMillion = prices?.BatchSize is > 0 ? 10_000.0 / prices.BatchSize.Value : 0.0;
        double? inputPrice = prices?.InputPrice is { } ip ? ip * usdPerMillion : null;
        double? outputPrice = prices?.OutputPrice is { } op ? op * usdPerMillion : null;
        double? cachePrice = prices?.CacheReadPrice is { } cp ? cp * usdPerMillion : null;
        var version = remote.Version.StartsWith(remote.Id + "-", StringComparison.Ordinal)
            ? remote.Version[(remote.Id.Length + 1)..]
            : remote.Version;
        var limits = remote.Capabilities.Limits;
        var supports = remote.Capabilities.Supports;

        if (!IsChat(remote))
        {
            var imageRoute = RouteFor(remote.Id, "images", baseUrl);
            var prompt = limits?.MaxPromptTokens;
            var input = remote.SupportedEndpoints is not null &&
                        remote.SupportedEndpoints.Contains("/v1/images/edits")
                ? new[] { "text", "image" }
                : new[] { "text" };
            return new CopilotModelInfo(
                id, previous?.Name ?? remote.Name, version, previous?.Family ?? remote.Capabilities.Family,
                limits?.MaxContextWindowTokens ?? prompt, prompt, limits?.MaxOutputTokens,
                false, false, remote.SupportedEndpoints ?? ["/v1/images/generations"],
                inputPrice, outputPrice,
                Enabled: true, Auto: remote.Auto, IsChatFallback: remote.IsChatFallback,
                AutoDiscount: prices?.AutoDiscount, CacheReadPrice: cachePrice,
                IsImage: true, Endpoint: imageRoute.Endpoint, Package: imageRoute.Package,
                BaseUrl: imageRoute.BaseUrl,
                Variants: [], VisionMediaTypes: limits?.VisionMediaTypes);
        }

        var endpoint = Endpoint(remote.SupportedEndpoints) ?? FallbackEndpoint(remote.Id);
        var route = RouteFor(remote.Id, endpoint, baseUrl);
        var visionMedia = limits?.VisionMediaTypes ?? [];
        var vision = supports.Vision == true || visionMedia.Any(m => m.StartsWith("image/", StringComparison.Ordinal));
        var pdf = route.Endpoint != "chat" && supports.Vision == true &&
                  visionMedia.Contains("application/pdf");
        var variants = Variants(remote, route.Endpoint == "messages").ToList();
        if (route.Endpoint == "responses" &&
            previous?.Variants?.Any(v => v.Id == "persistent") == true &&
            !variants.Any(v => v.Id == "persistent"))
            variants.Add(PersistentVariant());

        var endpoints = remote.SupportedEndpoints ?? [endpoint switch
        {
            "messages" => "/v1/messages",
            "responses" => "/responses",
            _ => "/chat/completions",
        }];

        return new CopilotModelInfo(
            id, previous?.Name ?? remote.Name, version, previous?.Family ?? remote.Capabilities.Family,
            limits?.MaxContextWindowTokens ?? limits?.MaxPromptTokens, limits?.MaxPromptTokens,
            limits?.MaxOutputTokens,
            supports.Streaming ?? true, supports.ToolCalls ?? true, endpoints,
            inputPrice, outputPrice,
            Enabled: remote.ModelPickerEnabled, Auto: remote.Auto,
            IsChatFallback: remote.IsChatFallback, AutoDiscount: prices?.AutoDiscount,
            CacheReadPrice: cachePrice, IsImage: false,
            Endpoint: route.Endpoint, Package: route.Package, BaseUrl: route.BaseUrl,
            SupportsVision: vision, SupportsStructuredOutputs: supports.StructuredOutputs ?? false,
            SupportsAdaptiveThinking: supports.AdaptiveThinking ?? false,
            MaxThinkingBudgetSet: supports.MaxThinkingBudget is not null,
            MaxThinkingBudget: supports.MaxThinkingBudget, MinThinkingBudget: supports.MinThinkingBudget,
            ReasoningEfforts: supports.ReasoningEffort,
            VisionMediaTypes: visionMedia,
            Variants: variants);
    }

    /// <summary>合并远端事实与本地模型模板，保留别名与元数据但只保留远端仍存在的模型。</summary>
    public static IReadOnlyList<CopilotModelInfo> Derive(
        string baseUrl, IReadOnlyDictionary<string, CopilotRemoteModel> remote,
        IEnumerable<CopilotModelInfo> existing)
    {
        var result = new Dictionary<string, CopilotModelInfo>(StringComparer.Ordinal);
        foreach (var model in existing)
        {
            var key = string.IsNullOrEmpty(model.Package) ? model.Id : model.Id;
            if (!remote.TryGetValue(key, out var current)) continue;
            result[model.Id] = Build(model.Id, current, baseUrl, model);
        }
        foreach (var (id, model) in remote)
            if (!result.ContainsKey(id)) result[id] = Build(id, model, baseUrl);
        return result.Values.ToArray();
    }

    /// <summary>Copilot Auto 虚拟模型：从 Auto 池推导最小公共上下文/输出限制和账户 tiers 变体。</summary>
    public static CopilotModelInfo? AutoModel(
        string baseUrl, IReadOnlyDictionary<string, CopilotRemoteModel> remote,
        IEnumerable<string>? tiers = null)
    {
        var pool = remote.Values.Where(IsChat)
            .Where(m => m.Auto || m.Billing?.AutoDiscount is not null).ToArray();
        if (pool.Length == 0) return null;
        var route = RouteFor(AutoModelId, "chat", baseUrl);
        var limits = pool.Select(m => m.Capabilities.Limits).Where(l => l is not null).Select(l => l!).ToArray();
        var context = limits.Min(l => l.MaxContextWindowTokens ?? l.MaxPromptTokens ?? 0);
        var input = limits.Min(l => l.MaxPromptTokens ?? 0);
        var output = limits.Min(l => l.MaxOutputTokens ?? 0);
        return new CopilotModelInfo(
            AutoModelId, "Auto", "", "auto", context, input, output,
            true, true, ["/chat/completions"], null, null,
            Enabled: true, Auto: true, Endpoint: route.Endpoint, Package: route.Package,
            BaseUrl: route.BaseUrl, SupportsVision: true,
            Variants: (tiers ?? StandardTiers).Select(t => new CopilotModelVariant(t)).ToArray());
    }

    /// <summary>解析 GET /meta 的 auto.tiers（仅 type=auto 且 status.enabled）。</summary>
    public static IReadOnlyList<string> ParseTiers(JsonElement meta)
    {
        var auto = Prop(meta, "auto");
        if (auto.ValueKind != JsonValueKind.Object || !auto.TryGetProperty("tiers", out var tiers) ||
            tiers.ValueKind != JsonValueKind.Array)
            return StandardTiers;
        var result = new List<string>();
        foreach (var item in tiers.EnumerateArray())
        {
            var id = S(item, "id");
            var type = S(item, "type");
            var enabled = B(Prop(item, "status"), "enabled", false);
            if (id is not null && type == "auto" && enabled == true) result.Add(id);
        }
        return result;
    }

    /// <summary>解析 POST /auto 的路由响应。</summary>
    public static CopilotAutoRoute? ParseAutoRoute(JsonElement response)
    {
        var token = S(response, "session_token");
        var expires = L(response, "expires_at");
        var model = S(Prop(response, "selected_model"), "id");
        return token is not null && expires is not null && model is not null
            ? new CopilotAutoRoute(token, expires.Value, model)
            : null;
    }

    private static JsonElement Prop(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : default;

    private static string? S(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;

    private static int? I(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.TryGetInt32(out var i)
            ? i : null;

    private static long? L(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.TryGetInt64(out var i)
            ? i : null;

    private static double? D(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.TryGetDouble(out var d)
            ? d : null;

    private static bool? B(JsonElement e, string name, bool? fallback = null) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) &&
        (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False)
            ? v.GetBoolean() : fallback;

    private static IReadOnlyList<string>? StrArray(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var arr) && arr.ValueKind == JsonValueKind.Array
            ? arr.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String)
                .Select(x => x.GetString()!).ToArray()
            : null;
}
