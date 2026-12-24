using System.Text.Json;
using OpenCodeNet.Core.Agents;
using OpenCodeNet.Core.Chat;
using OpenCodeNet.Core.Permissions;
using OpenCodeNet.Core.Sessions;
using OpenCodeNet.Core.Tools;

namespace OpenCodeNet.Core.Loop;

/// <summary>
/// Agent 主循环（Harness 的核心）：
/// 模型调用 → 解析工具调用 → 权限决策 → 执行工具 → 结果回填 → 下一轮，直到模型给出最终文本或达到步数上限。
/// </summary>
public sealed class AgentLoop
{
    private readonly IChatModel _model;
    private readonly ToolRegistry _tools;
    private readonly PermissionService _permissions;
    private readonly string _workspaceRoot;
    private readonly AgentLoopOptions _options;
    private readonly IServiceProvider? _services;

    public AgentLoop(IChatModel model, ToolRegistry tools, PermissionService permissions, string workspaceRoot,
        AgentLoopOptions? options = null, IServiceProvider? services = null)
    {
        _model = model;
        _tools = tools;
        _permissions = permissions;
        _workspaceRoot = workspaceRoot;
        _options = options ?? new AgentLoopOptions();
        _services = services;
    }

    public async Task<AgentRunResult> RunAsync(
        Session session,
        AgentKind kind,
        string systemPrompt,
        Func<PermissionRequest, Task<PermissionDecision>> askPermission,
        Action<AgentEvent>? onEvent = null,
        CancellationToken cancellationToken = default)
    {
        onEvent ??= _ => { };
        var totalInput = 0;
        var totalOutput = 0;
        var specs = _tools.Specs(kind);
        var toolContext = new ToolContext { WorkspaceRoot = _workspaceRoot, Services = _services };

        for (var step = 1; step <= _options.MaxSteps; step++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CompactIfNeeded(session, onEvent);
            onEvent(new StepStarted(step));

            var request = new List<ChatMessage>(session.Messages.Count + 1) { ChatMessage.System(systemPrompt) };
            request.AddRange(session.Messages);
            var context = new AgentContext(session, kind, systemPrompt, request, step);

            foreach (var middleware in _options.Middlewares)
                await middleware.BeforeModelAsync(context, cancellationToken);

            var useStreaming = _options.EnableStreaming && _model is IStreamingChatModel;
            AssistantTurn turn;
            try
            {
                turn = useStreaming && _model is IStreamingChatModel streaming
                    ? await streaming.StreamAsync(
                        request,
                        specs,
                        delta => onEvent(new AssistantDelta(delta)),
                        cancellationToken)
                    : await _model.CompleteAsync(request, specs, cancellationToken);
            }
            catch (OperationCanceledException) { throw; }
            catch (ModelHttpException ex) when (ex.ErrorCode == "FreeUsageLimitError" || ex.StatusCode == 429)
            {
                var message = ex.ErrorCode == "FreeUsageLimitError"
                    ? "OpenCode Free 免费额度已用尽或当前客户端不受支持：免费模型仅限 OpenCode 官方客户端使用；" +
                      "请登录 OpenCode 账号、订阅 OpenCode Go，或在「提供商 / 模型」页切换到其它可用模型（如 OpenAI / DeepSeek / Ollama）。"
                    : "模型请求过于频繁或额度不足（429），请稍后重试或更换模型。";
                return new AgentRunResult(message, step, false, new TokenUsage(totalInput, totalOutput), Failed: true);
            }
            catch (Exception ex)
            {
                var message = $"模型调用失败: {ex.Message}";
                return new AgentRunResult(message, step, false, new TokenUsage(totalInput, totalOutput), Failed: true);
            }

            foreach (var middleware in _options.Middlewares)
                await middleware.AfterModelAsync(context, turn, cancellationToken);

            if (turn.Usage is { } usage)
            {
                totalInput += usage.InputTokens;
                totalOutput += usage.OutputTokens;
            }

            // 没有工具调用 → 最终答复，结束循环
            if (turn.ToolCalls.Count == 0)
            {
                var text = string.IsNullOrWhiteSpace(turn.Text) ? "(模型返回了空响应)" : turn.Text!;
                session.Messages.Add(ChatMessage.Assistant(text));
                if (!useStreaming) onEvent(new AssistantMessage(text));
                return new AgentRunResult(text, step, false, new TokenUsage(totalInput, totalOutput));
            }

            // 有工具调用：先把 assistant（文本 + tool_calls）写入历史，再逐个执行
            session.Messages.Add(ChatMessage.Assistant(turn.Text, turn.ToolCalls.ToList()));
            if (!useStreaming && !string.IsNullOrWhiteSpace(turn.Text)) onEvent(new AssistantMessage(turn.Text!));

            foreach (var call in turn.ToolCalls)
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var middleware in _options.Middlewares)
                    await middleware.BeforeToolAsync(context, call, cancellationToken);

                onEvent(new ToolCallStarted(call.Name, call.ArgumentsJson));

                var (output, isError) = await ExecuteToolAsync(call, kind, toolContext, askPermission, cancellationToken);
                output = ToolInputs.Truncate(output, _options.MaxToolResultChars);

                foreach (var middleware in _options.Middlewares)
                    await middleware.AfterToolAsync(context, call, output, isError, cancellationToken);

                session.Messages.Add(ChatMessage.ToolResult(call.Id, call.Name, output));

                onEvent(new ToolCallFinished(call.Name, ToolInputs.Truncate(output.ReplaceLineEndings(" "), 200), isError));
            }
        }

        var limitMessage = $"已达到最大步数限制（{_options.MaxSteps} 步），任务可能未完成。可以继续对话让我接着做，或调大 opencode-net.json 里的 maxSteps。";
        return new AgentRunResult(limitMessage, _options.MaxSteps, true, new TokenUsage(totalInput, totalOutput));
    }

    private async Task<(string Output, bool IsError)> ExecuteToolAsync(
        ToolCall call,
        AgentKind kind,
        ToolContext toolContext,
        Func<PermissionRequest, Task<PermissionDecision>> askPermission,
        CancellationToken cancellationToken)
    {
        var tool = _tools.Get(call.Name);
        if (tool is null)
            return ($"未知工具: {call.Name}。可用工具: {string.Join(", ", _tools.All.Select(t => t.Name))}", true);

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
        }
        catch (JsonException ex)
        {
            return ($"工具参数不是合法 JSON: {ex.Message}", true);
        }

        using (doc)
        {
            var args = doc.RootElement;
            if (args.ValueKind != JsonValueKind.Object)
                return ("工具参数必须是 JSON 对象", true);

            var fingerprint = ToolInputs.Fingerprint(call.Name, args);
            var behavior = _permissions.Decide(call.Name, fingerprint, tool.IsReadOnly, kind);

            if (behavior == PermissionBehavior.Deny)
                return ($"权限被拒绝（{call.Name}: {fingerprint}）。不要重复同样的调用；请调整方案或向用户说明需要什么权限。", true);

            if (behavior == PermissionBehavior.Ask)
            {
                var decision = await askPermission(new PermissionRequest(call.Name, fingerprint, tool.IsReadOnly));
                if (decision == PermissionDecision.Deny)
                    return ($"用户拒绝了权限请求（{call.Name}: {fingerprint}）。不要重复同样的调用；请询问用户或换一种方式。", true);
                if (decision == PermissionDecision.AlwaysAllow)
                    _permissions.RememberAlways(call.Name, fingerprint);
            }

            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(TimeSpan.FromMinutes(10));
                var result = await tool.ExecuteAsync(args, toolContext, timeoutCts.Token);
                return (result.Output, result.IsError);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return ($"工具执行超时（{call.Name}）", true);
            }
            catch (ArgumentException ex)
            {
                return ($"参数错误: {ex.Message}", true);
            }
            catch (Exception ex)
            {
                return ($"工具执行异常: {ex.GetType().Name}: {ex.Message}", true);
            }
        }
    }

    /// <summary>简化版上下文压缩：超过字符阈值时，把较早的工具输出替换为占位文本，只保留最近若干条。</summary>
    private void CompactIfNeeded(Session session, Action<AgentEvent> onEvent)
    {
        var total = 0;
        foreach (var m in session.Messages)
            total += (m.Content?.Length ?? 0) + (m.ToolCalls?.Sum(c => c.ArgumentsJson.Length) ?? 0);
        if (total <= _options.CompactionThresholdChars) return;

        var toolIndexes = new List<int>();
        for (var i = 0; i < session.Messages.Count; i++)
            if (session.Messages[i].Role == ChatRole.Tool) toolIndexes.Add(i);

        var removeCount = toolIndexes.Count - _options.KeepRecentToolOutputs;
        var removed = 0;
        for (var k = 0; k < removeCount; k++)
        {
            var m = session.Messages[toolIndexes[k]];
            const string placeholder = "[compacted] 早期工具输出已被清理以节省上下文；若仍需要，请重新调用工具。";
            if (m.Content is { Length: > 80 } && !m.Content.StartsWith("[compacted]", StringComparison.Ordinal))
            {
                m.Content = placeholder;
                removed++;
            }
        }
        if (removed > 0) onEvent(new ContextCompacted(removed));
    }
}
