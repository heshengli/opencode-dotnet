using System.Text;
using System.Text.Json;
using AngleSharp.Html.Parser;
using Markdig;

namespace OpenCodeNet.Core.Tools;

/// <summary>对齐 origin/dev 的 webfetch：抓取 URL 并转为 Markdown 文本。</summary>
public sealed class WebFetchTool : IAgentTool
{
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = true })
    {
        Timeout = TimeSpan.FromSeconds(30),
    };

    public string Name => "webfetch";
    public bool IsReadOnly => true;

    public string Description =>
        "抓取指定 URL 的网页内容并转成 Markdown。用于读取在线文档、API 说明等；返回截断后的正文。";

    public string ParametersJsonSchema => """
    {
      "type": "object",
      "properties": {
        "url": { "type": "string", "description": "要抓取的完整 http/https URL" },
        "format": { "type": "string", "enum": ["markdown", "text", "html"], "description": "输出格式，默认 markdown" },
        "maxChars": { "type": "integer", "description": "最大返回字符数，默认 12000" }
      },
      "required": ["url"],
      "additionalProperties": false
    }
    """;

    public async Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken)
    {
        var url = JsonArgs.RequireString(args, "url");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return new ToolResult("无效的 http/https URL", true);
        var format = JsonArgs.OptionalString(args, "format") ?? "markdown";
        var maxChars = Math.Clamp(JsonArgs.OptionalInt(args, "maxChars") ?? 12000, 500, 100000);

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            req.Headers.UserAgent.ParseAdd("OpenCodeNet/0.4 (+https://opencode.ai)");
            using var res = await Http.SendAsync(req, cancellationToken);
            var raw = await res.Content.ReadAsStringAsync(cancellationToken);
            if (!res.IsSuccessStatusCode)
                return new ToolResult($"HTTP {(int)res.StatusCode}: {raw[..Math.Min(raw.Length, 500)]}", true);

            var contentType = res.Content.Headers.ContentType?.MediaType ?? "";
            string body;
            if (format == "html" || contentType.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) || contentType.StartsWith("text/plain", StringComparison.OrdinalIgnoreCase))
                body = raw;
            else
            {
                var parser = new HtmlParser();
                var doc = parser.ParseDocument(raw);
                foreach (var sel in new[] { "script", "style", "noscript", "svg", "nav", "footer" })
                    foreach (var el in doc.QuerySelectorAll(sel).ToList()) el.Remove();
                var main = doc.QuerySelector("main, article, #content, .markdown-body") ?? doc.Body;
                var html = main?.InnerHtml ?? raw;
                body = format == "text"
                    ? (main?.TextContent ?? "").Trim()
                    : Markdown.ToPlainText(html).Trim();
                if (format == "markdown")
                {
                    // 保留基础 Markdown 结构：用 AngleSharp 转写简化版
                    body = HtmlToMarkdown(main?.InnerHtml ?? raw);
                }
            }

            if (body.Length > maxChars)
                body = body[..maxChars] + $"\n... (已截断，共 {body.Length} 字符)";
            return new ToolResult($"URL: {uri}\n\n{body}");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new ToolResult($"抓取失败: {ex.Message}", true);
        }
    }

    private static string HtmlToMarkdown(string html)
    {
        var parser = new HtmlParser();
        var doc = parser.ParseDocument("<div>" + html + "</div>");
        var sb = new StringBuilder();
        void Walk(AngleSharp.Dom.INode node)
        {
            if (node is AngleSharp.Dom.IElement el)
            {
                var tag = el.LocalName.ToLowerInvariant();
                var prefix = tag switch
                {
                    "h1" => "# ", "h2" => "## ", "h3" => "### ", "h4" => "#### ",
                    "li" => "- ", "blockquote" => "> ", _ => ""
                };
                if (prefix.Length > 0) sb.Append('\n').Append(prefix);
                if (tag == "br") { sb.Append('\n'); return; }
                if (tag == "pre" || tag == "code") { sb.Append('`'); }
                if (tag == "a" && el.GetAttribute("href") is { Length: > 0 } href)
                {
                    sb.Append('[');
                    foreach (var c in el.ChildNodes) Walk(c);
                    sb.Append($"]({href})");
                    return;
                }
                foreach (var c in el.ChildNodes) Walk(c);
                if (tag == "pre" || tag == "code") sb.Append('`');
                if (tag is "p" or "div" or "h1" or "h2" or "h3" or "h4" or "li" or "tr") sb.Append('\n');
            }
            else if (node is AngleSharp.Dom.IText t)
                sb.Append(t.Text);
        }
        foreach (var c in doc.Body!.ChildNodes) Walk(c);
        return RegexWhitespace(sb.ToString());
    }

    private static string RegexWhitespace(string s)
    {
        var raw = s.Replace("\r\n", "\n").Split('\n').Select(l => l.TrimEnd());
        var kept = new List<string>();
        foreach (var l in raw)
        {
            if (string.IsNullOrWhiteSpace(l) && kept.Count > 0 && string.IsNullOrWhiteSpace(kept[^1])) continue;
            kept.Add(l);
        }
        return string.Join("\n", kept).Trim();
    }
}
