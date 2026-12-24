using System.Text;
using System.Text.Json;

namespace OpenCodeNet.Core.Providers;

public sealed record CopilotRequestMetadata(bool Agent, bool Vision);

/// <summary>
/// GitHub Copilot 请求头与会话 Interaction 语义。
/// 对齐 packages/core/src/plugin/provider/github-copilot.ts 的
/// copilotEntitlementError / interactionType / requestMetadata / applyHeaders / utilityTitle。
/// </summary>
public static class CopilotRequestPolicy
{
    public const string DefaultUserAgent = "vscode/1.99.0 copilot-chat/0.30.0";
    public const string UtilityTitleModel = "gpt-4o-mini";

    public static string NormalizeDomain(string input) =>
        input.Replace("https://", "", StringComparison.OrdinalIgnoreCase)
            .Replace("http://", "", StringComparison.OrdinalIgnoreCase)
            .TrimEnd('/');

    public static string UserUrl(string? enterprise = null) =>
        $"https://api.{(string.IsNullOrEmpty(enterprise) ? "github.com" : NormalizeDomain(enterprise))}/copilot_internal/user";

    public static string BaseUrl(string? enterprise = null) =>
        string.IsNullOrEmpty(enterprise)
            ? GitHubCopilotProvider.DefaultApiBaseUrl
            : $"https://copilot-api.{NormalizeDomain(enterprise)}";

    public static string? EntitlementError(bool? chatEnabled, bool? canSignupForLimited)
    {
        if (chatEnabled != false) return null;
        return canSignupForLimited == true
            ? "This GitHub account is not signed up for GitHub Copilot. Sign up for Copilot Free at https://github.com/features/copilot/plans and connect again."
            : "This GitHub account does not have GitHub Copilot access. It needs an active Copilot subscription or a seat assigned by an organization.";
    }

    public static string InteractionType(string kind, bool child = false) => kind switch
    {
        "title" => "conversation-background",
        "compaction" => "conversation-compaction",
        _ => child ? "conversation-subagent" : "conversation-agent",
    };

    public static CopilotRequestMetadata RequestMetadata(string url, JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object)
            return new CopilotRequestMetadata(false, false);

        if (body.TryGetProperty("input", out var input) && input.ValueKind == JsonValueKind.Array)
        {
            var items = input.EnumerateArray().ToArray();
            var last = items.LastOrDefault();
            var agent = last.ValueKind != JsonValueKind.Object ||
                        Prop(last, "role") is not { ValueKind: JsonValueKind.String } s || s.GetString() != "user";
            var vision = items.Any(item =>
                item.ValueKind == JsonValueKind.Object &&
                new[] { "content", "output" }.Any(k => HasPart(Prop(item, k), "input_image")));
            return new CopilotRequestMetadata(agent, vision);
        }

        if (body.TryGetProperty("messages", out var messages) && messages.ValueKind == JsonValueKind.Array)
        {
            var items = messages.EnumerateArray().ToArray();
            var last = items.LastOrDefault();
            if (url.Contains("completions", StringComparison.OrdinalIgnoreCase))
            {
                var previous = items.Length >= 2 ? items[^2] : default;
                var agent = last.ValueKind != JsonValueKind.Object ||
                            Prop(last, "role") is not { ValueKind: JsonValueKind.String } s || s.GetString() != "user" ||
                            (previous.ValueKind == JsonValueKind.Object &&
                             Prop(previous, "role") is { ValueKind: JsonValueKind.String } ps && ps.GetString() == "tool");
                var vision = items.Any(m => HasPart(Prop(m, "content"), "image_url"));
                return new CopilotRequestMetadata(agent, vision);
            }
            var content = Prop(last, "content");
            var agentOther = last.ValueKind != JsonValueKind.Object ||
                             Prop(last, "role") is not { ValueKind: JsonValueKind.String } rs || rs.GetString() != "user" ||
                             content.ValueKind != JsonValueKind.Array ||
                             !content.EnumerateArray().Any(p => p.ValueKind == JsonValueKind.Object &&
                                 Prop(p, "type") is { ValueKind: JsonValueKind.String } ts && ts.GetString() != "tool_result");
            var visionOther = items.Any(m =>
                HasPart(Prop(m, "content"), "image") ||
                (Prop(m, "content").ValueKind == JsonValueKind.Array &&
                 Prop(m, "content").EnumerateArray().Any(p => p.ValueKind == JsonValueKind.Object &&
                     Prop(p, "type") is { ValueKind: JsonValueKind.String } t && t.GetString() == "tool_result" &&
                     HasPart(Prop(p, "content"), "image"))));
            return new CopilotRequestMetadata(agentOther, visionOther);
        }
        return new CopilotRequestMetadata(false, false);
    }

    /// <summary>按 Copilot 客户端约定设置请求头；token 会覆盖已有的 authorization/x-api-key。</summary>
    public static void ApplyHeaders(
        IDictionary<string, string> headers, string? token, CopilotRequestMetadata metadata)
    {
        var keys = headers.Keys.Where(k =>
            k.Equals("authorization", StringComparison.OrdinalIgnoreCase) ||
            k.Equals("x-api-key", StringComparison.OrdinalIgnoreCase)).ToArray();
        foreach (var k in keys) headers.Remove(k);
        if (!string.IsNullOrEmpty(token)) headers["Authorization"] = "Bearer " + token;

        headers["User-Agent"] = DefaultUserAgent;
        headers["Openai-Intent"] = "conversation-edits";
        headers["X-GitHub-Api-Version"] = GitHubCopilotProvider.ApiVersion;
        if (metadata.Agent) headers["x-initiator"] = "agent";
        else if (!headers.Keys.Any(k => k.Equals("x-initiator", StringComparison.OrdinalIgnoreCase)))
            headers["x-initiator"] = "user";
        if (metadata.Vision) headers["Copilot-Vision-Request"] = "true";
    }

    private static bool HasPart(JsonElement content, string type)
    {
        if (content.ValueKind != JsonValueKind.Array) return false;
        return content.EnumerateArray().Any(p => p.ValueKind == JsonValueKind.Object &&
            Prop(p, "type") is { ValueKind: JsonValueKind.String } t && t.GetString() == type);
    }

    private static JsonElement Prop(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : default;

    /// <summary>免费、受限的工具模型生成会话标题（gpt-4o-mini，非流式）。</summary>
    public static async Task<string?> UtilityTitleAsync(
        HttpClient http, string baseUrl, string token, string sessionId,
        string system, IReadOnlyList<(string Role, string Text)> messages,
        int? maxTokens = null, CancellationToken ct = default)
    {
        var list = new List<object>();
        if (!string.IsNullOrEmpty(system)) list.Add(new { role = "system", content = system });
        foreach (var (role, contentText) in messages) list.Add(new { role, content = contentText });
        var body = new Dictionary<string, object?>
        {
            ["model"] = UtilityTitleModel,
            ["messages"] = list,
            ["stream"] = false,
        };
        if (maxTokens is not null) body["max_tokens"] = maxTokens;
        using var req = new HttpRequestMessage(HttpMethod.Post, baseUrl.TrimEnd('/') + "/chat/completions")
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
        foreach (var (k, v) in GitHubCopilotProvider.RequestHeaders(token))
            req.Headers.TryAddWithoutValidation(k, v);
        req.Headers.TryAddWithoutValidation("Openai-Intent", "conversation-edits");
        req.Headers.TryAddWithoutValidation("X-Interaction-Type", "agent-session-name-generation");
        req.Headers.TryAddWithoutValidation("X-Interaction-Id", sessionId);
        req.Headers.TryAddWithoutValidation("x-initiator", "agent");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(20));
        using var resp = await http.SendAsync(req, cts.Token);
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cts.Token));
        var choices = Prop(doc.RootElement, "choices");
        if (choices.ValueKind != JsonValueKind.Array) return null;
        var first = choices.EnumerateArray().FirstOrDefault();
        var contentEl = Prop(Prop(first, "message"), "content");
        var text = contentEl.ValueKind == JsonValueKind.String ? contentEl.GetString() : null;
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }
}
