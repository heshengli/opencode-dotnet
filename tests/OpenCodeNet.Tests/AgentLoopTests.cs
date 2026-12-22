using OpenCodeNet.Core.Agents;
using OpenCodeNet.Core.Chat;
using OpenCodeNet.Core.Loop;
using OpenCodeNet.Core.Permissions;
using OpenCodeNet.Core.Sessions;
using OpenCodeNet.Core.Tools;

namespace OpenCodeNet.Tests;

public sealed class AgentLoopTests : IDisposable
{
    private readonly TempDir _ws = new();

    public void Dispose() => _ws.Dispose();

    private sealed class FakeModel : IChatModel
    {
        private readonly Queue<AssistantTurn> _turns;
        public List<IReadOnlyList<ChatMessage>> Requests { get; } = [];
        public List<IReadOnlyList<ToolSpec>> ToolLists { get; } = [];

        public FakeModel(params AssistantTurn[] turns) => _turns = new Queue<AssistantTurn>(turns);

        public Task<AssistantTurn> CompleteAsync(IReadOnlyList<ChatMessage> messages, IReadOnlyList<ToolSpec> tools, CancellationToken cancellationToken = default)
        {
            Requests.Add(messages.ToList());
            ToolLists.Add(tools.ToList());
            return Task.FromResult(_turns.Count > 0 ? _turns.Dequeue() : new AssistantTurn("done", [], null));
        }
    }

    private sealed class FakeStreamingModel : IStreamingChatModel
    {
        private readonly AssistantTurn _turn;
        private readonly string[] _deltas;

        public FakeStreamingModel(AssistantTurn turn, params string[] deltas)
        {
            _turn = turn;
            _deltas = deltas;
        }

        public Task<AssistantTurn> CompleteAsync(IReadOnlyList<ChatMessage> messages, IReadOnlyList<ToolSpec> tools, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Streaming path should be used.");

        public Task<AssistantTurn> StreamAsync(
            IReadOnlyList<ChatMessage> messages,
            IReadOnlyList<ToolSpec> tools,
            Action<string> onDelta,
            CancellationToken cancellationToken = default)
        {
            foreach (var delta in _deltas) onDelta(delta);
            return Task.FromResult(_turn);
        }
    }

    private static ToolCall Call(string id, string name, string argsJson) => new() { Id = id, Name = name, ArgumentsJson = argsJson };

    private static Session NewSession(string userText, AgentKind kind = AgentKind.Build)
    {
        var s = Session.New(kind, "fake");
        s.Messages.Add(ChatMessage.User(userText));
        return s;
    }

    [Fact]
    public async Task Loop_ExecutesTool_ThenReturnsFinalText()
    {
        _ws.Write("hello.txt", "line1\nline2\n");
        var model = new FakeModel(
            new AssistantTurn("Let me read the file.", [Call("call_1", "read", """{"path":"hello.txt"}""")], new TokenUsage(10, 5)),
            new AssistantTurn("The file has two lines.", [], new TokenUsage(20, 7)));

        var loop = new AgentLoop(model, new ToolRegistry(BuiltInTools.CreateAll()), new PermissionService(), _ws.Root);
        var session = NewSession("read hello.txt");
        var events = new List<AgentEvent>();

        var result = await loop.RunAsync(session, AgentKind.Build, "sys", _ => Task.FromResult(PermissionDecision.Allow), events.Add);

        Assert.Equal("The file has two lines.", result.FinalText);
        Assert.Equal(2, result.Steps);
        Assert.False(result.HitMaxSteps);
        Assert.Equal(10 + 20, result.TotalUsage.InputTokens);
        Assert.Equal(5 + 7, result.TotalUsage.OutputTokens);

        var toolMsg = Assert.Single(session.Messages, m => m.Role == ChatRole.Tool);
        Assert.Equal("call_1", toolMsg.ToolCallId);
        Assert.Contains("line1", toolMsg.Content);

        // 第二次请求里应包含 system、user、assistant(tool_calls) 和 tool 结果
        var second = model.Requests[1];
        Assert.Equal(ChatRole.System, second[0].Role);
        Assert.Contains(second, m => m.Role == ChatRole.Tool && m.ToolCallId == "call_1");
        Assert.Contains(events, e => e is ToolCallStarted);
        Assert.Contains(events, e => e is ToolCallFinished { IsError: false });
        Assert.Contains(events, e => e is AssistantMessage { Text: "The file has two lines." });
    }

    [Fact]
    public async Task Loop_UserDenies_WriteDoesNotHappen_AndErrorGoesBackToModel()
    {
        var model = new FakeModel(
            new AssistantTurn(null, [Call("c1", "write", """{"path":"a.txt","content":"x"}""")], null),
            new AssistantTurn("写入被拒绝，我将换一种方式。", [], null));

        var loop = new AgentLoop(model, new ToolRegistry(BuiltInTools.CreateAll()), new PermissionService(), _ws.Root);
        var session = NewSession("write a.txt");
        var asked = 0;

        var result = await loop.RunAsync(session, AgentKind.Build, "sys", _ =>
        {
            asked++;
            return Task.FromResult(PermissionDecision.Deny);
        });

        Assert.Equal(1, asked);
        Assert.False(File.Exists(Path.Combine(_ws.Root, "a.txt")));
        var toolMsg = Assert.Single(session.Messages, m => m.Role == ChatRole.Tool);
        Assert.Contains("拒绝", toolMsg.Content);
        Assert.Contains("换一种方式", result.FinalText);
    }

    [Fact]
    public async Task Loop_PlanMode_DeniesWrite_WithoutAsking_AndHidesWriteToolsFromModel()
    {
        var model = new FakeModel(
            new AssistantTurn(null, [Call("c1", "write", """{"path":"a.txt","content":"x"}""")], null),
            new AssistantTurn("计划：先读代码再改。", [], null));

        var loop = new AgentLoop(model, new ToolRegistry(BuiltInTools.CreateAll()), new PermissionService(), _ws.Root);
        var session = NewSession("write a.txt", AgentKind.Plan);
        var asked = 0;

        await loop.RunAsync(session, AgentKind.Plan, "sys", _ =>
        {
            asked++;
            return Task.FromResult(PermissionDecision.Allow);
        });

        Assert.Equal(0, asked);
        Assert.False(File.Exists(Path.Combine(_ws.Root, "a.txt")));
        var toolMsg = Assert.Single(session.Messages, m => m.Role == ChatRole.Tool);
        Assert.Contains("权限被拒绝", toolMsg.Content);

        // Plan 模式下提供给模型的工具中不应包含写工具
        Assert.DoesNotContain(model.ToolLists[0], t => t.Name == "write");
        Assert.Contains(model.ToolLists[0], t => t.Name == "read");
    }

    [Fact]
    public async Task Loop_StopsAtMaxSteps()
    {
        var model = new FakeModel(
            new AssistantTurn(null, [Call("c1", "glob", """{"pattern":"**/*.cs"}""")], null),
            new AssistantTurn(null, [Call("c2", "glob", """{"pattern":"**/*.cs"}""")], null),
            new AssistantTurn(null, [Call("c3", "glob", """{"pattern":"**/*.cs"}""")], null));

        var loop = new AgentLoop(model, new ToolRegistry(BuiltInTools.CreateAll()), new PermissionService(), _ws.Root,
            new AgentLoopOptions { MaxSteps = 2 });
        var session = NewSession("loop forever");

        var result = await loop.RunAsync(session, AgentKind.Build, "sys", _ => Task.FromResult(PermissionDecision.Allow));

        Assert.True(result.HitMaxSteps);
        Assert.Equal(2, result.Steps);
        Assert.Contains("最大步数", result.FinalText);
        Assert.Equal(2, model.Requests.Count);
    }

    [Fact]
    public async Task Loop_CompactsOldToolOutputs_WhenOverThreshold()
    {
        _ws.Write("big.txt", new string('x', 200));
        var model = new FakeModel(
            new AssistantTurn(null, [Call("c1", "read", """{"path":"big.txt"}""")], null),
            new AssistantTurn(null, [Call("c2", "read", """{"path":"big.txt"}""")], null),
            new AssistantTurn("done", [], null));

        var loop = new AgentLoop(model, new ToolRegistry(BuiltInTools.CreateAll()), new PermissionService(), _ws.Root,
            new AgentLoopOptions { CompactionThresholdChars = 50, KeepRecentToolOutputs = 1 });
        var session = NewSession("read twice");
        var events = new List<AgentEvent>();

        await loop.RunAsync(session, AgentKind.Build, "sys", _ => Task.FromResult(PermissionDecision.Allow), events.Add);

        var toolMsgs = session.Messages.Where(m => m.Role == ChatRole.Tool).ToList();
        Assert.Equal(2, toolMsgs.Count);
        Assert.StartsWith("[compacted]", toolMsgs[0].Content);
        Assert.Contains("xxxx", toolMsgs[1].Content);
        Assert.Contains(events, e => e is ContextCompacted { RemovedToolOutputs: 1 });
    }

    [Fact]
    public async Task Loop_HandlesUnknownToolAndBadJson_AsToolErrors()
    {
        var model = new FakeModel(
            new AssistantTurn(null, [Call("c1", "no_such_tool", "{}"), Call("c2", "read", "{not json")], null),
            new AssistantTurn("工具出错，改天再试。", [], null));

        var loop = new AgentLoop(model, new ToolRegistry(BuiltInTools.CreateAll()), new PermissionService(), _ws.Root);
        var session = NewSession("trigger errors");

        await loop.RunAsync(session, AgentKind.Build, "sys", _ => Task.FromResult(PermissionDecision.Allow));

        var toolMsgs = session.Messages.Where(m => m.Role == ChatRole.Tool).ToList();
        Assert.Equal(2, toolMsgs.Count);
        Assert.Contains("未知工具", toolMsgs[0].Content);
        Assert.Contains("不是合法 JSON", toolMsgs[1].Content);
    }

    [Fact]
    public async Task Loop_UsesStreamingModel_AndEmitsAssistantDelta()
    {
        var model = new FakeStreamingModel(
            new AssistantTurn("流式答复", [], null),
            "流式", "答复");

        var loop = new AgentLoop(model, new ToolRegistry(BuiltInTools.CreateAll()), new PermissionService(), _ws.Root);
        var session = NewSession("stream please");
        var events = new List<AgentEvent>();

        var result = await loop.RunAsync(session, AgentKind.Build, "sys", _ => Task.FromResult(PermissionDecision.Allow), events.Add);

        Assert.Equal("流式答复", result.FinalText);
        Assert.Contains(events, e => e is AssistantDelta { Text: "流式" });
        Assert.Contains(events, e => e is AssistantDelta { Text: "答复" });
        Assert.DoesNotContain(events, e => e is AssistantMessage);
        Assert.Equal("流式答复", session.Messages.Last().Content);
    }
}
