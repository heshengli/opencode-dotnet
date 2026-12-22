using OpenCodeNet.Core.Chat;

namespace OpenCodeNet.Core.Loop;

/// <summary>Agent 循环对外发出的事件（CLI 用它打印进度，测试用它断言，未来可接 OTel/AG-UI）。</summary>
public abstract record AgentEvent;

public sealed record StepStarted(int Step) : AgentEvent;

public sealed record AssistantMessage(string Text) : AgentEvent;

/// <summary>流式模型返回的文本增量；UI 可把同一条消息气泡逐段追加。</summary>
public sealed record AssistantDelta(string Text) : AgentEvent;

public sealed record ToolCallStarted(string Name, string ArgsJson) : AgentEvent;

public sealed record ToolCallFinished(string Name, string OutputPreview, bool IsError) : AgentEvent;

public sealed record ContextCompacted(int RemovedToolOutputs) : AgentEvent;

public sealed class AgentLoopOptions
{
    public int MaxSteps { get; init; } = 30;

    /// <summary>模型实现 IStreamingChatModel 时是否走流式路径；关闭后统一走 CompleteAsync。</summary>
    public bool EnableStreaming { get; init; } = true;

    /// <summary>单条工具结果回填给模型的最大字符数（防止一次输出撑爆上下文）。</summary>
    public int MaxToolResultChars { get; init; } = 20_000;

    /// <summary>会话总字符数超过此阈值时，清理较早的工具输出（简化版上下文压缩）。</summary>
    public int CompactionThresholdChars { get; init; } = 300_000;

    /// <summary>压缩时保留最近多少条工具输出不清理。</summary>
    public int KeepRecentToolOutputs { get; init; } = 6;

    /// <summary>按顺序执行的横切中间件；默认空，行为与 v0.7 之前完全一致。</summary>
    public IReadOnlyList<AgentMiddleware> Middlewares { get; init; } = [];
}

public sealed record AgentRunResult(string FinalText, int Steps, bool HitMaxSteps, TokenUsage TotalUsage, bool Failed = false);
