using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OpenCodeNet.Protocol;

/// <summary>
/// 上游 <c>packages/protocol/script/openapi-parameters.ts</c> 与 <c>openapi-stabilize.ts</c> 的 C# 等价实现：
/// 修复 Effect 写入参数 description 的位置、并以内容哈希稳定化匿名 OpenAPI 组件名。
/// </summary>
public static class OpenApiScripts
{
    private const string RefPrefix = "#/components/schemas/";

    /// <summary>
    /// 将 schema.description 或 schema.allOf 中单键 description 成员提升到 parameters[].description，
    /// 并从 schema 中移除已提升的描述（上游 liftParameterDescriptions）。
    /// </summary>
    public static JsonObject LiftParameterDescriptions(JsonObject document)
    {
        if (document["paths"] is not JsonObject paths) return document;
        foreach (var operations in paths)
        {
            if (operations.Value is not JsonObject operationMap) continue;
            foreach (var operation in operationMap)
            {
                if (operation.Value is not JsonObject op || op["parameters"] is not JsonArray parameters) continue;
                foreach (var node in parameters)
                {
                    if (node is not JsonObject parameter) continue;
                    if (parameter["schema"] is not JsonObject schema || parameter.ContainsKey("description")) continue;
                    var description = FindDescription(schema);
                    if (description is null) continue;
                    parameter["description"] = description;
                    parameter["schema"] = WithoutDescription(schema);
                }
            }
        }
        return document;
    }

    private static string? FindDescription(JsonObject schema)
    {
        if (schema["allOf"] is JsonArray allOf)
            foreach (var member in allOf)
                if (IsDescriptionMember(member, out var desc)) return desc;
        return schema["description"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    }

    private static bool IsDescriptionMember(JsonNode? member, out string description)
    {
        description = "";
        if (member is not JsonObject obj || obj.Count != 1) return false;
        if (obj["description"] is JsonValue v && v.TryGetValue<string>(out var s))
        {
            description = s;
            return true;
        }
        return false;
    }

    private static JsonNode WithoutDescription(JsonObject schema)
    {
        var rest = new JsonObject();
        foreach (var (key, value) in schema)
            if (key is not ("description" or "allOf")) rest[key] = value?.DeepClone();
        var allOf = new JsonArray();
        if (schema["allOf"] is JsonArray source)
            foreach (var member in source)
                if (!IsDescriptionMember(member, out _)) allOf.Add(member?.DeepClone());
        if (allOf.Count == 0) return rest;
        if (allOf.Count == 1 && rest.Count == 0) return allOf[0]!.DeepClone();
        rest["allOf"] = allOf;
        return rest;
    }

    /// <summary>
    /// 将 Effect 按出现顺序生成的匿名组件名（Union_3 / Objects_12 / Arrays_7 / *Encoded_37）
    /// 替换为规范化内容的 SHA-256 前 12 位哈希，并对组件键排序、折叠重复副本（上游 stabilizeOpenApi）。
    /// </summary>
    public static JsonObject StabilizeOpenApi(JsonObject source)
    {
        if (source["components"] is not JsonObject components ||
            components["schemas"] is not JsonObject schemas)
            return source;

        var families = new[] { "Union_", "Objects_", "Arrays_" };
        var encoded = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in schemas.Select(kv => kv.Key))
        {
            var match = System.Text.RegularExpressions.Regex.Match(name, @"^(.+Encoded)_\d+$");
            if (match.Success) encoded.Add(match.Groups[1].Value);
        }
        var anonymous = new Dictionary<string, JsonNode>(StringComparer.Ordinal);
        foreach (var (name, schema) in schemas)
        {
            if (schema is null) continue;
            var baseName = System.Text.RegularExpressions.Regex.Replace(name, @"_\d+$", "");
            var family = System.Text.RegularExpressions.Regex.Replace(name, @"\d+$", "");
            if (families.Contains(family) || encoded.Contains(baseName))
                anonymous[name] = schema;
        }

        var renames = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, schema) in anonymous)
        {
            var hash = Sha256Hex12(Canonical(schema, anonymous));
            var stem = System.Text.RegularExpressions.Regex.Replace(name, @"_\d*$", "");
            renames[name] = $"{stem}_{hash}";
        }

        var result = (JsonObject)RenameRefs(source, name => renames.GetValueOrDefault(name, name))!;
        var stable = new Dictionary<string, JsonNode>(StringComparer.Ordinal);
        var resultSchemas = result["components"]!["schemas"]!.AsObject()!;
        foreach (var (name, schema) in resultSchemas)
        {
            if (schema is null) continue;
            var target = renames.GetValueOrDefault(name, name);
            if (stable.TryGetValue(target, out var previous) && Canonical(previous) != Canonical(schema))
                throw new InvalidOperationException($"Content-addressed OpenAPI component collision: {target}");
            stable[target] = schema;
        }
        resultSchemas.Clear();
        foreach (var (name, schema) in stable.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            resultSchemas[name] = schema;
        return CollapseCopies(result);
    }

    private static JsonObject CollapseCopies(JsonObject document)
    {
        if (document["components"] is not JsonObject components ||
            components["schemas"] is not JsonObject schemas)
            return document;

        var copies = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in schemas.Select(kv => kv.Key).ToArray())
        {
            var match = System.Text.RegularExpressions.Regex.Match(name, @"^(.+)_\d+$");
            if (match.Success && schemas.ContainsKey(match.Groups[1].Value))
                copies[name] = match.Groups[1].Value;
        }
        string Resolve(string name) => copies.TryGetValue(name, out var original) ? Resolve(original) : name;
        string Folded(JsonNode? node) => Canonical(RenameRefs(node, Resolve));

        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var (copy, original) in copies.ToArray())
            {
                if (Folded(schemas[copy]) == Folded(schemas[original])) continue;
                copies.Remove(copy);
                changed = true;
            }
        }
        if (copies.Count == 0) return document;

        var result = (JsonObject)RenameRefs(document, Resolve)!;
        var resultSchemas = result["components"]!["schemas"]!.AsObject()!;
        foreach (var copy in copies.Keys.ToArray()) resultSchemas.Remove(copy);
        return result;
    }

    private static string? RefName(JsonNode? value) =>
        value is JsonValue v && v.TryGetValue<string>(out var s) && s.StartsWith(RefPrefix, StringComparison.Ordinal)
            ? s[RefPrefix.Length..]
            : null;

    private static JsonNode? RenameRefs(JsonNode? node, Func<string, string> rename)
    {
        if (node is JsonArray array)
        {
            var result = new JsonArray();
            foreach (var item in array) result.Add(RenameRefs(item, rename));
            return result;
        }
        if (node is not JsonObject obj) return node?.DeepClone();
        var copy = new JsonObject();
        foreach (var (key, value) in obj)
        {
            var name = key == "$ref" ? RefName(value) : null;
            copy[key] = name is null ? RenameRefs(value, rename) : RefPrefix + rename(name);
        }
        return copy;
    }

    private static string Canonical(JsonNode? node, IReadOnlyDictionary<string, JsonNode>? inline = null, HashSet<string>? seen = null)
    {
        seen ??= new HashSet<string>(StringComparer.Ordinal);
        if (node is JsonArray array)
            return "[" + string.Join(",", array.Select(item => Canonical(item, inline, seen))) + "]";
        if (node is not JsonObject obj) return node is null ? "null" : node.ToJsonString();

        var parts = new List<string>();
        foreach (var (key, value) in obj.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            var name = key == "$ref" ? RefName(value) : null;
            string encoded;
            if (name is not null && inline is not null && inline.ContainsKey(name))
            {
                if (!seen.Add(name)) throw new InvalidOperationException($"Recursive anonymous OpenAPI component: {name}");
                var next = new HashSet<string>(seen, StringComparer.Ordinal);
                encoded = Canonical(inline[name], inline, next);
            }
            else encoded = Canonical(value, inline, seen);
            parts.Add(JsonSerializer.Serialize(key) + ":" + encoded);
        }
        return "{" + string.Join(",", parts) + "}";
    }

    private static string Sha256Hex12(string text)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(hash).ToLowerInvariant()[..12];
    }
}
