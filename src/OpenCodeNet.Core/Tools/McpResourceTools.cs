using System.Text.Json;
using OpenCodeNet.Core.Media;

namespace OpenCodeNet.Core.Tools;

/// <summary>对齐 origin/dev mcp-resource.ts：列出 MCP 资源与模板，过滤 ui:// 视图。</summary>
public sealed class ListMcpResourcesTool : IAgentTool
{
    public string Name => "list_mcp_resources";
    public bool IsReadOnly => true;

    public string Description =>
        "List documents, records, and other data exposed by MCP servers. Use this when the user refers to something " +
        "that is not a local file, such as a URI with a custom scheme, then load a match with read_mcp_resource. " +
        "Templates are resources addressed by a parameter such as a record ID; fill in uriTemplate placeholders before reading.";

    public string ParametersJsonSchema => """
    {
      "type": "object",
      "properties": {
        "server": { "type": "string", "description": "MCP server name as configured. Omit to list every server." }
      },
      "additionalProperties": false
    }
    """;

    public Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken)
    {
        var host = ParityToolServices.Resolve(context.Services)?.McpResources ?? new EmptyMcpResourceHost();
        var server = JsonArgs.OptionalString(args, "server");
        var (resources, templates) = host.Catalog(server);
        var output = new
        {
            resources = resources.Where(r => !r.Uri.StartsWith("ui://", StringComparison.Ordinal)),
            templates = templates.Where(t => !t.UriTemplate.StartsWith("ui://", StringComparison.Ordinal)),
        };
        return Task.FromResult(new ToolResult(JsonSerializer.Serialize(output, new JsonSerializerOptions(JsonSerializerDefaults.Web))));
    }
}

/// <summary>对齐 origin/dev mcp-resource.ts：按 server + URI 读取 MCP 资源，媒体内容以 data URL 呈现。</summary>
public sealed class ReadMcpResourceTool : IAgentTool
{
    private static readonly HashSet<string> MediaMimes = new(MediaMime.Extensions.Keys, StringComparer.OrdinalIgnoreCase);

    public string Name => "read_mcp_resource";
    public bool IsReadOnly => true;

    public string Description =>
        "Read one MCP resource by server and URI. Not for local files. Always return the full contents rather than " +
        "slicing or filtering them; oversized output is truncated automatically and the full content is saved to a " +
        "file you can read. Images and PDFs are shown to you directly.";

    public string ParametersJsonSchema => """
    {
      "type": "object",
      "properties": {
        "server": { "type": "string", "description": "The server field of the discovered resource." },
        "uri": { "type": "string", "description": "Exact resource URI from discovery, an expanded uriTemplate, or the user." }
      },
      "required": ["server", "uri"],
      "additionalProperties": false
    }
    """;

    public Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken)
    {
        var server = JsonArgs.RequireString(args, "server");
        var uri = JsonArgs.RequireString(args, "uri");

        // skill://<id>/<file> 是技能文件而非 MCP 资源
        if (uri.StartsWith("skill://", StringComparison.OrdinalIgnoreCase))
        {
            var rest = uri["skill://".Length..];
            var slash = rest.IndexOf('/');
            var id = slash > 0 ? rest[..slash] : rest;
            return Task.FromResult(new ToolResult(
                $"{uri} is a file of skill {id}, not an MCP resource. Read it with the read tool at that exact path.", true));
        }

        var host = ParityToolServices.Resolve(context.Services)?.McpResources ?? new EmptyMcpResourceHost();
        var resource = host.ReadResource(server, uri);
        if (resource is null)
            return Task.FromResult(new ToolResult($"MCP server \"{server}\" is not connected or does not expose resources", true));

        var content = new List<object>();
        var hasMedia = false;
        foreach (var part in resource)
        {
            if (part.Text is not null)
                content.Add(new { type = "text", text = $"[Resource {part.Uri}]\n{part.Text}" });
            else if (part.MimeType is not null && part.BlobBase64 is not null)
            {
                var mime = MediaMime.Essence(part.MimeType);
                if (MediaMimes.Contains(mime))
                {
                    hasMedia = true;
                    content.Add(new { type = "text", text = $"[Resource {part.Uri} ({mime})]" });
                    content.Add(new { type = "file", uri = $"data:{mime};base64,{part.BlobBase64}", mime });
                }
            }
        }
        var output = JsonSerializer.Serialize(new { contents = resource }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        return Task.FromResult(new ToolResult(hasMedia
            ? JsonSerializer.Serialize(content, new JsonSerializerOptions(JsonSerializerDefaults.Web))
            : output));
    }
}

/// <summary>对齐 origin/dev mcp-events.ts：列出 MCP 服务器可推送事件供自动化触发器使用。</summary>
public sealed class ListMcpEventsTool : IAgentTool
{
    public string Name => "list_mcp_events";
    public bool IsReadOnly => true;

    public string Description => "List the events an MCP server sends. Use one as an automation's event trigger.";

    public string ParametersJsonSchema => """
    {
      "type": "object",
      "properties": {
        "server": { "type": "string", "description": "MCP server name as configured" }
      },
      "required": ["server"],
      "additionalProperties": false
    }
    """;

    public Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken)
    {
        var server = JsonArgs.RequireString(args, "server");
        var host = ParityToolServices.Resolve(context.Services)?.McpResources ?? new EmptyMcpResourceHost();
        var events = host.Events(server);
        if (events is null)
            return Task.FromResult(new ToolResult($"MCP server \"{server}\" is not connected or sends no events", true));
        var output = new
        {
            events = events.Where(e => e.Push).Select(e => new
            {
                server = e.Server,
                @event = e.Event,
                e.Description,
                args = e.Args,
                data = e.Data,
            }),
        };
        return Task.FromResult(new ToolResult(JsonSerializer.Serialize(output, new JsonSerializerOptions(JsonSerializerDefaults.Web))));
    }
}
