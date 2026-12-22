using OpenCodeNet.Core.Chat;

namespace OpenCodeNet.Core.Loop;

/// <summary>
/// 把 AgentLoop 的四个中间件钩子写成结构化轨迹。
/// 借鉴 Trae Agent 的 trajectory 思想，但保持 Core 零第三方依赖。
/// </summary>
public sealed class TrajectoryMiddleware : AgentMiddleware
{
    private readonly ITrajectoryRecorder _recorder;
    private readonly int _maxOutputChars;

    public TrajectoryMiddleware(ITrajectoryRecorder recorder, int maxOutputChars = 4000)
    {
        _recorder = recorder;
        _maxOutputChars = maxOutputChars;
    }

    public override Task BeforeModelAsync(AgentContext context, CancellationToken cancellationToken = default) =>
        _recorder.WriteAsync("model.request", new
        {
            step = context.Step,
            mode = context.Kind.ToString(),
            messages = context.Request.Select(m => new
            {
                role = m.Role.ToString(),
                content = Truncate(m.Content ?? "", _maxOutputChars),
            }).ToList(),
        }, cancellationToken);

    public override Task AfterModelAsync(AgentContext context, AssistantTurn turn, CancellationToken cancellationToken = default) =>
        _recorder.WriteAsync("model.response", new
        {
            step = context.Step,
            text = Truncate(turn.Text ?? "", _maxOutputChars),
            toolCalls = turn.ToolCalls.Select(c => new { c.Id, c.Name, arguments = Truncate(c.ArgumentsJson, _maxOutputChars) }).ToList(),
            usage = turn.Usage is { } u ? new { input = u.InputTokens, output = u.OutputTokens } : null,
        }, cancellationToken);

    public override Task BeforeToolAsync(AgentContext context, ToolCall call, CancellationToken cancellationToken = default) =>
        _recorder.WriteAsync("tool.call", new
        {
            step = context.Step,
            name = call.Name,
            arguments = Truncate(call.ArgumentsJson, _maxOutputChars),
        }, cancellationToken);

    public override Task AfterToolAsync(
        AgentContext context,
        ToolCall call,
        string output,
        bool isError,
        CancellationToken cancellationToken = default) =>
        _recorder.WriteAsync("tool.result", new
        {
            step = context.Step,
            name = call.Name,
            isError,
            output = Truncate(output, _maxOutputChars),
        }, cancellationToken);

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max] + "…";
}
