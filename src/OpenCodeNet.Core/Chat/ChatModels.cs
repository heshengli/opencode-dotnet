namespace OpenCodeNet.Core.Chat;

public enum ChatRole
{
    System,
    User,
    Assistant,
    Tool,
}

/// <summary>模型发起的一次工具调用请求。</summary>
public sealed class ToolCall
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string ArgumentsJson { get; set; } = "{}";
}

/// <summary>对话消息。工具结果通过 Role=Tool + ToolCallId 关联到对应的调用。</summary>
public sealed class ChatMessage
{
    public ChatRole Role { get; set; }
    public string? Content { get; set; }
    public List<ToolCall>? ToolCalls { get; set; }
    public string? ToolCallId { get; set; }
    public string? ToolName { get; set; }

    public static ChatMessage System(string content) => new() { Role = ChatRole.System, Content = content };

    public static ChatMessage User(string content) => new() { Role = ChatRole.User, Content = content };

    public static ChatMessage Assistant(string? content, List<ToolCall>? toolCalls = null) =>
        new() { Role = ChatRole.Assistant, Content = content, ToolCalls = toolCalls is { Count: > 0 } ? toolCalls : null };

    public static ChatMessage ToolResult(string callId, string toolName, string content) =>
        new() { Role = ChatRole.Tool, ToolCallId = callId, ToolName = toolName, Content = content };
}

/// <summary>提供给模型的工具规格（名称 + 描述 + JSON Schema）。描述本身就是 prompt 的一部分。</summary>
public sealed record ToolSpec(string Name, string Description, string ParametersJsonSchema);

public sealed record TokenUsage(int InputTokens, int OutputTokens);

/// <summary>一次模型调用的结果：文本、工具调用（0..N 个）、用量。</summary>
public sealed record AssistantTurn(string? Text, IReadOnlyList<ToolCall> ToolCalls, TokenUsage? Usage);

/// <summary>模型抽象。对应 Microsoft.Extensions.AI 的 IChatClient（这里为实现教学版，零第三方依赖）。</summary>
public interface IChatModel
{
    Task<AssistantTurn> CompleteAsync(
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<ToolSpec> tools,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// 可选流式扩展：支持 SSE 增量返回文本的模型实现它。
/// Harness 通过能力检测决定是否走流式；不支持的模型仍走 IChatModel.CompleteAsync。
/// </summary>
public interface IStreamingChatModel : IChatModel
{
    Task<AssistantTurn> StreamAsync(
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<ToolSpec> tools,
        Action<string> onDelta,
        CancellationToken cancellationToken = default);
}

public sealed class ModelHttpException : Exception
{
    public int StatusCode { get; }
    public string? ErrorCode { get; }

    public ModelHttpException(int statusCode, string message, string? errorCode = null) : base(message)
    {
        StatusCode = statusCode;
        ErrorCode = errorCode;
    }
}
