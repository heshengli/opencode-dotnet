using OpenCodeNet.Core.Agents;
using OpenCodeNet.Core.Tools;

namespace OpenCodeNet.Core.Services;

public sealed record AgentInfo(
    string Name,
    AgentKind Kind,
    string Description,
    IReadOnlyList<string> Tools);

/// <summary>
/// 对应 OpenCode schema/agent + /api/agent 的轻量版本：
/// 把 build/plan 两个内置 agent 暴露为可查询的服务。
/// </summary>
public sealed class AgentService
{
    private readonly IReadOnlyList<AgentInfo> _agents;

    public AgentService()
    {
        var tools = new ToolRegistry(BuiltInTools.CreateAll());
        _agents =
        [
            new AgentInfo(
                "build",
                AgentKind.Build,
                "Full access to all built-in tools, subject to permission policy.",
                tools.Specs(AgentKind.Build).Select(t => t.Name).ToList()),
            new AgentInfo(
                "plan",
                AgentKind.Plan,
                "Read-only analysis: read/search tools only, no writes and no shell.",
                tools.Specs(AgentKind.Plan).Select(t => t.Name).ToList()),
        ];
    }

    public IReadOnlyList<AgentInfo> List() => _agents;

    public AgentInfo? Get(string name) =>
        _agents.FirstOrDefault(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase));
}
