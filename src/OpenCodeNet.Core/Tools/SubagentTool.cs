using System.Text.Json;
using OpenCodeNet.Core.Media;

namespace OpenCodeNet.Core.Tools;

/// <summary>
/// 对齐 origin/dev subagent.ts：在子会话中后台启动专门子代理，立即返回 sessionID，
/// 完成时通过 &lt;background-result kind="subagent"&gt; 通知；支持 follow-up、深度限制、
/// agent 校验、权限指纹与关闭的 Code Mode 子代理拒绝。
/// </summary>
public sealed class SubagentTool : IAgentTool
{
    private readonly MediaJobRegistry? _fallbackJobs;

    public SubagentTool(MediaJobRegistry? jobs = null) => _fallbackJobs = jobs;

    public string Name => "subagent";
    public bool IsReadOnly => false;

    public string Description =>
        "Spawns an agent in a child session to work on the specified task. Subagents always run in the background: " +
        "the call returns immediately with a sessionID, and you receive a `<background-result kind=\"subagent\">` message " +
        "when the child goes idle. Keep working on non-overlapping tasks; do not sleep, poll, or proactively check on " +
        "the child's progress. Pass the returned sessionID to continue that specific child conversation.";

    public string ParametersJsonSchema => """
    {
      "type": "object",
      "properties": {
        "agent": { "type": "string", "description": "The type of specialized agent to use for this task." },
        "description": { "type": "string", "description": "A short 3-5 word label for the task, displayed to the user" },
        "prompt": { "type": "string", "description": "The task for the subagent to perform" },
        "model": { "type": "string", "description": "Optional providerID/modelID or providerID/modelID#variant; only when the user asks for a specific chat model." },
        "sessionID": { "type": "string", "description": "Send a follow-up to an existing subagent, running or finished. Omit to start a new one." }
      },
      "required": ["agent", "description", "prompt"],
      "additionalProperties": false
    }
    """;

    /// <summary>对齐 origin/dev SubagentTool.backgroundResult。</summary>
    public static string BackgroundResult(string sessionId) => string.Join("\n",
        $"The subagent is working in the background (sessionID: {sessionId}). You will receive a <background-result kind=\"subagent\"> message when it goes idle.",
        "DO NOT sleep, poll, proactively check on its progress, or duplicate this subagent's work.",
        "Work on non-overlapping tasks, or briefly tell the user what you launched and end your response.",
        "To send it follow-ups or change its instructions while it runs, call subagent again with this sessionID.");

    public async Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken)
    {
        var agent = JsonArgs.RequireString(args, "agent");
        var description = JsonArgs.RequireString(args, "description");
        var prompt = JsonArgs.RequireString(args, "prompt");
        var existingId = JsonArgs.OptionalString(args, "sessionID");
        var requestedModel = JsonArgs.OptionalString(args, "model");

        if (requestedModel is not null && MediaModelRef.TryParse(requestedModel) is null)
            return new ToolResult($"Invalid model \"{requestedModel}\". Use \"providerID/modelID\" or \"providerID/modelID#variant\".", true);

        var services = ParityToolServices.Resolve(context.Services);
        var jobs = _fallbackJobs ?? new MediaJobRegistry();
        var host = services?.Subagents ?? new LocalSubagentHost(context.WorkspaceRoot);

        // 深度限制（对齐 origin/dev SubagentDepth.reached）
        if (host.DepthOf(context.SessionId) >= host.MaxDepth)
            return new ToolResult($"Subagent depth limit reached ({host.MaxDepth}). Increase \"experimental.subagent_depth\" to allow nested subagents.", true);

        var info = host.Agents.FirstOrDefault(a => a.Id.Equals(agent, StringComparison.OrdinalIgnoreCase) ||
                                                   a.Name.Equals(agent, StringComparison.OrdinalIgnoreCase));
        if (info is null) return new ToolResult($"Unknown agent: {agent}", true);
        if (info.Primary) return new ToolResult($"Agent {agent} cannot run as a subagent", true);

        SubagentSession? existing = null;
        if (!string.IsNullOrWhiteSpace(existingId))
        {
            existing = await host.GetAsync(existingId, cancellationToken);
            if (existing is null) return new ToolResult($"Subagent session not found: {existingId}", true);
            if (existing.ParentId != context.SessionId)
                return new ToolResult($"Session {existing.Id} is not a child of the current session", true);
            if (existing.Closed)
                return new ToolResult($"Session {existing.Id} is a closed Code Mode agent() child and can't be continued. Start a new subagent instead (omit sessionID).", true);
        }

        if (existing is not null)
        {
            var switched = !existing.Agent.Equals(info.Id, StringComparison.OrdinalIgnoreCase);
            var switchModel = requestedModel ?? (switched ? info.Model : null);
            if (switched || switchModel is not null)
                await host.SwitchAsync(existing.Id, switched ? info.Id : null, switchModel, cancellationToken);
        }

        var child = existing ?? await host.CreateAsync(
            new SubagentLaunch(context.SessionId, info.Id, description, prompt, requestedModel), cancellationToken);

        var deliver = existing is null
            ? "You are a subagent spawned by another session.\n" + prompt
            : prompt;
        var modelName = requestedModel ?? child.Model ?? info.Model ?? "inherited";

        var alreadyRunning = existing is not null && jobs.Get(existing.Id)?.State == "running";
        if (!alreadyRunning)
        {
            jobs.Start(child.Id, "subagent", description, child.Id, modelName,
                ct => host.ExecuteAsync(child, deliver, ct));
        }
        else
        {
            _ = host.ExecuteAsync(child, deliver, cancellationToken);
        }

        return new ToolResult(BackgroundResult(child.Id));
    }
}
