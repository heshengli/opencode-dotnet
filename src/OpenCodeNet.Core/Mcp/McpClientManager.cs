using System.Text.Json;
using ModelContextProtocol.Client;
using OpenCodeNet.Core.Tools;

namespace OpenCodeNet.Core.Mcp;

/// <summary>MCP 服务器配置（对齐 origin/dev packages/core/src/mcp/target.ts）。</summary>
public sealed record McpServerConfig(
    string Name,
    string Type,            // "stdio" | "http"
    string? Command = null,
    IReadOnlyList<string>? Arguments = null,
    string? Url = null,
    string? WorkingDirectory = null,
    IReadOnlyDictionary<string, string>? Environment = null);

/// <summary>把单个 MCP 工具适配为 Agent 可调用工具。</summary>
public sealed class McpBridgeTool : IAgentTool
{
    private readonly McpClientTool _tool;
    private readonly string _serverName;

    public McpBridgeTool(McpClientTool tool, string serverName)
    {
        _tool = tool;
        _serverName = serverName;
    }

    public string Name => _tool.Name;
    public bool IsReadOnly => _tool.ProtocolTool.Annotations?.ReadOnlyHint == true;
    public string Description => $"[{_serverName}] {_tool.Description ?? _tool.Title ?? _tool.Name}";

    public string ParametersJsonSchema =>
        _tool.JsonSchema.ValueKind == JsonValueKind.Undefined
            ? """{"type":"object","additionalProperties":true}"""
            : _tool.JsonSchema.GetRawText();

    public async Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken)
    {
        try
        {
            var dict = new Dictionary<string, object?>();
            if (args.ValueKind == JsonValueKind.Object)
                foreach (var p in args.EnumerateObject())
                    dict[p.Name] = p.Value.Clone();
            var result = await _tool.CallAsync(dict, cancellationToken: cancellationToken);
            var texts = result.Content?
                .Where(c => c is ModelContextProtocol.Protocol.TextContentBlock)
                .Select(c => ((ModelContextProtocol.Protocol.TextContentBlock)c).Text)
                .ToList() ?? [];
            var output = string.Join("\n", texts);
            if (result.IsError == true) return new ToolResult(output, true);
            return new ToolResult(string.IsNullOrWhiteSpace(output) ? "(MCP 工具执行完成，无文本输出)" : output);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new ToolResult($"MCP 工具 '{_serverName}/{Name}' 调用失败: {ex.Message}", true);
        }
    }
}

/// <summary>
/// 管理 MCP 服务器连接与工具桥接（对齐 origin/dev packages/core/src/mcp/client.ts + pool.ts）。
/// 支持 stdio 与 Streamable HTTP 两种传输；连接失败不影响其它服务器和内置工具。
/// </summary>
public sealed class McpClientManager : IAsyncDisposable
{
    private readonly List<(McpClient Client, IClientTransport Transport, string Name)> _connections = [];

    public IReadOnlyList<IAgentTool> Tools { get; private set; } = [];

    public async Task<IReadOnlyList<IAgentTool>> ConnectAsync(
        IEnumerable<McpServerConfig> configs, CancellationToken cancellationToken = default)
    {
        var tools = new List<IAgentTool>();
        foreach (var cfg in configs)
        {
            try
            {
                IClientTransport transport = cfg.Type.Equals("http", StringComparison.OrdinalIgnoreCase)
                    ? new HttpClientTransport(new HttpClientTransportOptions
                    {
                        Endpoint = new Uri(cfg.Url ?? ""),
                        TransportMode = HttpTransportMode.StreamableHttp,
                    })
                    : new StdioClientTransport(new StdioClientTransportOptions
                    {
                        Command = cfg.Command ?? "",
                        Arguments = cfg.Arguments?.ToList() ?? [],
                        WorkingDirectory = cfg.WorkingDirectory,
                        EnvironmentVariables = cfg.Environment is null ? null : cfg.Environment.ToDictionary(k => k.Key, k => (string?)k.Value),
                    });

                var client = await McpClient.CreateAsync(transport, cancellationToken: cancellationToken);
                _connections.Add((client, transport, cfg.Name));
                var list = await client.ListToolsAsync(cancellationToken: cancellationToken);
                foreach (var tool in list)
                    tools.Add(new McpBridgeTool(tool, cfg.Name));
            }
            catch (Exception) { /* 单个 MCP 服务器失败不影响其它 */ }
        }
        Tools = tools;
        return tools;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var (client, transport, _) in _connections)
        {
            try { await client.DisposeAsync(); } catch { }
            if (transport is IAsyncDisposable ad) { try { await ad.DisposeAsync(); } catch { } }
        }
        _connections.Clear();
    }
}
