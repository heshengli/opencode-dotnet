using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OpenCodeNet.Core.Codemode;

/// <summary>
/// JSON Schema → TypeScript 类型渲染与工具输入契约（对齐 @opencode/codemode tool-schema.ts）。
/// 仅处理 raw JSON Schema；Effect Schema 在 C# 侧无对应运行时，输入统一为 JSON Schema 字符串/元素。
/// </summary>
public static partial class CodeModeToolSchema
{
    [GeneratedRegex("^[A-Za-z_$][A-Za-z0-9_$]*$")]
    private static partial Regex IdentifierRegex();

    [GeneratedRegex("[A-Za-z0-9]*[a-z0-9][A-Z][A-Za-z0-9]*")]
    private static partial Regex CamelWordRegex();

    public const int MaxRenderDepth = 8;

    private static readonly HashSet<string> AnnotationKeywords = new(StringComparer.Ordinal)
    {
        "title", "description", "default", "examples", "readOnly", "writeOnly"
    };

    public static bool IsIdentifierSegment(string name) => IdentifierRegex().IsMatch(name);

    public static string RenderKey(string name) => IsIdentifierSegment(name) ? name : JsonSerializer.Serialize(name);

    /// <summary>解析 #/$defs/Name 或 #/definitions/Name 两段式 URI fragment，返回定义名。</summary>
    public static string? DefinitionName(string? reference)
    {
        if (reference is null || !reference.StartsWith("#/", StringComparison.Ordinal)) return null;
        var tokens = reference[2..].Split('/');
        if (tokens.Length != 2) return null;
        if (tokens[0] is not ("$defs" or "definitions")) return null;
        return UnescapePointer(tokens[1]);
    }

    private static string UnescapePointer(string token) => token.Replace("~1", "/").Replace("~0", "~");

    public static string JsonSchemaToTypeScript(string schemaJson, bool pretty = false)
    {
        try
        {
            using var doc = JsonDocument.Parse(schemaJson);
            return RenderSchema(doc.RootElement, new Dictionary<string, JsonElement>(), pretty, 0, new HashSet<string>(StringComparer.Ordinal));
        }
        catch (JsonException) { return "unknown"; }
    }

    public static string JsonSchemaToTypeScript(JsonElement schema, bool pretty = false) =>
        RenderSchema(schema, new Dictionary<string, JsonElement>(), pretty, 0, new HashSet<string>(StringComparer.Ordinal));

    /// <summary>渲染输入参数签名：freeform 单字符串字段直接作为标签，其余渲染对象参数。</summary>
    public static string InputTypeScript(CodeModeToolSpec spec, bool pretty = false) =>
        JsonSchemaToTypeScript(spec.InputJsonSchema, pretty);

    public static string OutputTypeScript(CodeModeToolSpec spec, bool pretty = false) =>
        string.IsNullOrWhiteSpace(spec.OutputJsonSchema) ? "void" : JsonSchemaToTypeScript(spec.OutputJsonSchema, pretty);

    /// <summary>raw JSON Schema 解码恒等；输出契约缺省时不返回输出值（对齐 decodeOutput）。</summary>
    public static object? DecodeInput(CodeModeToolSpec spec, object? value) => value;

    public static object? DecodeOutput(CodeModeToolSpec spec, object? value) =>
        string.IsNullOrWhiteSpace(spec.OutputJsonSchema) ? null : value;

    public static bool IsEmptyInput(CodeModeToolSpec spec) => InputTypeScript(spec) == "{}";

    public sealed record InputProperty(string Name, string? Description, bool Required);

    /// <summary>按 properties 原顺序提取输入字段（对齐 inputProperties）。</summary>
    public static IReadOnlyList<InputProperty> InputProperties(CodeModeToolSpec spec)
    {
        try
        {
            using var doc = JsonDocument.Parse(spec.InputJsonSchema);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("$ref", out var r))
            {
                var name = DefinitionName(r.GetString());
                var defs = CollectDefinitions(root);
                if (name is null || !defs.TryGetValue(name, out var resolved)) return [];
                root = resolved;
            }
            if (root.ValueKind != JsonValueKind.Object) return [];
            var required = new HashSet<string>(StringComparer.Ordinal);
            if (root.TryGetProperty("required", out var req) && req.ValueKind == JsonValueKind.Array)
                foreach (var x in req.EnumerateArray())
                    if (x.ValueKind == JsonValueKind.String) required.Add(x.GetString()!);
            if (!root.TryGetProperty("properties", out var props) || props.ValueKind != JsonValueKind.Object) return [];
            var result = new List<InputProperty>();
            foreach (var p in props.EnumerateObject())
                result.Add(new InputProperty(p.Name,
                    p.Value.ValueKind == JsonValueKind.Object && p.Value.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String
                        ? d.GetString() : null,
                    required.Contains(p.Name)));
            return result;
        }
        catch (JsonException) { return []; }
    }

    /// <summary>freeform 单字符串必填字段的签名（对齐 stringParameter）。</summary>
    public static (string Name, string Signature)? StringParameter(CodeModeToolSpec spec)
    {
        if (!spec.Freeform) return null;
        try
        {
            using var doc = JsonDocument.Parse(spec.InputJsonSchema);
            var root = doc.RootElement;
            var defs = CollectDefinitions(root);
            if (root.TryGetProperty("$ref", out var r))
            {
                var name = DefinitionName(r.GetString());
                if (name is null || !defs.TryGetValue(name, out var resolved)) return null;
                root = resolved;
            }
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("properties", out var props) ||
                props.ValueKind != JsonValueKind.Object) return null;
            var fields = props.EnumerateObject().ToList();
            if (fields.Count != 1) return null;
            var field = fields[0];
            var type = field.Value.ValueKind == JsonValueKind.Object && field.Value.TryGetProperty("type", out var t) &&
                       t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            if (type != "string") return null;
            var required = new HashSet<string>(StringComparer.Ordinal);
            if (root.TryGetProperty("required", out var req) && req.ValueKind == JsonValueKind.Array)
                foreach (var x in req.EnumerateArray())
                    if (x.ValueKind == JsonValueKind.String) required.Add(x.GetString()!);
            if (!required.Contains(field.Name)) return null;
            var label = IsIdentifierSegment(field.Name) ? field.Name : "input";
            return (field.Name, $"({label}: string)");
        }
        catch (JsonException) { return null; }
    }

    private static Dictionary<string, JsonElement> CollectDefinitions(JsonElement root)
    {
        var defs = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (root.ValueKind != JsonValueKind.Object) return defs;
        foreach (var key in new[] { "definitions", "$defs" })
        {
            if (!root.TryGetProperty(key, out var map) || map.ValueKind != JsonValueKind.Object) continue;
            foreach (var p in map.EnumerateObject()) defs[p.Name] = p.Value.Clone();
        }
        return defs;
    }

    private static string RenderSchema(
        JsonElement schema,
        Dictionary<string, JsonElement> inheritedDefs,
        bool pretty,
        int depth,
        HashSet<string> seen)
    {
        if (depth > MaxRenderDepth || schema.ValueKind != JsonValueKind.Object) return "unknown";
        var defs = new Dictionary<string, JsonElement>(inheritedDefs, StringComparer.Ordinal);
        foreach (var key in new[] { "definitions", "$defs" })
        {
            if (!schema.TryGetProperty(key, out var map) || map.ValueKind != JsonValueKind.Object) continue;
            foreach (var p in map.EnumerateObject()) defs[p.Name] = p.Value.Clone();
        }

        if (schema.TryGetProperty("$ref", out var refEl) && refEl.ValueKind == JsonValueKind.String)
        {
            var name = DefinitionName(refEl.GetString());
            if (name is not null && defs.TryGetValue(name, out var def) && seen.Add(name))
            {
                var rendered = RenderSchema(def, defs, pretty, depth, seen);
                seen.Remove(name);
                var siblings = WithoutKey(schema, "$ref");
                var siblingType = RenderSchema(siblings, defs, pretty, depth + 1, seen);
                return Intersection([rendered, siblingType]);
            }
            return "unknown";
        }

        if (schema.TryGetProperty("const", out var c)) return RenderLiteral(c);

        if (schema.TryGetProperty("enum", out var en) && en.ValueKind == JsonValueKind.Array)
        {
            var vals = en.EnumerateArray().Select(RenderLiteral).ToList();
            return vals.Count == 0 ? "never" : string.Join(" | ", vals);
        }

        var union = schema.TryGetProperty("anyOf", out var any) ? any
            : schema.TryGetProperty("oneOf", out var one) ? one : default;
        if (union.ValueKind == JsonValueKind.Array)
        {
            var branches = union.EnumerateArray().ToList();
            var members = branches.Select(b => RenderSchema(b, defs, pretty, depth + 1, seen)).ToList();
            var stripped = WithoutKey(WithoutKey(schema, "anyOf"), "oneOf");
            var siblingType = RenderSchema(stripped, defs, pretty, depth + 1, seen);
            return Intersection([string.Join(" | ", members), siblingType]);
        }

        if (schema.TryGetProperty("allOf", out var all) && all.ValueKind == JsonValueKind.Array)
        {
            var members = all.EnumerateArray().Select(b => RenderSchema(b, defs, pretty, depth + 1, seen)).ToList();
            var stripped = WithoutKey(schema, "allOf");
            return Intersection([RenderSchema(stripped, defs, pretty, depth + 1, seen), .. members]);
        }

        var type = schema.TryGetProperty("type", out var t) ? t : default;
        if (type.ValueKind == JsonValueKind.Array)
            return string.Join(" | ", type.EnumerateArray().Select(x =>
                RenderSchema(WithType(schema, x), defs, pretty, depth + 1, seen)));

        var typeName = type.ValueKind == JsonValueKind.String ? type.GetString() : null;
        switch (typeName)
        {
            case "string": return "string";
            case "number":
            case "integer": return "number";
            case "boolean": return "boolean";
            case "null": return "null";
            case "array":
                var item = schema.TryGetProperty("items", out var it) ? RenderSchema(it, defs, pretty, depth + 1, seen) : "unknown";
                return $"Array<{item}>";
            case "object":
                return RenderObject(schema, defs, pretty, depth, seen);
        }

        if (schema.TryGetProperty("properties", out _)) return RenderObject(schema, defs, pretty, depth, seen);

        // Effect empty struct: {"not":{"type":"null"}} with only annotation keywords alongside.
        if (IsEmptyStruct(schema)) return "{}";

        return "unknown";
    }

    private static string RenderObject(
        JsonElement schema, Dictionary<string, JsonElement> defs, bool pretty, int depth, HashSet<string> seen)
    {
        var required = new HashSet<string>(StringComparer.Ordinal);
        if (schema.TryGetProperty("required", out var req) && req.ValueKind == JsonValueKind.Array)
            foreach (var x in req.EnumerateArray())
                if (x.ValueKind == JsonValueKind.String) required.Add(x.GetString()!);

        var fields = new List<(string Name, string Type, JsonElement Schema)>();
        if (schema.TryGetProperty("properties", out var props) && props.ValueKind == JsonValueKind.Object)
            foreach (var p in props.EnumerateObject())
                fields.Add((p.Name, RenderSchema(p.Value, defs, pretty, depth + 1, seen), p.Value));

        string? indexType = null;
        if (schema.TryGetProperty("additionalProperties", out var ap) && ap.ValueKind == JsonValueKind.Object)
            indexType = RenderSchema(ap, defs, pretty, depth + 1, seen);

        if (!pretty)
        {
            var parts = fields.Select(f => $"{RenderKey(f.Name)}{(required.Contains(f.Name) ? "" : "?")}: {f.Type}").ToList();
            if (indexType is not null) parts.Add($"[key: string]: {indexType}");
            return parts.Count == 0 ? "{}" : "{ " + string.Join("; ", parts) + " }";
        }

        if (fields.Count == 0 && indexType is null) return "{}";
        var pad = new string(' ', 2 * (depth + 1));
        var lines = new List<string>();
        foreach (var f in fields)
        {
            var doc = DocComment(f.Schema, pad);
            lines.Add($"{doc}{pad}{RenderKey(f.Name)}{(required.Contains(f.Name) ? "" : "?")}: {f.Type},");
        }
        if (indexType is not null) lines.Add($"{pad}[key: string]: {indexType},");
        return "{\n" + string.Join("\n", lines) + "\n" + new string(' ', 2 * depth) + "}";
    }

    private static string RenderLiteral(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => JsonSerializer.Serialize(value.GetString()),
        JsonValueKind.Number => value.GetRawText(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        JsonValueKind.Null => "null",
        _ => "unknown"
    };

    private static string Intersection(IReadOnlyList<string> members)
    {
        var kept = members.Where(m => m != "unknown").Distinct(StringComparer.Ordinal).ToList();
        if (kept.Count == 0) return "unknown";
        if (kept.Count == 1) return kept[0];
        return string.Join(" & ", kept.Select(m => m.Contains(" | ", StringComparison.Ordinal) ? $"({m})" : m));
    }

    private static bool IsEmptyStruct(JsonElement schema)
    {
        if (!schema.TryGetProperty("not", out var notEl) || notEl.ValueKind != JsonValueKind.Object) return false;
        if (!notEl.TryGetProperty("type", out var nt) || nt.GetString() != "null" || notEl.EnumerateObject().Count() != 1) return false;
        foreach (var p in schema.EnumerateObject())
            if (p.Name != "not" && !AnnotationKeywords.Contains(p.Name)) return false;
        return true;
    }

    private static JsonElement WithType(JsonElement schema, JsonElement type)
    {
        using var doc = JsonDocument.Parse(schema.GetRawText());
        var obj = new Dictionary<string, object?>();
        foreach (var p in doc.RootElement.EnumerateObject())
            if (p.Name != "type") obj[p.Name] = p.Value.Clone();
        obj["type"] = type.Clone();
        return JsonSerializer.SerializeToElement(obj);
    }

    private static JsonElement WithoutKey(JsonElement schema, string key)
    {
        using var doc = JsonDocument.Parse(schema.GetRawText());
        var obj = new Dictionary<string, object?>();
        foreach (var p in doc.RootElement.EnumerateObject())
            if (p.Name != key) obj[p.Name] = p.Value.Clone();
        return JsonSerializer.SerializeToElement(obj);
    }

    /// <summary>pretty 模式下的 JSDoc 标签行（对齐 docTags + jsdoc）。</summary>
    public static string DocComment(JsonElement schema, string pad)
    {
        if (schema.ValueKind != JsonValueKind.Object) return "";
        var tags = new List<string>();
        if (schema.TryGetProperty("deprecated", out var dep) && dep.ValueKind == JsonValueKind.True) tags.Add("@deprecated");
        if (schema.TryGetProperty("default", out var dflt))
        {
            try { tags.Add("@default " + dflt.GetRawText()); } catch (InvalidOperationException) { }
        }
        if (schema.TryGetProperty("format", out var fmt) && fmt.ValueKind == JsonValueKind.String) tags.Add("@format " + fmt.GetString());
        if (schema.TryGetProperty("type", out var ty) && ty.GetString() == "integer") tags.Add("@integer");
        foreach (var (key, tag) in new[]
        {
            ("minimum", "@minimum"), ("maximum", "@maximum"), ("exclusiveMinimum", "@exclusiveMinimum"),
            ("exclusiveMaximum", "@exclusiveMaximum"), ("multipleOf", "@multipleOf"),
            ("minLength", "@minLength"), ("maxLength", "@maxLength"), ("pattern", "@pattern"),
            ("minItems", "@minItems"), ("maxItems", "@maxItems")
        })
            if (schema.TryGetProperty(key, out var v) && v.ValueKind is JsonValueKind.Number or JsonValueKind.String)
                tags.Add($"{tag} {v.GetRawText()}");
        if (schema.TryGetProperty("uniqueItems", out var uq) && uq.ValueKind == JsonValueKind.True) tags.Add("@uniqueItems true");

        var lines = new List<string>();
        if (schema.TryGetProperty("description", out var desc) && desc.ValueKind == JsonValueKind.String)
            foreach (var line in desc.GetString()!.Split('\n'))
                lines.Add(line.TrimEnd());
        while (lines.Count > 0 && lines[0].Length == 0) lines.RemoveAt(0);
        while (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        if (lines.Count == 1 && !lines[0].EndsWith('.') && !lines[0].EndsWith('。')) lines[0] += ".";
        if (tags.Count > 0)
        {
            if (lines.Count == 1) lines[0] += " " + string.Join(" ", tags);
            else lines.AddRange(tags);
        }
        var escaped = lines.Select(l => l.Replace("*/", "* /")).ToList();
        if (escaped.Count == 0) return "";
        if (escaped.Count == 1 && pad.Length + escaped[0].Length + 7 <= 120)
            return $"{pad}/** {escaped[0]} */\n";
        return $"{pad}/**\n" + string.Join("\n", escaped.Select(l => $"{pad} * {l}")) + $"\n{pad} */\n";
    }

    /// <summary>驼峰完整词 + 切分词（对齐 searchWords），供 BM25 检索复用。</summary>
    public static IReadOnlyList<string> SearchWords(string text)
    {
        var words = new List<string>();
        words.AddRange(CodeModeToolRuntime.SplitWords(text));
        foreach (Match m in CamelWordRegex().Matches(text))
            words.Add(m.Value.ToLowerInvariant());
        return words.Select(CodeModeToolRuntime.Stem).ToList();
    }
}
