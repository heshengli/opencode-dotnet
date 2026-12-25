using System.Text.Json;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using NJsonSchema;
using NJsonSchema.Validation;

namespace OpenCodeNet.Core.Codemode;

/// <summary>
/// Code Mode `agent()` / `agent.start()` / `llm()` 全局扩展的核心模型与校验。
/// 对齐 origin/dev packages/core/src/codemode/agents.ts 与 tool/plugin/codemode-agents.md。
/// </summary>
public static class CodeModeAgents
{
    public const string MetadataKey = "codemodeAgent";
    public const string OutputTool = "structured_output";
    public const string DefaultAgent = "general";
    public const int LlmAttempts = 3;
    public const string ReminderPrompt =
        $"You ended without calling {OutputTool}. Call it now with your result, and do nothing else.";

    public static readonly string SkillContent = """
        # Code Mode agents

        Inside `execute`, `agent` and `llm` let one script run many model calls:

        | Call | What it does | Cost |
        |----|----|----|
        | `agent(prompt, options?)` | Starts a subagent in its own child session, with tools, waits for its result, and closes it | A full subagent run |
        | `agent.start(options?)` | Starts a reusable worker handle for multi-turn `ask()` calls in one script, with clean closure | A full subagent run |
        | `llm(prompt, options?)` | One model call: no tools, no conversation history | One request |

        ## agent()

        Options (anything else is an error): `schema`, `agent` (default `"general"`, `"explore"` for read-only),
        `model` (`"providerID/modelID"` or `#variant`), `label`, `retries` (0–3 extra attempts on non-limit failures).

        The child starts with no context: put everything it needs in the prompt. Its result goes to your script, not to a
        person. `agent()` rejects when the child fails; stopping or finishing the script stops its children and any
        background jobs they left running.

        ## agent.start()

        ```js
        const worker = await agent.start({ agent: "general", label: "fix auth" })
        try {
          await worker.ask("Implement the fix in src/auth.ts")
          const verdict = await worker.ask("Check the fix", { schema: { type: "object", properties: { fixed: { type: "boolean" } }, required: ["fixed"] } })
          return verdict
        } finally { await worker.close() }
        ```

        Start options: `agent`, `model`, `label`. Handle: `id`, `ask(message, { schema?, retries? })`, `jobs()`,
        `stop()`, `close()`. Multiple `ask()` calls run one at a time in FIFO order. Handles close automatically when the
        script ends, including on a throw or interruption.

        ## llm()

        `await llm(prompt, { schema?, system?, model?, label?, retries? })` makes one stateless model call with no tools
        or history. Without `#variant` it uses the model's `low` variant when available. It sees only `system` and
        `prompt`. Use it to classify, extract, summarize, deduplicate or judge text the script already has.

        ## Schemas

        Pass standard JSON Schema (Draft 2020-12). `pattern` is guidance shown to the model but is not enforced during
        validation. A root that is not an object works: it is wrapped as `{ value }` and unwrapped before the script gets
        it. `agent()` / `worker.ask()` allow one reminder per attempt plus `retries`; `llm()` makes up to 3 schema attempts.

        ## Rules of thumb

        Independent calls run together when started before awaiting; `Promise.all` rejects on the first failure, use
        `Promise.allSettled` when some may fail. After any usage or rate limit, no more calls start. Scripts are
        JavaScript, not TypeScript, and have no timers.
        """;

    public static readonly string Guide = """
        ## agent(), agent.start() and llm() in Code Mode

        Inside `execute`, these globals accept an optional options object. Unknown keys are errors.
        - `await agent(prompt, { schema?, agent?, model?, label?, retries? })` runs one child with tools and no parent history, waits for it, and returns its final text or a value checked against `schema` (a JSON Schema object). The child is a full subagent run; `agent()` stops anything it left running when the call ends.
        - `const w = await agent.start({ agent?, model?, label? })` starts a reusable worker that keeps its history for this script. `await w.ask(message, { schema?, retries? })` runs one turn and returns its reply, or a value checked against `schema`. `w.id` is its transcript ID. `await w.jobs()` lists its running background jobs. `await w.stop()` interrupts active and queued work but leaves the handle open; `await w.close()` disposes of it.
        - `await llm(prompt, { schema?, system?, model?, label?, retries? })` makes one stateless model call with no tools or history. Without `schema` it returns text; with `schema` it returns the checked value.

        `agent` is the subagent role (`"general"` by default, `"explore"` for read-only work). `model` is `"providerID/modelID"` or `"providerID/modelID#variant"`; `retries` allows 0–3 extra attempts on failure. After any usage or rate limit, no more calls start. The `codemode-agents` skill has advanced fan-out, verification and reuse patterns.
        """;

    public static readonly string LlmOnlyGuide = """
        ## llm() in Code Mode

        Scripts you run with `execute` also have this global:
        - `await llm(prompt, { schema?, system?, model?, label?, retries? })` makes one model call with no tools or history. With `schema` it returns the value checked against that JSON Schema. Without a `#variant`, `llm()` prefers the model's `low`, `minimal`, then `none` variant. `retries` allows 0–3 extra attempts on failure. After any usage or rate limit, no more calls start.
        """;

    /// <summary>子会话元数据标记（忽略从父会话继承的标记，仅当 childID == sessionID 时生效）。</summary>
    public sealed record SessionMarker(
        string ChildId,
        bool Structured,
        string? Kind = null,
        string? RunId = null,
        JsonElement? Schema = null,
        bool Wrapped = false,
        bool Closed = false);

    public static SessionMarker? ReadMarker(string sessionId, JsonElement? metadata)
    {
        if (metadata is null || metadata.Value.ValueKind != JsonValueKind.Object) return null;
        if (!metadata.Value.TryGetProperty(MetadataKey, out var entry) || entry.ValueKind != JsonValueKind.Object)
            return null;
        if (!entry.TryGetProperty("childID", out var cid) || cid.ValueKind != JsonValueKind.String ||
            !string.Equals(cid.GetString(), sessionId, StringComparison.Ordinal))
            return null;
        if (!entry.TryGetProperty("structured", out var st) ||
            st.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return null;
        string? OptStr(string k) => entry.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        bool OptBool(string k) => entry.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.True;
        var kind = OptStr("kind");
        return new SessionMarker(
            sessionId,
            st.ValueKind == JsonValueKind.True,
            kind is "agent" or "worker" ? kind : null,
            OptStr("runID"),
            entry.TryGetProperty("schema", out var sc) && sc.ValueKind == JsonValueKind.Object ? sc : null,
            OptBool("wrapped"),
            OptBool("closed"));
    }

    public static Dictionary<string, object?> ClosedMetadata(string sessionId, JsonElement? metadata)
    {
        var map = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (metadata is not null && metadata.Value.ValueKind == JsonValueKind.Object)
            foreach (var p in metadata.Value.EnumerateObject())
                map[p.Name] = p.Value.Clone();
        map[MetadataKey] = new Dictionary<string, object?>
        {
            ["childID"] = sessionId,
            ["structured"] = false,
            ["closed"] = true,
        };
        return map;
    }

    /// <summary>已编译的输出 schema（pattern 不强制校验，与上游一致）。</summary>
    public sealed record CompiledOutput(JsonElement Json, bool Wrapped, JsonSchema Schema);

    /// <summary>把脚本传入的 JSON Schema 规范化：非对象根包装为 { value }，并移除 pattern 关键字。</summary>
    public static (bool Ok, CompiledOutput? Output, string? Error) Compile(JsonElement schema, bool wrapped)
    {
        var stripped = StripPatterns(schema);
        var json = stripped.GetRawText();
        try
        {
            var compiled = JsonSchema.FromJsonAsync(json, CancellationToken.None).GetAwaiter().GetResult();
            return (true, new CompiledOutput(stripped.Clone(), wrapped, compiled), null);
        }
        catch (Exception ex)
        {
            return (false, null, $"schema is not a JSON Schema this runtime can validate against: {ex.Message}");
        }
    }

    public static (bool Ok, CompiledOutput? Output, string? Error) Output(JsonElement schema)
    {
        if (schema.ValueKind != JsonValueKind.Object)
            return (false, null, "schema must be a JSON Schema object.");
        if (TryString(schema, "type") == "object")
            return Compile(schema, false);
        var wrapper = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var key in new[] { "$schema", "$id", "$defs", "definitions" })
            if (schema.TryGetProperty(key, out var v)) wrapper[key] = v.Clone();
        wrapper["type"] = "object";
        wrapper["properties"] = new Dictionary<string, object?> { ["value"] = schema.Clone() };
        wrapper["required"] = new[] { "value" };
        wrapper["additionalProperties"] = false;
        return Compile(JsonSerializer.SerializeToElement(wrapper), true);
    }

    /// <summary>校验模型返回值；失败时给出可读的问题列表，供模型修复重试。</summary>
    /// 对齐上游 check()：wrapped 时先校验外层 { value } 对象，成功后才解包返回脚本所需值。
    public static (bool Ok, object? Value, string? Error) Check(CompiledOutput output, object? value)
    {
        JToken token;
        try
        {
            token = JToken.FromObject(value ?? new object(), Newtonsoft.Json.JsonSerializer.CreateDefault());
        }
        catch (Exception ex)
        {
            return (false, null, $"- root: cannot validate value ({ex.Message})");
        }
        var errors = output.Schema.Validate(token);
        if (errors.Count == 0)
        {
            var decoded = output.Wrapped && value is IDictionary<string, object?> m && m.TryGetValue("value", out var v)
                ? v : value;
            return (true, decoded, null);
        }
        var lines = errors.Take(8).Select(e => $"- {FormatPath(e.Path, output.Wrapped)}: {FormatError(e)}").ToList();
        if (errors.Count > 8) lines.Add($"- ...and {errors.Count - 8} more");
        return (false, null, string.Join("\n", lines));
    }

    private static string FormatPath(string? path, bool wrapped)
    {
        if (string.IsNullOrEmpty(path)) return "root";
        var p = path.TrimStart('#').TrimStart('/').Replace('/', '.');
        if (wrapped)
        {
            if (p == "value" || p.StartsWith("value.", StringComparison.Ordinal))
                p = p.Length == 5 ? "" : p[6..];
        }
        return string.IsNullOrEmpty(p) ? "root" : p;
    }

    private static string FormatError(ValidationError e) =>
        string.IsNullOrWhiteSpace(e.ToString()) ? $"{e.Kind}" : e.ToString()!.Replace("\r", "").Replace("\n", " ");

    /// <summary>递归移除 JSON Schema 中的 pattern 关键字（作为模型指引，不作为校验约束）。</summary>
    private static JsonElement StripPatterns(JsonElement element)
    {
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer))
            WriteStripped(w, element);
        using var doc = JsonDocument.Parse(buffer.ToArray());
        return doc.RootElement.Clone();
    }

    private static void WriteStripped(Utf8JsonWriter w, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                w.WriteStartObject();
                foreach (var p in element.EnumerateObject())
                {
                    if (p.Name == "pattern") continue;
                    w.WritePropertyName(p.Name);
                    WriteStripped(w, p.Value);
                }
                w.WriteEndObject();
                break;
            case JsonValueKind.Array:
                w.WriteStartArray();
                foreach (var item in element.EnumerateArray()) WriteStripped(w, item);
                w.WriteEndArray();
                break;
            default:
                element.WriteTo(w);
                break;
        }
    }

    /// <summary>严格解析 options：未知键、非法 retries、非对象均报错。</summary>
    public static (bool Ok, IDictionary<string, object?>? Options, string? Error) ParseOptions(
        object? raw, IReadOnlyCollection<string> allowed, string name)
    {
        if (raw is null) return (true, null, null);
        var normalized = CodeModeData.Normalize(raw, 32, out var err);
        if (err is not null) return (false, null, $"{name}() options are invalid: {err}");
        if (normalized is not Dictionary<string, object?> map)
            return (false, null, $"{name}() options must be an object.");
        var unknown = map.Keys.Where(k => !allowed.Contains(k, StringComparer.Ordinal)).ToArray();
        if (unknown.Length > 0)
            return (false, null,
                $"{name}() options are invalid (valid options: {string.Join(", ", allowed)}): unknown key(s) {string.Join(", ", unknown)}");
        if (map.TryGetValue("retries", out var r) && r is not null)
        {
            // Jint 传入的 JS number 在 CLR 侧可能是 double/long/decimal，只要值为整数即接受并归一为 int。
            var ri = ToInt(r);
            if (ri is null or < 0 or > 3)
                return (false, null, $"{name}() options are invalid: retries must be an integer between 0 and 3.");
            map["retries"] = ri.Value;
        }
        return (true, map, null);
    }

    private static int? ToInt(object? value) => value switch
    {
        int i => i,
        long l => l is >= int.MinValue and <= int.MaxValue ? (int)l : null,
        double d when d == Math.Floor(d) && d is >= int.MinValue and <= int.MaxValue => (int)d,
        decimal m when m == Math.Floor(m) && m is >= int.MinValue and <= int.MaxValue => (int)m,
        _ => null,
    };

    public static (bool Ok, string? Prompt, string? Error) ParsePrompt(object? raw, string name)
    {
        var normalized = CodeModeData.Normalize(raw, 32, out _);
        if (normalized is not string s || string.IsNullOrWhiteSpace(s))
            return (false, null, $"{name}(prompt, options?) needs a non-empty prompt string.");
        return (true, s, null);
    }

    public static (bool Ok, CompiledOutput? Output, string? Error) ParseOutput(object? raw, string name)
    {
        if (raw is null) return (true, null, null);
        var normalized = CodeModeData.Normalize(raw, 32, out var err);
        if (err is not null || normalized is not JsonElement && normalized is not IDictionary<string, object?>)
            return (false, null, $"{name}(): schema must be a JSON Schema object.");
        var json = JsonSerializer.SerializeToElement(normalized);
        var res = Output(json);
        return res.Ok ? (true, res.Output, null) : (false, null, $"{name}(): {res.Error}");
    }

    public static string? OptString(IDictionary<string, object?>? options, string key) =>
        options is not null && options.TryGetValue(key, out var v) && v is not null ? v.ToString() : null;

    public static int OptRetries(IDictionary<string, object?>? options) =>
        options is not null && options.TryGetValue("retries", out var v) ? ToInt(v) ?? 0 : 0;

    /// <summary>usage / quota / rate-limit 类错误将触发本次脚本的熔断，阻止后续 agent/llm 调用。</summary>
    public static bool IsLimit(string? type) =>
        type is not null && Regex.IsMatch(type, "rate-limit|quota|-limit$", RegexOptions.IgnoreCase);

    public static string Title(string prompt)
    {
        var line = prompt.Trim().Split('\n')[0];
        return line.Length > 60 ? line[..59] + "…" : line;
    }

    public static string FollowUpStructured(string message) =>
        $"{message}\n\nWhen you are done, call the `{OutputTool}` tool once with your result. " +
        "Its input schema is the shape the script needs; your turn ends as soon as it is accepted. Do not put the result in a text reply.";

    /// <summary>对齐 upstream frame()：为子代理构造无上下文的独立任务提示。</summary>
    public static string Frame(string prompt, bool structured, bool legacy = false) => string.Join("\n",
        "You are a subagent started by a Code Mode script. The script reads your response as data as soon as you stop; no person reads it.",
        "- Do the task below, and only that task.",
        legacy
            ? "- If a background script or shell command is running and your answer depends on it, wait for it before finishing instead of ending your turn early. Anything still running when the worker closes is stopped."
            : null,
        structured
            ? $"- When you are done, call the `{OutputTool}` tool once with your result. Its input schema is the shape the script needs; your turn ends as soon as it is accepted. Do not put the result in a text reply."
            : "- End with the result itself as your final message: no greetings, confirmations or summary of what you did. If asked for JSON, reply with only the JSON, with no code fence.",
        "",
        "Task:",
        prompt);

    private static string? TryString(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}

/// <summary>agent() / agent.start() / llm() 的调用错误；Limit 为 true 时触发脚本级熔断。</summary>
public sealed class CodeModeAgentException(string message, bool limit = false) : Exception(message)
{
    public bool Limit { get; } = limit;
}

/// <summary>一次脚本运行内的 agent/llm 调用状态：limit 熔断 + retries 门控。</summary>
public sealed class CodeModeAgentRunState
{
    public string? Stopped { get; private set; }

    public void RecordLimit(string message) => Stopped ??= message;

    public string? StoppedError(string kind) =>
        Stopped is null ? null : $"{kind}() was not started: an earlier call hit a limit ({Stopped}).";

    /// <summary>按 retries 重试非 limit 失败，并在命中 limit 后同步状态。</summary>
    public async Task<T> GateAsync<T>(string kind, int retries, Func<Task<T>> call)
    {
        if (Stopped is not null) throw new CodeModeAgentException(StoppedError(kind)!, true);
        var attempts = 0;
        while (true)
        {
            try
            {
                if (Stopped is not null) throw new CodeModeAgentException(StoppedError(kind)!, true);
                return await call().ConfigureAwait(false);
            }
            catch (CodeModeAgentException ex) when (ex.Limit)
            {
                RecordLimit(ex.Message);
                throw;
            }
            catch (CodeModeAgentException) when (attempts < retries)
            {
                attempts++;
            }
        }
    }
}

/// <summary>Code Mode durable agent() 的持久化数据：恢复时重连到该子会话。</summary>
public sealed record CodeModeAgentData(string ChildSessionId);

public sealed record CodeModeAgentStartInput(
    string Prompt,
    string? Agent,
    string? Model,
    string? Label,
    JsonElement? Schema,
    bool Wrapped,
    int Retries);

public sealed record CodeModeWorkerJob(
    string Id,
    string Kind,
    string Title,
    string? Command,
    string Status,
    long StartedAt);

public interface ICodeModeAgentWorker
{
    string Id { get; }
    Task<object?> AskAsync(string message, JsonElement? schema, bool wrapped, int retries, CancellationToken ct);
    Task<IReadOnlyList<CodeModeWorkerJob>> JobsAsync(CancellationToken ct);
    Task StopAsync(CancellationToken ct);
    Task CloseAsync(CancellationToken ct);
}

/// <summary>Code Mode agent()/agent.start()/llm() 的宿主实现（由 codemode-agents 插件提供）。</summary>
public interface ICodeModeAgentsImplementation
{
    /// <summary>durable agent.start：创建并唤醒子会话，返回可序列化的 AgentData。</summary>
    Task<JsonElement> AgentStartAsync(CodeModeAgentStartInput input, string sessionId, string? runId, CancellationToken ct);

    /// <summary>durable agent.wait：重连子会话、等待 quiescence、校验 schema 并关闭子会话。</summary>
    Task<object?> AgentWaitAsync(JsonElement data, CodeModeAgentStartInput input, CancellationToken ct);

    /// <summary>仅在真正中断时调用，挂起绝不调用。</summary>
    Task AgentCancelAsync(JsonElement data, CancellationToken ct);

    /// <summary>启动可复用 worker（多轮 ask 保持历史）。</summary>
    Task<ICodeModeAgentWorker> StartWorkerAsync(string? agent, string? model, string? label, string sessionId, CancellationToken ct);

    /// <summary>无工具、无历史的一次模型调用。</summary>
    Task<object?> LlmAsync(
        string prompt, string? system, string? model, string? label,
        JsonElement? schema, bool wrapped, int retries, string sessionId, CancellationToken ct);

    /// <summary>当前会话是否允许再启动子代理（深度与角色校验）。</summary>
    string? ValidateSpawn(string sessionId, string? agent);

    /// <summary>仅暴露 llm() 而不暴露 agent()/agent.start() 的受限宿主。</summary>
    bool LlmOnly => false;
}
