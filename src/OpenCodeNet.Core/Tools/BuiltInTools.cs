namespace OpenCodeNet.Core.Tools;

public static class BuiltInTools
{
    /// <summary>对齐 origin/dev 的内置工具集（基础文件/shell 工具 + 扩展工具 + Code Mode execute）。</summary>
    public static IReadOnlyList<IAgentTool> CreateAll()
    {
        var background = new BackgroundWorkRegistry();
        var mediaJobs = new Media.MediaJobRegistry(background);
        return CreateTools(background, mediaJobs);
    }

    /// <summary>供 Server/CLI 复用同一后台取消与通知体系构造工具集。</summary>
    public static IReadOnlyList<IAgentTool> CreateTools(
        BackgroundWorkRegistry background, Media.MediaJobRegistry mediaJobs)
    {
        var tools = new List<IAgentTool>
        {
            new ReadTool(),
            new WriteTool(),
            new EditTool(),
            new BashTool(),
            new GlobTool(),
            new GrepTool(),
            new PatchTool(),
            new TodoWriteTool(),
            new WebFetchTool(),
            new WebSearchTool(),
            new FileDiffTool(),
            new QuestionTool(),
            new SkillTool(),
            new SessionSearchTool(),
            new SessionInterruptTool(),
            new SubagentTool(mediaJobs),
            new CancelTool(background),
            new CdTool(),
            new ClassifyTool(),
            new ArtifactTool(),
            new AutomationTool(),
            new GenerateImageTool(mediaJobs),
            new GenerateVideoTool(mediaJobs),
            // 剩余 parity 工具面（对齐 origin/dev mcp-resource / mcp-events / opencode / cross-session / machine）
            new ListMcpResourcesTool(),
            new ReadMcpResourceTool(),
            new ListMcpEventsTool(),
            new OpenCodeRenameTool(),
            new OpenCodeMoveTool(),
            new OpenCodeWorktreeTools.Create(),
            new OpenCodeWorktreeTools.List(),
            new OpenCodeWorktreeTools.Remove(),
            new OpenCodeModelsTool(),
            new CrossSessionCreateTool(),
            new CrossSessionPromptTool(),
            new MachineTools.List(),
            new MachineTools.Copy(),
            new MachineTools.Move(),
            new MachineTools.Forward(),
            new MachineTools.Unforward(),
            // Code Mode 子代理结构化输出工具（仅带 schema marker 的 agent 子会话可用）
            new Codemode.StructuredOutputTool(),
        };
        ToolRegistry? registry = null;
        tools.Add(new Codemode.CodeModeExecuteTool(() => registry ??= new ToolRegistry(tools)));
        return tools;
    }

    /// <summary>内置工具 + 配置中的 MCP 服务器工具（对齐 origin/dev location-scoped tool registration）。
    /// 调用方需在使用完毕后 DisposeAsync 以关闭 MCP 连接。</summary>
    public static async Task<ToolBundle> CreateAllWithMcpAsync(
        string workspaceRoot, CancellationToken cancellationToken = default)
    {
        var all = new List<IAgentTool>(CreateAll());
        Mcp.McpClientManager? mcp = null;
        var servers = Config.ConfigLoader.LoadMcpServers(workspaceRoot);
        if (servers.Count > 0)
        {
            mcp = new Mcp.McpClientManager();
            all.AddRange(await mcp.ConnectAsync(servers, cancellationToken));
        }
        return new ToolBundle(all, mcp);
    }
}

public sealed class ToolBundle : IAsyncDisposable
{
    public IReadOnlyList<IAgentTool> Tools { get; }
    private readonly Mcp.McpClientManager? _mcp;

    public ToolBundle(IReadOnlyList<IAgentTool> tools, Mcp.McpClientManager? mcp = null)
    {
        Tools = tools;
        _mcp = mcp;
    }

    public async ValueTask DisposeAsync()
    {
        if (_mcp is not null) await _mcp.DisposeAsync();
    }
}
