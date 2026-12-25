using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OpenCodeNet.Core.Codemode;

/// <summary>
/// OpenAPI 工具执行期（对齐 @opencode/codemode openapi/runtime.ts）：
/// 路径/查询/头/体绑定、认证方案解析与应用、状态码判定、50 MiB 响应上限与 1024 字符错误体截断。
/// </summary>
public static partial class CodeModeOpenApi
{
    [GeneratedRegex(@"[!'()*]")]
    private static partial Regex ExtraReservedRegex();

    [GeneratedRegex(@"\{[^{}]+\}")]
    private static partial Regex PathTemplateRegex();

    /// <summary>一次 OpenAPI 调用的结果；Ok 为 true 时 Value 为解析后的响应体，否则 Error 为工具级错误说明。</summary>
    public sealed record OpenApiInvokeResult(object? Value, string? Error)
    {
        public bool Ok => Error is null;
        public static OpenApiInvokeResult Success(object? value) => new(value, null);
        public static OpenApiInvokeResult Fail(string message) => new(null, message);
    }

    private sealed record AppliedAuth(Dictionary<string, string> Headers, Dictionary<string, string> Query);

    private sealed record BuiltRequest(
        string Url,
        string Method,
        List<KeyValuePair<string, string>> Query,
        Dictionary<string, string> Headers,
        string? BodyJson,
        string? BodyMediaType);

    /// <summary>按 GeneratedTool 规格执行一次 HTTP 调用；认证在请求构造之后解析，与上游顺序一致。</summary>
    public static async Task<OpenApiInvokeResult> InvokeAsync(
        GeneratedTool tool,
        object? input,
        HttpClient client,
        CancellationToken cancellationToken = default)
    {
        var value = input is IDictionary<string, object?> map
            ? map
            : new Dictionary<string, object?>(StringComparer.Ordinal);
        var built = BuildRequest(tool, value);
        if (built.Error is not null) return OpenApiInvokeResult.Fail(built.Error);
        var request = built.Request!;

        var (auth, authError) = ResolveAuth(tool);
        if (authError is not null) return OpenApiInvokeResult.Fail(authError);
        foreach (var (name, item) in auth!.Query)
            request.Query.Add(new KeyValuePair<string, string>(name, item));
        foreach (var (name, item) in auth.Headers)
            request.Headers[name] = item;

        var fullUrl = request.Query.Count == 0
            ? request.Url
            : request.Url + (request.Url.Contains('?') ? "&" : "?") +
              string.Join("&", request.Query.Select(kv =>
                  $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));

        using var message = new HttpRequestMessage(new HttpMethod(request.Method), fullUrl);
        foreach (var (name, item) in request.Headers)
            message.Headers.TryAddWithoutValidation(name, item);
        if (request.BodyJson is not null)
        {
            message.Content = new StringContent(request.BodyJson, Encoding.UTF8);
            message.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(request.BodyMediaType!);
        }

        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or IOException)
        {
            return OpenApiInvokeResult.Fail($"{tool.Label()} failed: transport error ({ex.Message})");
        }

        using (response)
        {
            var (text, readError) = await ReadResponseBodyAsync(response, tool, cancellationToken).ConfigureAwait(false);
            if (readError is not null) return OpenApiInvokeResult.Fail(readError);

            var contentType = response.Content.Headers.ContentType?.MediaType;
            var json = contentType is not null && IsJsonMediaType(contentType);
            object? parsed = null;
            var malformed = false;
            if (text.Length == 0) parsed = null;
            else if (json)
            {
                try
                {
                    using var doc = JsonDocument.Parse(text);
                    parsed = doc.RootElement.Clone();
                }
                catch (JsonException) { malformed = true; }
            }
            else parsed = text;

            var status = (int)response.StatusCode;
            if (status < 200 || status >= 300)
            {
                var rendered = parsed is JsonElement je
                    ? (je.ValueKind == JsonValueKind.String ? je.GetString() ?? "" : text)
                    : parsed as string ?? text;
                var summary = rendered.Length == 0 || rendered == "null"
                    ? "no response body"
                    : rendered.Length > MaxErrorBodyChars
                        ? rendered[..MaxErrorBodyChars] + "..."
                        : rendered;
                return OpenApiInvokeResult.Fail($"{tool.Label()} failed with HTTP {status}: {summary}");
            }
            if (json && malformed)
                return OpenApiInvokeResult.Fail($"{tool.Label()} returned malformed JSON.");
            return OpenApiInvokeResult.Success(parsed);
        }
    }

    /// <summary>生成的工具对应的 method + path 标签（用于错误信息）。</summary>
    private static string Label(this GeneratedTool tool) =>
        $"{tool.Operation.Method} {tool.Operation.Path}";

    private static (string? Error, BuiltRequest? Request) BuildRequest(
        GeneratedTool tool, IDictionary<string, object?> input)
    {
        var label = tool.Label();
        var url = BuildUrl(tool, input);
        if (url.Error is not null) return (url.Error, null);
        var missing = tool.Fields.FirstOrDefault(f =>
            f.Required && f.Location != "path" && !input.ContainsKey(f.InputName));
        if (missing is not null)
        {
            var kind = missing.Location == "body" ? "body field" : $"{missing.Location} parameter";
            return ($"Missing required {kind} '{missing.InputName}'.", null);
        }

        var query = new List<KeyValuePair<string, string>>();
        foreach (var field in tool.Fields.Where(f => f.Location == "query"))
        {
            if (!input.TryGetValue(field.InputName, out var item)) continue;
            var serialized = SerializeQuery(field, item);
            if (serialized.Error is not null) return (serialized.Error, null);
            query.AddRange(serialized.Pairs);
        }

        var headers = new Dictionary<string, string>(tool.Headers, StringComparer.OrdinalIgnoreCase);
        foreach (var field in tool.Fields.Where(f => f.Location == "header"))
        {
            if (!input.TryGetValue(field.InputName, out var item)) continue;
            var serialized = SerializeSimple(field, item, s => s);
            if (serialized.Error is not null) return (serialized.Error, null);
            headers[field.Name] = serialized.Text!;
        }

        string? bodyJson = null;
        string? bodyMediaType = null;
        if (tool.Body?.Mode == "value")
        {
            var field = tool.Fields.FirstOrDefault(f => f.Location == "body");
            if (field is not null && input.TryGetValue(field.InputName, out var body) && body is not null)
                (bodyJson, bodyMediaType) = (JsonSerializer.Serialize(body), tool.Body.MediaType);
        }
        else if (tool.Body?.Mode == "object")
        {
            var entries = tool.Fields
                .Where(f => f.Location == "body" && input.TryGetValue(f.InputName, out var v) && v is not null)
                .Select(f => new KeyValuePair<string, object?>(f.Name, input[f.InputName]))
                .ToList();
            if (tool.Body.Required || entries.Count > 0)
            {
                var obj = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var (k, v) in entries) obj[k] = v;
                bodyJson = JsonSerializer.Serialize(obj);
                bodyMediaType = tool.Body.MediaType;
            }
        }

        return (null, new BuiltRequest(url.Text!, tool.Method, query, headers, bodyJson, bodyMediaType));
    }

    private static (AppliedAuth Value, string? Error) ResolveAuth(GeneratedTool tool)
    {
        var none = new AppliedAuth(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, string>(StringComparer.Ordinal));
        if (tool.Security.Count == 0) return (none, null);

        var unavailable = new List<string>();
        foreach (var requirement in tool.Security)
        {
            if (requirement.Count == 0) return (none, null);
            var credentials = new List<(string Name, SecurityScheme Scheme, Credential Credential)>();
            var failed = false;
            foreach (var (name, _) in requirement)
            {
                if (!tool.Schemes.TryGetValue(name, out var scheme) || tool.AuthResolver is null)
                {
                    unavailable.Add(name);
                    failed = true;
                    break;
                }
                var context = new AuthContext(name, scheme, requirement[name] ?? [], tool.Operation);
                Credential? credential;
                try { credential = tool.AuthResolver(context); }
                catch (Exception ex) { return (none, $"{tool.Label()} authentication resolution failed: {ex.Message}"); }
                if (credential is null)
                {
                    unavailable.Add(name);
                    failed = true;
                    break;
                }
                credentials.Add((name, scheme, credential));
            }
            if (failed) continue;
            var (applied, error) = ApplyCredentials(credentials, tool.Label());
            return error is null ? (applied, null) : (none, error);
        }
        return (none, $"{tool.Label()} requires authentication; no credential available for: {string.Join(", ", unavailable.Distinct())}.");
    }

    private static (AppliedAuth Value, string? Error) ApplyCredentials(
        IReadOnlyList<(string Name, SecurityScheme Scheme, Credential Credential)> credentials, string label)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var query = new Dictionary<string, string>(StringComparer.Ordinal);
        string? Add(string carrier, string name, string value)
        {
            var target = carrier == "header" ? headers : query;
            if (target.ContainsKey(name))
                return $"Authentication resolves multiple credentials for {carrier} '{name}'.";
            target[name] = value;
            return null;
        }
        foreach (var (name, definition, credential) in credentials)
        {
            if (credential.Type == "bearer")
            {
                var dup = Add("header", "authorization", $"Bearer {credential.Token}");
                if (dup is not null) return (new AppliedAuth(headers, query), dup);
                continue;
            }
            if (credential.Type == "basic")
            {
                var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{credential.Username}:{credential.Password}"));
                var dup = Add("header", "authorization", $"Basic {encoded}");
                if (dup is not null) return (new AppliedAuth(headers, query), dup);
                continue;
            }
            if (credential.Type == "header")
            {
                var dup = Add("header", (credential.Name ?? "").ToLowerInvariant(), credential.Value ?? "");
                if (dup is not null) return (new AppliedAuth(headers, query), dup);
                continue;
            }
            if (definition.Type != "apiKey")
                return (new AppliedAuth(headers, query),
                    $"Security scheme '{name}' is not an apiKey scheme; resolve a bearer, basic, or header credential for it.");
            if (definition.In == "cookie")
                return (new AppliedAuth(headers, query), $"Cookie authentication '{name}' is not supported.");
            var parameter = definition.In == "header" ? definition.Name!.ToLowerInvariant() : definition.Name!;
            var collision = Add(definition.In!, parameter, credential.Value ?? "");
            if (collision is not null) return (new AppliedAuth(headers, query), collision);
        }
        return (new AppliedAuth(headers, query), null);
    }

    private static (string? Text, string? Error) BuildUrl(GeneratedTool tool, IDictionary<string, object?> input)
    {
        var url = tool.Url;
        foreach (var field in tool.Fields.Where(f => f.Location == "path"))
        {
            if (!input.TryGetValue(field.InputName, out var item) || item is null)
                return (null, $"Missing required path parameter '{field.InputName}'.");
            var encoded = SerializeSimple(field, item, EncodePathSegment);
            if (encoded.Error is not null) return (null, encoded.Error);
            var fieldValue = encoded.Text!;
            if (fieldValue is "" or "." or "..")
                return (null, $"Invalid path parameter '{field.InputName}'.");
            url = url.Replace("{" + field.Name + "}", fieldValue, StringComparison.Ordinal);
        }
        var unresolved = PathTemplateRegex().Match(url);
        if (unresolved.Success) return (null, $"Unresolved path parameter {unresolved.Value}.");
        return (url, null);
    }

    private static string EncodePathSegment(string value) =>
        Uri.EscapeDataString(value).Replace("!", "%21").Replace("'", "%27")
            .Replace("(", "%28").Replace(")", "%29").Replace("*", "%2A");

    private static (string? Text, string? Error) SerializeSimple(InputField field, object? value, Func<string, string> encode)
    {
        string? Scalar(object? item)
        {
            if (item is not null && item is not string && item is not bool &&
                item is not int and not long and not double and not float and not decimal)
                return $"Parameter '{field.InputName}' contains an unsupported nested value.";
            return encode(Convert.ToString(item, CultureInfo.InvariantCulture) ?? "");
        }
        if (value is System.Collections.IEnumerable list && value is not string and not IDictionary<string, object?>)
        {
            var items = new List<string>();
            foreach (var element in list)
            {
                var rendered = Scalar(element);
                if (rendered is null) return (null, $"Parameter '{field.InputName}' contains an unsupported nested value.");
                items.Add(rendered);
            }
            return (string.Join(",", items), null);
        }
        if (value is IDictionary<string, object?> obj)
        {
            var entries = new List<string>();
            foreach (var (name, item) in obj)
            {
                var rendered = Scalar(item);
                if (rendered is null) return (null, $"Parameter '{field.InputName}' contains an unsupported nested value.");
                if (field.Explode == true) entries.Add($"{encode(name)}={rendered}");
                else { entries.Add(encode(name)); entries.Add(rendered); }
            }
            return (string.Join(",", entries), null);
        }
        var scalarResult = Scalar(value);
        return scalarResult is null ? (null, $"Parameter '{field.InputName}' contains an unsupported nested value.") : (scalarResult, null);
    }

    private static (List<KeyValuePair<string, string>> Pairs, string? Error) SerializeQuery(InputField field, object? value)
    {
        if (field.Style == "deepObject")
        {
            if (value is not IDictionary<string, object?> obj)
                return ([], $"Deep-object parameter '{field.InputName}' must be an object.");
            var pairs = new List<KeyValuePair<string, string>>();
            foreach (var (name, item) in obj)
            {
                if (item is not null && item is IDictionary<string, object?>)
                    return ([], $"Deep-object parameter '{field.InputName}' contains an unsupported nested value.");
                pairs.Add(new KeyValuePair<string, string>($"{field.Name}[{name}]",
                    Convert.ToString(item, CultureInfo.InvariantCulture) ?? ""));
            }
            return (pairs, null);
        }
        if (value is System.Collections.IEnumerable list && value is not string and not IDictionary<string, object?>)
        {
            if (field.Explode != true)
            {
                var rendered = SerializeSimple(field, value, s => s);
                return rendered.Error is not null
                    ? ([], rendered.Error)
                    : ([new KeyValuePair<string, string>(field.Name, rendered.Text!)], null);
            }
            var pairs = new List<KeyValuePair<string, string>>();
            foreach (var item in list)
            {
                if (item is not null and not string and not bool and not int and not long and not double and not float and not decimal)
                    return ([], $"Parameter '{field.InputName}' contains an unsupported nested value.");
                pairs.Add(new KeyValuePair<string, string>(field.Name, Convert.ToString(item, CultureInfo.InvariantCulture) ?? ""));
            }
            return (pairs, null);
        }
        if (value is IDictionary<string, object?> map && field.Explode == true)
        {
            var pairs = new List<KeyValuePair<string, string>>();
            foreach (var (name, item) in map)
            {
                if (item is not null && item is IDictionary<string, object?>)
                    return ([], $"Query parameter '{field.InputName}' contains an unsupported nested value.");
                pairs.Add(new KeyValuePair<string, string>(name, Convert.ToString(item, CultureInfo.InvariantCulture) ?? ""));
            }
            return (pairs, null);
        }
        var single = SerializeSimple(field, value, s => s);
        return single.Error is not null
            ? ([], single.Error)
            : ([new KeyValuePair<string, string>(field.Name, single.Text!)], null);
    }

    private static async Task<(string Text, string? Error)> ReadResponseBodyAsync(
        HttpResponseMessage response, GeneratedTool tool, CancellationToken cancellationToken)
    {
        var declared = response.Content.Headers.ContentLength;
        if (declared is > MaxResponseBodyBytes)
            return ("", $"{tool.Label()} response exceeds 50 MiB.");
        var buffer = new byte[Math.Min(MaxResponseBodyBytes, (int)Math.Min(declared ?? 64 * 1024, int.MaxValue))];
        var size = 0;
        using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var chunk = new byte[64 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            if (size + read > MaxResponseBodyBytes)
                return ("", $"{tool.Label()} response exceeds 50 MiB.");
            if (size + read > buffer.Length)
            {
                var grown = new byte[Math.Min(MaxResponseBodyBytes, Math.Max(size + read, buffer.Length * 2))];
                Array.Copy(buffer, grown, size);
                buffer = grown;
            }
            Array.Copy(chunk, 0, buffer, size, read);
            size += read;
        }
        return (new UTF8Encoding(false, false).GetString(buffer, 0, size), null);
    }
}
