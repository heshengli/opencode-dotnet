using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OpenCodeNet.Core.Codemode;

/// <summary>
/// Code Mode 目录与发现：TS 风格签名、命名空间树、search() 与模型可见指令。
/// 对齐 @opencode/codemode 的 catalog / searchSignature / toolExpression 与 core/src/codemode/instructions.ts。
/// </summary>
public static class CodeModeCatalogBuilder
{
    private static readonly Regex Identifier = new(@"^[A-Za-z_$][A-Za-z0-9_$]*$", RegexOptions.Compiled);

    public static string RenderKey(string name) => Identifier.IsMatch(name) ? name : JsonSerializer.Serialize(name);

    /// <summary>把点分工具路径渲染成可调用表达式，如 tools.orders.lookup 或 tools.context7["resolve-library-id"]。</summary>
    public static string ToolExpression(string path)
    {
        var parts = path.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return "tools";
        var sb = new StringBuilder("tools");
        foreach (var p in parts) sb.Append(Identifier.IsMatch(p) ? "." + p : $"[{JsonSerializer.Serialize(p)}]");
        return sb.ToString();
    }

    /// <summary>从 JSON Schema 渲染 TS 风格参数签名。</summary>
    public static string Signature(CodeModeToolSpec spec)
    {
        var expr = ToolExpression(spec.Path);
        string param;
        if (spec.Freeform)
        {
            var (field, type) = FreeformField(spec.InputJsonSchema);
            param = $"{RenderKey(field)}: {type}";
        }
        else
        {
            param = RenderParams(spec.InputJsonSchema);
        }
        var ret = string.IsNullOrWhiteSpace(spec.OutputJsonSchema) ? "Promise<void>" : $"Promise<{RenderType(spec.OutputJsonSchema)}>";
        return $"{expr}({param}): {ret}";
    }

    private static (string Field, string Type) FreeformField(string schemaJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(schemaJson);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("properties", out var props) &&
                props.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in props.EnumerateObject())
                {
                    var type = p.Value.ValueKind == JsonValueKind.Object && p.Value.TryGetProperty("type", out var t)
                        ? t.GetString() ?? "string"
                        : "string";
                    return (p.Name, type);
                }
            }
        }
        catch (JsonException) { /* 回退 */ }
        return ("input", "string");
    }

    private static string RenderParams(string schemaJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(schemaJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return "input: any";
            var required = new HashSet<string>(StringComparer.Ordinal);
            if (root.TryGetProperty("required", out var req) && req.ValueKind == JsonValueKind.Array)
                foreach (var r in req.EnumerateArray())
                    if (r.ValueKind == JsonValueKind.String) required.Add(r.GetString()!);
            if (!root.TryGetProperty("properties", out var props) || props.ValueKind != JsonValueKind.Object)
                return required.Count > 0 ? "input: any" : "input?: any";
            var parts = new List<string>();
            foreach (var p in props.EnumerateObject())
                parts.Add($"{RenderKey(p.Name)}{(required.Contains(p.Name) ? "" : "?")}: {RenderType(p.Value.GetRawText())}");
            return parts.Count == 0 ? "" : "{ " + string.Join(", ", parts) + " }";
        }
        catch (JsonException) { return "input: any"; }
    }

    private static string RenderType(string? schemaJson)
    {
        if (string.IsNullOrWhiteSpace(schemaJson)) return "any";
        try
        {
            using var doc = JsonDocument.Parse(schemaJson);
            return RenderType(doc.RootElement, 0);
        }
        catch (JsonException) { return "any"; }
    }

    private static string RenderType(JsonElement schema, int depth)
    {
        if (depth > 6) return "any";
        if (schema.ValueKind != JsonValueKind.Object) return "any";
        if (schema.TryGetProperty("const", out var c)) return c.ValueKind == JsonValueKind.String ? JsonSerializer.Serialize(c.GetString()) : c.GetRawText();
        if (schema.TryGetProperty("enum", out var en) && en.ValueKind == JsonValueKind.Array)
        {
            var vals = en.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? JsonSerializer.Serialize(x.GetString()) : x.GetRawText());
            return string.Join(" | ", vals);
        }
        if (schema.TryGetProperty("anyOf", out var any) && any.ValueKind == JsonValueKind.Array)
            return string.Join(" | ", any.EnumerateArray().Select(x => RenderType(x, depth + 1)));
        if (schema.TryGetProperty("oneOf", out var one) && one.ValueKind == JsonValueKind.Array)
            return string.Join(" | ", one.EnumerateArray().Select(x => RenderType(x, depth + 1)));
        var type = schema.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
        switch (type)
        {
            case "string": return "string";
            case "integer":
            case "number": return "number";
            case "boolean": return "boolean";
            case "null": return "null";
            case "array":
                var item = schema.TryGetProperty("items", out var it) ? RenderType(it, depth + 1) : "any";
                return $"{item}[]";
            case "object":
                if (!schema.TryGetProperty("properties", out var props) || props.ValueKind != JsonValueKind.Object)
                    return "Record<string, any>";
                var required = new HashSet<string>(StringComparer.Ordinal);
                if (schema.TryGetProperty("required", out var req) && req.ValueKind == JsonValueKind.Array)
                    foreach (var r in req.EnumerateArray())
                        if (r.ValueKind == JsonValueKind.String) required.Add(r.GetString()!);
                var fields = new List<string>();
                foreach (var p in props.EnumerateObject())
                    fields.Add($"{RenderKey(p.Name)}{(required.Contains(p.Name) ? "" : "?")}: {RenderType(p.Value, depth + 1)}");
                return fields.Count == 0 ? "Record<string, any>" : "{ " + string.Join("; ", fields) + " }";
            default: return "any";
        }
    }

    /// <summary>生成模型可见目录（按路径排序，命名空间分组）。</summary>
    public static CodeModeCatalog Build(IEnumerable<CodeModeToolSpec> tools)
    {
        var list = tools.OrderBy(t => t.Path, StringComparer.Ordinal).ToList();
        var blocks = new List<CodeModeCatalogEntry>();
        var namespaces = new HashSet<string>(StringComparer.Ordinal);

        foreach (var t in list)
        {
            var parts = t.Path.Split('.', StringSplitOptions.RemoveEmptyEntries);
            for (var i = 1; i < parts.Length; i++)
                namespaces.Add(string.Join('.', parts[..i]));
        }

        foreach (var ns in namespaces.OrderBy(x => x, StringComparer.Ordinal))
        {
            var parts = ns.Split('.');
            var desc = list.FirstOrDefault(t => t.Path.StartsWith(ns + ".", StringComparison.Ordinal) &&
                                                !string.IsNullOrEmpty(t.NamespaceDescription))?.NamespaceDescription;
            blocks.Add(new CodeModeCatalogEntry("namespace", parts,
                $"namespace {ns}" + (string.IsNullOrEmpty(desc) ? "" : $" — {desc}")));
        }

        foreach (var t in list)
        {
            var sig = Signature(t);
            blocks.Add(new CodeModeCatalogEntry("tool", t.Path.Split('.'),
                $"{sig}" + (string.IsNullOrWhiteSpace(t.Description) ? "" : $" — {t.Description}"),
                sig, Pinned: true));
        }

        var header = list.Count == 0
            ? "No Code Mode tools are currently available."
            : $"Code Mode runtime: {list.Count} tools across {namespaces.Count} namespaces. Call them via `tools` with exact paths and signatures.";
        return new CodeModeCatalog(header, blocks);
    }

    /// <summary>search() 内置：精确路径、命名空间过滤、空查询浏览与分页。</summary>
    public static CodeModeSearchResult Search(
        CodeModeCatalog catalog,
        string? query = null,
        string? ns = null,
        int offset = 0,
        int limit = 50)
    {
        if (offset < 0) offset = 0;
        if (limit <= 0) limit = 50;
        var entries = catalog.Blocks.Where(b => b.Type is "tool" or "namespace").ToList();
        var q = query?.Trim() ?? "";
        IEnumerable<CodeModeCatalogEntry> matched = entries;
        if (q.Length > 0)
        {
            var exact = entries.Where(b => string.Join('.', b.Path).Equals(q, StringComparison.OrdinalIgnoreCase)).ToList();
            if (exact.Count > 0) matched = exact;
            else matched = entries.Where(b =>
                string.Join('.', b.Path).Contains(q, StringComparison.OrdinalIgnoreCase) ||
                b.Text.Contains(q, StringComparison.OrdinalIgnoreCase));
        }
        if (!string.IsNullOrWhiteSpace(ns))
        {
            var prefix = ns.Trim().TrimEnd('.') + ".";
            matched = matched.Where(b => b.Type == "namespace"
                ? string.Join('.', b.Path).StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                  string.Join('.', b.Path).Equals(ns, StringComparison.OrdinalIgnoreCase)
                : string.Join('.', b.Path).StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        }
        var all = matched.ToList();
        return new CodeModeSearchResult(all.Skip(offset).Take(limit).ToList(), all.Count, offset, limit);
    }

    /// <summary>渲染注入到 execute 工具描述的模型可见指令（对齐 core/src/codemode/instructions.ts）。</summary>
    public static string RenderInstructions(CodeModeCatalog catalog, bool full = false)
    {
        if (catalog.Blocks.Count == 0)
            return "No Code Mode tools are currently available. Do not call `execute` until tools are available.";

        var sb = new StringBuilder();
        sb.AppendLine("Run plain JavaScript in a confined Code Mode runtime to script tool calls and compose results.");
        sb.AppendLine("Send plain JavaScript exactly as written: no code fence, JSON or other wrapper.");
        sb.AppendLine("The `sessionID` global is the calling session's ID.");
        sb.AppendLine("## Tools");
        foreach (var b in catalog.Blocks) sb.AppendLine(b.Text);
        sb.AppendLine();
        sb.AppendLine("Rules:");
        sb.AppendLine("- Call only tools listed above or returned by `search(...)`, via `tools` with exact paths and signatures.");
        sb.AppendLine("- Prefer an explicit `return`; otherwise the final top-level expression becomes the result.");
        sb.AppendLine("- `await` every call whose completion matters; pending calls are interrupted when the script ends.");
        sb.AppendLine("- Independent calls may run together with `Promise.allSettled`; dependent steps in order.");
        sb.AppendLine("- `search({ query, namespace, offset, limit })` discovers tools and counts toward `maxToolCalls`.");
        sb.AppendLine("- No imports, timers, `process`, filesystem, or direct application APIs; all external access goes through `tools` or `fetch`.");
        if (full) sb.AppendLine("- Full Code Mode is enabled: `Bun`-style file helpers are available through the `tools` namespace.");
        return sb.ToString().TrimEnd();
    }
}
