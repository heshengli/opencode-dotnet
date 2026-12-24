using System.Text;
using System.Text.Json;
using Acornima;
using Acornima.Ast;
using Jint;
using Jint.Native;
using Jint.Runtime;

namespace OpenCodeNet.Core.Codemode;

/// <summary>宿主调用拒绝/失败的内部异常类型，用于映射到 CodeMode 诊断。</summary>
internal sealed class CodeModeHostException(CodeModeDiagnosticKind kind, string message, string? tool = null)
    : Exception(message)
{
    public CodeModeDiagnosticKind Kind { get; } = kind;
    public string? Tool { get; } = tool;
}

/// <summary>
/// 受控 Code Mode 运行时（对齐 @opencode/codemode + psychoscript 沙箱模型）：
/// - 纯解释器执行，禁止 CLR/文件系统/进程/网络直接访问，外部交互仅经 tools 与显式扩展；
/// - 工具按命名空间组织，支持 search() 发现、TS 风格签名与 hooks；
/// - 限制 timeoutMs / maxToolCalls / maxOutputBytes / 数据深度；
/// - REPL 风格结果：无显式 return 时末尾表达式成为返回值，undefined 归为 null。
/// </summary>
public sealed class CodeModeRuntime
{
    private readonly IReadOnlyDictionary<string, CodeModeToolSpec> _tools;
    private readonly CodeModeLimits _limits;
    private readonly CodeModeHooks _hooks;
    private readonly string? _sessionId;
    private readonly Func<string, CancellationToken, Task<object?>>? _fetch;
    private readonly bool _fullMode;

    public CodeModeRuntime(
        IEnumerable<CodeModeToolSpec> tools,
        CodeModeLimits? limits = null,
        CodeModeHooks? hooks = null,
        string? sessionId = null,
        Func<string, CancellationToken, Task<object?>>? fetch = null,
        bool fullMode = false)
    {
        _tools = tools.ToDictionary(t => t.Path, StringComparer.OrdinalIgnoreCase);
        _limits = (limits ?? new CodeModeLimits()).Validate();
        _hooks = hooks ?? new CodeModeHooks();
        _sessionId = sessionId;
        _fetch = fetch;
        _fullMode = fullMode;
    }

    public IReadOnlyDictionary<string, CodeModeToolSpec> Tools => _tools;
    public CodeModeLimits Limits => _limits;

    public CodeModeCatalog Catalog() => CodeModeCatalogBuilder.Build(_tools.Values);

    public string RenderInstructions() => CodeModeCatalogBuilder.RenderInstructions(Catalog(), _fullMode);

    /// <summary>执行一段脚本，返回结构化的 CodeMode.Result。</summary>
    public async Task<CodeModeResult> ExecuteAsync(
        string code,
        string? runId = null,
        CancellationToken cancellationToken = default)
    {
        var run = runId ?? Guid.NewGuid().ToString("N");
        var logs = new List<string>();
        var warnings = new List<CodeModeDiagnostic>();
        var calls = new List<CodeModeToolCall>();
        var callSeq = 0;
        var truncated = false;
        CodeModeHostException? hostFailure = null;

        if (string.IsNullOrWhiteSpace(code))
            return Fail(new CodeModeDiagnostic(CodeModeDiagnosticKind.ParseError, "Source is empty"));

        var wrapped = Wrap(code, out var syntaxError);
        if (wrapped is null)
            return Fail(syntaxError!);

        var engine = new Engine(o =>
        {
            o.TimeoutInterval(TimeSpan.FromMilliseconds(_limits.TimeoutMs));
            o.Interop.AllowGetType = false;
            o.Interop.AllowSystemReflection = false;
            o.Interop.AllowWrite = false;
        });

        string NextKey() => $"{run}:{++callSeq}";

        void CheckBudget(string path)
        {
            if (_limits.MaxToolCalls is int max && calls.Count >= max)
            {
                hostFailure = new CodeModeHostException(CodeModeDiagnosticKind.ToolCallLimitExceeded,
                    $"maxToolCalls ({max}) exceeded", path);
                throw hostFailure;
            }
        }

        async Task<object?> InvokeTool(string path, CodeModeToolSpec spec, object? rawArg)
        {
            CheckBudget(path);
            var key = NextKey();
            var normalized = CodeModeData.Normalize(rawArg, _limits.MaxDepth, out var normError);
            if (normError is not null)
                throw new CodeModeHostException(CodeModeDiagnosticKind.InvalidToolInput, normError, path);

            var json = JsonSerializer.SerializeToElement(normalized ?? new { });
            if (spec.Freeform && json.ValueKind == JsonValueKind.Object && json.EnumerateObject().Count() == 1)
            {
                var only = json.EnumerateObject().First();
                if (only.Value.ValueKind == JsonValueKind.String)
                    json = JsonSerializer.SerializeToElement(only.Value.GetString());
            }

            var ctx = new CodeModeToolCallContext(key, path, CodeModeData.Normalize(json, _limits.MaxDepth, out _));
            var call = new CodeModeToolCall(key, path, ctx.Input, "running");
            calls.Add(call);
            try
            {
                if (_hooks.BeforeTool is not null)
                    await _hooks.BeforeTool(ctx, cancellationToken).ConfigureAwait(false);

                var result = await spec.Execute(json, key, cancellationToken).ConfigureAwait(false);
                var outData = CodeModeData.Normalize(result, _limits.MaxDepth, out var outErr);
                if (outErr is not null)
                    throw new CodeModeHostException(CodeModeDiagnosticKind.InvalidToolOutput, outErr, path);

                calls[calls.Count - 1] = call with { Status = "completed", Output = outData };
                if (_hooks.AfterTool is not null)
                    await _hooks.AfterTool(ctx, calls[calls.Count - 1], cancellationToken).ConfigureAwait(false);
                return outData;
            }
            catch (Exception ex)
            {
                var kind = ex is CodeModeHostException h ? h.Kind : CodeModeDiagnosticKind.ToolFailure;
                var msg = ex is CodeModeHostException ? ex.Message : $"{ex.GetType().Name}: {ex.Message}";
                calls[calls.Count - 1] = call with { Status = "error", Error = msg };
                if (_hooks.AfterTool is not null)
                    try { await _hooks.AfterTool(ctx, calls[calls.Count - 1], CancellationToken.None).ConfigureAwait(false); }
                    catch { /* after 钩子异常不覆盖主失败 */ }
                var hostEx = new CodeModeHostException(kind, msg, path);
                if (kind is CodeModeDiagnosticKind.ToolCallLimitExceeded or CodeModeDiagnosticKind.InvalidToolInput)
                    hostFailure = hostEx;
                throw hostEx;
            }
        }

        object? Search(object? arg)
        {
            CheckBudget("search");
            var normalized = CodeModeData.Normalize(arg, _limits.MaxDepth, out _);
            var map = normalized as IDictionary<string, object?>;
            string? query = normalized is string sq ? sq : null, ns = null;
            var offset = 0;
            var limit = 50;
            if (map is not null)
            {
                if (map.TryGetValue("query", out var q)) query = q?.ToString();
                if (map.TryGetValue("namespace", out var n)) ns = n?.ToString();
                if (map.TryGetValue("offset", out var o) && o is not null && int.TryParse(o.ToString(), out var ov)) offset = ov;
                if (map.TryGetValue("limit", out var l) && l is not null && int.TryParse(l.ToString(), out var lv)) limit = lv;
            }
            var res = CodeModeCatalogBuilder.Search(Catalog(), query, ns, offset, limit);
            var key = NextKey();
            calls.Add(new CodeModeToolCall(key, "search", new Dictionary<string, object?>
            {
                ["query"] = query, ["namespace"] = ns, ["offset"] = offset, ["limit"] = limit,
            }, "completed", new Dictionary<string, object?>
            {
                ["total"] = res.Total,
                ["results"] = res.Results.Select(r => new Dictionary<string, object?>
                {
                    ["path"] = string.Join('.', r.Path), ["type"] = r.Type, ["signature"] = r.Signature ?? r.Text,
                }).ToArray(),
            }));
            return new Dictionary<string, object?>
            {
                ["total"] = res.Total,
                ["offset"] = res.Offset,
                ["limit"] = res.Limit,
                ["results"] = res.Results.Select(r => new Dictionary<string, object?>
                {
                    ["path"] = string.Join('.', r.Path),
                    ["type"] = r.Type,
                    ["text"] = r.Text,
                    ["signature"] = r.Signature ?? r.Text,
                }).ToArray(),
            };
        }

        void Log(string level, object? arg)
        {
            var text = arg is null ? "null" : arg is string s ? s : JsonSerializer.Serialize(CodeModeData.Normalize(arg, _limits.MaxDepth, out _));
            var line = $"[{level}] {text}";
            if (_limits.MaxOutputBytes is int max)
            {
                var used = logs.Sum(x => Encoding.UTF8.GetByteCount(x));
                if (used + Encoding.UTF8.GetByteCount(line) > max) { truncated = true; return; }
            }
            logs.Add(line);
        }

        engine.SetValue("tools", BuildToolTree(InvokeTool));
        engine.SetValue("search", (Func<object?, object?>)Search);
        engine.SetValue("console", new Dictionary<string, object?>
        {
            ["log"] = (Action<object?>)(a => Log("log", a)),
            ["warn"] = (Action<object?>)(a => Log("warn", a)),
            ["error"] = (Action<object?>)(a => Log("error", a)),
        });
        if (_sessionId is not null) engine.SetValue("sessionID", _sessionId);
        if (_fetch is not null)
        {
            engine.SetValue("fetch", (Func<object?, Task<object?>>)(async arg =>
            {
                var normalized = CodeModeData.Normalize(arg, _limits.MaxDepth, out _);
                var url = normalized is string s ? s : normalized is IDictionary<string, object?> m && m.TryGetValue("url", out var u) ? u?.ToString() : null;
                if (string.IsNullOrWhiteSpace(url))
                    throw new CodeModeHostException(CodeModeDiagnosticKind.InvalidToolInput, "fetch requires a url", "fetch");
                return await _fetch(url!, cancellationToken).ConfigureAwait(false);
            }));
        }

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromMilliseconds(_limits.TimeoutMs));
            var jsValue = await engine.EvaluateAsync(wrapped, "codemode", cts.Token).ConfigureAwait(false);
            var value = ToData(jsValue, _limits.MaxDepth, out var convErr);
            if (convErr is not null)
                return Fail(new CodeModeDiagnostic(CodeModeDiagnosticKind.InvalidDataValue, convErr));
            if (_limits.MaxOutputBytes is int maxBytes)
            {
                var json = JsonSerializer.Serialize(value ?? new { });
                if (Encoding.UTF8.GetByteCount(json) > maxBytes)
                {
                    var cut = CodeModeData.Truncate(json, maxBytes);
                    try { value = JsonSerializer.Deserialize<object?>(cut); } catch (JsonException) { value = cut; }
                    truncated = true;
                    warnings.Add(new CodeModeDiagnostic(CodeModeDiagnosticKind.Truncated, "Result truncated by maxOutputBytes"));
                }
            }
            if (truncated && !warnings.Any(w => w.Kind == CodeModeDiagnosticKind.Truncated))
                warnings.Add(new CodeModeDiagnostic(CodeModeDiagnosticKind.Truncated, "Logs truncated by maxOutputBytes"));
            return new CodeModeResult(true, value, warnings, logs, truncated, calls);
        }
        catch (Exception ex)
        {
            var diag = Classify(ex, hostFailure);
            return new CodeModeResult(false, null, warnings, logs, truncated, calls, diag);
        }
    }

    private CodeModeResult Fail(CodeModeDiagnostic diag) => new(false, Error: diag, ToolCalls: []);

    private static CodeModeDiagnostic Classify(Exception ex, CodeModeHostException? hostFailure)
    {
        if (hostFailure is not null)
            return new CodeModeDiagnostic(hostFailure.Kind, hostFailure.Message, Tool: hostFailure.Tool);
        if (ex is CodeModeHostException h)
            return new CodeModeDiagnostic(h.Kind, h.Message, Tool: h.Tool);
        var inner = ex;
        while (inner is not null)
        {
            if (inner is CodeModeHostException hh)
                return new CodeModeDiagnostic(hh.Kind, hh.Message, Tool: hh.Tool);
            if (inner is TimeoutException or OperationCanceledException && !string.IsNullOrEmpty(inner.Message) &&
                inner.Message.Contains("timeout", StringComparison.OrdinalIgnoreCase))
                return new CodeModeDiagnostic(CodeModeDiagnosticKind.TimeoutExceeded, inner.Message);
            inner = inner.InnerException;
        }
        var msg = ex.Message;
        if (msg.Contains("timed out", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("Timeout", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("execution time", StringComparison.OrdinalIgnoreCase))
            return new CodeModeDiagnostic(CodeModeDiagnosticKind.TimeoutExceeded, msg);
        if (ex is JavaScriptException js)
            return new CodeModeDiagnostic(CodeModeDiagnosticKind.ExecutionFailure, msg, js.Location.Start.Line, js.Location.Start.Column);
        return new CodeModeDiagnostic(CodeModeDiagnosticKind.ExecutionFailure, msg);
    }

    private Dictionary<string, object?> BuildToolTree(Func<string, CodeModeToolSpec, object?, Task<object?>> invoke)
    {
        var root = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (path, spec) in _tools)
        {
            var parts = path.Split('.', StringSplitOptions.RemoveEmptyEntries);
            var node = root;
            for (var i = 0; i < parts.Length - 1; i++)
            {
                if (!node.TryGetValue(parts[i], out var child) || child is not Dictionary<string, object?> childMap)
                {
                    childMap = new Dictionary<string, object?>(StringComparer.Ordinal);
                    node[parts[i]] = childMap;
                }
                node = childMap;
            }
            var leaf = parts[^1];
            var key = path;
            var target = spec;
            node[leaf] = (Func<object?, Task<object?>>)(arg => invoke(key, target, arg));
        }
        return root;
    }

    /// <summary>
    /// 将用户脚本包装为 async IIFE：允许顶层 await/return，并把末尾裸表达式转成 return。
    /// 同时拒绝 import/export 等不支持的语法（对齐 psychoscript 的 UnsupportedSyntax）。
    /// </summary>
    private static string? Wrap(string code, out CodeModeDiagnostic? error)
    {
        error = null;
        var parser = new Parser(new ParserOptions
        {
            AllowAwaitOutsideFunction = true,
            AllowReturnOutsideFunction = true,
        });
        Script script;
        try
        {
            script = parser.ParseScript(code);
        }
        catch (ParseErrorException pe)
        {
            var kind = pe.Message.Contains("import", StringComparison.OrdinalIgnoreCase) ||
                       pe.Message.Contains("export", StringComparison.OrdinalIgnoreCase)
                ? CodeModeDiagnosticKind.UnsupportedSyntax
                : CodeModeDiagnosticKind.ParseError;
            error = new CodeModeDiagnostic(kind, pe.Message,
                pe.LineNumber > 0 ? pe.LineNumber : null, pe.Column);
            return null;
        }

        foreach (var stmt in script.Body)
        {
            if (stmt is ImportDeclaration or ExportNamedDeclaration or ExportDefaultDeclaration or ExportAllDeclaration)
            {
                error = new CodeModeDiagnostic(CodeModeDiagnosticKind.UnsupportedSyntax,
                    "import/export are not available in Code Mode", stmt.Location.Start.Line, stmt.Location.Start.Column);
                return null;
            }
        }

        var body = code;
        var last = script.Body.Count > 0 ? script.Body[^1] : null;
        if (last is ExpressionStatement && last.Range.End > last.Range.Start)
        {
            var (start, end) = last.Range;
            var expr = code[start..end].TrimEnd();
            var lineEnd = end;
            while (lineEnd > start && code[lineEnd - 1] == ';') lineEnd--;
            var before = code[..start];
            var after = code[lineEnd..];
            body = before + "return " + expr.TrimEnd(';') + ";" + after;
        }

        return "(async () => {\n" + body + "\n})()";
    }

    private static object? ToData(JsValue value, int depth, out string? error)
    {
        error = null;
        if (depth <= 0) { error = "结果嵌套超过最大深度"; return null; }
        if (value.IsUndefined() || value.IsNull()) return null;
        if (value.IsBoolean()) return value.AsBoolean();
        if (value.IsNumber())
        {
            var n = value.AsNumber();
            if (double.IsNaN(n) || double.IsInfinity(n)) return null;
            return n == Math.Truncate(n) && n >= long.MinValue && n <= long.MaxValue ? (object)(long)n : n;
        }
        if (value.IsString()) return value.AsString();
        if (value.IsPromise())
        {
            error = "结果包含不支持的 Promise 值";
            return null;
        }
        if (value.IsObject())
        {
            var obj = value.AsObject();
            if (obj is Jint.Native.Function.Function)
            {
                error = "结果包含不支持的函数值";
                return null;
            }
            if (obj.IsArray())
            {
                var len = (int)Math.Min(obj.Get("length").AsNumber(), 10_000);
                var arr = new List<object?>(len);
                for (var i = 0; i < len; i++)
                {
                    arr.Add(ToData(obj.Get(i.ToString()), depth - 1, out var e));
                    if (e is not null) { error = e; return null; }
                }
                return arr;
            }
            var map = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var key in obj.GetOwnPropertyKeys())
            {
                var k = key.ToString();
                if (string.IsNullOrEmpty(k)) continue;
                map[k] = ToData(obj.Get(key), depth - 1, out var e);
                if (e is not null) { error = e; return null; }
            }
            return map;
        }
        return null;
    }
}
