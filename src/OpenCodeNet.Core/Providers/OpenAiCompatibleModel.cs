using System.IO;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenCodeNet.Core.Chat;

namespace OpenCodeNet.Core.Providers;

public sealed record OpenAiModelOptions
{
    public required string BaseUrl { get; init; }
    public string? ApiKey { get; init; }
    public required string Model { get; init; }
    public double? Temperature { get; init; }
    /// <summary>企业身份联合 Bearer token 提供者（每次请求解析以使用刷新后的 token）。</summary>
    public Func<CancellationToken, Task<string?>>? BearerTokenProvider { get; init; }
    /// <summary>动态请求头（如 {identity:acme} -> 每次请求解析）。</summary>
    public IReadOnlyDictionary<string, Func<CancellationToken, Task<string>>>? DynamicHeaders { get; init; }
}

/// <summary>
/// OpenAI 兼容的 /chat/completions 客户端（DeepSeek、Qwen、GLM、Ollama、vLLM、OpenAI 均可用）。
/// 教学重点：消息如何映射、tool_calls 如何解析、错误/重试如何处理。
/// </summary>
public sealed class OpenAiCompatibleModel : IStreamingChatModel
{
    private readonly HttpClient _http;
    private readonly OpenAiModelOptions _options;
    private readonly string _endpoint;

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public OpenAiCompatibleModel(HttpClient http, OpenAiModelOptions options)
    {
        _http = http;
        _options = options;
        _endpoint = options.BaseUrl.TrimEnd('/') + "/chat/completions";
    }

    public async Task<AssistantTurn> CompleteAsync(
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<ToolSpec> tools,
        CancellationToken cancellationToken = default)
    {
        var body = BuildRequestBody(messages, tools);
        var json = JsonSerializer.Serialize(body, JsonOpts);

        const int maxAttempts = 3;
        for (var attempt = 1; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint);
            await ApplyAuthAsync(request, cancellationToken);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");

            HttpResponseMessage response;
            try
            {
                response = await _http.SendAsync(request, cancellationToken);
            }
            catch (HttpRequestException ex) when (attempt < maxAttempts)
            {
                await Task.Delay(500 * attempt, cancellationToken);
                _ = ex;
                continue;
            }

            using (response)
            {
                var text = await response.Content.ReadAsStringAsync(cancellationToken);
                if (response.IsSuccessStatusCode)
                    return ParseResponse(text);

                var status = (int)response.StatusCode;
                var errorCode = ExtractErrorCode(text);
                // 确定性错误（如 FreeUsageLimitError）重试无意义，直接失败
                if (status == 429 && errorCode is not null)
                    throw new ModelHttpException(status, $"模型接口返回 {status}: {Truncate(text, 600)}", errorCode);
                if ((status == 429 || status >= 500) && attempt < maxAttempts)
                {
                    await Task.Delay(800 * attempt, cancellationToken);
                    continue;
                }

                throw new ModelHttpException(status, $"模型接口返回 {status}: {Truncate(text, 600)}", errorCode);
            }
        }
    }

    /// <summary>
    /// OpenAI 兼容 SSE 流式调用。文本增量通过 onDelta 立即回调；工具调用仍按 index 累积，
    /// 最终返回与 CompleteAsync 同形状的 AssistantTurn，保证 AgentLoop 上层不用分叉。
    /// </summary>
    public async Task<AssistantTurn> StreamAsync(
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<ToolSpec> tools,
        Action<string> onDelta,
        CancellationToken cancellationToken = default)
    {
        var body = BuildRequestBody(messages, tools, stream: true);
        var json = JsonSerializer.Serialize(body, JsonOpts);

        const int maxAttempts = 3;
        for (var attempt = 1; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint);
            await ApplyAuthAsync(request, cancellationToken);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");

            HttpResponseMessage response;
            try
            {
                response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            }
            catch (HttpRequestException) when (attempt < maxAttempts)
            {
                await Task.Delay(500 * attempt, cancellationToken);
                continue;
            }

            using (response)
            {
                if (!response.IsSuccessStatusCode)
                {
                    var status = (int)response.StatusCode;
                    var errorText = await response.Content.ReadAsStringAsync(cancellationToken);
                    var errorCode = ExtractErrorCode(errorText);
                    if (status == 429 && errorCode is not null)
                        throw new ModelHttpException(status, $"模型接口返回 {status}: {Truncate(errorText, 600)}", errorCode);
                    if ((status == 429 || status >= 500) && attempt < maxAttempts)
                    {
                        await Task.Delay(800 * attempt, cancellationToken);
                        continue;
                    }
                    throw new ModelHttpException(status, $"模型接口返回 {status}: {Truncate(errorText, 600)}", errorCode);
                }

                return await ParseStreamAsync(response, onDelta, cancellationToken);
            }
        }
    }

    private static async Task<AssistantTurn> ParseStreamAsync(
        HttpResponseMessage response,
        Action<string> onDelta,
        CancellationToken cancellationToken)
    {
        var content = new StringBuilder();
        var calls = new SortedDictionary<int, ToolCallAccumulator>();
        TokenUsage? usage = null;

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line) || !line.StartsWith("data:", StringComparison.Ordinal))
                continue;

            var payload = line[5..].Trim();
            if (payload == "[DONE]") break;

            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(payload);
            }
            catch (JsonException)
            {
                // 某些代理会插入非 JSON 心跳；忽略即可。
                continue;
            }

            using (doc)
            {
                var root = doc.RootElement;
                if (usage is null && root.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
                    usage = ParseUsage(u);

                if (!root.TryGetProperty("choices", out var choices) ||
                    choices.ValueKind != JsonValueKind.Array ||
                    choices.GetArrayLength() == 0)
                    continue;

                var choice = choices[0];
                if (!choice.TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object)
                    continue;

                if (delta.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String)
                {
                    var piece = c.GetString();
                    if (!string.IsNullOrEmpty(piece))
                    {
                        content.Append(piece);
                        onDelta(piece);
                    }
                }

                if (delta.TryGetProperty("tool_calls", out var toolCalls) && toolCalls.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in toolCalls.EnumerateArray())
                    {
                        var index = item.TryGetProperty("index", out var idx) && idx.ValueKind == JsonValueKind.Number
                            ? idx.GetInt32()
                            : calls.Count;

                        if (!calls.TryGetValue(index, out var acc))
                        {
                            acc = new ToolCallAccumulator();
                            calls[index] = acc;
                        }

                        if (item.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                        {
                            var value = id.GetString();
                            if (!string.IsNullOrEmpty(value)) acc.Id = value!;
                        }

                        if (item.TryGetProperty("function", out var fn) && fn.ValueKind == JsonValueKind.Object)
                        {
                            if (fn.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String)
                            {
                                var namePiece = n.GetString();
                                if (!string.IsNullOrEmpty(namePiece)) acc.Name = namePiece!;
                            }
                            if (fn.TryGetProperty("arguments", out var a) && a.ValueKind == JsonValueKind.String)
                                acc.Arguments.Append(a.GetString());
                        }
                    }
                }
            }
        }

        var resultCalls = calls
            .Select(pair => new ToolCall
            {
                Id = string.IsNullOrEmpty(pair.Value.Id) ? $"call_{pair.Key}" : pair.Value.Id,
                Name = pair.Value.Name,
                ArgumentsJson = pair.Value.Arguments.Length == 0 ? "{}" : pair.Value.Arguments.ToString(),
            })
            .ToList();

        return new AssistantTurn(content.ToString(), resultCalls, usage);
    }

    private sealed class ToolCallAccumulator
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public StringBuilder Arguments { get; } = new();
    }

    private static TokenUsage? ParseUsage(JsonElement u)
    {
        var inTok = u.TryGetProperty("prompt_tokens", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetInt32() : 0;
        var outTok = u.TryGetProperty("completion_tokens", out var o) && o.ValueKind == JsonValueKind.Number ? o.GetInt32() : 0;
        return new TokenUsage(inTok, outTok);
    }

    /// <summary>每次请求解析身份 token 与动态请求头（对齐 specs/v2/identities.md）。</summary>
    private async Task ApplyAuthAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (_options.DynamicHeaders is { Count: > 0 })
        {
            foreach (var (key, resolve) in _options.DynamicHeaders)
            {
                var value = await resolve(ct);
                request.Headers.Remove(key);
                request.Headers.TryAddWithoutValidation(key, value);
            }
            return; // {identity:...} 头存在时不发送 Authorization
        }
        var token = _options.BearerTokenProvider is not null
            ? await _options.BearerTokenProvider(ct)
            : _options.ApiKey;
        if (!string.IsNullOrEmpty(token))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    private Dictionary<string, object?> BuildRequestBody(IReadOnlyList<ChatMessage> messages, IReadOnlyList<ToolSpec> tools, bool stream = false)
    {
        var list = new List<Dictionary<string, object?>>(messages.Count);
        foreach (var m in messages)
        {
            switch (m.Role)
            {
                case ChatRole.System:
                    list.Add(new() { ["role"] = "system", ["content"] = m.Content ?? "" });
                    break;
                case ChatRole.User:
                    list.Add(new() { ["role"] = "user", ["content"] = m.Content ?? "" });
                    break;
                case ChatRole.Assistant:
                    var msg = new Dictionary<string, object?> { ["role"] = "assistant", ["content"] = m.Content ?? "" };
                    if (m.ToolCalls is { Count: > 0 })
                    {
                        msg["tool_calls"] = m.ToolCalls.Select(c => new Dictionary<string, object?>
                        {
                            ["id"] = c.Id,
                            ["type"] = "function",
                            ["function"] = new Dictionary<string, object?> { ["name"] = c.Name, ["arguments"] = c.ArgumentsJson },
                        }).ToList();
                    }
                    list.Add(msg);
                    break;
                case ChatRole.Tool:
                    list.Add(new()
                    {
                        ["role"] = "tool",
                        ["tool_call_id"] = m.ToolCallId ?? "",
                        ["content"] = m.Content ?? "",
                    });
                    break;
            }
        }

        var body = new Dictionary<string, object?>
        {
            ["model"] = _options.Model,
            ["messages"] = list,
            ["stream"] = stream,
        };
        if (_options.Temperature is { } temp) body["temperature"] = temp;

        if (tools.Count > 0)
        {
            body["tools"] = tools.Select(t => new Dictionary<string, object?>
            {
                ["type"] = "function",
                ["function"] = new Dictionary<string, object?>
                {
                    ["name"] = t.Name,
                    ["description"] = t.Description,
                    ["parameters"] = JsonDocument.Parse(t.ParametersJsonSchema).RootElement.Clone(),
                },
            }).ToList();
            body["tool_choice"] = "auto";
        }

        return body;
    }

    private static AssistantTurn ParseResponse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
            throw new ModelHttpException(500, $"模型响应中没有 choices: {Truncate(json, 400)}");

        var message = choices[0].GetProperty("message");
        string? content = null;
        if (message.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String)
            content = c.GetString();

        var calls = new List<ToolCall>();
        if (message.TryGetProperty("tool_calls", out var tc) && tc.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in tc.EnumerateArray())
            {
                var fn = item.TryGetProperty("function", out var f) ? f : default;
                var name = fn.ValueKind == JsonValueKind.Object && fn.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                var args = fn.ValueKind == JsonValueKind.Object && fn.TryGetProperty("arguments", out var a)
                    ? (a.ValueKind == JsonValueKind.String ? a.GetString() ?? "{}" : a.GetRawText())
                    : "{}";
                var id = item.TryGetProperty("id", out var i) ? i.GetString() ?? $"call_{calls.Count}" : $"call_{calls.Count}";
                calls.Add(new ToolCall { Id = id, Name = name, ArgumentsJson = string.IsNullOrWhiteSpace(args) ? "{}" : args });
            }
        }

        TokenUsage? usage = null;
        if (root.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
        {
            var inTok = u.TryGetProperty("prompt_tokens", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetInt32() : 0;
            var outTok = u.TryGetProperty("completion_tokens", out var o) && o.ValueKind == JsonValueKind.Number ? o.GetInt32() : 0;
            usage = new TokenUsage(inTok, outTok);
        }

        return new AssistantTurn(content, calls, usage);
    }

    /// <summary>从 OpenAI 风格错误体 {"error":{"type":"..."}} 中提取机器可读错误码。</summary>
    private static string? ExtractErrorCode(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object)
                {
                    if (err.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String)
                        return t.GetString();
                    if (err.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String)
                        return c.GetString();
                }
                if (root.TryGetProperty("type", out var rt) && rt.ValueKind == JsonValueKind.String)
                    return rt.GetString();
            }
        }
        catch (JsonException) { }
        return null;
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}
