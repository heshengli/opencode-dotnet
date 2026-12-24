using System.Text.Json;
using OpenCodeNet.Core.Chat;
using OpenCodeNet.Core.Codemode;
using OpenCodeNet.Core.Tools;

namespace OpenCodeNet.Tests;

public sealed class CodeModeAgentsTests
{
    private sealed class TempDir : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "ocn-agents-" + Guid.NewGuid().ToString("N"));
        public TempDir() => Directory.CreateDirectory(Root);
        public void Dispose()
        {
            try { Directory.Delete(Root, recursive: true); } catch { }
        }
    }

    private sealed class FakeTurnRunner : ICodeModeAgentTurnRunner
    {
        private readonly Func<CodeModeAgentTurnRequest, int, CancellationToken, Task<CodeModeAgentTurnResult>> _handler;
        public List<CodeModeAgentTurnRequest> Requests { get; } = [];
        public FakeTurnRunner(Func<CodeModeAgentTurnRequest, int, CancellationToken, Task<CodeModeAgentTurnResult>> handler)
            => _handler = handler;
        public FakeTurnRunner(Func<CodeModeAgentTurnRequest, CodeModeAgentTurnResult> handler)
            : this((r, _, _) => Task.FromResult(handler(r))) { }

        public async Task<CodeModeAgentTurnResult> RunAsync(CodeModeAgentTurnRequest request, CancellationToken ct)
        {
            lock (Requests) Requests.Add(request);
            return await _handler(request, Requests.Count, ct).ConfigureAwait(false);
        }
    }

    private sealed class FakeModelCatalog : ISessionAdminHost
    {
        public bool Local => true;
        public string? OwnProviderId => "p";
        public IReadOnlyDictionary<string, string> ProviderNames => new Dictionary<string, string> { ["p"] = "P" };
        public IReadOnlyList<OpenCodeModelEntry> Models(string type = "chat") =>
        [
            new("p", "m", "M", 0, ["low", "minimal", "high"], "fam"),
        ];
        public bool Rename(string sessionId, string title, out string error) { error = ""; return true; }
        public bool Move(string sessionId, string directory, out string error) { error = ""; return true; }
        public (bool Ok, string? Directory, string? Error) WorktreeCreate(string name) => (true, "/wt", null);
        public (bool Ok, IReadOnlyList<string> Worktrees, string? Error) WorktreeList() => (true, [], null);
        public (bool Ok, string? Error) WorktreeRemove(string directory, bool force) => (true, null);
    }

    private static CodeModeRuntime Runtime(
        LocalCodeModeAgentsHost host, IReadOnlyList<CodeModeToolSpec>? tools = null) =>
        new(tools ?? [], agents: host, sessionId: "parent");

    private static JsonElement Schema(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public void Schema_ObjectAndNonObjectRootAndPatternIgnored()
    {
        var obj = CodeModeAgents.Output(Schema("""
            {"type":"object","properties":{"name":{"type":"string","pattern":"^[a-z]+$"},"age":{"type":"integer","minimum":1}},
             "required":["name","age"],"additionalProperties":false}
            """));
        Assert.True(obj.Ok);
        Assert.False(obj.Output!.Wrapped);
        var okObj = CodeModeAgents.Check(obj.Output!, new Dictionary<string, object?> { ["name"] = "ABC", ["age"] = 3L });
        Assert.True(okObj.Ok, okObj.Error);
        var bad = CodeModeAgents.Check(obj.Output!, new Dictionary<string, object?> { ["name"] = "ok", ["age"] = 0L });
        Assert.False(bad.Ok);
        Assert.Contains("age", bad.Error);

        var arr = CodeModeAgents.Output(Schema("""{"type":"array","items":{"type":"string"}}"""));
        Assert.True(arr.Ok);
        Assert.True(arr.Output!.Wrapped);
        var ok = CodeModeAgents.Check(arr.Output!, new Dictionary<string, object?>
        {
            ["value"] = new List<object?> { "a", "b" },
        });
        Assert.True(ok.Ok);
        Assert.Equal(new List<object?> { "a", "b" }, ok.Value);
        var badArr = CodeModeAgents.Check(arr.Output!, new Dictionary<string, object?>
        {
            ["value"] = new List<object?> { "a", 1L },
        });
        Assert.False(badArr.Ok);
        Assert.Contains("value", badArr.Error);
    }

    [Fact]
    public void ParseOptions_StrictUnknownKeysAndRetries()
    {
        var ok = CodeModeAgents.ParseOptions(new Dictionary<string, object?> { ["agent"] = "general", ["retries"] = 2 },
            ["agent", "model", "label", "schema", "retries"], "agent");
        Assert.True(ok.Ok);
        Assert.Equal(2, CodeModeAgents.OptRetries(ok.Options));

        var unknown = CodeModeAgents.ParseOptions(new Dictionary<string, object?> { ["bogus"] = 1 },
            ["agent", "model", "label", "schema", "retries"], "agent");
        Assert.False(unknown.Ok);
        Assert.Contains("unknown key", unknown.Error);

        var badRetries = CodeModeAgents.ParseOptions(new Dictionary<string, object?> { ["retries"] = 4 },
            ["agent", "model", "label", "schema", "retries"], "agent");
        Assert.False(badRetries.Ok);
    }

    [Fact]
    public void FrameAndMarker_IgnoresInheritedParentMarker()
    {
        var frame = CodeModeAgents.Frame("do it", true);
        Assert.Contains(CodeModeAgents.OutputTool, frame);
        Assert.Contains("Task:\ndo it", frame);

        var marker = Schema("""
            {"codemodeAgent":{"childID":"child-1","structured":true,"kind":"agent","runID":"run-9",
                              "schema":{"type":"object"},"wrapped":false}}
            """);
        Assert.NotNull(CodeModeAgents.ReadMarker("child-1", marker));
        Assert.Null(CodeModeAgents.ReadMarker("parent-1", marker)); // 父会话继承标记被忽略
        var closed = CodeModeAgents.ClosedMetadata("child-1", marker);
        var closedJson = JsonSerializer.SerializeToElement(closed);
        Assert.True(CodeModeAgents.ReadMarker("child-1", closedJson)!.Closed);
    }

    [Fact]
    public async Task AgentRunState_LimitCircuitBreakerAndRetries()
    {
        var state = new CodeModeAgentRunState();
        var attempts = 0;
        var value = await state.GateAsync<object?>("agent", 2, () =>
        {
            attempts++;
            if (attempts < 3) throw new CodeModeAgentException("transient");
            return Task.FromResult<object?>("done");
        });
        Assert.Equal("done", value);
        Assert.Equal(3, attempts);

        await Assert.ThrowsAsync<CodeModeAgentException>(() => state.GateAsync<object?>("llm", 3,
            () => throw new CodeModeAgentException("rate limit", true)));
        Assert.NotNull(state.Stopped);
        var next = await Assert.ThrowsAsync<CodeModeAgentException>(() => state.GateAsync("agent", 0,
            () => Task.FromResult<object?>("never")));
        Assert.True(next.Limit);
        Assert.Contains("was not started", next.Message);
    }

    [Fact]
    public async Task Agent_DurableWaitValidatesSchemaWithOneReminderAndClosesChild()
    {
        using var dir = new TempDir();
        var runner = new FakeTurnRunner(req =>
            req.Prompt.Contains(CodeModeAgents.ReminderPrompt, StringComparison.Ordinal)
                ? new CodeModeAgentTurnResult(null, Schema("""{"severity":"high"}"""))
                : new CodeModeAgentTurnResult("I inspected the code."));
        var host = new LocalCodeModeAgentsHost(new LocalSubagentHost(dir.Root), runner,
            new CodeModeAgentTranscriptStore(dir.Root));
        var runtime = Runtime(host);

        var result = await runtime.ExecuteAsync("""
            return await agent("Check severity", { schema: { type: "object", properties: { severity: { type: "string" } }, required: ["severity"] } });
            """);
        Assert.True(result.Ok, result.Error?.Message);
        var map = Assert.IsAssignableFrom<IDictionary<string, object?>>(result.Value);
        Assert.Equal("high", map["severity"]);
        Assert.Contains(CodeModeAgents.ReminderPrompt, runner.Requests[^1].Prompt);
        var store = new CodeModeAgentTranscriptStore(dir.Root);
        var child = Directory.GetFiles(Path.Combine(dir.Root, ".opencode-net", "codemode-agents"), "*.json")
            .Select(f => store.Load(Path.GetFileNameWithoutExtension(f))).First();
        Assert.NotNull(child);
        Assert.True(child!.Closed);
    }

    [Fact]
    public async Task Agent_TextResultAndRetries()
    {
        using var dir = new TempDir();
        var runner = new FakeTurnRunner((_, attempt, _) => Task.FromResult(
            attempt < 2 ? new CodeModeAgentTurnResult(null, ErrorType: "error")
                        : new CodeModeAgentTurnResult("final answer")));
        var host = new LocalCodeModeAgentsHost(new LocalSubagentHost(dir.Root), runner,
            new CodeModeAgentTranscriptStore(dir.Root));
        var runtime = Runtime(host);
        var result = await runtime.ExecuteAsync("""return await agent("Summarize", { retries: 2 });""");
        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal("final answer", result.Value);
        Assert.Equal(2, runner.Requests.Count);
    }

    [Fact]
    public async Task Agent_LimitStopsFurtherCalls()
    {
        using var dir = new TempDir();
        var runner = new FakeTurnRunner(_ => new CodeModeAgentTurnResult(null, Limit: true, ErrorType: "rate-limit"));
        var host = new LocalCodeModeAgentsHost(new LocalSubagentHost(dir.Root), runner,
            new CodeModeAgentTranscriptStore(dir.Root));
        var runtime = Runtime(host);
        var result = await runtime.ExecuteAsync("""
            try { await agent("one"); } catch (e) {}
            return await llm("two");
            """);
        Assert.False(result.Ok);
        Assert.Contains("was not started", result.Error!.Message);
        Assert.Single(runner.Requests);
    }

    [Fact]
    public async Task Worker_FifoAskStopCloseAndJobs()
    {
        using var dir = new TempDir();
        var order = new List<string>();
        var gate = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new CodeModeWorker("w1",
            runAsk: async (message, _, _, _, _, ct) =>
            {
                lock (order) order.Add(message);
                if (message == "first") return await gate.Task.WaitAsync(ct);
                return "ok:" + message;
            },
            listJobs: _ => Task.FromResult<IReadOnlyList<CodeModeWorkerJob>>(
                [new CodeModeWorkerJob("j1", "shell", "ls", "ls", "running", 1)]),
            onStop: _ => Task.CompletedTask,
            onClose: _ => Task.CompletedTask,
            gate: (_, call, ct) => call(ct),
            callError: ex => ex is CodeModeAgentException a ? a : new CodeModeAgentException(ex.Message));

        var first = worker.AskAsync("first", null, false, 0, CancellationToken.None);
        var second = worker.AskAsync("second", null, false, 0, CancellationToken.None);
        await Task.Delay(30); // 确保 first 已进入 runAsk
        Assert.Single(order);

        await worker.StopAsync(CancellationToken.None);
        await Assert.ThrowsAsync<CodeModeAgentException>(() => first);
        await Assert.ThrowsAsync<CodeModeAgentException>(() => second);
        Assert.Single(order); // epoch 过滤使排队的 second 不再执行

        var third = await worker.AskAsync("third", null, false, 0, CancellationToken.None);
        Assert.Equal("ok:third", third);
        var jobs = await worker.JobsAsync(CancellationToken.None);
        Assert.Single(jobs);
        Assert.Equal("shell", jobs[0].Kind);

        await worker.CloseAsync();
        await worker.CloseAsync(); // 幂等
        await Assert.ThrowsAsync<CodeModeAgentException>(() =>
            worker.AskAsync("after", null, false, 0, CancellationToken.None));
        worker.Dispose();
    }

    [Fact]
    public async Task WorkerHandle_AskJobsCloseAndAutoCloseOnScriptEnd()
    {
        using var dir = new TempDir();
        var runner = new FakeTurnRunner(req =>
        {
            var marker = "Task:\n";
            var idx = req.Prompt.LastIndexOf(marker, StringComparison.Ordinal);
            var task = idx >= 0 ? req.Prompt[(idx + marker.Length)..] : req.Prompt;
            return new CodeModeAgentTurnResult("reply:" + task);
        });
        var host = new LocalCodeModeAgentsHost(new LocalSubagentHost(dir.Root), runner,
            new CodeModeAgentTranscriptStore(dir.Root));
        var runtime = Runtime(host);

        var result = await runtime.ExecuteAsync("""
            const w = await agent.start({ agent: "general", label: "helper" });
            const a = await w.ask("one");
            const jobs = await w.jobs();
            await w.close();
            return { a, jobs, id: w.id };
            """);
        Assert.True(result.Ok, result.Error?.Message);
        var map = Assert.IsAssignableFrom<IDictionary<string, object?>>(result.Value);
        Assert.Equal("reply:one", map["a"]);
        Assert.NotNull(map["id"]);
        Assert.IsAssignableFrom<IEnumerable<object?>>(map["jobs"]);
        Assert.DoesNotContain("reply:", runner.Requests[0].Prompt); // 首轮带 frame 前缀

        // 脚本结束自动关闭未显式 close 的 worker
        var leaked = await runtime.ExecuteAsync("""
            const w = await agent.start();
            return w.id;
            """);
        Assert.True(leaked.Ok, leaked.Error?.Message);
        var store = new CodeModeAgentTranscriptStore(dir.Root);
        var transcripts = Directory.GetFiles(Path.Combine(dir.Root, ".opencode-net", "codemode-agents"), "*.json")
            .Select(f => store.Load(Path.GetFileNameWithoutExtension(f)))
            .Where(t => t is not null).ToList();
        Assert.All(transcripts, t => Assert.True(t!.Closed));
    }

    [Fact]
    public async Task Llm_StatelessLowVariantAndSchemaRepair()
    {
        using var dir = new TempDir();
        var runner = new FakeTurnRunner((_, attempt, _) => Task.FromResult(attempt == 1
            ? new CodeModeAgentTurnResult(null, Schema("""{"kind":"BUG"}"""))
            : new CodeModeAgentTurnResult(null, Schema("""{"kind":"bug","confidence":0.9}"""))));
        var host = new LocalCodeModeAgentsHost(new LocalSubagentHost(dir.Root), runner,
            new CodeModeAgentTranscriptStore(dir.Root), admin: new FakeModelCatalog());
        var runtime = Runtime(host);

        var result = await runtime.ExecuteAsync("""
            return await llm("Classify", {
              model: "p/m", system: "be terse",
              schema: { type: "object", properties: { kind: { enum: ["bug", "feature"] }, confidence: { type: "number" } },
                        required: ["kind", "confidence"], additionalProperties: false }
            });
            """);
        Assert.True(result.Ok, result.Error?.Message);
        var map = Assert.IsAssignableFrom<IDictionary<string, object?>>(result.Value);
        Assert.Equal("bug", map["kind"]);
        Assert.Equal(2, runner.Requests.Count);
        Assert.Equal("p/m#low", runner.Requests[0].Model);
        Assert.Contains("did not match the required schema", runner.Requests[1].Prompt);
        Assert.Empty(runner.Requests[0].History);
    }

    [Fact]
    public async Task Agent_SuspendResumeReconnectsDurableChild()
    {
        using var dir = new TempDir();
        var gate = new TaskCompletionSource<CodeModeAgentTurnResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new FakeTurnRunner(async (_, _, ct) => await gate.Task.WaitAsync(ct));
        var host = new LocalCodeModeAgentsHost(new LocalSubagentHost(dir.Root), runner,
            new CodeModeAgentTranscriptStore(dir.Root));
        var runtime = Runtime(host);
        var code = """return await agent("Long task");""";

        var program = runtime.Program(code, "run-1");
        var running = program.RunAsync();
        await Task.Delay(60);
        var outcome = await program.SuspendAsync(new CodeModeSuspendOptions(), TimeSpan.FromSeconds(5));
        Assert.True(outcome.Suspended, $"result={outcome.Result?.Error?.Message}");
        var state = outcome.State!;
        Assert.Contains(state.DurableStarted.Keys, k => k == "run-1:1");

        // 恢复前先唤醒子代理，恢复后 durable wait 重连并从 transcript 读取结果。
        var store = new CodeModeAgentTranscriptStore(dir.Root);
        var childId = state.DurableStarted.Values
            .Select(d => d.TryGetProperty("childSessionID", out var c) ? c.GetString() : null)
            .First(id => id is not null)!;
        var transcript = store.Load(childId)!;
        transcript.Turns.Add(new CodeModeAgentTurn("assistant", "resumed result"));
        store.Save(transcript);
        gate.SetResult(new CodeModeAgentTurnResult("resumed result"));

        var resumed = await runtime.Resume(state).RunAsync();
        Assert.True(resumed.Result!.Ok, resumed.Result.Error?.Message);
        Assert.Equal("resumed result", resumed.Result.Value);
        await running;
    }

    [Fact]
    public void Instructions_IncludeAgentsGuideAndLlmOnly()
    {
        using var dir = new TempDir();
        var full = new LocalCodeModeAgentsHost(new LocalSubagentHost(dir.Root),
            new FakeTurnRunner(_ => new CodeModeAgentTurnResult("x")),
            new CodeModeAgentTranscriptStore(dir.Root));
        Assert.Contains("agent.start", Runtime(full).RenderInstructions());
        Assert.Contains("agent.start", CodeModeAgents.SkillContent);

        var llmOnly = new LocalCodeModeAgentsHost(new LocalSubagentHost(dir.Root),
            new FakeTurnRunner(_ => new CodeModeAgentTurnResult("x")),
            new CodeModeAgentTranscriptStore(dir.Root), llmOnly: true);
        var text = Runtime(llmOnly).RenderInstructions();
        Assert.Contains("llm()", text);
        Assert.DoesNotContain("agent.start", text);
    }

    [Fact]
    public void ValidateSpawn_RejectsUnknownPrimaryAndDepth()
    {
        using var dir = new TempDir();
        var sub = new LocalSubagentHost(dir.Root) { MaxDepth = 2 };
        var host = new LocalCodeModeAgentsHost(sub,
            new FakeTurnRunner(_ => new CodeModeAgentTurnResult("x")),
            new CodeModeAgentTranscriptStore(dir.Root));
        Assert.Contains("Unknown agent", host.ValidateSpawn("p", "nonexistent")!);
        Assert.Contains("cannot run as a subagent", host.ValidateSpawn("p", "build")!);
        Assert.Null(host.ValidateSpawn("p", "general"));
    }

    [Fact]
    public async Task StructuredOutputTool_RejectsOutsideSchemaMarker()
    {
        using var dir = new TempDir();
        var tool = new StructuredOutputTool(new CodeModeAgentTranscriptStore(dir.Root));
        var result = await tool.ExecuteAsync(Schema("""{"x":1}"""), new ToolContext
        {
            WorkspaceRoot = dir.Root,
            SessionId = "plain-session",
        }, CancellationToken.None);
        Assert.True(result.IsError);
        Assert.Contains("only works in an agent", result.Output);
    }

    [Fact]
    public void Display_ExtractsProgressFields()
    {
        var d = CodeModeAgentsGuideDisplay();
        Assert.Equal("rev", d["label"]);
        Assert.Equal("general", d["agent"]);
    }

    private static Dictionary<string, object?> CodeModeAgentsGuideDisplay()
    {
        var args = new object?[] { "do it", new Dictionary<string, object?> { ["label"] = "rev", ["agent"] = "general" } };
        // display 属于运行时扩展元信息，这里校验选项解析能取出同样字段。
        var parsed = CodeModeAgents.ParseOptions(args[1],
            ["agent", "model", "label", "schema", "retries"], "agent");
        Assert.True(parsed.Ok);
        return new Dictionary<string, object?>
        {
            ["label"] = CodeModeAgents.OptString(parsed.Options, "label")!,
            ["agent"] = CodeModeAgents.OptString(parsed.Options, "agent")!,
        };
    }

}
