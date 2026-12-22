using System.Text.Json;
using OpenCodeNet.Core.Agents;
using OpenCodeNet.Core.Chat;
using OpenCodeNet.Core.Loop;
using OpenCodeNet.Core.Permissions;
using OpenCodeNet.Core.Sessions;
using OpenCodeNet.Core.Tools;

namespace OpenCodeNet.Tests;

public sealed class MiddlewareTests : IDisposable
{
    private readonly TempDir _ws = new();

    public void Dispose() => _ws.Dispose();

    private sealed class FakeModel : IChatModel
    {
        private readonly Queue<AssistantTurn> _turns;

        public FakeModel(params AssistantTurn[] turns) => _turns = new Queue<AssistantTurn>(turns);

        public Task<AssistantTurn> CompleteAsync(
            IReadOnlyList<ChatMessage> messages,
            IReadOnlyList<ToolSpec> tools,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(_turns.Count > 0 ? _turns.Dequeue() : new AssistantTurn("done", [], null));
    }

    private sealed class CountingMiddleware : AgentMiddleware
    {
        public int BeforeModel { get; private set; }
        public int AfterModel { get; private set; }
        public int BeforeTool { get; private set; }
        public int AfterTool { get; private set; }

        public override Task BeforeModelAsync(AgentContext context, CancellationToken cancellationToken = default)
        {
            BeforeModel++;
            return Task.CompletedTask;
        }

        public override Task AfterModelAsync(AgentContext context, AssistantTurn turn, CancellationToken cancellationToken = default)
        {
            AfterModel++;
            return Task.CompletedTask;
        }

        public override Task BeforeToolAsync(AgentContext context, ToolCall call, CancellationToken cancellationToken = default)
        {
            BeforeTool++;
            return Task.CompletedTask;
        }

        public override Task AfterToolAsync(AgentContext context, ToolCall call, string output, bool isError, CancellationToken cancellationToken = default)
        {
            AfterTool++;
            return Task.CompletedTask;
        }
    }

    private static Session NewSession(string input)
    {
        var session = Session.New(AgentKind.Build, "fake");
        session.Messages.Add(ChatMessage.User(input));
        return session;
    }

    [Fact]
    public async Task AgentLoop_InvokesMiddlewareHooks()
    {
        var model = new FakeModel(new AssistantTurn("ok", [], null));
        var middleware = new CountingMiddleware();
        var loop = new AgentLoop(
            model,
            new ToolRegistry(BuiltInTools.CreateAll()),
            new PermissionService(),
            _ws.Root,
            new AgentLoopOptions { Middlewares = [middleware] });

        var result = await loop.RunAsync(NewSession("hello"), AgentKind.Build, "sys", _ => Task.FromResult(PermissionDecision.Allow));

        Assert.Equal("ok", result.FinalText);
        Assert.Equal(1, middleware.BeforeModel);
        Assert.Equal(1, middleware.AfterModel);
        Assert.Equal(0, middleware.BeforeTool);
        Assert.Equal(0, middleware.AfterTool);
    }

    [Fact]
    public async Task TrajectoryMiddleware_WritesJsonlEvents()
    {
        _ws.Write("hello.txt", "line1\n");
        var model = new FakeModel(
            new AssistantTurn(null, [new ToolCall { Id = "c1", Name = "read", ArgumentsJson = """{"path":"hello.txt"}""" }], null),
            new AssistantTurn("done", [], null));
        var path = Path.Combine(_ws.Root, "trajectory.jsonl");
        var recorder = new JsonlTrajectoryRecorder(path);
        var loop = new AgentLoop(
            model,
            new ToolRegistry(BuiltInTools.CreateAll()),
            new PermissionService(),
            _ws.Root,
            new AgentLoopOptions { Middlewares = [new TrajectoryMiddleware(recorder)] });

        await loop.RunAsync(NewSession("read hello.txt"), AgentKind.Build, "sys", _ => Task.FromResult(PermissionDecision.Allow));

        var lines = File.ReadAllLines(path);
        Assert.NotEmpty(lines);
        Assert.Contains(lines, line => line.Contains("\"model.request\"", StringComparison.Ordinal));
        Assert.Contains(lines, line => line.Contains("\"model.response\"", StringComparison.Ordinal));
        Assert.Contains(lines, line => line.Contains("\"tool.call\"", StringComparison.Ordinal));
        Assert.Contains(lines, line => line.Contains("\"tool.result\"", StringComparison.Ordinal));

        using var doc = JsonDocument.Parse(lines[0]);
        Assert.True(doc.RootElement.TryGetProperty("at", out _));
        Assert.True(doc.RootElement.TryGetProperty("type", out _));
    }
}
