using System.Text.Json;
using System.Text.Json.Nodes;

namespace OpenCodeNet.Core.Providers;

public sealed record ModelsDevProviderInfo(
    string Id, string Name, string? Package, string? BaseUrl, IReadOnlyList<string> Environment);

public sealed record ModelsDevModelInfo(
    string Id, string ProviderId, string Name, string Type, string Family,
    string? Protocol, string? Package, string? BaseUrl,
    IReadOnlyList<string> Input, IReadOnlyList<string> Output, bool Tools,
    int Context, int? InputLimit, int OutputLimit,
    double InputPrice, double OutputPrice, double CacheReadPrice, double CacheWritePrice,
    IReadOnlyList<ModelVariant> Variants, string? DefaultVariant,
    string ReleaseDate, string Status, bool ReasoningSupported);

public sealed record ModelsDevSnapshot(
    ModelsDevProviderInfo Info, IReadOnlyList<ModelsDevModelInfo> Models);

public sealed record ModelsDevCost(double Input, double Output, double CacheRead, double CacheWrite);

/// <summary>
/// models.dev v2（及 v1）目录解码、协议路由与变体生成。
/// 对齐 packages/core/src/models-dev.ts、models-dev/v1.ts 与 variant.ts 的核心子集。
/// </summary>
public static class ModelsDevCatalog
{
    public const string DefaultSource = "https://models.opencode.ai";
    public const string CatalogPath =
        "/experimental/v2.0/api.json?type=chat,decision,image,video,realtime,embedding,transcription,speech";

    private static readonly string[] KnownTypes =
    [
        "chat", "decision", "image", "video", "realtime", "embedding", "transcription", "speech",
    ];

    public static bool IsV1(JsonElement catalog)
    {
        if (catalog.ValueKind != JsonValueKind.Object) return false;
        return catalog.EnumerateObject().Any(p =>
            p.Value.ValueKind == JsonValueKind.Object && p.Value.TryGetProperty("npm", out _));
    }

    /// <summary>把 v1 目录转成 v2 形状（v2 provider 保持原样）。</summary>
    public static JsonElement ToV2(JsonElement catalog)
    {
        if (!IsV1(catalog)) return catalog.Clone();
        var root = new JsonObject();
        foreach (var provider in catalog.EnumerateObject())
        {
            var p = provider.Value;
            if (p.ValueKind != JsonValueKind.Object || !p.TryGetProperty("npm", out _))
            {
                root[provider.Name] = JsonNode.Parse(p.GetRawText());
                continue;
            }
            var npm = JsonHelper.S(p, "npm") ?? "";
            var providerApi = JsonHelper.S(p, "api") ?? "";
            var defaultProtocol = npm is "@ai-sdk/openai" or "@ai-sdk/azure" or "@ai-sdk/xai"
                ? "responses" : "chat-completions";
            var models = new JsonObject();
            if (p.TryGetProperty("models", out var ms) && ms.ValueKind == JsonValueKind.Object)
            {
                foreach (var m in ms.EnumerateObject())
                {
                    var item = m.Value;
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var protocol = defaultProtocol;
                    var field = JsonHelper.S(item, "interleaved");
                    if (item.TryGetProperty("provider", out var pinfo) && pinfo.ValueKind == JsonValueKind.Object)
                    {
                        protocol = JsonHelper.S(pinfo, "shape") == "responses" ? "responses" : defaultProtocol;
                        field ??= JsonHelper.S(pinfo, "field");
                    }
                    var apiEntry = new JsonObject
                    {
                        ["base_url"] = JsonHelper.S(item, "provider") is null
                            ? providerApi
                            : JsonHelper.S(JsonHelper.Prop(item, "provider"), "api") ?? providerApi,
                        ["sdk"] = new JsonObject { ["aisdk"] = npm },
                    };
                    if (field is not null)
                        apiEntry["compatibility"] = new JsonObject { ["reasoning_field"] = field };
                    var converted = new JsonObject
                    {
                        ["id"] = JsonHelper.S(item, "id") ?? m.Name,
                        ["type"] = JsonHelper.S(item, "type") ?? "chat",
                        ["name"] = JsonHelper.S(item, "name") ?? m.Name,
                        ["family"] = JsonHelper.S(item, "family"),
                        ["release_date"] = JsonHelper.S(item, "release_date") ?? "",
                        ["status"] = JsonHelper.S(item, "status"),
                        ["modalities"] = item.TryGetProperty("modalities", out var mods)
                            ? JsonNode.Parse(mods.GetRawText())
                            : new JsonObject
                            {
                                ["input"] = new JsonArray("text"),
                                ["output"] = new JsonArray("text"),
                            },
                        ["capabilities"] = new JsonObject
                        {
                            ["tools"] = new JsonObject
                                { ["supported"] = JsonHelper.B(item, "tool_call") ?? false },
                            ["reasoning"] = ConvertV1Reasoning(item),
                            ["temperature"] = JsonHelper.B(item, "temperature"),
                        },
                        ["limit"] = item.TryGetProperty("limit", out var lim)
                            ? JsonNode.Parse(lim.GetRawText()) : null,
                        ["cost"] = item.TryGetProperty("cost", out var c) ? ConvertV1Cost(c) : null,
                        ["api"] = new JsonObject { [protocol] = apiEntry },
                    };
                    models[m.Name] = converted;
                }
            }
            root[provider.Name] = new JsonObject
            {
                ["id"] = JsonHelper.S(p, "id") ?? provider.Name,
                ["name"] = JsonHelper.S(p, "name") ?? provider.Name,
                ["env"] = p.TryGetProperty("env", out var env) && env.ValueKind == JsonValueKind.Array
                    ? JsonNode.Parse(env.GetRawText()) : new JsonArray(),
                ["models"] = models,
            };
        }
        return JsonDocument.Parse(root.ToJsonString()).RootElement.Clone();
    }

    private static JsonObject ConvertV1Reasoning(JsonElement item)
    {
        if (JsonHelper.B(item, "reasoning") != true) return new JsonObject { ["supported"] = false };
        var result = new JsonObject { ["supported"] = true };
        if (item.TryGetProperty("reasoning_options", out var opts) && opts.ValueKind == JsonValueKind.Array)
        {
            foreach (var o in opts.EnumerateArray())
            {
                var type = JsonHelper.S(o, "type");
                if (type == "toggle") result["toggle"] = true;
                else if (type == "effort" && o.TryGetProperty("values", out var vals) && vals.ValueKind == JsonValueKind.Array)
                    result["effort"] = new JsonArray(vals.EnumerateArray()
                        .Where(v => v.ValueKind == JsonValueKind.String && v.GetString() != "null")
                        .Select(v => (JsonNode?)v.GetString()).ToArray());
                else if (type == "budget_tokens")
                    result["budget"] = new JsonObject
                    {
                        ["min"] = JsonHelper.I(o, "min"),
                        ["max"] = JsonHelper.I(o, "max"),
                    };
            }
        }
        return result;
    }

    private static JsonObject ConvertV1Cost(JsonElement c)
    {
        var tiers = new JsonArray();
        if (c.TryGetProperty("tiers", out var ts) && ts.ValueKind == JsonValueKind.Array)
            foreach (var t in ts.EnumerateArray())
            {
                var size = JsonHelper.D(JsonHelper.Prop(t, "tier"), "size");
                if (size is null) continue;
                tiers.Add(new JsonObject
                {
                    ["when"] = new JsonObject { ["context"] = new JsonObject { ["gt"] = size } },
                    ["price"] = JsonHelper.D(t, "input"),
                    ["cache"] = new JsonObject
                    {
                        ["read"] = JsonHelper.D(t, "cache_read"),
                        ["write"] = JsonHelper.D(t, "cache_write"),
                    },
                });
            }
        return new JsonObject
        {
            ["text"] = new JsonObject
            {
                ["input"] = new JsonObject
                {
                    ["price"] = JsonHelper.D(c, "input") ?? 0.0,
                    ["cache"] = new JsonObject
                    {
                        ["read"] = JsonHelper.D(c, "cache_read"),
                        ["write"] = JsonHelper.D(c, "cache_write"),
                    },
                    ["overrides"] = tiers,
                },
                ["output"] = new JsonObject
                {
                    ["price"] = JsonHelper.D(c, "output") ?? 0.0,
                },
            },
        };
    }

    public static IReadOnlyList<ModelsDevSnapshot> Normalize(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return Normalize(ToV2(doc.RootElement));
    }

    public static IReadOnlyList<ModelsDevSnapshot> Normalize(JsonElement catalog)
    {
        if (catalog.ValueKind != JsonValueKind.Object) return [];
        var v2 = ToV2(catalog);
        var snapshots = new List<ModelsDevSnapshot>();
        foreach (var provider in v2.EnumerateObject())
        {
            var p = provider.Value;
            if (p.ValueKind != JsonValueKind.Object) continue;
            var id = JsonHelper.S(p, "id") ?? provider.Name;
            var name = JsonHelper.S(p, "name") ?? id;
            var env = JsonHelper.StrArray(p, "env");
            if (!p.TryGetProperty("models", out var ms) || ms.ValueKind != JsonValueKind.Object) continue;
            var models = new List<ModelsDevModelInfo>();
            string? mostCommonPackage = null;
            string? providerBaseUrl = null;
            var routes = new List<(string Key, ApiRoute Route)>();
            foreach (var m in ms.EnumerateObject())
            {
                var route = Route(JsonHelper.Prop(m.Value, "api"));
                if (route is null) continue;
                routes.Add((m.Name, route));
                if (route.Package is not null)
                    mostCommonPackage ??= route.Package;
            }
            providerBaseUrl = routes.Select(r => r.Route.BaseUrl)
                .FirstOrDefault(u => !string.IsNullOrEmpty(u));

            foreach (var (key, route) in routes)
            {
                var item = JsonHelper.Prop(ms, key);
                if (item.ValueKind != JsonValueKind.Object) continue;
                var type = JsonHelper.S(item, "type") ?? "chat";
                if (!KnownTypes.Contains(type)) continue;
                var modelId = JsonHelper.S(item, "id") ?? key;
                var modelName = JsonHelper.S(item, "name") ?? modelId;
                var mods = JsonHelper.Prop(item, "modalities");
                var input = JsonHelper.StrArray(mods, "input").Select(Modality).Distinct().ToArray();
                var output = JsonHelper.StrArray(mods, "output").Select(Modality).Distinct().ToArray();
                var caps = JsonHelper.Prop(item, "capabilities");
                var tools = JsonHelper.B(JsonHelper.Prop(caps, "tools"), "supported") ?? false;
                var reasoning = JsonHelper.Prop(caps, "reasoning");
                var limit = JsonHelper.Prop(item, "limit");
                var context = (int)(JsonHelper.D(limit, "context") ?? 0);
                var inputLimit = JsonHelper.I(limit, "input");
                var outputLimit = (int)(JsonHelper.D(limit, "output") ?? 0);
                var cost = Cost(JsonHelper.Prop(item, "cost"));
                var variants = VariantResolver.Resolve(route.Protocol ?? "chat-completions", reasoning,
                    outputLimit, modelId);
                var defaultVariant = VariantResolver.DefaultVariant(reasoning, variants);
                models.Add(new ModelsDevModelInfo(
                    modelId, id, modelName, type, JsonHelper.S(item, "family") ?? "",
                    route.Protocol, route.Package != mostCommonPackage ? route.Package : null,
                    route.BaseUrl != providerBaseUrl ? route.BaseUrl : null,
                    input, output, tools, context, inputLimit, outputLimit,
                    cost.Input, cost.Output, cost.CacheRead, cost.CacheWrite,
                    variants, defaultVariant, JsonHelper.S(item, "release_date") ?? "",
                    JsonHelper.S(item, "status") ?? "active",
                    JsonHelper.B(reasoning, "supported") ?? false));
            }
            if (models.Count == 0) continue;
            snapshots.Add(new ModelsDevSnapshot(
                new ModelsDevProviderInfo(id, name, mostCommonPackage, providerBaseUrl, env), models));
        }
        return snapshots;
    }

    private sealed record ApiRoute(string? Protocol, string? Package, string? BaseUrl);

    private static ApiRoute? Route(JsonElement api)
    {
        if (api.ValueKind != JsonValueKind.Object) return null;
        foreach (var entry in api.EnumerateObject())
        {
            var sdk = JsonHelper.Prop(entry.Value, "sdk");
            var package = JsonHelper.S(sdk, "opencodeai") ?? JsonHelper.S(sdk, "aisdk");
            if (package is null) continue;
            var baseUrl = JsonHelper.S(entry.Value, "base_url");
            return new ApiRoute(entry.Name, package, string.IsNullOrEmpty(baseUrl) ? null : baseUrl);
        }
        return null;
    }

    /// <summary>解析 v2 的 cost.text 或 v1 转换后的 cost.text；只保留每 token 的基础档与首个 context 档。</summary>
    public static ModelsDevCost Cost(JsonElement cost)
    {
        if (cost.ValueKind != JsonValueKind.Object) return new ModelsDevCost(0, 0, 0, 0);
        var text = JsonHelper.Prop(cost, "text");
        if (text.ValueKind != JsonValueKind.Object) return new ModelsDevCost(0, 0, 0, 0);
        var input = JsonHelper.Prop(text, "input");
        var output = JsonHelper.Prop(text, "output");
        if (input.ValueKind != JsonValueKind.Object || output.ValueKind != JsonValueKind.Object)
            return new ModelsDevCost(0, 0, 0, 0);
        var unit = JsonHelper.S(input, "unit");
        if (unit is not null && unit != "token") return new ModelsDevCost(0, 0, 0, 0);
        var cache = JsonHelper.Prop(input, "cache");
        var write = JsonHelper.Prop(cache, "write");
        return new ModelsDevCost(
            JsonHelper.D(input, "price") ?? 0,
            JsonHelper.D(output, "price") ?? 0,
            JsonHelper.D(cache, "read") ?? 0,
            write.ValueKind == JsonValueKind.Number ? (JsonHelper.D(cache, "write") ?? 0) : 0);
    }

    private static string Modality(string value)
    {
        if (value == "application/pdf") return "pdf";
        var kind = value.Split('/')[0];
        return kind is "text" or "image" or "audio" or "video" ? kind : value;
    }

    /// <summary>拉取远端 models.dev 目录（v2 优先，404 回退 v1），或读取本地 JSON 文件。</summary>
    public static async Task<IReadOnlyList<ModelsDevSnapshot>> LoadAsync(
        HttpClient? http = null, string? url = null, string? file = null, CancellationToken ct = default)
    {
        if (!string.IsNullOrEmpty(file))
            return Normalize(await File.ReadAllTextAsync(file, ct));
        var client = http ?? new HttpClient();
        var source = (url ?? DefaultSource).TrimEnd('/');
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(10));
        string json;
        try
        {
            using var resp = await client.GetAsync(source + CatalogPath, cts.Token);
            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound && source == DefaultSource)
            {
                using var fallback = await client.GetAsync("https://models.dev/api.json", cts.Token);
                fallback.EnsureSuccessStatusCode();
                json = await fallback.Content.ReadAsStringAsync(cts.Token);
            }
            else
            {
                resp.EnsureSuccessStatusCode();
                json = await resp.Content.ReadAsStringAsync(cts.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("models.dev catalog request timed out");
        }
        return Normalize(json);
    }
}
