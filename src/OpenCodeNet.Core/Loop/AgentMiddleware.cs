using OpenCodeNet.Core.Agents;
using OpenCodeNet.Core.Chat;
using OpenCodeNet.Core.Sessions;

namespace OpenCodeNet.Core.Loop;

/// <summary>一次模型调用前后的上下文快照。中间件可读取但不应替换 Session 引用。</summary>
public sealed record AgentContext(
    Session Session,
    AgentKind Kind,
    string SystemPrompt,
    IReadOnlyList<ChatMessage> Request,
    int Step);

/// <summary>
/// AgentLoop 的四个横切钩子。默认空实现，子类只重写需要的阶段。
/// 这是从"写一个循环"走向"可组合 Harness"的关键抽象。
/// </summary>
public abstract class AgentMiddleware
{
    public virtual Task BeforeModelAsync(AgentContext context, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public virtual Task AfterModelAsync(AgentContext context, AssistantTurn turn, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public virtual Task BeforeToolAsync(AgentContext context, ToolCall call, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public virtual Task AfterToolAsync(
        AgentContext context,
        ToolCall call,
        string output,
        bool isError,
        CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
}
