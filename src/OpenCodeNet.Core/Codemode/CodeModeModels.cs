using System.Text.Json;

namespace OpenCodeNet.Core.Codemode;

/// <summary>诊断类型（对齐 @opencode/codemode README 的 Diagnostic kinds）。</summary>
public enum CodeModeDiagnosticKind
{
    ParseError,
    UnsupportedSyntax,
    UnknownTool,
    InvalidToolInput,
    InvalidToolOutput,
    InvalidDataValue,
    ToolCallLimitExceeded,
    TimeoutExceeded,
    ToolFailure,
    ExecutionFailure,
    Truncated,
}

public sealed record CodeModeDiagnostic(
    CodeModeDiagnosticKind Kind,
    string Message,
    int? Line = null,
    int? Column = null,
    string? Tool = null);

/// <summary>一次宿主调用的记录（对齐 core/src/codemode/tool.ts ExecuteCall）。</summary>
public sealed record CodeModeToolCall(
    string Key,
    string Path,
    object? Input,
    string Status, // running | completed | error | interrupted
    object? Output = null,
    string? Error = null);

/// <summary>执行结果（对齐 CodeMode.Result）。</summary>
public sealed record CodeModeResult(
    bool Ok,
    object? Value = null,
    IReadOnlyList<CodeModeDiagnostic>? Warnings = null,
    IReadOnlyList<string>? Logs = null,
    bool Truncated = false,
    IReadOnlyList<CodeModeToolCall>? ToolCalls = null,
    CodeModeDiagnostic? Error = null);

/// <summary>执行限制：无默认值的行为由 nullable 表达（对齐 CodeMode Execution Limits）。</summary>
public sealed record CodeModeLimits(
    int TimeoutMs = 30_000,
    int? MaxToolCalls = null,
    int? MaxOutputBytes = null,
    int MaxDepth = 32)
{
    public CodeModeLimits Validate()
    {
        if (TimeoutMs <= 0) throw new ArgumentOutOfRangeException(nameof(TimeoutMs));
        if (MaxToolCalls is <= 0) throw new ArgumentOutOfRangeException(nameof(MaxToolCalls));
        if (MaxOutputBytes is <= 0) throw new ArgumentOutOfRangeException(nameof(MaxOutputBytes));
        if (MaxDepth is <= 0 or > 64) throw new ArgumentOutOfRangeException(nameof(MaxDepth));
        return this;
    }
}

/// <summary>工具调用钩子上下文：key 为幂等键 &lt;runId&gt;:&lt;callId&gt;。</summary>
public sealed record CodeModeToolCallContext(string Key, string Path, object? Input);

public sealed class CodeModeHooks
{
    /// <summary>到达宿主之前触发；抛出异常即拒绝调用（宿主不会执行，脚本可捕获）。</summary>
    public Func<CodeModeToolCallContext, CancellationToken, Task>? BeforeTool { get; init; }

    /// <summary>宿主调用结束后触发，携带成功值或失败信息。</summary>
    public Func<CodeModeToolCallContext, CodeModeToolCall, CancellationToken, Task>? AfterTool { get; init; }
}

/// <summary>工具持久性：plain 不可挂起、idempotent 可重放、durable 跨挂起运行。</summary>
public enum CodeModeToolDurability { Plain, Idempotent, Durable }

/// <summary>Code Mode 工具定义：input/output 为模型可见的 JSON Schema 契约。</summary>
public sealed record CodeModeToolSpec(
    string Path,
    string Description,
    string InputJsonSchema,
    Func<JsonElement, string, CancellationToken, Task<object?>> Execute,
    string? OutputJsonSchema = null,
    bool Freeform = false,
    CodeModeToolDurability Durability = CodeModeToolDurability.Plain,
    string? NamespaceDescription = null);

/// <summary>命名空间描述（对齐 Namespace.make）。</summary>
public sealed record CodeModeNamespace(string Name, string Description, IReadOnlyList<CodeModeToolSpec> Tools);

public sealed record CodeModeCatalogEntry(
    string Type,       // tool | namespace | other | more
    string[] Path,
    string Text,
    string? Signature = null,
    bool Pinned = false,
    int Order = 0);

public sealed record CodeModeCatalog(string Header, IReadOnlyList<CodeModeCatalogEntry> Blocks);

public sealed record CodeModeSearchResult(
    IReadOnlyList<CodeModeCatalogEntry> Results,
    int Total,
    int Offset,
    int Limit);

public static class CodeModeData
{
    /// <summary>把 CLR 值规范成 JSON-safe 数据（深度受限、拒绝函数/Promise/循环引用）。</summary>
    public static object? Normalize(object? value, int maxDepth, out string? error)
    {
        error = null;
        return NormalizeCore(value, maxDepth, new HashSet<object>(ReferenceEqualityComparer.Instance), out error);
    }

    private static object? NormalizeCore(object? value, int depth, HashSet<object> seen, out string? error)
    {
        error = null;
        if (value is null) return null;
        if (depth <= 0) { error = "数据嵌套超过最大深度"; return null; }
        switch (value)
        {
            case string or bool or int or long or double or float or decimal or byte or short or uint or ulong:
                return value;
            case System.Text.Json.JsonElement je:
                return NormalizeJson(je, depth, out error);
            case System.Collections.IDictionary dict:
                if (!seen.Add(dict)) { error = "检测到循环引用"; return null; }
                var map = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (System.Collections.DictionaryEntry kv in dict)
                {
                    var k = kv.Key?.ToString() ?? "";
                    map[k] = NormalizeCore(kv.Value, depth - 1, seen, out var e);
                    if (e is not null) { error = e; seen.Remove(dict); return null; }
                }
                seen.Remove(dict);
                return map;
            case System.Collections.IEnumerable list when value is not string:
                if (!seen.Add(list)) { error = "检测到循环引用"; return null; }
                // Jint 把 JS 对象传给 CLR 委托时会产生 IEnumerable<KeyValuePair<string, object?>>
                if (TryKeyValuePairs(list, depth, seen, out var kvpMap, out var kvpError))
                {
                    seen.Remove(list);
                    error = kvpError;
                    return kvpMap;
                }
                var arr = new List<object?>();
                foreach (var item in list)
                {
                    arr.Add(NormalizeCore(item, depth - 1, seen, out var e));
                    if (e is not null) { error = e; seen.Remove(list); return null; }
                }
                seen.Remove(list);
                return arr;
            default:
                if (value.GetType().IsGenericType &&
                    value.GetType().GetGenericTypeDefinition() == typeof(KeyValuePair<,>))
                {
                    var t = value.GetType();
                    var k = t.GetProperty("Key")?.GetValue(value)?.ToString() ?? "";
                    var v = t.GetProperty("Value")?.GetValue(value);
                    var single = new Dictionary<string, object?>(StringComparer.Ordinal);
                    single[k] = NormalizeCore(v, depth - 1, seen, out error);
                    return single;
                }
                error = $"不支持的数据类型 {value.GetType().Name}";
                return null;
        }
    }

    private static bool TryKeyValuePairs(
        System.Collections.IEnumerable list, int depth, HashSet<object> seen,
        out Dictionary<string, object?>? map, out string? error)
    {
        map = null;
        error = null;
        object? first = null;
        foreach (var item in list) { first = item; break; }
        if (first is null) return false;
        var t = first.GetType();
        if (!t.IsGenericType || t.GetGenericTypeDefinition() != typeof(KeyValuePair<,>) ||
            t.GetGenericArguments()[0] != typeof(string)) return false;

        var keyProp = t.GetProperty("Key")!;
        var valProp = t.GetProperty("Value")!;
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var item in list)
        {
            if (item is null) continue;
            var key = keyProp.GetValue(item) as string ?? "";
            result[key] = NormalizeCore(valProp.GetValue(item), depth - 1, seen, out var e);
            if (e is not null) { error = e; return true; }
        }
        map = result;
        return true;
    }

    private static object? NormalizeJson(JsonElement je, int depth, out string? error)
    {
        error = null;
        if (depth <= 0) { error = "数据嵌套超过最大深度"; return null; }
        switch (je.ValueKind)
        {
            case JsonValueKind.Null or JsonValueKind.Undefined: return null;
            case JsonValueKind.String: return je.GetString();
            case JsonValueKind.True: return true;
            case JsonValueKind.False: return false;
            case JsonValueKind.Number:
                if (je.TryGetInt64(out var l)) return l;
                return je.GetDouble();
            case JsonValueKind.Array:
                var arr = new List<object?>();
                foreach (var item in je.EnumerateArray())
                {
                    arr.Add(NormalizeJson(item, depth - 1, out var e));
                    if (e is not null) { error = e; return null; }
                }
                return arr;
            case JsonValueKind.Object:
                var map = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var prop in je.EnumerateObject())
                {
                    map[prop.Name] = NormalizeJson(prop.Value, depth - 1, out var e);
                    if (e is not null) { error = e; return null; }
                }
                return map;
            default:
                error = "无法识别的 JSON 值";
                return null;
        }
    }

    public static string Preview(object? value, int maxBytes)
    {
        var text = JsonSerializer.Serialize(value ?? new { }, new JsonSerializerOptions { WriteIndented = false });
        return Truncate(text, maxBytes);
    }

    public static string Truncate(string text, int maxBytes)
    {
        if (maxBytes <= 0) return "";
        var bytes = System.Text.Encoding.UTF8.GetBytes(text);
        if (bytes.Length <= maxBytes) return text;
        var slice = System.Text.Encoding.UTF8.GetString(bytes, 0, maxBytes);
        return slice + "\n... [truncated]";
    }
}
