using System.Text.Json;
using OpenCodeNet.Core.Chat;
using OpenCodeNet.Core.Media;
using OpenCodeNet.Core.Tools;

namespace OpenCodeNet.Core.Codemode;

/// <summary>子代理一轮对话记录（轻量 transcript，供多轮 worker、schema 提醒与恢复读取）。</summary>
public sealed record CodeModeAgentTurn(
    string Role,
    string? Text = null,
    JsonElement? StructuredOutput = null,
    string? ErrorType = null);

public sealed class CodeModeAgentTranscript(
    string sessionId,
    string parentId,
    string agent,
    string? model,
    CodeModeAgents.SessionMarker marker,
    List<CodeModeAgentTurn> turns,
    bool closed = false)
{
    public string SessionId { get; } = sessionId;
    public string ParentId { get; } = parentId;
    public string Agent { get; } = agent;
    public string? Model { get; } = model;
    public CodeModeAgents.SessionMarker Marker { get; set; } = marker;
    public List<CodeModeAgentTurn> Turns { get; } = turns;
    public bool Closed { get; set; } = closed;

    public string? LastAssistantText => Turns.LastOrDefault(t => t.Role == "assistant")?.Text;
    public int TaskPromptCount(string task) => Turns.Count(t => t.Role == "user" && t.Text == task);
    public CodeModeAgentTurn? LastAssistantAfter(int index) =>
        Turns.Skip(index + 1).LastOrDefault(t => t.Role == "assistant");
    public int LastAssistantIndex() => Turns.FindLastIndex(t => t.Role == "assistant");
}

/// <summary>transcript 与标记的本地持久化（对齐 upstream 把 codemodeAgent 标记写进子会话 metadata）。</summary>
public sealed class CodeModeAgentTranscriptStore
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, object> FileLocks =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly string _dir;
    public CodeModeAgentTranscriptStore(string workspace)
    {
        _dir = Path.Combine(workspace, ".opencode-net", "codemode-agents");
        Directory.CreateDirectory(_dir);
    }

    private string PathOf(string id) => Path.Combine(_dir, id + ".json");
    private static object LockFor(string path) => FileLocks.GetOrAdd(Path.GetFullPath(path), _ => new object());

    private static string? ReadTextSafe(string path)
    {
        for (var i = 0; i < 10; i++)
        {
            try { return File.ReadAllText(path); }
            catch (IOException) { Thread.Sleep(5); }
        }
        return null;
    }

    private static void WriteTextSafe(string path, string content)
    {
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            for (var i = 0; i < 10; i++)
            {
                try
                {
                    File.WriteAllText(tmp, content);
                    File.Move(tmp, path, overwrite: true);
                    return;
                }
                catch (IOException)
                {
                    Thread.Sleep(5);
                    try { File.Delete(tmp); } catch { }
                }
            }
            File.WriteAllText(path, content);
        }
        finally
        {
            try { File.Delete(tmp); } catch { }
        }
    }

    public CodeModeAgentTranscript? Load(string sessionId)
    {
        var path = PathOf(sessionId);
        lock (LockFor(path))
        {
            if (!File.Exists(path)) return null;
            var text = ReadTextSafe(path);
            if (text is null) return null;
            try
            {
            using var doc = JsonDocument.Parse(text);
            var r = doc.RootElement;
            string Str(string k) => r.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
            string? OptStr(string k) => r.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            var markerEl = r.TryGetProperty("marker", out var m) ? m : default;
            var marker = new CodeModeAgents.SessionMarker(
                Str("sessionId"),
                markerEl.ValueKind == JsonValueKind.Object &&
                markerEl.TryGetProperty("structured", out var s) && s.ValueKind == JsonValueKind.True,
                markerEl.ValueKind == JsonValueKind.Object && markerEl.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null,
                markerEl.ValueKind == JsonValueKind.Object && markerEl.TryGetProperty("runID", out var rid) && rid.ValueKind == JsonValueKind.String ? rid.GetString() : null,
                markerEl.ValueKind == JsonValueKind.Object && markerEl.TryGetProperty("schema", out var sc) && sc.ValueKind == JsonValueKind.Object ? sc.Clone() : null,
                markerEl.ValueKind == JsonValueKind.Object && markerEl.TryGetProperty("wrapped", out var wr) && wr.ValueKind == JsonValueKind.True,
                markerEl.ValueKind == JsonValueKind.Object && markerEl.TryGetProperty("closed", out var cl) && cl.ValueKind == JsonValueKind.True);
            var turns = new List<CodeModeAgentTurn>();
            if (r.TryGetProperty("turns", out var ts) && ts.ValueKind == JsonValueKind.Array)
                foreach (var t in ts.EnumerateArray())
                {
                    if (t.ValueKind != JsonValueKind.Object) continue;
                    turns.Add(new CodeModeAgentTurn(
                        t.TryGetProperty("role", out var ro) && ro.ValueKind == JsonValueKind.String ? ro.GetString()! : "user",
                        t.TryGetProperty("text", out var tx) && tx.ValueKind == JsonValueKind.String ? tx.GetString() : null,
                        t.TryGetProperty("structuredOutput", out var so) && so.ValueKind != JsonValueKind.Undefined ? so.Clone() : null,
                        t.TryGetProperty("errorType", out var et) && et.ValueKind == JsonValueKind.String ? et.GetString() : null));
                }
            return new CodeModeAgentTranscript(Str("sessionId"), Str("parentId"), Str("agent"), OptStr("model"),
                marker, turns, r.TryGetProperty("closed", out var c) && c.ValueKind == JsonValueKind.True);
        }
            catch (JsonException) { return null; }
        }
    }

    public void Save(CodeModeAgentTranscript transcript)
    {
        var path = PathOf(transcript.SessionId);
        var marker = new Dictionary<string, object?>
        {
            ["childID"] = transcript.SessionId,
            ["structured"] = transcript.Marker.Structured,
        };
        if (transcript.Marker.Kind is not null) marker["kind"] = transcript.Marker.Kind;
        if (transcript.Marker.RunId is not null) marker["runID"] = transcript.Marker.RunId;
        if (transcript.Marker.Schema is not null) marker["schema"] = transcript.Marker.Schema.Value;
        if (transcript.Marker.Wrapped) marker["wrapped"] = true;
        if (transcript.Marker.Closed) marker["closed"] = true;
        var json = JsonSerializer.Serialize(new
        {
            sessionId = transcript.SessionId,
            parentId = transcript.ParentId,
            agent = transcript.Agent,
            model = transcript.Model,
            closed = transcript.Closed,
            marker,
            turns = transcript.Turns.Select(t => new
            {
                role = t.Role,
                text = t.Text,
                structuredOutput = t.StructuredOutput is { ValueKind: not JsonValueKind.Undefined } ? t.StructuredOutput : null,
                errorType = t.ErrorType,
            }),
        });
        lock (LockFor(path)) WriteTextSafe(path, json);
    }
}

/// <summary>带 schema 的 Code Mode 子代理专用结构化输出工具；仅允许直接调用，不得在 execute 内调用。</summary>
public sealed class StructuredOutputTool : IAgentTool
{
    private readonly CodeModeAgentTranscriptStore? _fixedStore;
    private readonly Dictionary<string, CodeModeAgentTranscriptStore> _stores = new(StringComparer.Ordinal);

    public StructuredOutputTool(CodeModeAgentTranscriptStore? store = null) => _fixedStore = store;

    private CodeModeAgentTranscriptStore StoreFor(ToolContext context)
    {
        if (_fixedStore is not null) return _fixedStore;
        lock (_stores)
        {
            if (!_stores.TryGetValue(context.WorkspaceRoot, out var store))
                _stores[context.WorkspaceRoot] = store = new CodeModeAgentTranscriptStore(context.WorkspaceRoot);
            return store;
        }
    }

    public string Name => CodeModeAgents.OutputTool;
    public bool IsReadOnly => false;
    public string Description =>
        "Return your final result to the script that started you. Call it once when your work is done; your turn ends immediately once the result is accepted.";
    public string ParametersJsonSchema => """{"type":"object"}""";

    public Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken)
    {
        var store = StoreFor(context);
        var transcript = store.Load(context.SessionId);
        var marker = transcript?.Marker ?? (context.Metadata is not null
            ? CodeModeAgents.ReadMarker(context.SessionId, context.Metadata)
            : null);
        if (marker is null || marker.Structured || marker.Closed || marker.Schema is null)
            return Task.FromResult(new ToolResult(
                $"{Name} only works in an agent started by a Code Mode script with a schema.", IsError: true));
        var compiled = CodeModeAgents.Compile(marker.Schema.Value, marker.Wrapped);
        if (!compiled.Ok)
            return Task.FromResult(new ToolResult($"Invalid stored output schema: {compiled.Error}", IsError: true));
        var checkedValue = CodeModeAgents.Check(compiled.Output!, CodeModeData.Normalize(args, 32, out _));
        if (!checkedValue.Ok)
            return Task.FromResult(new ToolResult(
                $"The result does not match the required schema:\n{checkedValue.Error}\n\nCall {Name} again with a corrected result.",
                IsError: true));
        if (transcript is not null)
        {
            transcript.Turns.Add(new CodeModeAgentTurn("assistant", null, args.Clone()));
            store.Save(transcript);
        }
        return Task.FromResult(new ToolResult("Result recorded and returned to the script."));
    }
}

/// <summary>一次子代理模型调用请求与结果（可注入自定义执行器覆盖）。</summary>
public sealed record CodeModeAgentTurnRequest(
    string ChildSessionId,
    string ParentSessionId,
    string Agent,
    string? Model,
    string Prompt,
    IReadOnlyList<CodeModeAgentTurn> History,
    CodeModeAgents.CompiledOutput? Output,
    string? System = null);

public sealed record CodeModeAgentTurnResult(
    string? Text,
    JsonElement? StructuredOutput = null,
    bool Limit = false,
    string? ErrorType = null);

public interface ICodeModeAgentTurnRunner
{
    Task<CodeModeAgentTurnResult> RunAsync(CodeModeAgentTurnRequest request, CancellationToken ct);
}

/// <summary>默认模型调用器：用 IChatModel 执行无历史/带 transcript 历史的单轮调用，结构化输出通过 structured_output 工具契约。</summary>
public sealed class LocalCodeModeAgentTurnRunner(IChatModel model) : ICodeModeAgentTurnRunner
{
    public async Task<CodeModeAgentTurnResult> RunAsync(CodeModeAgentTurnRequest request, CancellationToken ct)
    {
        var messages = new List<ChatMessage>();
        if (request.System is not null) messages.Add(ChatMessage.System(request.System));
        foreach (var turn in request.History)
        {
            if (turn.Role == "user" && turn.Text is not null) messages.Add(ChatMessage.User(turn.Text));
            else if (turn.Role == "assistant")
            {
                if (turn.StructuredOutput is { ValueKind: not JsonValueKind.Undefined } so)
                    messages.Add(ChatMessage.Assistant(null, [new ToolCall
                    {
                        Id = "structured_output",
                        Name = CodeModeAgents.OutputTool,
                        ArgumentsJson = so.GetRawText(),
                    }]));
                else messages.Add(ChatMessage.Assistant(turn.Text));
            }
        }
        messages.Add(ChatMessage.User(request.Prompt));

        var tools = request.Output is null
            ? Array.Empty<ToolSpec>()
            : [new ToolSpec(CodeModeAgents.OutputTool,
                "Return your final result to the script that started you. Call it once when your work is done.",
                request.Output.Json.GetRawText())];

        try
        {
            var reply = await model.CompleteAsync(messages, tools, ct).ConfigureAwait(false);
            var call = reply.ToolCalls?.FirstOrDefault(c =>
                c.Name.Equals(CodeModeAgents.OutputTool, StringComparison.OrdinalIgnoreCase));
            if (call is not null)
            {
                using var doc = JsonDocument.Parse(call.ArgumentsJson);
                return new CodeModeAgentTurnResult(reply.Text, doc.RootElement.Clone());
            }
            return new CodeModeAgentTurnResult(reply.Text);
        }
        catch (ModelHttpException ex) when (ex.StatusCode is 429 or 402 or 403)
        {
            return new CodeModeAgentTurnResult(null, Limit: true, ErrorType: "rate-limit");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            var limit = CodeModeAgents.IsLimit(ex.Message) ||
                        ex.Message.Contains("rate limit", StringComparison.OrdinalIgnoreCase) ||
                        ex.Message.Contains("quota", StringComparison.OrdinalIgnoreCase);
            return new CodeModeAgentTurnResult(null, Limit: limit, ErrorType: limit ? "rate-limit" : "error");
        }
    }
}

/// <summary>
/// Code Mode agents 的本地默认宿主实现。对齐 origin/dev packages/core/src/tool/plugin/codemode-agents.ts：
/// 支持 durable agent()、可复用 worker（ask/jobs/stop/close）、无状态 llm()、
/// 深度/primary 校验、schema 校验与提醒、retries、limit 熔断。
/// </summary>
public sealed class LocalCodeModeAgentsHost : ICodeModeAgentsImplementation
{
    private readonly ISubagentHost _subagents;
    private readonly ICodeModeAgentTurnRunner _runner;
    private readonly CodeModeAgentTranscriptStore _store;
    private readonly MediaJobRegistry? _jobs;
    private readonly ISessionAdminHost? _admin;
    private readonly Dictionary<string, (Task<CodeModeAgentTurnResult> Task, CancellationTokenSource Cts)> _active = new(StringComparer.Ordinal);
    private readonly HashSet<string> _openWorkers = new(StringComparer.Ordinal);
    private readonly object _sync = new();

    public LocalCodeModeAgentsHost(
        ISubagentHost subagents,
        ICodeModeAgentTurnRunner runner,
        CodeModeAgentTranscriptStore store,
        MediaJobRegistry? jobs = null,
        ISessionAdminHost? admin = null,
        bool llmOnly = false)
    {
        _subagents = subagents;
        _runner = runner;
        _store = store;
        _jobs = jobs;
        _admin = admin;
        LlmOnly = llmOnly;
    }

    /// <summary>为仅暴露 llm() 的会话构造宿主（agent()/agent.start() 返回不可用）。</summary>
    public bool LlmOnly { get; }

    public string? ValidateSpawn(string sessionId, string? agent)
    {
        if (LlmOnly) return "agent() and agent.start() are not available in this session.";
        if (_subagents.DepthOf(sessionId) >= _subagents.MaxDepth)
            return $"agent() cannot start agents this deep (limit {_subagents.MaxDepth}). Increase \"experimental.subagent_depth\" to allow nested agents.";
        var id = agent ?? CodeModeAgents.DefaultAgent;
        var info = ResolveAgent(id);
        if (info is null) return $"Unknown agent: {id}";
        if (info.Primary) return $"Agent {info.Id} cannot run as a subagent";
        return null;
    }

    private SubagentInfo? ResolveAgent(string id) =>
        _subagents.Agents.FirstOrDefault(a =>
            a.Id.Equals(id, StringComparison.OrdinalIgnoreCase) ||
            a.Name.Equals(id, StringComparison.OrdinalIgnoreCase));

    private string? ResolveModel(string? requested, SubagentInfo info, string parentSessionId)
    {
        if (requested is null) return info.Model;
        if (MediaModelRef.TryParse(requested) is null)
            throw new CodeModeAgentException(
                $"Invalid model \"{requested}\". Use \"providerID/modelID\" or \"providerID/modelID#variant\".");
        return requested;
    }

    private CodeModeAgents.CompiledOutput? CompileOutput(JsonElement? schema, bool wrapped)
    {
        if (schema is null) return null;
        var res = CodeModeAgents.Compile(schema.Value, wrapped);
        if (!res.Ok) throw new CodeModeAgentException(res.Error!);
        return res.Output;
    }

    private static CodeModeAgentException AsCallError(Exception ex, string sessionId) => ex switch
    {
        CodeModeAgentException a => a,
        _ => new CodeModeAgentException($"{ex.Message} (session {sessionId})",
            CodeModeAgents.IsLimit(ex.GetType().Name))
    };

    public async Task<JsonElement> AgentStartAsync(
        CodeModeAgentStartInput input, string sessionId, string? runId, CancellationToken ct)
    {
        var error = ValidateSpawn(sessionId, input.Agent);
        if (error is not null) throw new CodeModeAgentException(error);
        var info = ResolveAgent(input.Agent ?? CodeModeAgents.DefaultAgent)!;
        var model = ResolveModel(input.Model, info, sessionId);
        var output = CompileOutput(input.Schema, input.Wrapped);
        var marker = new CodeModeAgents.SessionMarker(
            "", output is not null, "agent", runId, input.Schema, input.Wrapped, false);

        var taskPrompt = CodeModeAgents.Frame(input.Prompt, output is not null);
        var child = await _subagents.CreateAsync(new SubagentLaunch(
            sessionId, info.Id, input.Label ?? CodeModeAgents.Title(input.Prompt), taskPrompt, model), ct).ConfigureAwait(false);
        marker = marker with { ChildId = child.Id };
        var transcript = new CodeModeAgentTranscript(child.Id, sessionId, info.Id, model, marker,
            [new CodeModeAgentTurn("user", taskPrompt)]);
        _store.Save(transcript);

        // start 仅负责创建并唤醒子会话，立即返回可序列化 data；wait 才等待结果，从而支持挂起/恢复。
        var cts = new CancellationTokenSource();
        var run = Task.Run(() => ExecuteOneTurnAsync(transcript, taskPrompt, output, cts.Token), CancellationToken.None);
        lock (_sync) _active[child.Id] = (run, cts);

        return JsonSerializer.SerializeToElement(new
        {
            childSessionID = child.Id,
            prompt = input.Prompt,
            agent = input.Agent,
            model = input.Model,
            label = input.Label,
            schema = input.Schema,
            wrapped = input.Wrapped,
            retries = input.Retries,
        });
    }

    private async Task<CodeModeAgentTurnResult> ExecuteOneTurnAsync(
        CodeModeAgentTranscript transcript, string prompt, CodeModeAgents.CompiledOutput? output, CancellationToken ct)
    {
        var request = new CodeModeAgentTurnRequest(
            transcript.SessionId, transcript.ParentId, transcript.Agent, transcript.Model,
            prompt, transcript.Turns.Where(t => !(t.Role == "user" && t.Text == prompt)).ToList(), output);
        var result = await _runner.RunAsync(request, ct).ConfigureAwait(false);
        lock (_sync)
        {
            transcript.Turns.Add(new CodeModeAgentTurn(
                "assistant", result.Text, result.StructuredOutput, result.ErrorType));
            _store.Save(transcript);
        }
        return result;
    }

    public async Task<object?> AgentWaitAsync(JsonElement data, CodeModeAgentStartInput input, CancellationToken ct)
    {
        var childId = GetString(data, "childSessionID") ?? throw new CodeModeAgentException("Missing childSessionID.");
        var output = CompileOutput(input.Schema, input.Wrapped);
        var taskPrompt = CodeModeAgents.Frame(input.Prompt, output is not null);
        var retries = input.Retries;
        try
        {
            var value = await RunWithRetriesAsync(childId, taskPrompt, output, retries, ct).ConfigureAwait(false);
            return value;
        }
        finally
        {
            await CloseChildAsync(childId).ConfigureAwait(false);
        }
    }

    private async Task<object?> RunWithRetriesAsync(
        string childId, string taskPrompt, CodeModeAgents.CompiledOutput? output, int retries, CancellationToken ct)
    {
        var attempts = 0;
        while (true)
        {
            var transcript = _store.Load(childId);
            if (transcript is null) throw new CodeModeAgentException($"Agent session not found: {childId}");
            // 每次尝试只锚定最新一次 task prompt 之后的 assistant 结果。
            var lastUserIdx = transcript.Turns.FindLastIndex(t => t.Role == "user" && t.Text == taskPrompt);
            var before = lastUserIdx >= 0 ? transcript.Turns.Skip(lastUserIdx + 1).LastOrDefault(t => t.Role == "assistant") : null;

            Task<CodeModeAgentTurnResult> pending;
            lock (_sync)
            {
                if (_active.TryGetValue(childId, out var entry))
                {
                    pending = entry.Task;
                    // worker/恢复场景由调用方驱动，这里等待已启动任务。
                }
                else
                {
                    var cts = new CancellationTokenSource();
                    pending = Task.Run(() => ExecuteOneTurnAsync(transcript, taskPrompt, output, cts.Token), CancellationToken.None);
                    _active[childId] = (pending, cts);
                }
            }
            CodeModeAgentTurnResult result;
            try { result = await pending.WaitAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            finally
            {
                lock (_sync)
                {
                    if (_active.TryGetValue(childId, out var e) && ReferenceEquals(e.Task, pending))
                    {
                        _active.Remove(childId);
                        e.Cts.Dispose();
                    }
                }
            }

            if (result.Limit)
                throw new CodeModeAgentException($"The agent hit a usage or rate limit (session {childId}).", true);
            if (result.ErrorType == "aborted")
                throw new CodeModeAgentException($"The agent turn was aborted (session {childId}).");

            transcript = _store.Load(childId) ?? transcript;
            var fresh = before is null
                ? transcript.Turns.LastOrDefault(t => t.Role == "assistant")
                : transcript.LastAssistantAfter(lastUserIdx);
            if (output is null)
            {
                if (result.ErrorType is null)
                    return fresh?.Text ?? result.Text ?? "";
                if (attempts >= retries)
                    throw new CodeModeAgentException($"The agent failed (session {childId}): {result.ErrorType}");
                attempts++;
                transcript.Turns.Add(new CodeModeAgentTurn("user", taskPrompt));
                _store.Save(transcript);
                continue;
            }

            if (fresh?.StructuredOutput is { ValueKind: not JsonValueKind.Undefined } so)
            {
                var checkedValue = CodeModeAgents.Check(output, CodeModeData.Normalize(so, 32, out _));
                if (checkedValue.Ok) return checkedValue.Value;
            }
            // 一轮 schema 提醒：模型常在被告知后改调 structured_output。
            var lastUser = transcript.Turns.LastOrDefault(t => t.Role == "user");
            if (lastUser?.Text != CodeModeAgents.ReminderPrompt)
            {
                transcript.Turns.Add(new CodeModeAgentTurn("user", CodeModeAgents.ReminderPrompt));
                _store.Save(transcript);
                var reminder = await ExecuteOneTurnAsync(transcript, CodeModeAgents.ReminderPrompt, output, ct).ConfigureAwait(false);
                if (reminder.Limit)
                    throw new CodeModeAgentException($"The agent hit a usage or rate limit (session {childId}).", true);
                transcript = _store.Load(childId) ?? transcript;
                var reminded = transcript.Turns.LastOrDefault(t => t.Role == "assistant")?.StructuredOutput;
                if (reminded is { ValueKind: not JsonValueKind.Undefined } rso)
                {
                    var checkedReminder = CodeModeAgents.Check(output, CodeModeData.Normalize(rso, 32, out _));
                    if (checkedReminder.Ok) return checkedReminder.Value;
                }
            }
            if (result.ErrorType is not null || attempts >= retries)
                throw new CodeModeAgentException(
                    $"The agent finished without returning a result that matches the schema (session {childId}).");
            attempts++;
            transcript.Turns.Add(new CodeModeAgentTurn("user", taskPrompt));
            _store.Save(transcript);
        }
    }

    public async Task AgentCancelAsync(JsonElement data, CancellationToken ct)
    {
        var childId = GetString(data, "childSessionID");
        if (childId is not null) await CloseChildAsync(childId).ConfigureAwait(false);
    }

    private async Task CloseChildAsync(string childId)
    {
        lock (_sync)
        {
            if (_active.Remove(childId, out var entry))
            {
                entry.Cts.Cancel();
                entry.Cts.Dispose();
            }
            _openWorkers.Remove(childId);
        }
        var transcript = _store.Load(childId);
        if (transcript is not null && !transcript.Marker.Closed)
        {
            transcript.Closed = true;
            transcript.Marker = transcript.Marker with { Closed = true, Structured = false };
            _store.Save(transcript);
        }
        await StopTreeAsync(childId).ConfigureAwait(false);
    }

    private Task StopTreeAsync(string childId)
    {
        if (_jobs is null) return Task.CompletedTask;
        foreach (var job in _jobs.List().Where(j => j.Path == childId || j.Id.StartsWith(childId, StringComparison.Ordinal)))
            _jobs.Cancel(job.Id);
        return Task.CompletedTask;
    }

    public Task<ICodeModeAgentWorker> StartWorkerAsync(
        string? agent, string? model, string? label, string sessionId, CancellationToken ct)
    {
        var error = ValidateSpawn(sessionId, agent);
        if (error is not null) throw new CodeModeAgentException(error);
        var info = ResolveAgent(agent ?? CodeModeAgents.DefaultAgent)!;
        var resolvedModel = ResolveModel(model, info, sessionId);
        var child = _subagents.CreateAsync(new SubagentLaunch(
            sessionId, info.Id, label ?? info.Id, "", resolvedModel), ct).GetAwaiter().GetResult();
        var marker = new CodeModeAgents.SessionMarker(child.Id, false, "worker", null, null, false, false);
        var transcript = new CodeModeAgentTranscript(child.Id, sessionId, info.Id, resolvedModel, marker, []);
        _store.Save(transcript);
        lock (_sync) _openWorkers.Add(child.Id);

        CancellationTokenSource? activeCts = null;
        var worker = new CodeModeWorker(
            child.Id,
            runAsk: (message, schema, wrapped, retries, isClosing, token) =>
                RunWorkerAskAsync(transcript, message, schema, wrapped, token),
            listJobs: token =>
            {
                if (_jobs is null) return Task.FromResult<IReadOnlyList<CodeModeWorkerJob>>([]);
                return Task.FromResult<IReadOnlyList<CodeModeWorkerJob>>(_jobs.List()
                    .Where(j => j.Path == child.Id && j.State == "running")
                    .Select(j => new CodeModeWorkerJob(j.Id, j.Type, j.Title ?? j.Id, null, "running",
                        j.StartedAt)).ToArray());
            },
            onStop: token =>
            {
                lock (_sync)
                {
                    activeCts?.Cancel();
                    activeCts = null;
                }
                return StopTreeAsync(child.Id);
            },
            onClose: token => CloseChildAsync(child.Id),
            gate: (retries, call, token) => GateAsync(retries, call, token),
            callError: ex => ex is CodeModeAgentException a ? a : AsCallError(ex, child.Id),
            onRelease: () => { lock (_sync) _openWorkers.Remove(child.Id); },
            onMarkStopping: () => { },
            onUnmarkStopping: () => { });
        return Task.FromResult<ICodeModeAgentWorker>(worker);
    }

    private async Task<object?> RunWorkerAskAsync(
        CodeModeAgentTranscript transcript, string message, JsonElement? schema, bool wrapped, CancellationToken ct)
    {
        var output = CompileOutput(schema, wrapped);
        var current = _store.Load(transcript.SessionId) ?? transcript;
        var firstTurn = current.Turns.Count == 0;
        var prompt = firstTurn
            ? CodeModeAgents.Frame(message, output is not null)
            : output is null ? message : CodeModeAgents.FollowUpStructured(message);
        current.Turns.Add(new CodeModeAgentTurn("user", prompt));
        _store.Save(current);

        // 结构化输出允许一次提醒，与 upstream runAsk 一致。
        var texts = output is null ? [prompt] : new[] { prompt, CodeModeAgents.ReminderPrompt };
        foreach (var text in texts)
        {
            if (text != prompt)
            {
                current.Turns.Add(new CodeModeAgentTurn("user", text));
                _store.Save(current);
            }
            var result = await ExecuteOneTurnAsync(current, text, output, ct).ConfigureAwait(false);
            if (result.Limit)
                throw new CodeModeAgentException($"The worker hit a usage or rate limit (session {current.SessionId}).", true);
            if (result.ErrorType is not null)
                throw new CodeModeAgentException($"The worker turn failed (session {current.SessionId}): {result.ErrorType}");
            current = _store.Load(current.SessionId) ?? current;
            if (output is null) return current.LastAssistantText ?? result.Text ?? "";
            var so = current.Turns.LastOrDefault(t => t.Role == "assistant")?.StructuredOutput;
            if (so is { ValueKind: not JsonValueKind.Undefined } value)
            {
                var checkedValue = CodeModeAgents.Check(output, CodeModeData.Normalize(value, 32, out _));
                if (checkedValue.Ok) return checkedValue.Value;
            }
        }
        throw new CodeModeAgentException(
            $"The worker finished without returning a result that matches the schema (session {current.SessionId}).");
    }

    private static async Task<object?> GateAsync(
        int retries, Func<CancellationToken, Task<object?>> call, CancellationToken ct)
    {
        var attempts = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try { return await call(ct).ConfigureAwait(false); }
            catch (CodeModeWorkerStoppedException) { throw; }
            catch (CodeModeAgentException a) when (a.Limit || attempts >= retries) { throw; }
            catch (CodeModeAgentException) { attempts++; }
        }
    }

    public async Task<object?> LlmAsync(
        string prompt, string? system, string? model, string? label,
        JsonElement? schema, bool wrapped, int retries, string sessionId, CancellationToken ct)
    {
        var output = CompileOutput(schema, wrapped);
        var resolved = LowVariant(model);
        // llm() 无对话历史：system 通过独立字段传递，而非塞进 History。
        var request = new CodeModeAgentTurnRequest(sessionId, sessionId, "llm", resolved, prompt, [], output, system);
        if (output is null)
        {
            var plain = await _runner.RunAsync(request, ct).ConfigureAwait(false);
            if (plain.Limit) throw new CodeModeAgentException("llm() hit a usage or rate limit.", true);
            return plain.Text ?? "";
        }
        string? issues = null;
        for (var attempt = 0; attempt < CodeModeAgents.LlmAttempts; attempt++)
        {
            var text = issues is null
                ? prompt
                : $"{prompt}\n\nYour previous answer did not match the required schema:\n{issues}\nAnswer again, fixing these.";
            var result = await _runner.RunAsync(request with { Prompt = text }, ct).ConfigureAwait(false);
            if (result.Limit) throw new CodeModeAgentException("llm() hit a usage or rate limit.", true);
            var candidate = result.StructuredOutput is { ValueKind: not JsonValueKind.Undefined } so
                ? (object?)CodeModeData.Normalize(so, 32, out _)
                : null;
            (bool Ok, object? Value, string? Error) checkedValue = candidate is null
                ? (false, null, "- the answer did not use the required output tool")
                : CodeModeAgents.Check(output, candidate);
            if (checkedValue.Ok) return checkedValue.Value;
            issues = checkedValue.Error;
        }
        throw new CodeModeAgentException(
            $"llm() did not return a value that matches the schema after {CodeModeAgents.LlmAttempts} attempts:\n{issues}");
    }

    private string? LowVariant(string? model)
    {
        if (model is null || model.Contains('#') || _admin is null) return model;
        var slash = model.IndexOf('/');
        if (slash <= 0) return model;
        var provider = model[..slash];
        var id = model[(slash + 1)..];
        var entry = _admin.Models().FirstOrDefault(m =>
            m.ProviderId.Equals(provider, StringComparison.OrdinalIgnoreCase) &&
            m.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (entry is null) return model;
        foreach (var v in new[] { "low", "minimal", "none" })
            if (entry.Variants.Contains(v, StringComparer.OrdinalIgnoreCase)) return $"{model}#{v}";
        return model;
    }

    private static string? GetString(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;
}

/// <summary>从 ToolContext.Services 解析 Code Mode agents 宿主；无模型时返回 null（不暴露 agent/llm 全局）。</summary>
public static class CodeModeAgentsResolver
{
    public static ICodeModeAgentsImplementation? ForContext(ToolContext context)
    {
        var sp = context.Services;
        if (sp?.GetService(typeof(ICodeModeAgentsImplementation)) is ICodeModeAgentsImplementation direct)
            return direct;
        var runner = sp?.GetService(typeof(ICodeModeAgentTurnRunner)) as ICodeModeAgentTurnRunner;
        if (runner is null)
        {
            var model = sp?.GetService(typeof(IChatModel)) as IChatModel;
            if (model is null) return null;
            runner = new LocalCodeModeAgentTurnRunner(model);
        }
        var parity = ParityToolServices.Resolve(sp);
        var subagents = parity?.Subagents ?? new LocalSubagentHost(context.WorkspaceRoot);
        var jobs = sp?.GetService(typeof(MediaJobRegistry)) as MediaJobRegistry;
        var admin = parity?.SessionAdmin ?? new LocalSessionAdminHost(context.WorkspaceRoot);
        return new LocalCodeModeAgentsHost(subagents, runner,
            new CodeModeAgentTranscriptStore(context.WorkspaceRoot), jobs, admin);
    }
}
