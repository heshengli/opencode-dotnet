using OpenCodeNet.Core.Agents;
using OpenCodeNet.Core.Chat;
using OpenCodeNet.Core.Config;
using OpenCodeNet.Core.Loop;
using OpenCodeNet.Core.Media;
using OpenCodeNet.Core.Protocol;
using OpenCodeNet.Core.Permissions;
using OpenCodeNet.Core.Providers;
using OpenCodeNet.Core.Sessions;
using OpenCodeNet.Core.Tools;

namespace OpenCodeNet.Server;

/// <summary>
/// 服务端运行 AgentLoop 的装配层。对应 OpenCode server handlers + core session 执行部分。
/// 无交互式权限 UI：服务端模式默认拒绝需要询问的写操作。
/// </summary>
public sealed class ServerAgentRunner
{
    private readonly ServerWorkspace _workspace;
    private readonly ServerEventBus _bus;
    private readonly MediaJobRegistry? _mediaJobs;

    public ServerAgentRunner(ServerWorkspace workspace, ServerEventBus bus, MediaJobRegistry? mediaJobs = null)
    {
        _workspace = workspace;
        _bus = bus;
        _mediaJobs = mediaJobs;
    }

    public async Task<AgentRunResult> RunAsync(
        Session session,
        AgentKind kind,
        string input,
        CancellationToken cancellationToken = default)
    {
        var config = ConfigLoader.Load(_workspace.Root);
        var baseUrl = ResolveWithEnv("OPENAI_BASE_URL", config.BaseUrl, "https://api.openai.com/v1");
        var modelName = ResolveWithEnv("OPENCODE_MODEL", session.Model ?? config.Model, "");
        if (string.IsNullOrWhiteSpace(modelName))
            throw new InvalidOperationException("服务端未配置模型：设置 OPENCODE_MODEL 或 opencode-net.json");

        var apiKeyEnv = string.IsNullOrWhiteSpace(config.ApiKeyEnv) ? "OPENAI_API_KEY" : config.ApiKeyEnv;
        var apiKey = Environment.GetEnvironmentVariable(apiKeyEnv);
        var isLocal = baseUrl.Contains("localhost", StringComparison.OrdinalIgnoreCase) ||
                      baseUrl.Contains("127.0.0.1", StringComparison.Ordinal);
        if (string.IsNullOrEmpty(apiKey) && !isLocal)
            throw new InvalidOperationException($"服务端缺少 API Key：{apiKeyEnv}");

        var handler = new HttpClientHandler { UseProxy = !isLocal };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(180) };
        IChatModel model = new OpenAiCompatibleModel(http, new OpenAiModelOptions
        {
            BaseUrl = baseUrl,
            ApiKey = apiKey,
            Model = modelName,
            Temperature = config.Temperature,
        });

        var tools = new ToolRegistry(BuiltInTools.CreateAll());
        var permissions = PermissionService.FromConfig(
            config.Permission,
            new PermissionRuleStore(_workspace.Root).List());
        var options = new AgentLoopOptions { MaxSteps = config.MaxSteps ?? 30 };
        var mediaServices = MediaToolServices.CreateProvider(jobs: _mediaJobs, workspace: _workspace.Root);
        var loop = new AgentLoop(model, tools, permissions, _workspace.Root, options, mediaServices);
        var prompt = PromptBuilder.Build(kind, _workspace.Root, ConfigLoader.LoadAgentsMd(_workspace.Root), OpenCodeNet.Core.Codemode.CodeModeToolBridge.RenderInstructions(tools, _workspace.Root, kind.ToString().ToLowerInvariant(), session.Id));

        session.Model = modelName;
        session.AgentKind = kind;
        session.Messages.Add(ChatMessage.User(input));

        return await loop.RunAsync(
            session,
            kind,
            prompt,
            _ => Task.FromResult(PermissionDecision.Deny),
            ev => PublishAsync(session.Id, ev).AsTask().FireAndForget(),
            cancellationToken);
    }

    private ValueTask PublishAsync(string sessionId, AgentEvent ev)
    {
        var (type, payload) = ev switch
        {
            StepStarted e => (EventCatalog.StepStarted, (object)new { sessionId, e.Step }),
            AssistantDelta e => (EventCatalog.AssistantDelta, (object)new { sessionId, e.Text }),
            AssistantMessage e => (EventCatalog.AssistantMessage, (object)new { sessionId, e.Text }),
            ToolCallStarted e => (EventCatalog.ToolCallStarted, (object)new { sessionId, e.Name, args = e.ArgsJson }),
            ToolCallFinished e => (EventCatalog.ToolCallFinished, (object)new { sessionId, e.Name, e.IsError, output = e.OutputPreview }),
            ContextCompacted e => (EventCatalog.ContextCompacted, (object)new { sessionId, e.RemovedToolOutputs }),
            _ => ("agent.event", (object)new { sessionId, ev = ev.ToString() }),
        };
        return _bus.PublishAsync(EventEnvelope.Ephemeral(type, payload));
    }

    private static string ResolveWithEnv(string envName, string? configured, string fallback)
    {
        var env = Environment.GetEnvironmentVariable(envName);
        if (!string.IsNullOrWhiteSpace(env)) return env;
        return string.IsNullOrWhiteSpace(configured) ? fallback : configured;
    }
}

internal static class FireAndForgetExtensions
{
    public static void FireAndForget(this Task task) => _ = task.ContinueWith(
        t => _ = t.Exception,
        TaskContinuationOptions.OnlyOnFaulted);
}
