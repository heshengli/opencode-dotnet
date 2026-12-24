using System.Text.Json;
using System.Text.RegularExpressions;

namespace OpenCodeNet.Core.Tools;

/// <summary>
/// 对齐 origin/dev packages/core/src/tool/plugin/websearch.ts。
/// 支持 DuckDuckGo HTML 检索（无需 API Key）以及可选的 Brave/Tavily 搜索 API（通过环境变量）。
/// </summary>
public sealed class WebSearchTool : IAgentTool
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(25) };

    public string Name => "websearch";
    public bool IsReadOnly => true;

    public string Description =>
        "联网搜索最新信息。用于查询文档、API、报错、版本更新等时效性内容；返回标题、链接与摘要列表。";

    public string ParametersJsonSchema => """
    {
      "type": "object",
      "properties": {
        "query": { "type": "string", "description": "搜索关键词" },
        "limit": { "type": "integer", "description": "返回结果条数，默认 5，最大 10" }
      },
      "required": ["query"],
      "additionalProperties": false
    }
    """;

    public async Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken)
    {
        var query = JsonArgs.RequireString(args, "query");
        var limit = Math.Clamp(JsonArgs.OptionalInt(args, "limit") ?? 5, 1, 10);

        var braveKey = Environment.GetEnvironmentVariable("BRAVE_API_KEY");
        if (!string.IsNullOrWhiteSpace(braveKey))
            return await SearchBraveAsync(query, limit, braveKey, cancellationToken);

        var tavilyKey = Environment.GetEnvironmentVariable("TAVILY_API_KEY");
        if (!string.IsNullOrWhiteSpace(tavilyKey))
            return await SearchTavilyAsync(query, limit, tavilyKey, cancellationToken);

        return await SearchDuckDuckGoAsync(query, limit, cancellationToken);
    }

    private async Task<ToolResult> SearchBraveAsync(string query, int limit, string key, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.search.brave.com/res/v1/web/search?q={Uri.EscapeDataString(query)}&count={limit}");
            req.Headers.Add("X-Subscription-Token", key);
            req.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
            using var res = await Http.SendAsync(req, ct);
            var json = await res.Content.ReadAsStringAsync(ct);
            if (!res.IsSuccessStatusCode) return new ToolResult($"Brave 搜索失败 HTTP {(int)res.StatusCode}: {json[..Math.Min(json.Length, 300)]}", true);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("web", out var web) || !web.TryGetProperty("results", out var results))
                return new ToolResult("未找到结果");
            var lines = results.EnumerateArray().Select(r =>
                $"- [{Get(r, "title")}]({Get(r, "url")}): {Get(r, "description")}").ToList();
            return new ToolResult(string.Join("\n", lines).Length == 0 ? "未找到结果" : string.Join("\n", lines));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new ToolResult($"Brave 搜索失败: {ex.Message}", true);
        }
    }

    private async Task<ToolResult> SearchTavilyAsync(string query, int limit, string key, CancellationToken ct)
    {
        try
        {
            var body = JsonSerializer.Serialize(new { api_key = key, query, max_results = limit });
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.tavily.com/search")
            { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
            using var res = await Http.SendAsync(req, ct);
            var json = await res.Content.ReadAsStringAsync(ct);
            if (!res.IsSuccessStatusCode) return new ToolResult($"Tavily 搜索失败 HTTP {(int)res.StatusCode}", true);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("results", out var results)) return new ToolResult("未找到结果");
            var lines = results.EnumerateArray().Select(r =>
                $"- [{Get(r, "title")}]({Get(r, "url")}): {Get(r, "content")}").ToList();
            return new ToolResult(lines.Count == 0 ? "未找到结果" : string.Join("\n", lines));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new ToolResult($"Tavily 搜索失败: {ex.Message}", true);
        }
    }

    private async Task<ToolResult> SearchDuckDuckGoAsync(string query, int limit, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"https://html.duckduckgo.com/html/?q={Uri.EscapeDataString(query)}");
            req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (compatible; OpenCodeNet/0.4)");
            using var res = await Http.SendAsync(req, ct);
            var html = await res.Content.ReadAsStringAsync(ct);
            if (!res.IsSuccessStatusCode) return new ToolResult($"搜索失败 HTTP {(int)res.StatusCode}", true);

            var results = new List<string>();
            var pattern = new Regex(@"<a[^>]*class=""result__a""[^>]*href=""(?<url>[^""]+)""[^>]*>(?<title>.*?)</a>[\s\S]*?<a[^>]*class=""result__snippet""[^>]*>(?<snip>.*?)</a>", RegexOptions.IgnoreCase);
            foreach (Match m in pattern.Matches(html))
            {
                if (results.Count >= limit) break;
                var title = StripTags(m.Groups["title"].Value);
                var url = System.Net.WebUtility.HtmlDecode(m.Groups["url"].Value);
                var snip = StripTags(m.Groups["snippet"].Value);
                results.Add($"- [{title}]({url}): {snip}");
            }
            return new ToolResult(results.Count == 0 ? "未找到结果（可配置 BRAVE_API_KEY 或 TAVILY_API_KEY 提升稳定性）" : string.Join("\n", results));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new ToolResult($"搜索失败: {ex.Message}", true);
        }
    }

    private static string Get(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v.ToString() : "";

    private static string StripTags(string s) =>
        System.Net.WebUtility.HtmlDecode(Regex.Replace(s, "<[^>]+>", "")).Trim();
}
