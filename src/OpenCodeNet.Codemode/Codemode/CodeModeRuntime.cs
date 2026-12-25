using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Acornima;
using Acornima.Ast;
using Jint;
using Jint.Native;
using Jint.Runtime;

namespace OpenCodeNet.Core.Codemode;

/// <summary>宿主调用拒绝/失败的内部异常类型，用于映射到 CodeMode 诊断。</summary>
public sealed class CodeModeHostException(CodeModeDiagnosticKind kind, string message, string? tool = null, bool limit = false)
    : Exception(message)
{
    public CodeModeDiagnosticKind Kind { get; } = kind;
    public string? Tool { get; } = tool;
    /// <summary>usage / quota / rate-limit 标记：触发 Code Mode agents 的脚本级熔断。</summary>
    public bool Limit { get; } = limit;
}

/// <summary>协作式挂起信号：从异步工具调用/JS 求值中展开，以在安全点捕获快照。</summary>
internal sealed class CodeModeSuspendSignal : Exception;

/// <summary>
/// 受控 Code Mode 运行时（对齐 @opencode/codemode + psychoscript 沙箱模型）：
/// - 纯解释器执行，禁止 CLR/文件系统/进程/网络直接访问，外部交互仅经 tools 与显式扩展；
/// - 工具按命名空间组织，支持 search() 发现、TS 风格签名与 hooks；
/// - 限制 timeoutMs / maxToolCalls / maxOutputBytes / 数据深度；
/// - REPL 风格结果：无显式 return 时末尾表达式成为返回值，undefined 归为 null；
/// - 支持可挂起运行（Program/Suspend/Resume）与 idempotent / durable 工具阶段。
/// </summary>
public sealed class CodeModeRuntime
{
    private readonly IReadOnlyDictionary<string, CodeModeToolSpec> _tools;
    private readonly CodeModeLimits _limits;
    private readonly CodeModeHooks _hooks;
    private readonly string? _sessionId;
    private readonly Func<string, CancellationToken, Task<object?>>? _fetch;
    private readonly bool _fullMode;
    private readonly string _buildFingerprint;
    private readonly IReadOnlyList<string> _extensions;
    private readonly ICodeModeAgentsImplementation? _agents;
    private readonly CodeModeToolIndex _toolIndex;

    public CodeModeRuntime(
        IEnumerable<CodeModeToolSpec> tools,
        CodeModeLimits? limits = null,
        CodeModeHooks? hooks = null,
        string? sessionId = null,
        Func<string, CancellationToken, Task<object?>>? fetch = null,
        bool fullMode = false,
        string? buildFingerprint = null,
        IEnumerable<string>? extensions = null,
        ICodeModeAgentsImplementation? agents = null)
    {
        var dict = tools.ToDictionary(t => t.Path, StringComparer.OrdinalIgnoreCase);
        _agents = agents;
        if (agents is not null)
        {
            // agent() 作为 durable 工具接入现有 start/wait/cancel 与挂起恢复机制；
            // llm() 为幂等工具；agent.start() 因返回进程内 worker 句柄而由 JS 绑定直接驱动。
            dict["__agent"] = CodeModeToolSpec.DurableTool("__agent", "agent() subagent",
                """{"type":"object"}""",
                new CodeModeDurablePhases(
                    Start: (input, ctx, ct) => AgentStartAsync(agents, input, ctx, ct),
                    Wait: (data, ctx, ct) => AgentWaitAsync(agents, data, ctx, ct),
                    Cancel: (data, ct) => agents.AgentCancelAsync(data, ct)));
            dict["__llm"] = CodeModeToolSpec.Idempotent("__llm", "llm() stateless call",
                """{"type":"object"}""",
                (input, _, ct) => LlmToolAsync(agents, input, ct));
        }
        _tools = dict;
        _limits = (limits ?? new CodeModeLimits()).Validate();
        _hooks = hooks ?? new CodeModeHooks();
        _sessionId = sessionId;
        _fetch = fetch;
        _fullMode = fullMode;
        _buildFingerprint = CodeModeSnapshot.BuildFingerprint(buildFingerprint);
        var extList = (extensions ?? []).ToList();
        if (agents is not null && !extList.Contains("agents", StringComparer.Ordinal))
            extList.Add("agents");
        _extensions = extList.OrderBy(x => x, StringComparer.Ordinal).ToArray();
        _toolIndex = CodeModeToolRuntime.CreateIndex(
            _tools.Values.Where(t => !t.Path.StartsWith("__", StringComparison.Ordinal)));
    }

    public IReadOnlyDictionary<string, CodeModeToolSpec> Tools => _tools;
    public CodeModeLimits Limits => _limits;
    public string BuildFingerprint => _buildFingerprint;
    public IReadOnlyList<string> Extensions => _extensions;

    public CodeModeCatalog Catalog() => CodeModeCatalogBuilder.Build(
        _tools.Values.Where(t => !t.Path.StartsWith("__", StringComparison.Ordinal)));

    /// <summary>
    /// 静态准入检查（对齐上游 core/src/automation/code.ts 的 CodeMode.scanProgram 用法）：
    /// 扫描脚本中的静态 tools.&lt;path&gt;(...) 调用，拒绝动态下标/别名/import，并校验路径在本运行时已注册。
    /// </summary>
    public CodeModeScanResult Admit(string code)
    {
        var scanned = CodeModeScan.ScanTools(code);
        if (scanned is not CodeModeScanResult.Ok ok) return scanned;
        foreach (var path in ok.Tools)
        {
            var normalized = path.StartsWith("tools.", StringComparison.Ordinal) ? path["tools.".Length..] : path;
            if (!_tools.ContainsKey(normalized))
                return new CodeModeScanResult.Fail(new CodeModeDiagnostic(
                    CodeModeDiagnosticKind.InvalidToolInput, $"Unknown tool '{path}'."));
        }
        return ok;
    }

    public string RenderInstructions()
    {
        var text = CodeModeCatalogBuilder.RenderInstructions(Catalog(), _fullMode);
        if (_agents is null) return text;
        return text + "\n\n" + (_agents.LlmOnly
            ? CodeModeAgents.LlmOnlyGuide
            : CodeModeAgents.Guide);
    }

    /// <summary>创建一次可挂起的运行（未调用 RunAsync 前不执行任何代码）。</summary>
    public CodeModeProgram Program(string code, string? runId = null, CodeModeSuspendOptions? suspendOptions = null)
    {
        var id = runId ?? Guid.NewGuid().ToString("N");
        return new CodeModeProgram(id, (handle, ct) =>
            ExecuteCoreAsync(code, id, null, handle, ct));
    }

    /// <summary>
    /// 以已保存的快照构造恢复运行；校验构建指纹、扩展集合、durable 工具可用性与源码一致性。
    /// 不匹配时抛出 <see cref="CodeModeSuspendException"/>（SnapshotError）。
    /// </summary>
    public CodeModeProgram Resume(CodeModeSnapshot state, CodeModeSuspendOptions? suspendOptions = null)
    {
        ValidateSnapshot(state);
        return new CodeModeProgram(state.RunId, (handle, ct) =>
            ExecuteCoreAsync(state.Code, state.RunId, state, handle, ct));
    }

    private void ValidateSnapshot(CodeModeSnapshot state)
    {
        if (state.Version != _buildFingerprint)
            throw new CodeModeSuspendException(CodeModeSuspendErrorKind.VersionMismatch,
                $"Snapshot build '{state.Version}' does not match runtime '{_buildFingerprint}'.");
        var available = new HashSet<string>(_extensions, StringComparer.Ordinal);
        var missing = state.Extensions.Where(x => !available.Contains(x)).ToArray();
        if (missing.Length > 0)
            throw new CodeModeSuspendException(CodeModeSuspendErrorKind.ExtensionsMismatch,
                "Snapshot requires missing extensions: " + string.Join(", ", missing));
        if (string.IsNullOrWhiteSpace(state.Code) || state.Limits.TimeoutMs <= 0)
            throw new CodeModeSuspendException(CodeModeSuspendErrorKind.InvalidState, "Snapshot is incomplete.");
        foreach (var (key, _) in state.DurableStarted)
        {
            var name = state.Calls.FirstOrDefault(c => c.Key == key)?.Name;
            if (name is null || !_tools.TryGetValue(name, out var spec) ||
                spec.Durability != CodeModeToolDurability.Durable || spec.Durable is null)
                throw new CodeModeSuspendException(CodeModeSuspendErrorKind.ToolUnavailable,
                    $"Started durable call '{key}' cannot be resumed: tool '{name}' is missing or no longer durable.");
        }
    }

    /// <summary>执行一段脚本，返回结构化的 CodeMode.Result（一次性运行，不支持挂起）。</summary>
    public async Task<CodeModeResult> ExecuteAsync(
        string code,
        string? runId = null,
        CancellationToken cancellationToken = default)
    {
        var outcome = await Program(code, runId).RunAsync(cancellationToken).ConfigureAwait(false);
        return outcome.Result ?? Fail(new CodeModeDiagnostic(CodeModeDiagnosticKind.ExecutionFailure, "Execution did not produce a result"));
    }

    private async Task<CodeModeOutcome> ExecuteCoreAsync(
        string code, string? runId, CodeModeSnapshot? snapshot,
        CodeModeSuspendHandle handle, CancellationToken cancellationToken)
    {
        var isResume = snapshot is not null;
        var run = snapshot?.RunId ?? runId ?? Guid.NewGuid().ToString("N");
        var limits = (snapshot?.Limits ?? _limits).Validate();
        var logs = new List<string>(snapshot?.Logs ?? []);
        var warnings = new List<CodeModeDiagnostic>();
        var calls = new List<CodeModeToolCall>();
        var gate = new object();
        var truncated = false;
        CodeModeHostException? hostFailure = null;
        var sw = Stopwatch.StartNew();

        if (string.IsNullOrWhiteSpace(code))
            return CodeModeOutcome.FromResult(Fail(new CodeModeDiagnostic(CodeModeDiagnosticKind.ParseError, "Source is empty")));

        var wrapped = Wrap(code, out var syntaxError);
        if (wrapped is null)
            return CodeModeOutcome.FromResult(Fail(syntaxError!));

        // ---------- 恢复状态 ----------
        var admitted = new Dictionary<string, string>(StringComparer.Ordinal); // key -> tool path
        var perRun = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var c in snapshot?.Calls ?? [])
        {
            admitted[c.Key] = c.Name;
            var owner = RunOfKey(c.Key) ?? run;
            perRun[owner] = perRun.GetValueOrDefault(owner) + 1;
        }
        var before = new HashSet<string>(snapshot?.Before ?? [], StringComparer.Ordinal);
        var durableStarted = new Dictionary<string, JsonElement>(snapshot?.DurableStarted ?? new Dictionary<string, JsonElement>(), StringComparer.Ordinal);
        var durableCompleted = new Dictionary<string, JsonElement>(snapshot?.DurableCompleted ?? new Dictionary<string, JsonElement>(), StringComparer.Ordinal);
        var completedOutputs = new Dictionary<string, JsonElement>(snapshot?.CompletedOutputs ?? new Dictionary<string, JsonElement>(), StringComparer.Ordinal);
        var pendingIdempotent = new HashSet<string>(snapshot?.PendingIdempotent ?? [], StringComparer.Ordinal);
        // 恢复时从脚本开头重放，调用键必须从头确定性生成，才能命中已完成调用的缓存输出。
        var callSeq = 0;
        var activeTimeMs = snapshot?.ActiveTimeMs ?? 0;
        var resumeCount = (snapshot?.ResumeCount ?? 0) + (isResume ? 1 : 0);
        var agentRun = new CodeModeAgentRunState();
        var workers = new List<ICodeModeAgentWorker>();

        CodeModeSnapshot BuildSnapshot(int activeMs) => new(
            _buildFingerprint, run, code, _sessionId, _extensions, limits, activeMs,
            callSeq, resumeCount,
            admitted.Select(kv => new CodeModeAdmittedCall(kv.Value, kv.Key)).ToArray(),
            before.ToArray(), durableStarted, durableCompleted, completedOutputs,
            pendingIdempotent.ToArray(), logs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        var engine = new Engine(o =>
        {
            o.TimeoutInterval(TimeSpan.FromMilliseconds(limits.TimeoutMs));
            o.Interop.AllowGetType = false;
            o.Interop.AllowSystemReflection = false;
            o.Interop.AllowWrite = false;
        });

        string NextKey() => $"{run}:{++callSeq}";

        void CheckSuspend()
        {
            if (!handle.IsSuspending) return;
            // 在安全点预判快照大小：超限则让挂起失败、运行继续，不中断脚本。
            if (handle.Options?.MaxBytes is int maxBytes)
            {
                sw.Stop();
                var activeMs = activeTimeMs + (int)Math.Min(sw.ElapsedMilliseconds, int.MaxValue);
                if (BuildSnapshot(activeMs).ToBytes().Length > maxBytes)
                {
                    handle.ClearSuspendRequest();
                    handle.FailSuspend(new CodeModeSuspendException(CodeModeSuspendErrorKind.SnapshotTooLarge,
                        $"Suspended state exceeds maxBytes ({maxBytes})."));
                    sw.Start();
                    return;
                }
            }
            throw new CodeModeSuspendSignal();
        }

        void Admit(string path, string key, bool idempotent)
        {
            if (idempotent && admitted.ContainsKey(key)) return;
            var owner = RunOfKey(key) ?? run;
            if (limits.MaxToolCalls is int max && perRun.GetValueOrDefault(owner) >= max)
                throw new CodeModeHostException(CodeModeDiagnosticKind.ToolCallLimitExceeded,
                    $"Execution exceeded its tool-call limit of {max}.", path);
            admitted[key] = path;
            perRun[owner] = perRun.GetValueOrDefault(owner) + 1;
        }

        async Task BeforeOnce(string key, CodeModeToolCallContext ctx, CancellationToken ct)
        {
            if (_hooks.BeforeTool is null || before.Contains(key)) return;
            await _hooks.BeforeTool(ctx, ct).ConfigureAwait(false);
            lock (gate) before.Add(key);
        }

        async Task AfterTool(CodeModeToolCallContext ctx, CodeModeToolCall call, CancellationToken ct)
        {
            if (_hooks.AfterTool is null) return;
            try { await _hooks.AfterTool(ctx, call, ct).ConfigureAwait(false); }
            catch { /* after 钩子异常不覆盖主结果 */ }
        }

        JsonElement NormalizeData(object? value, string path, CodeModeDiagnosticKind kind)
        {
            var normalized = CodeModeData.Normalize(value, limits.MaxDepth, out var err);
            if (err is not null) throw new CodeModeHostException(kind, err, path);
            return JsonSerializer.SerializeToElement(normalized ?? new { });
        }

        object? FromJson(JsonElement json)
        {
            var data = CodeModeData.Normalize(json, limits.MaxDepth, out _);
            return data;
        }

        JsonElement DecodeArgs(object? rawArg, CodeModeToolSpec spec, string path)
        {
            var normalized = CodeModeData.Normalize(rawArg, limits.MaxDepth, out var normError);
            if (normError is not null)
                throw new CodeModeHostException(CodeModeDiagnosticKind.InvalidToolInput, normError, path);
            var json = JsonSerializer.SerializeToElement(normalized ?? new { });
            if (spec.Freeform && json.ValueKind == JsonValueKind.Object && json.EnumerateObject().Count() == 1)
            {
                var only = json.EnumerateObject().First();
                if (only.Value.ValueKind == JsonValueKind.String)
                    json = JsonSerializer.SerializeToElement(only.Value.GetString());
            }
            return json;
        }

        // 统一记录调用状态（避免异步任务与 JS 线程争用列表）
        void SetCall(CodeModeToolCall call)
        {
            lock (gate)
            {
                var idx = calls.FindIndex(c => c.Key == call.Key);
                if (idx >= 0) calls[idx] = call;
                else calls.Add(call);
            }
        }

        // durable 工具的 wait：start 返回后立即调用，恢复时也对全部 started 调用立即调用。
        async Task<object?> DurableWait(
            string key, string path, CodeModeToolSpec spec, JsonElement data,
            CodeModeToolCallContext ctx, CodeModeToolCall call, CancellationToken ct)
        {
            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct, handle.SuspendToken);
            try
            {
                var raw = await spec.Durable!.Wait(data, ctx, waitCts.Token).ConfigureAwait(false);
                var outJson = NormalizeData(raw, path, CodeModeDiagnosticKind.InvalidToolOutput);
                var outData = FromJson(outJson);
                lock (gate)
                {
                    durableCompleted[key] = outJson;
                    durableStarted.Remove(key);
                    pendingIdempotent.Remove(key);
                }
                var done = call with { Status = "completed", Output = outData };
                SetCall(done);
                await AfterTool(ctx, done, CancellationToken.None).ConfigureAwait(false);
                return outData;
            }
            catch (OperationCanceledException) when (handle.IsSuspending && !ct.IsCancellationRequested)
            {
                SetCall(call with { Status = "interrupted" });
                throw new CodeModeSuspendSignal();
            }
            catch (Exception) when (IsSuspendCancel(waitCts, ct, handle))
            {
                // 宿主工具可能把挂起中断的取消包装成自己的异常（如 WebFetchTool）。
                SetCall(call with { Status = "interrupted" });
                throw new CodeModeSuspendSignal();
            }
            catch (OperationCanceledException) when (!handle.IsSuspending)
            {
                // 真实取消：保留 durableStarted，由 ExecuteCoreAsync 的 finally 调用 cancel(data)。
                SetCall(call with { Status = "interrupted" });
                throw;
            }
            catch (Exception ex)
            {
                var kind = ex is CodeModeHostException h ? h.Kind : CodeModeDiagnosticKind.ToolFailure;
                var msg = ex is CodeModeHostException ? ex.Message : $"{ex.GetType().Name}: {ex.Message}";
                var failed = call with { Status = "error", Error = msg };
                SetCall(failed);
                lock (gate) durableStarted.Remove(key);
                await AfterTool(ctx, failed, CancellationToken.None).ConfigureAwait(false);
                var hostEx = new CodeModeHostException(kind, msg, path, FindAgentLimit(ex));
                if (kind is CodeModeDiagnosticKind.ToolCallLimitExceeded or CodeModeDiagnosticKind.InvalidToolInput)
                    hostFailure = hostEx;
                throw hostEx;
            }
        }

        async Task<object?> InvokeTool(string path, CodeModeToolSpec spec, object? rawArg)
        {
            CheckSuspend();
            var key = NextKey();

            // 恢复时已完成的调用（含 durable 已完成输出）直接回放缓存，避免重复执行宿主副作用。
            JsonElement cachedJson;
            lock (gate)
            {
                completedOutputs.TryGetValue(key, out cachedJson);
                if (cachedJson.ValueKind == JsonValueKind.Undefined)
                    durableCompleted.TryGetValue(key, out cachedJson);
            }
            if (cachedJson.ValueKind != JsonValueKind.Undefined)
            {
                var replayCall = new CodeModeToolCall(key, path, FromJson(cachedJson), "completed", FromJson(cachedJson));
                SetCall(replayCall);
                return replayCall.Output;
            }

            var inputJson = DecodeArgs(rawArg, spec, path);
            var idempotent = spec.Durability == CodeModeToolDurability.Idempotent;
            var durable = spec.Durability == CodeModeToolDurability.Durable && spec.Durable is not null;
            bool again;
            lock (gate) again = idempotent && admitted.ContainsKey(key);
            var ctx = new CodeModeToolCallContext(key, path, FromJson(inputJson), again, idempotent, () => handle.IsSuspending);
            var call = new CodeModeToolCall(key, path, ctx.Input, "running");

            // durable.start：不允许挂起；start 返回 JSON data 后即解除阻断，wait 可被挂起中断。
            if (durable)
            {
                var inputData = inputJson;
                JsonElement startData;
                handle.EnterBlocking(key);
                try
                {
                    Admit(path, key, false);
                    SetCall(call);
                    await BeforeOnce(key, ctx, cancellationToken).ConfigureAwait(false);
                    var raw = await spec.Durable!.Start(inputData, ctx, cancellationToken).ConfigureAwait(false);
                    startData = NormalizeData(raw, path, CodeModeDiagnosticKind.InvalidToolOutput);
                    lock (gate) durableStarted[key] = startData;
                }
                catch (CodeModeSuspendSignal) { throw; }
                catch (Exception ex)
                {
                    var kind = ex is CodeModeHostException h ? h.Kind : CodeModeDiagnosticKind.ToolFailure;
                    var msg = ex is CodeModeHostException ? ex.Message : $"{ex.GetType().Name}: {ex.Message}";
                    var failed = call with { Status = "error", Error = msg };
                    bool admittedCall;
                    lock (gate) admittedCall = admitted.ContainsKey(key);
                    if (admittedCall) SetCall(failed);
                    await AfterTool(ctx, failed, CancellationToken.None).ConfigureAwait(false);
                    var hostEx = new CodeModeHostException(kind, msg, path, FindAgentLimit(ex));
                    if (kind is CodeModeDiagnosticKind.ToolCallLimitExceeded or CodeModeDiagnosticKind.InvalidToolInput)
                        hostFailure = hostEx;
                    throw hostEx;
                }
                finally { handle.ExitBlocking(key); }
                // start 完成后解除阻断，wait 通过 SuspendToken 协作中断，挂起时保留 durableStarted。
                return await DurableWait(key, path, spec, startData, ctx, call, cancellationToken).ConfigureAwait(false);
            }

            if (idempotent)
            {
                Admit(path, key, true);
                SetCall(call);
                await BeforeOnce(key, ctx, cancellationToken).ConfigureAwait(false);
                using var callCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, handle.SuspendToken);
                try
                {
                    var raw = await spec.Execute(inputJson, key, callCts.Token).ConfigureAwait(false);
                    var outJson = NormalizeData(raw, path, CodeModeDiagnosticKind.InvalidToolOutput);
                    var outData = FromJson(outJson);
                    lock (gate)
                    {
                        completedOutputs[key] = outJson;
                        pendingIdempotent.Remove(key);
                    }
                    var done = call with { Status = "completed", Output = outData };
                    SetCall(done);
                    await AfterTool(ctx, done, CancellationToken.None).ConfigureAwait(false);
                    return outData;
                }
                catch (OperationCanceledException) when (handle.IsSuspending && !cancellationToken.IsCancellationRequested)
                {
                    // 挂起中断幂等调用：不触发 tool.after，保留在 pendingIdempotent 中待恢复重跑。
                    SetCall(call with { Status = "interrupted" });
                    lock (gate) pendingIdempotent.Add(key);
                    throw new CodeModeSuspendSignal();
                }
                catch (Exception) when (IsSuspendCancel(callCts, cancellationToken, handle))
                {
                    // 宿主工具可能把挂起中断的取消包装成自己的异常（如 WebFetchTool 抓取失败）。
                    SetCall(call with { Status = "interrupted" });
                    lock (gate) pendingIdempotent.Add(key);
                    throw new CodeModeSuspendSignal();
                }
                catch (Exception ex)
                {
                    var kind = ex is CodeModeHostException h ? h.Kind : CodeModeDiagnosticKind.ToolFailure;
                    var msg = ex is CodeModeHostException ? ex.Message : $"{ex.GetType().Name}: {ex.Message}";
                    var failed = call with { Status = "error", Error = msg };
                    bool admittedCall;
                    lock (gate) admittedCall = admitted.ContainsKey(key);
                    if (admittedCall) SetCall(failed);
                    await AfterTool(ctx, failed, CancellationToken.None).ConfigureAwait(false);
                    var hostEx = new CodeModeHostException(kind, msg, path, FindAgentLimit(ex));
                    if (kind is CodeModeDiagnosticKind.ToolCallLimitExceeded or CodeModeDiagnosticKind.InvalidToolInput)
                        hostFailure = hostEx;
                    throw hostEx;
                }
            }

            // plain 调用阻断挂起
            handle.EnterBlocking(key);
            try
            {
                Admit(path, key, false);
                SetCall(call);
                await BeforeOnce(key, ctx, cancellationToken).ConfigureAwait(false);
                var raw = await spec.Execute(inputJson, key, cancellationToken).ConfigureAwait(false);
                var outJson = NormalizeData(raw, path, CodeModeDiagnosticKind.InvalidToolOutput);
                var outData = FromJson(outJson);
                lock (gate) completedOutputs[key] = outJson;
                var done = call with { Status = "completed", Output = outData };
                SetCall(done);
                await AfterTool(ctx, done, CancellationToken.None).ConfigureAwait(false);
                return outData;
            }
            catch (Exception ex)
            {
                var kind = ex is CodeModeHostException h ? h.Kind : CodeModeDiagnosticKind.ToolFailure;
                var msg = ex is CodeModeHostException ? ex.Message : $"{ex.GetType().Name}: {ex.Message}";
                var failed = call with { Status = "error", Error = msg };
                bool admittedCall;
                lock (gate) admittedCall = admitted.ContainsKey(key);
                if (admittedCall) SetCall(failed);
                await AfterTool(ctx, failed, CancellationToken.None).ConfigureAwait(false);
                var hostEx = new CodeModeHostException(kind, msg, path, FindAgentLimit(ex));
                if (kind is CodeModeDiagnosticKind.ToolCallLimitExceeded or CodeModeDiagnosticKind.InvalidToolInput)
                    hostFailure = hostEx;
                throw hostEx;
            }
            finally { handle.ExitBlocking(key); }
        }

        object? Search(object? arg)
        {
            CheckSuspend();
            var key = NextKey();
            Admit("search", key, false);
            var normalized = CodeModeData.Normalize(arg, limits.MaxDepth, out _);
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
            // 字段加权 BM25 检索（对齐上游 tool-runtime.ts makeSearchTool），同时保留 total/results 兼容字段。
            var bm = CodeModeToolRuntime.Search(_toolIndex, query, ns, offset, limit);
            var results = bm.Items.Select(r => new Dictionary<string, object?>
            {
                ["path"] = r.Path.StartsWith("tools.", StringComparison.Ordinal) ? r.Path["tools.".Length..] : r.Path,
                ["type"] = "tool",
                ["text"] = r.Description,
                ["signature"] = r.Signature,
            }).ToArray();
            var items = bm.Items.Select(r => new Dictionary<string, object?>
            {
                ["path"] = r.Path,
                ["description"] = r.Description,
                ["signature"] = r.Signature,
            }).ToArray();
            var total = bm.Items.Count + bm.Remaining;
            SetCall(new CodeModeToolCall(key, "search", new Dictionary<string, object?>
            {
                ["query"] = query, ["namespace"] = ns, ["offset"] = offset, ["limit"] = limit,
            }, "completed", new Dictionary<string, object?>
            {
                ["total"] = total,
                ["results"] = results,
            }));
            return new Dictionary<string, object?>
            {
                ["total"] = total,
                ["offset"] = offset,
                ["limit"] = limit,
                ["results"] = results,
                ["items"] = items,
                ["remaining"] = bm.Remaining,
                ["next"] = bm.NextOffset is { } no ? new Dictionary<string, object?> { ["offset"] = (object)no } : null,
            };
        }

        void Log(string level, object? arg)
        {
            var text = arg is null ? "null" : arg is string s ? s : JsonSerializer.Serialize(CodeModeData.Normalize(arg, limits.MaxDepth, out _));
            var line = $"[{level}] {text}";
            if (limits.MaxOutputBytes is int max)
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
                CheckSuspend();
                var fkey = NextKey();
                handle.EnterBlocking(fkey);
                try
                {
                    var normalized = CodeModeData.Normalize(arg, limits.MaxDepth, out _);
                    var url = normalized is string s ? s : normalized is IDictionary<string, object?> m && m.TryGetValue("url", out var u) ? u?.ToString() : null;
                    if (string.IsNullOrWhiteSpace(url))
                        throw new CodeModeHostException(CodeModeDiagnosticKind.InvalidToolInput, "fetch requires a url", "fetch");
                    return await _fetch(url!, cancellationToken).ConfigureAwait(false);
                }
                finally { handle.ExitBlocking(fkey); }
            }));
        }

        if (_agents is not null)
        {
            // agent(prompt, options?) -> durable 工具 __agent；llm(prompt, options?) -> 幂等工具 __llm。
            engine.SetValue("__agentInvoke", (Func<object?, object?, Task<object?>>)(async (prompt, options) =>
            {
                var stopped = agentRun.StoppedError("agent");
                if (stopped is not null) throw new CodeModeHostException(CodeModeDiagnosticKind.ToolFailure, stopped, "agent");
                var args = new Dictionary<string, object?> { ["prompt"] = prompt, ["options"] = options };
                try { return await InvokeTool("__agent", _tools["__agent"], args).ConfigureAwait(false); }
                catch (CodeModeHostException ex) when (ex.Limit)
                {
                    agentRun.RecordLimit(ex.Message);
                    throw;
                }
            }));
            engine.SetValue("__llmInvoke", (Func<object?, object?, Task<object?>>)(async (prompt, options) =>
            {
                var stopped = agentRun.StoppedError("llm");
                if (stopped is not null) throw new CodeModeHostException(CodeModeDiagnosticKind.ToolFailure, stopped, "llm");
                var args = new Dictionary<string, object?> { ["prompt"] = prompt, ["options"] = options };
                try { return await InvokeTool("__llm", _tools["__llm"], args).ConfigureAwait(false); }
                catch (CodeModeHostException ex) when (ex.Limit)
                {
                    agentRun.RecordLimit(ex.Message);
                    throw;
                }
            }));
            engine.SetValue("__agentStartInvoke", (Func<object?, Task<object?>>)(async options =>
            {
                var stopped = agentRun.StoppedError("agent");
                if (stopped is not null) throw new CodeModeHostException(CodeModeDiagnosticKind.ToolFailure, stopped, "agent.start");
                var parsed = CodeModeAgents.ParseOptions(options, StartOptionKeys, "agent.start");
                if (!parsed.Ok) throw new CodeModeHostException(CodeModeDiagnosticKind.InvalidToolInput, parsed.Error!, "agent.start");
                CheckSuspend();
                var key = NextKey();
                handle.EnterBlocking(key);
                try
                {
                    Admit("agent.start", key, false);
                    var call = new CodeModeToolCall(key, "agent.start", CodeModeData.Normalize(options, limits.MaxDepth, out _), "running");
                    SetCall(call);
                    var ctx = new CodeModeToolCallContext(key, "agent.start", call.Input, false, false, () => handle.IsSuspending);
                    await BeforeOnce(key, ctx, cancellationToken).ConfigureAwait(false);
                    var worker = await _agents.StartWorkerAsync(
                        CodeModeAgents.OptString(parsed.Options, "agent"),
                        CodeModeAgents.OptString(parsed.Options, "model"),
                        CodeModeAgents.OptString(parsed.Options, "label"),
                        _sessionId ?? "", cancellationToken).ConfigureAwait(false);
                    lock (gate) workers.Add(worker);
                    var done = call with { Status = "completed", Output = worker.Id };
                    SetCall(done);
                    await AfterTool(ctx, done, CancellationToken.None).ConfigureAwait(false);
                    return worker;
                }
                catch (CodeModeAgentException ex)
                {
                    if (ex.Limit) agentRun.RecordLimit(ex.Message);
                    throw new CodeModeHostException(CodeModeDiagnosticKind.ToolFailure, ex.Message, "agent.start");
                }
                finally { handle.ExitBlocking(key); }
            }));

            // 把 CLR worker 句柄包装成 JS 对象：{ id, ask, jobs, stop, close }。
            engine.SetValue("__workerHandle", (Func<object?, object?>)(raw =>
            {
                var worker = (ICodeModeAgentWorker)raw!;
                return new Dictionary<string, object?>
                {
                    ["id"] = worker.Id,
                    ["ask"] = (Func<object?, object?, Task<object?>>)(async (message, options) =>
                    {
                        var stopped = agentRun.StoppedError("worker.ask");
                        if (stopped is not null) throw new CodeModeHostException(CodeModeDiagnosticKind.ToolFailure, stopped, "worker.ask");
                        var parsedPrompt = CodeModeAgents.ParsePrompt(message, "handle.ask");
                        if (!parsedPrompt.Ok) throw new CodeModeHostException(CodeModeDiagnosticKind.InvalidToolInput, parsedPrompt.Error!, "handle.ask");
                        var parsed = CodeModeAgents.ParseOptions(options, AskOptionKeys, "handle.ask");
                        if (!parsed.Ok) throw new CodeModeHostException(CodeModeDiagnosticKind.InvalidToolInput, parsed.Error!, "handle.ask");
                        var output = CodeModeAgents.ParseOutput(OptObj(parsed.Options, "schema"), "handle.ask");
                        if (!output.Ok) throw new CodeModeHostException(CodeModeDiagnosticKind.InvalidToolInput, output.Error!, "handle.ask");
                        CheckSuspend();
                        var key = NextKey();
                        handle.EnterBlocking(key);
                        try
                        {
                            Admit("worker.ask", key, false);
                            var call = new CodeModeToolCall(key, "worker.ask", parsedPrompt.Prompt, "running");
                            SetCall(call);
                            var ctx = new CodeModeToolCallContext(key, "worker.ask", call.Input, false, false, () => handle.IsSuspending);
                            await BeforeOnce(key, ctx, cancellationToken).ConfigureAwait(false);
                            var value = await agentRun.GateAsync("agent", CodeModeAgents.OptRetries(parsed.Options),
                                () => worker.AskAsync(parsedPrompt.Prompt!, output.Output?.Json,
                                    output.Output?.Wrapped ?? false, CodeModeAgents.OptRetries(parsed.Options), cancellationToken))
                                .ConfigureAwait(false);
                            var outJson = NormalizeData(value, "worker.ask", CodeModeDiagnosticKind.InvalidToolOutput);
                            var outData = FromJson(outJson);
                            var done = call with { Status = "completed", Output = outData };
                            SetCall(done);
                            await AfterTool(ctx, done, CancellationToken.None).ConfigureAwait(false);
                            return outData;
                        }
                        catch (CodeModeAgentException ex)
                        {
                            if (ex.Limit) agentRun.RecordLimit(ex.Message);
                            throw new CodeModeHostException(CodeModeDiagnosticKind.ToolFailure, ex.Message, "worker.ask");
                        }
                        finally { handle.ExitBlocking(key); }
                    }),
                    ["jobs"] = (Func<Task<object?>>)(async () =>
                    {
                        CheckSuspend();
                        var key = NextKey();
                        handle.EnterBlocking(key);
                        try
                        {
                            var jobs = await worker.JobsAsync(cancellationToken).ConfigureAwait(false);
                            var list = jobs.Select(j => (object?)new Dictionary<string, object?>
                            {
                                ["id"] = j.Id,
                                ["kind"] = j.Kind,
                                ["title"] = j.Title,
                                ["command"] = j.Command,
                                ["status"] = j.Status,
                                ["startedAt"] = j.StartedAt,
                            }).ToList();
                            return NormalizeData(list, "worker.jobs", CodeModeDiagnosticKind.InvalidToolOutput) is JsonElement je
                                ? (FromJson(je) as List<object?>)?.ToArray() : null;
                        }
                        finally { handle.ExitBlocking(key); }
                    }),
                    ["stop"] = (Func<Task<object?>>)(async () =>
                    {
                        CheckSuspend();
                        var key = NextKey();
                        handle.EnterBlocking(key);
                        try { await worker.StopAsync(cancellationToken).ConfigureAwait(false); return null; }
                        finally { handle.ExitBlocking(key); }
                    }),
                    ["close"] = (Func<Task<object?>>)(async () =>
                    {
                        CheckSuspend();
                        var key = NextKey();
                        handle.EnterBlocking(key);
                        try { await worker.CloseAsync(cancellationToken).ConfigureAwait(false); return null; }
                        finally { handle.ExitBlocking(key); }
                    }),
                };
            }));
            engine.Execute("""
                var agent = function(prompt, options) { return __agentInvoke(prompt, options); };
                agent.start = function(options) { return __agentStartInvoke(options).then(function(w) { return __workerHandle(w); }); };
                var llm = function(prompt, options) { return __llmInvoke(prompt, options); };
                """);
        }

        // 恢复时立即对所有 started 的 durable 调用重连 wait(data)，与 JS 是否 await 无关。
        if (isResume && durableStarted.Count > 0)
        {
            foreach (var (key, data) in durableStarted.ToArray())
            {
                var name = admitted.GetValueOrDefault(key);
                if (name is null || !_tools.TryGetValue(name, out var spec) || spec.Durable is null) continue;
                var ctx = new CodeModeToolCallContext(key, name, null, Again: true, Idempotent: false, () => handle.IsSuspending);
                var call = new CodeModeToolCall(key, name, null, "running");
                SetCall(call);
                await DurableWait(key, name, spec, data, ctx, call, cancellationToken).ConfigureAwait(false);
            }
        }

        CodeModeResult? finalResult = null;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromMilliseconds(limits.TimeoutMs));
            var jsValue = await engine.EvaluateAsync(wrapped, "codemode", cts.Token).ConfigureAwait(false);
            var value = ToData(jsValue, limits.MaxDepth, out var convErr);
            if (convErr is not null)
                finalResult = Fail(new CodeModeDiagnostic(CodeModeDiagnosticKind.InvalidDataValue, convErr), calls, logs, warnings, truncated);
            else
            {
                if (limits.MaxOutputBytes is int maxBytes)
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
                finalResult = new CodeModeResult(true, value, warnings, logs, truncated, calls);
            }
        }
        catch (Exception ex) when (IsSuspendSignal(ex))
        {
            sw.Stop();
            activeTimeMs += (int)Math.Min(sw.ElapsedMilliseconds, int.MaxValue);
            sw.Reset(); // finally 不再重复累计本次挂起前的活跃时间
            var state = BuildSnapshot(activeTimeMs);
            handle.TrySuspend(state);
            return CodeModeOutcome.FromSuspended(state);
        }
        catch (Exception ex)
        {
            finalResult = new CodeModeResult(false, null, warnings, logs, truncated, calls, Classify(ex, hostFailure));
        }
        finally
        {
            sw.Stop();
            activeTimeMs += (int)Math.Min(sw.ElapsedMilliseconds, int.MaxValue);
            // 真实中断/结束才调用 durable.cancel(data)，挂起绝不调用。
            if (!handle.IsSuspending && durableStarted.Count > 0)
                await CancelStartedDurable(durableStarted, admitted, _tools, cancellationToken).ConfigureAwait(false);
            // 脚本结束时自动关闭它启动的所有 worker（含 throw / 中断），取消后台 job 与子会话。
            foreach (var worker in workers)
            {
                try { await worker.CloseAsync(CancellationToken.None).ConfigureAwait(false); }
                catch { /* 关闭失败不覆盖主结果 */ }
            }
        }

        handle.Finish(finalResult!);
        return CodeModeOutcome.FromResult(finalResult!);
    }

    // ---------- Code Mode agents 全局扩展（agent / agent.start / llm） ----------

    private static readonly string[] AgentOptionKeys = ["agent", "model", "label", "schema", "retries"];
    private static readonly string[] StartOptionKeys = ["agent", "model", "label"];
    private static readonly string[] LlmOptionKeys = ["model", "system", "label", "schema", "retries"];
    private static readonly string[] AskOptionKeys = ["schema", "retries"];

    private static async Task<object?> AgentStartAsync(
        ICodeModeAgentsImplementation agents, JsonElement input,
        CodeModeToolCallContext ctx, CancellationToken ct)
    {
        var parsed = ParseAgentInput(input, "agent");
        try { return await agents.AgentStartAsync(parsed, ctx.Path, null, ct).ConfigureAwait(false); }
        catch (CodeModeAgentException ex)
        {
            throw new CodeModeHostException(CodeModeDiagnosticKind.ToolFailure, ex.Message, "__agent", ex.Limit);
        }
    }

    private static async Task<object?> AgentWaitAsync(
        ICodeModeAgentsImplementation agents, JsonElement data,
        CodeModeToolCallContext ctx, CancellationToken ct)
    {
        // start 返回的 data 持久化了完整输入，恢复时无需依赖进程内调用参数。
        var parsed = ParseAgentData(data);
        try { return await agents.AgentWaitAsync(data, parsed, ct).ConfigureAwait(false); }
        catch (CodeModeAgentException ex)
        {
            throw new CodeModeHostException(CodeModeDiagnosticKind.ToolFailure, ex.Message, "__agent", ex.Limit);
        }
    }

    private static bool FindAgentLimit(Exception ex)
    {
        for (var cur = ex; cur is not null; cur = cur.InnerException)
        {
            if (cur is CodeModeAgentException a && a.Limit) return true;
            if (cur is CodeModeHostException h && h.Limit) return true;
        }
        return false;
    }

    private static CodeModeAgentStartInput ParseAgentData(JsonElement data)
    {
        string? Str(string k) => data.ValueKind == JsonValueKind.Object &&
                                 data.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        var schema = data.ValueKind == JsonValueKind.Object &&
                     data.TryGetProperty("schema", out var sc) && sc.ValueKind == JsonValueKind.Object ? sc.Clone() : (JsonElement?)null;
        var wrapped = data.ValueKind == JsonValueKind.Object &&
                      data.TryGetProperty("wrapped", out var wr) && wr.ValueKind == JsonValueKind.True;
        var retries = data.ValueKind == JsonValueKind.Object &&
                      data.TryGetProperty("retries", out var r) && r.ValueKind == JsonValueKind.Number && r.TryGetInt32(out var ri) ? ri : 0;
        return new CodeModeAgentStartInput(Str("prompt") ?? "", Str("agent"), Str("model"), Str("label"),
            schema, wrapped, retries);
    }

    private static async Task<object?> LlmToolAsync(
        ICodeModeAgentsImplementation agents, JsonElement input, CancellationToken ct)
    {
        var p = CodeModeAgents.ParsePrompt(GetArg(input, "prompt"), "llm");
        if (!p.Ok) throw new CodeModeHostException(CodeModeDiagnosticKind.InvalidToolInput, p.Error!, "__llm");
        var optsRaw = input.ValueKind == JsonValueKind.Object && input.TryGetProperty("options", out var o)
            ? (object?)CodeModeData.Normalize(o, 32, out _)
            : null;
        var parsed = CodeModeAgents.ParseOptions(optsRaw, LlmOptionKeys, "llm");
        if (!parsed.Ok) throw new CodeModeHostException(CodeModeDiagnosticKind.InvalidToolInput, parsed.Error!, "__llm");
        var output = CodeModeAgents.ParseOutput(OptObj(parsed.Options, "schema"), "llm");
        if (!output.Ok) throw new CodeModeHostException(CodeModeDiagnosticKind.InvalidToolInput, output.Error!, "__llm");
        try
        {
            return await agents.LlmAsync(
                p.Prompt!, CodeModeAgents.OptString(parsed.Options, "system"),
                CodeModeAgents.OptString(parsed.Options, "model"),
                CodeModeAgents.OptString(parsed.Options, "label"),
                output.Output?.Json, output.Output?.Wrapped ?? false,
                CodeModeAgents.OptRetries(parsed.Options), "", ct).ConfigureAwait(false);
        }
        catch (CodeModeAgentException ex)
        {
            throw new CodeModeHostException(CodeModeDiagnosticKind.ToolFailure, ex.Message, "__llm", ex.Limit);
        }
    }

    private static CodeModeAgentStartInput ParseAgentInput(JsonElement input, string name)
    {
        var prompt = CodeModeAgents.ParsePrompt(GetArg(input, "prompt"), name);
        if (!prompt.Ok) throw new CodeModeHostException(CodeModeDiagnosticKind.InvalidToolInput, prompt.Error!, "__agent");
        var optsRaw = input.ValueKind == JsonValueKind.Object && input.TryGetProperty("options", out var o)
            ? (object?)CodeModeData.Normalize(o, 32, out _)
            : null;
        var opts = CodeModeAgents.ParseOptions(optsRaw, AgentOptionKeys, name);
        if (!opts.Ok) throw new CodeModeHostException(CodeModeDiagnosticKind.InvalidToolInput, opts.Error!, "__agent");
        var output = CodeModeAgents.ParseOutput(OptObj(opts.Options, "schema"), name);
        if (!output.Ok) throw new CodeModeHostException(CodeModeDiagnosticKind.InvalidToolInput, output.Error!, "__agent");
        return new CodeModeAgentStartInput(
            prompt.Prompt!,
            CodeModeAgents.OptString(opts.Options, "agent"),
            CodeModeAgents.OptString(opts.Options, "model"),
            CodeModeAgents.OptString(opts.Options, "label"),
            output.Output?.Json,
            output.Output?.Wrapped ?? false,
            CodeModeAgents.OptRetries(opts.Options));
    }

    private static object? GetArg(JsonElement input, string key) =>
        input.ValueKind == JsonValueKind.Object && input.TryGetProperty(key, out var v)
            ? CodeModeData.Normalize(v, 32, out _)
            : null;

    private static JsonElement? OptObj(IDictionary<string, object?>? opts, string key) =>
        opts is not null && opts.TryGetValue(key, out var v) && v is not null
            ? JsonSerializer.SerializeToElement(v)
            : null;

    private static async Task CancelStartedDurable(
        IReadOnlyDictionary<string, JsonElement> started,
        IReadOnlyDictionary<string, string> admitted,
        IReadOnlyDictionary<string, CodeModeToolSpec> tools,
        CancellationToken ct)
    {
        foreach (var (key, data) in started)
        {
            var name = admitted.GetValueOrDefault(key);
            if (name is null || !tools.TryGetValue(name, out var spec) || spec.Durable?.Cancel is null) continue;
            try { await spec.Durable.Cancel(data, ct).ConfigureAwait(false); }
            catch { /* cancel 失败不覆盖主结果 */ }
        }
    }

    private static string? RunOfKey(string key)
    {
        var idx = key.LastIndexOf(':');
        return idx >= 0 ? key[..idx] : null;
    }

    /// <summary>
    /// Jint 会把宿主委托/异步 Promise 抛出的挂起信号包装成 JavaScriptException（甚至序列化进消息文本），
    /// 需沿内链并检查消息文本识别。
    /// </summary>
    private static bool IsSuspendSignal(Exception ex)
    {
        for (var cur = ex; cur is not null; cur = cur.InnerException)
        {
            if (cur is CodeModeSuspendSignal) return true;
            if (cur.Message.Contains(nameof(CodeModeSuspendSignal), StringComparison.Ordinal)) return true;
        }
        return false;
    }

    /// <summary>
    /// 判断宿主工具抛出的异常是否源于挂起中断：链接令牌因 SuspendToken 取消，而外层运行令牌未取消。
    /// 用于识别把 OperationCanceledException 包装成自身异常的宿主工具（如 WebFetchTool）。
    /// </summary>
    private static bool IsSuspendCancel(
        CancellationTokenSource linked, CancellationToken outer, CodeModeSuspendHandle handle) =>
        handle.IsSuspending && !outer.IsCancellationRequested && linked.IsCancellationRequested;

    private static CodeModeResult Fail(CodeModeDiagnostic diag) => new(false, Error: diag, ToolCalls: []);

    private static CodeModeResult Fail(
        CodeModeDiagnostic diag,
        IReadOnlyList<CodeModeToolCall> calls,
        IReadOnlyList<string> logs,
        IReadOnlyList<CodeModeDiagnostic> warnings,
        bool truncated) => new(false, null, warnings, logs, truncated, calls, diag);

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
            if (path.StartsWith("__", StringComparison.Ordinal)) continue;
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
            // Jint 把 CLR 集合（List / 数组）包装成 ObjectWrapper，IsArray() 为 false，按数组展开。
            if (obj is Jint.Runtime.Interop.ObjectWrapper wrapper &&
                wrapper.Target is System.Collections.IEnumerable seq && wrapper.Target is not string &&
                wrapper.Target is not System.Collections.IDictionary)
            {
                var arr = new List<object?>();
                foreach (var item in seq)
                {
                    arr.Add(ToData(JsValue.FromObject(wrapper.Engine, item), depth - 1, out var e));
                    if (e is not null) { error = e; return null; }
                }
                return arr;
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
