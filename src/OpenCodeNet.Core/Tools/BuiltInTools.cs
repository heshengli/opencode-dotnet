namespace OpenCodeNet.Core.Tools;

public static class BuiltInTools
{
    /// <summary>对齐 origin/dev 的内置工具集（基础文件/shell 工具 + 扩展工具 + Code Mode execute）。</summary>
    public static IReadOnlyList<IAgentTool> CreateAll()
    {
        var background = new BackgroundWorkRegistry();
        var mediaJobs = new Media.MediaJobRegistry(background);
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
            new SubagentTool(),
            new CancelTool(background),
            new CdTool(),
            new ClassifyTool(),
            new ArtifactTool(),
            new AutomationTool(),
            new GenerateImageTool(mediaJobs),
            new GenerateVideoTool(mediaJobs),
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
