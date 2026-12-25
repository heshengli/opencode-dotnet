using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OpenCodeNet.Core.Codemode;

/// <summary>
/// OpenAPI 3.x → Code Mode 工具生成与执行（对齐 @opencode/codemode openapi/{spec,runtime,index,types}.ts）。
/// 拒绝 WebSocket / SSE / 二进制响应 / cookie 参数与认证 / 不支持的 style / 相对或无绝对路径的 server；
/// 方向性投影（request 删 readOnly、response 删 writeOnly），字段冲突消解，HTTP 请求绑定与 50 MiB 响应上限。
/// </summary>
public static partial class CodeModeOpenApi
{
    public const int MaxErrorBodyChars = 1024;
    public const int MaxResponseBodyBytes = 50 * 1024 * 1024;

    private static readonly HashSet<string> Methods = new(StringComparer.OrdinalIgnoreCase)
        { "get", "put", "post", "delete", "options", "head", "patch", "trace" };
    private static readonly string[] ParameterLocations = ["path", "query", "header"];
    private static readonly HashSet<string> IgnoredHeaders = new(StringComparer.OrdinalIgnoreCase)
        { "accept", "content-type", "authorization" };
    private static readonly HashSet<string> RequiredMethodSet = new(StringComparer.Ordinal)
        { "get", "put", "post", "delete", "options", "head", "patch", "trace" };

    public sealed record Operation(string? OperationId, string Method, string Path, string? Summary, string? Description);
    public sealed record SecurityScheme(string Type, string? Name = null, string? In = null, string? Scheme = null);
    public sealed record Credential(string Type, string? Token = null, string? Username = null, string? Password = null,
        string? Value = null, string? Name = null);
    public sealed record AuthContext(string Name, SecurityScheme Definition, IReadOnlyList<string> Scopes, Operation Operation);
    public sealed record Skipped(string Method, string Path, string Reason);
    public sealed record InputField(string InputName, string Name, string Location, bool Required,
        JsonElement Schema, string? Style, bool? Explode);
    public sealed record BodySpec(bool Required, string Mode, string MediaType);
    public sealed record GeneratedTool(
        string Path, string Description, string InputJsonSchema, string? OutputJsonSchema,
        string Url, IReadOnlyList<InputField> Fields, BodySpec? Body,
        IReadOnlyList<Dictionary<string, string[]>> Security,
        IReadOnlyDictionary<string, SecurityScheme> Schemes,
        Func<AuthContext, Credential?>? AuthResolver,
        IReadOnlyDictionary<string, string> Headers)
    {
        public required Operation Operation { get; init; }
        public string Method => Operation.Method;
    }
    public sealed record FromSpecResult(IReadOnlyList<GeneratedTool> Tools, IReadOnlyList<Skipped> Skipped);

    [GeneratedRegex(@"^\{[^{}]+\}$")]
    private static partial Regex TemplateVarRegex();

    [GeneratedRegex(@"^2\d\d$")]
    private static partial Regex SuccessStatusRegex();

    [GeneratedRegex(@"[^A-Za-z0-9_$]+")]
    private static partial Regex SanitizeSegmentRegex();

    [GeneratedRegex(@"^([0-9])")]
    private static partial Regex LeadingDigitRegex();

    private static void Deconstruct(this JsonProperty p, out string name, out JsonElement value)
    {
        name = p.Name;
        value = p.Value;
    }

    private static bool IsRecord(JsonElement e) => e.ValueKind == JsonValueKind.Object;
    private static string? NonEmptyString(JsonElement e) => e.ValueKind == JsonValueKind.String && e.GetString() is { Length: > 0 } s ? s : null;
    private static bool Own(JsonElement e, string key) => IsRecord(e) && e.TryGetProperty(key, out _);
    private static IEnumerable<JsonProperty> Props(JsonElement e) => IsRecord(e) ? e.EnumerateObject() : [];

    private static JsonElement Resolve(JsonElement root, JsonElement value)
    {
        var current = value;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (IsRecord(current) && current.TryGetProperty("$ref", out var refEl) &&
               NonEmptyString(refEl) is { } r && r.StartsWith("#/", StringComparison.Ordinal) && seen.Add(r))
        {
            var target = ResolvePointer(root, r);
            if (target.ValueKind == JsonValueKind.Undefined) break;
            current = target;
        }
        return current;
    }

    private static JsonElement ResolvePointer(JsonElement root, string reference)
    {
        var current = root;
        foreach (var raw in reference[2..].Split('/'))
        {
            var segment = raw.Replace("~1", "/").Replace("~0", "~");
            if (!IsRecord(current) || !current.TryGetProperty(segment, out current))
                return default;
        }
        return current;
    }

    private static bool IsJsonMediaType(string mediaType)
    {
        var essence = mediaType.Split(';')[0].Trim();
        return essence.Equals("application/json", StringComparison.OrdinalIgnoreCase) ||
               essence.EndsWith("+json", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsBinaryMediaType(string mediaType, JsonElement entry, JsonElement root)
    {
        var essence = mediaType.Split(';')[0].Trim();
        if (essence.Equals("text/event-stream", StringComparison.OrdinalIgnoreCase)) return false;
        if (!essence.StartsWith("text/", StringComparison.OrdinalIgnoreCase) && !IsJsonMediaType(essence)) return true;
        if (IsRecord(entry) && entry.TryGetProperty("schema", out var schema))
            return IsRecord(Resolve(root, schema)) && NonEmptyString(Resolve(root, schema), "format") == "binary";
        return false;
    }

    private static string? NonEmptyString(JsonElement e, string property) =>
        IsRecord(e) && e.TryGetProperty(property, out var v) ? NonEmptyString(v) : null;

    private static bool HasDirectionalSchemas(JsonElement root)
    {
        static bool Scan(JsonElement e)
        {
            if (e.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in e.EnumerateArray()) if (Scan(item)) return true;
                return false;
            }
            if (!IsRecord(e)) return false;
            foreach (var p in e.EnumerateObject())
            {
                if ((p.Name == "readOnly" || p.Name == "writeOnly") && p.Value.ValueKind == JsonValueKind.True) return true;
                if (Scan(p.Value)) return true;
            }
            return false;
        }
        return Scan(root);
    }

    /// <summary>方向性裁剪：request 删除 readOnly，response 删除 writeOnly，并同步 required。</summary>
    private static JsonElement ProjectSchema(JsonElement root, JsonElement schema, string direction)
    {
        var hidden = direction == "request" ? "readOnly" : "writeOnly";
        JsonElement Project(JsonElement value)
        {
            if (!IsRecord(value)) return value;
            var obj = new Dictionary<string, object?>(StringComparer.Ordinal);
            HashSet<string>? hiddenNames = null;
            if (value.TryGetProperty("properties", out var props) && IsRecord(props))
            {
                var kept = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var p in props.EnumerateObject())
                {
                    var resolved = Resolve(root, p.Value);
                    if (IsRecord(resolved) && resolved.TryGetProperty(hidden, out var h) && h.ValueKind == JsonValueKind.True)
                    {
                        (hiddenNames ??= new HashSet<string>(StringComparer.Ordinal)).Add(p.Name);
                        continue;
                    }
                    kept[p.Name] = Project(p.Value);
                }
                obj["properties"] = kept;
            }
            if (value.TryGetProperty("required", out var req) && req.ValueKind == JsonValueKind.Array)
                obj["required"] = req.EnumerateArray()
                    .Where(x => x.ValueKind == JsonValueKind.String && (hiddenNames is null || !hiddenNames.Contains(x.GetString()!)))
                    .Select(x => x.GetString()!).ToArray();
            foreach (var key in new[] { "items", "additionalProperties", "unevaluatedProperties", "propertyNames", "then", "else" })
                if (value.TryGetProperty(key, out var sub) && IsRecord(sub)) obj[key] = Project(sub);
            foreach (var key in new[] { "anyOf", "oneOf", "prefixItems" })
                if (value.TryGetProperty(key, out var arr) && arr.ValueKind == JsonValueKind.Array)
                    obj[key] = arr.EnumerateArray().Select(Project).ToArray();
            foreach (var key in new[] { "patternProperties", "dependentSchemas", "$defs", "definitions" })
                if (value.TryGetProperty(key, out var map) && IsRecord(map))
                    obj[key] = map.EnumerateObject().ToDictionary(p => p.Name, p => Project(p.Value), StringComparer.Ordinal);
            foreach (var p in value.EnumerateObject())
                if (!obj.ContainsKey(p.Name)) obj[p.Name] = p.Value.Clone();
            return JsonSerializer.SerializeToElement(obj);
        }
        return Project(schema);
    }

    private static string? ValidateBaseUrl(string? value)
    {
        if (value is null) return "spec declares no servers; pass baseUrl";
        if (!value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return $"server URL '{value}' is not an absolute HTTP(S) URL";
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https"))
            return $"server URL '{value}' is not an absolute HTTP(S) URL";
        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            return $"server URL '{value}' contains an unsupported query string or fragment";
        return null;
    }

    private static (string? Url, string? Error) SpecServerUrl(JsonElement servers)
    {
        if (servers.ValueKind != JsonValueKind.Array) return (null, null);
        foreach (var s in servers.EnumerateArray())
            if (IsRecord(s) && NonEmptyString(s, "url") is { } url)
                return TemplateVarRegex().IsMatch(url)
                    ? (null, $"server URL '{url}' is not an absolute URL; pass baseUrl")
                    : (url, ValidateBaseUrl(url));
        return (null, null);
    }

    private static (string? Url, string? Error) ResolveBaseUrl(
        JsonElement root, JsonElement pathItem, JsonElement operation, string? overrideBaseUrl)
    {
        if (overrideBaseUrl is not null) return (overrideBaseUrl, ValidateBaseUrl(overrideBaseUrl));
        foreach (var owner in new[] { operation, pathItem, root })
            if (Own(owner, "servers"))
            {
                var (url, error) = SpecServerUrl(owner.GetProperty("servers"));
                if (error is not null) return (null, error);
                if (url is not null) return (url, null);
            }
        return (null, "spec declares no servers; pass baseUrl");
    }

    private static (string? Reason, JsonElement? Schema) OperationOutput(JsonElement root, JsonElement operation)
    {
        if (Own(operation, "x-websocket") && operation.GetProperty("x-websocket").ValueKind == JsonValueKind.True)
            return ("WebSocket operations are not supported", null);
        if (!Own(operation, "responses") || !IsRecord(operation.GetProperty("responses")))
            return (null, null);
        var responses = operation.GetProperty("responses");
        var selected = Props(responses)
            .Where(p => SuccessStatusRegex().IsMatch(p.Name))
            .OrderBy(p => p.Name, StringComparer.Ordinal)
            .Select(p => p.Value)
            .ToList();
        selected.AddRange(Props(responses)
            .Where(p => p.Name.Equals("2XX", StringComparison.OrdinalIgnoreCase))
            .Select(p => p.Value));
        var outcomes = new List<object>();
        foreach (var resp in selected)
        {
            var resolved = Resolve(root, resp);
            if (!IsRecord(resolved) || NonEmptyString(resolved, "$ref") is not null)
                return ("successful response declaration is invalid or unresolved", null);
            if (!Own(resolved, "content")) { outcomes.Add(new { type = "null" }); continue; }
            var content = resolved.GetProperty("content");
            if (!IsRecord(content)) return (null, null);
            var contentList = Props(content).ToList();
            if (contentList.Count == 0) { outcomes.Add(new { type = "null" }); continue; }
            foreach (var (mediaType, entry) in contentList)
            {
                if (mediaType.Split(';')[0].Trim().Equals("text/event-stream", StringComparison.OrdinalIgnoreCase))
                    return ("SSE operations are not supported", null);
                if (IsBinaryMediaType(mediaType, entry, root))
                    return ("binary responses are not supported", null);
                var essence = mediaType.Split(';')[0].Trim();
                if (!IsJsonMediaType(essence)) outcomes.Add(new { type = "string" });
                else if (IsRecord(entry) && entry.TryGetProperty("schema", out var s))
                    outcomes.Add(ProjectSchema(root, s, "response"));
            }
        }
        if (outcomes.Count == 0) return (null, null);
        var merged = outcomes.Count == 1
            ? outcomes[0]
            : new { anyOf = outcomes };
        return (null, JsonSerializer.SerializeToElement(merged));
    }

    private static (string? Reason, List<InputField> Fields, BodySpec? Body) OperationInput(
        JsonElement root, JsonElement pathItem, JsonElement operation)
    {
        var rawParams = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var p in ConcatParams(pathItem, operation))
        {
            var resolved = Resolve(root, p);
            if (!IsRecord(resolved)) return ("parameter declaration is invalid or unresolved", [], null);
            var name = NonEmptyString(resolved, "name");
            var loc = NonEmptyString(resolved, "in");
            if (name is null || loc is null) return ("parameter declaration is missing name or location", [], null);
            rawParams[$"{loc}:{name}"] = resolved;
        }
        var fields = new List<InputField>();
        foreach (var param in rawParams.Values)
        {
            var name = NonEmptyString(param, "name")!;
            var location = NonEmptyString(param, "in")!;
            if (location == "cookie") return ($"cookie parameter '{name}' is not supported", [], null);
            if (!ParameterLocations.Contains(location)) return ($"parameter '{name}' uses unsupported location '{location}'", [], null);
            if (location == "header" && IgnoredHeaders.Contains(name)) continue;
            if (!Own(param, "schema") && !Own(param, "content"))
                return ($"parameter '{name}' declares neither schema nor content", [], null);
            if (Own(param, "content")) return ($"parameter '{name}' uses unsupported content encoding", [], null);
            if (Own(param, "style") && NonEmptyString(param, "style") is null)
                return ($"parameter '{name}' has an invalid style", [], null);
            if (Own(param, "explode") && param.GetProperty("explode").ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return ($"parameter '{name}' has an invalid explode value", [], null);
            if (Own(param, "allowReserved"))
            {
                if (param.GetProperty("allowReserved").ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    return ($"parameter '{name}' has an invalid allowReserved value", [], null);
                if (param.GetProperty("allowReserved").ValueKind == JsonValueKind.True)
                    return ($"parameter '{name}' uses unsupported allowReserved encoding", [], null);
            }
            var declaredStyle = NonEmptyString(param, "style") ?? (location == "query" ? "form" : "simple");
            if (location == "query" && declaredStyle is not ("form" or "deepObject"))
                return ($"query parameter '{name}' uses unsupported style '{declaredStyle}'", [], null);
            if (location != "query" && declaredStyle != "simple")
                return ($"{location} parameter '{name}' uses unsupported style '{declaredStyle}'", [], null);
            var style = declaredStyle == "deepObject" ? "deepObject" : declaredStyle == "form" ? "form" : "simple";
            var explode = Own(param, "explode")
                ? param.GetProperty("explode").ValueKind == JsonValueKind.True
                : style == "form";
            if (style == "deepObject" && !explode)
                return ($"query parameter '{name}' uses deepObject with explode=false", [], null);
            var required = (Own(param, "required") && param.GetProperty("required").ValueKind == JsonValueKind.True) || location == "path";
            var schema = ProjectSchema(root, param.GetProperty("schema"), "request");
            fields.Add(new InputField(name, name, location, required, schema, style, explode));
        }
        fields = fields.OrderBy(f => Array.IndexOf(ParameterLocations, f.Location)).ToList();

        BodySpec? body = null;
        if (Own(operation, "requestBody"))
        {
            var rb = Resolve(root, operation.GetProperty("requestBody"));
            if (IsRecord(rb))
            {
                var (mediaType, entry) = Props(Own(rb, "content") ? rb.GetProperty("content") : default)
                    .FirstOrDefault(p => IsJsonMediaType(p.Name) && IsRecord(p.Value));
                if (!IsJsonMediaType(mediaType))
                    return ($"request body has no JSON content (declared: {string.Join(", ", Props(Own(rb, "content") ? rb.GetProperty("content") : default).Select(p => p.Name))})", [], null);
                var required = Own(rb, "required") && rb.GetProperty("required").ValueKind == JsonValueKind.True;
                var projected = ProjectSchema(root, entry.GetProperty("schema"), "request");
                var flattenable = required && IsRecord(projected) &&
                    NonEmptyString(projected, "type") == "object" &&
                    IsRecord(Own(projected, "properties") ? projected.GetProperty("properties") : default) &&
                    (Own(projected, "additionalProperties") && projected.GetProperty("additionalProperties").ValueKind == JsonValueKind.False) &&
                    (!Own(projected, "nullable") || projected.GetProperty("nullable").ValueKind != JsonValueKind.True) &&
                    !Own(projected, "allOf") && !Own(projected, "anyOf") && !Own(projected, "oneOf");
                if (flattenable)
                {
                    var reqProps = new HashSet<string>(StringComparer.Ordinal);
                    if (Own(projected, "required") && projected.GetProperty("required").ValueKind == JsonValueKind.Array)
                        foreach (var r in projected.GetProperty("required").EnumerateArray())
                            if (r.ValueKind == JsonValueKind.String) reqProps.Add(r.GetString()!);
                    foreach (var p in projected.GetProperty("properties").EnumerateObject())
                        fields.Add(new InputField(p.Name, p.Name, "body", reqProps.Contains(p.Name), p.Value, null, null));
                    body = new BodySpec(required, "object", mediaType);
                }
                else
                {
                    fields.Add(new InputField("body", "body", "body", required, projected, null, null));
                    body = new BodySpec(required, "value", mediaType);
                }
            }
        }
        return (null, fields, body);
    }

    private static IEnumerable<JsonElement> ConcatParams(JsonElement pathItem, JsonElement operation)
    {
        if (Own(pathItem, "parameters") && pathItem.GetProperty("parameters").ValueKind == JsonValueKind.Array)
            foreach (var p in pathItem.GetProperty("parameters").EnumerateArray()) yield return p;
        if (Own(operation, "parameters") && operation.GetProperty("parameters").ValueKind == JsonValueKind.Array)
            foreach (var p in operation.GetProperty("parameters").EnumerateArray()) yield return p;
    }

    private static (string? Reason, Dictionary<string, SecurityScheme> Schemes) SecuritySchemes(JsonElement root)
    {
        var schemes = new Dictionary<string, SecurityScheme>(StringComparer.Ordinal);
        if (!Own(root, "components") || !IsRecord(root.GetProperty("components"))) return (null, schemes);
        var comp = root.GetProperty("components");
        if (!Own(comp, "securitySchemes") || !IsRecord(comp.GetProperty("securitySchemes"))) return (null, schemes);
        foreach (var (name, raw) in Props(comp.GetProperty("securitySchemes")))
        {
            var s = Resolve(root, raw);
            if (!IsRecord(s)) continue;
            var type = NonEmptyString(s, "type");
            if (type == "apiKey")
            {
                var inp = NonEmptyString(s, "in");
                var keyName = NonEmptyString(s, "name");
                if (inp is "header" or "query" or "cookie" && keyName is not null)
                    schemes[name] = new SecurityScheme("apiKey", keyName, inp);
            }
            else if (type == "http" && NonEmptyString(s, "scheme") is { } httpScheme)
                schemes[name] = new SecurityScheme("http", Scheme: httpScheme.ToLowerInvariant());
            else if (type is "oauth2" or "openIdConnect")
                schemes[name] = new SecurityScheme(type);
        }
        return (null, schemes);
    }

    private static (string? Reason, List<Dictionary<string, string[]>> Requirements) SecurityRequirements(JsonElement? value)
    {
        var list = new List<Dictionary<string, string[]>>();
        if (value is null) return (null, list);
        var v = value.Value;
        if (v.ValueKind != JsonValueKind.Array) return ("security declaration is not an array", list);
        foreach (var item in v.EnumerateArray())
        {
            if (!IsRecord(item)) return ("security requirement is not an object", list);
            var req = new Dictionary<string, string[]>(StringComparer.Ordinal);
            foreach (var p in item.EnumerateObject())
            {
                if (p.Value.ValueKind != JsonValueKind.Array) return ("security requirement scopes are not string arrays", list);
                var scopes = p.Value.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString()! : null).ToList();
                if (scopes.Any(x => x is null)) return ("security requirement scopes are not string arrays", list);
                req[p.Name] = scopes.Select(x => x!).ToArray();
            }
            list.Add(req);
        }
        return (null, list);
    }

    private static (string? Reason, List<Dictionary<string, string[]>> Requirements) OperationSecurity(
        JsonElement operation, JsonElement root, JsonElement? defaultSecurity, Dictionary<string, SecurityScheme> schemes)
    {
        JsonElement? value = Own(operation, "security") ? operation.GetProperty("security") : defaultSecurity;
        var (reason, parsed) = SecurityRequirements(value);
        if (reason is not null) return (reason, parsed);
        var filtered = new List<Dictionary<string, string[]>>();
        string? cookieScheme = null;
        var missing = new List<string>();
        foreach (var req in parsed)
        {
            if (req.Count == 0) { filtered.Add(req); continue; }
            var ok = true;
            foreach (var (name, _) in req)
            {
                if (!schemes.TryGetValue(name, out var scheme)) { ok = false; missing.Add(name); }
                else if (scheme.Type == "apiKey" && scheme.In == "cookie") { ok = false; cookieScheme ??= name; }
            }
            if (ok) filtered.Add(req);
        }
        if (parsed.Count > 0 && filtered.Count == 0)
            return (cookieScheme is not null
                ? $"cookie authentication '{cookieScheme}' is not supported"
                : $"security requirement references missing or malformed scheme: {string.Join(", ", missing)}", filtered);
        return (null, filtered);
    }

    private static string SanitizeSegment(string raw)
    {
        var s = SanitizeSegmentRegex().Replace(raw, "_").Trim('_');
        s = LeadingDigitRegex().Replace(s, "_$1");
        return s.Length == 0 ? "operation" : s;
    }

    private static string FallbackOperationId(string method, string path)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .SelectMany(part => part.StartsWith('{') && part.EndsWith('}')
                ? new[] { "by", part[1..^1] }
                : [part])
            .SelectMany(part => part.Split([.. new[] { ' ' }], StringSplitOptions.RemoveEmptyEntries))
            .SelectMany(part => Regex.Split(part, @"[^A-Za-z0-9]+").Where(w => w.Length > 0))
            .ToList();
        var words = new List<string> { method.ToLowerInvariant() };
        words.AddRange(parts.Select((w, i) => i == 0
            ? char.ToLowerInvariant(w[0]) + w[1..]
            : char.ToUpperInvariant(w[0]) + w[1..]));
        return string.Join("", words);
    }

    private static List<string> OperationPath(string method, string path, JsonElement operation,
        HashSet<string> used, HashSet<string> namespaces)
    {
        var raw = NonEmptyString(operation, "operationId") ?? FallbackOperationId(method, path);
        var segments = raw.Split('.', StringSplitOptions.RemoveEmptyEntries).Select(SanitizeSegment).ToList();
        if (segments.Count == 0) segments = ["operation"];
        bool Available(List<string> s)
        {
            var key = string.Join('.', s);
            if (used.Contains(key) || namespaces.Contains(key)) return false;
            for (var i = 1; i < s.Count; i++)
                if (used.Contains(string.Join('.', s[..i]))) return false;
            return true;
        }
        if (!Available(segments))
        {
            var conflict = -1;
            for (var i = 1; i <= segments.Count; i++)
                if (used.Contains(string.Join('.', segments[..i]))) conflict = i - 1;
            if (conflict >= 0 && conflict + 1 < segments.Count)
            {
                var collapsed = new List<string>(segments);
                var next = collapsed[conflict + 1];
                collapsed[conflict] = collapsed[conflict] + char.ToUpperInvariant(next[0]) + next[1..];
                collapsed.RemoveAt(conflict + 1);
                if (Available(collapsed)) segments = collapsed;
                else segments = Fallback(segments, used, namespaces);
            }
            else segments = Fallback(segments, used, namespaces);
        }
        used.Add(string.Join('.', segments));
        for (var i = 1; i < segments.Count; i++)
            namespaces.Add(string.Join('.', segments[..i]));
        return segments;
    }

    private static List<string> Fallback(List<string> segments, HashSet<string> used, HashSet<string> namespaces)
    {
        var fallback = string.Join("_", segments);
        if (!used.Contains(fallback) && !namespaces.Contains(fallback)) return [fallback];
        for (var i = 2; ; i++)
            if (!used.Contains($"{fallback}_{i}") && !namespaces.Contains($"{fallback}_{i}"))
                return [$"{fallback}_{i}"];
    }

    private static string InputSchema(List<InputField> fields)
    {
        var required = fields.Where(f => f.Required).Select(f => f.InputName).ToArray();
        var obj = new Dictionary<string, object?>
        {
            ["type"] = "object",
            ["properties"] = fields.ToDictionary(f => f.InputName, f => (object?)f.Schema.Clone(), StringComparer.Ordinal),
        };
        if (required.Length > 0) obj["required"] = required;
        return JsonSerializer.Serialize(obj);
    }

    /// <summary>从已解析的 OpenAPI 3.x 文档生成 Code Mode 工具规格；逐操作报告跳过原因。</summary>
    public static FromSpecResult FromSpec(
        JsonElement spec,
        string? baseUrl = null,
        Func<AuthContext, Credential?>? authResolver = null,
        IReadOnlyDictionary<string, string>? headers = null)
    {
        var tools = new List<GeneratedTool>();
        var skipped = new List<Skipped>();
        if (!IsRecord(spec)) return new FromSpecResult(tools, skipped);
        var directional = HasDirectionalSchemas(spec);
        var (_, schemes) = SecuritySchemes(spec);
        JsonElement? defaultSecurity = Own(spec, "security") ? spec.GetProperty("security") : null;
        var used = new HashSet<string>(StringComparer.Ordinal);
        var namespaces = new HashSet<string>(StringComparer.Ordinal);
        if (!Own(spec, "paths") || !IsRecord(spec.GetProperty("paths"))) return new FromSpecResult(tools, skipped);

        foreach (var (path, pathItem) in Props(spec.GetProperty("paths")))
        {
            if (!IsRecord(pathItem)) continue;
            foreach (var (method, operationRaw) in Props(pathItem))
            {
                if (!RequiredMethodSet.Contains(method) || !IsRecord(operationRaw)) continue;
                var operation = new Operation(
                    NonEmptyString(operationRaw, "operationId"), method.ToUpperInvariant(), path,
                    NonEmptyString(operationRaw, "summary"), NonEmptyString(operationRaw, "description"));
                var invalid = CheckOperation(spec, pathItem, operationRaw, operation, baseUrl, authResolver, schemes, defaultSecurity,
                    out var url, out var inputFields, out var body, out var outputSchema, out var security, out var description);
                if (invalid is not null) { skipped.Add(new Skipped(operation.Method, path, invalid)); continue; }
                var segments = OperationPath(operation.Method, path, operationRaw, used, namespaces);
                tools.Add(new GeneratedTool(
                    string.Join('.', segments), description, InputSchema(inputFields),
                    outputSchema is { } os ? os.GetRawText() : null,
                    url!, inputFields, body, security, schemes, authResolver, headers ?? new Dictionary<string, string>())
                { Operation = operation });
            }
        }
        return new FromSpecResult(tools, skipped);
    }

    private static string? CheckOperation(
        JsonElement root, JsonElement pathItem, JsonElement operationRaw, Operation operation,
        string? baseUrl, Func<AuthContext, Credential?>? authResolver,
        Dictionary<string, SecurityScheme> schemes, JsonElement? defaultSecurity,
        out string? url, out List<InputField> fields, out BodySpec? body,
        out JsonElement? outputSchema, out List<Dictionary<string, string[]>> security, out string description)
    {
        url = null; fields = []; body = null; outputSchema = null; security = [];
        description = operation.Description ?? operation.Summary ?? $"{operation.Method} {operation.Path}";
        var (outErr, outSchema) = OperationOutput(root, operationRaw);
        if (outErr is not null) return outErr;
        var (resolvedBaseUrl, baseErr) = ResolveBaseUrl(root, pathItem, operationRaw, baseUrl);
        if (baseErr is not null) return baseErr;
        var (inErr, inFields, inBody) = OperationInput(root, pathItem, operationRaw);
        if (inErr is not null) return inErr;
        var (secErr, secReqs) = OperationSecurity(operationRaw, root, defaultSecurity, schemes);
        if (secErr is not null) return secErr;
        url = resolvedBaseUrl!.TrimEnd('/') + operation.Path;
        fields = inFields; body = inBody; outputSchema = outSchema; security = secReqs;
        return null;
    }
}
