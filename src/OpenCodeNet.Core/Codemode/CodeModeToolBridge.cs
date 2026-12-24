using System.Text.Json;
using OpenCodeNet.Core.Tools;

namespace OpenCodeNet.Core.Codemode;

/// <summary>把现有 IAgentTool 注册表桥接为 Code Mode 工具规格，并把 execute 暴露回 AgentLoop。</summary>
public static class CodeModeToolBridge
{
    /// <summary>默认排除的工具（避免 Code Mode 递归调用自身）。</summary>
    public static IReadOnlyList<CodeModeToolSpec> Specs(ToolRegistry registry, ToolContext context, params string[] exclude)
    {
        var skip = new HashSet<string>(exclude, StringComparer.OrdinalIgnoreCase) { "execute" };
        return registry.All
            .Where(t => !skip.Contains(t.Name))
            .Select(t => new CodeModeToolSpec(
                Path: t.Name,
                Description: t.Description,
                InputJsonSchema: t.ParametersJsonSchema,
                Execute: (args, _, ct) => ExecuteTool(t, args, context, ct),
                Durability: t.IsReadOnly ? CodeModeToolDurability.Idempotent : CodeModeToolDurability.Plain))
            .ToList();
    }

    private static async Task<object?> ExecuteTool(IAgentTool tool, JsonElement args, ToolContext context, CancellationToken ct)
    {
        var result = await tool.ExecuteAsync(args, context, ct).ConfigureAwait(false);
        if (result.IsError)
            throw new CodeModeHostException(CodeModeDiagnosticKind.ToolFailure, result.Output, tool.Name);
        return result.Output;
    }

    /// <summary>构造可用的 Code Mode 运行时：注入全部注册工具（排除自身）、sessionID、可选 fetch 与钩子。</summary>
    public static CodeModeRuntime CreateRuntime(
        ToolRegistry registry,
        ToolContext context,
        CodeModeLimits? limits = null,
        CodeModeHooks? hooks = null,
        Func<string, CancellationToken, Task<object?>>? fetch = null,
        bool fullMode = false,
        string? buildFingerprint = null,
        IEnumerable<string>? extensions = null,
        ICodeModeAgentsImplementation? agents = null) =>
        new(Specs(registry, context), limits, hooks, context.SessionId, fetch, fullMode,
            buildFingerprint, extensions, agents);

    /// <summary>为 system prompt 渲染 Code Mode 目录指令；若未注册 execute 工具则返回 null。</summary>
    public static string? RenderInstructions(
        ToolRegistry registry, string workspaceRoot, string agent = "build", string sessionId = "") =>
        registry.Get("execute") is CodeModeExecuteTool execute
            ? execute.RenderInstructions(new ToolContext
            {
                WorkspaceRoot = workspaceRoot,
                Agent = agent,
                SessionId = sessionId,
            })
            : null;
}

/// <summary>
/// 模型可见的 `execute` 工具：在受控 Code Mode 运行时内执行 JavaScript 编排多个工具调用。
/// 对齐 origin/dev packages/core/src/codemode/tool.ts 的 execute 工具。
/// </summary>
public sealed class CodeModeExecuteTool : IAgentTool
{
    private readonly Func<ToolRegistry> _registryFactory;
    private readonly CodeModeLimits _limits;
    private readonly CodeModeHooks _hooks;
    private readonly Func<string, CancellationToken, Task<object?>>? _fetch;
    private readonly bool _fullMode;
    private readonly Func<ToolContext, ICodeModeAgentsImplementation?> _agentsFactory;

    public const string InputSchema = """
        {
          "type": "object",
          "properties": {
            "code": { "type": "string", "description": "Plain JavaScript to run in the confined Code Mode runtime (no code fence)" },
            "timeout": { "type": "integer", "description": "Optional execution timeout in milliseconds" }
          },
          "required": ["code"]
        }
        """;

    public CodeModeExecuteTool(
        ToolRegistry registry,
        CodeModeLimits? limits = null,
        CodeModeHooks? hooks = null,
        Func<string, CancellationToken, Task<object?>>? fetch = null,
        bool fullMode = false,
        Func<ToolContext, ICodeModeAgentsImplementation?>? agentsFactory = null)
        : this(() => registry, limits, hooks, fetch, fullMode, agentsFactory) { }

    /// <summary>延迟获取注册表，便于 BuiltInTools.CreateAll() 自引用注册。</summary>
    public CodeModeExecuteTool(
        Func<ToolRegistry> registryFactory,
        CodeModeLimits? limits = null,
        CodeModeHooks? hooks = null,
        Func<string, CancellationToken, Task<object?>>? fetch = null,
        bool fullMode = false,
        Func<ToolContext, ICodeModeAgentsImplementation?>? agentsFactory = null)
    {
        _registryFactory = registryFactory;
        _limits = limits ?? new CodeModeLimits();
        _hooks = hooks ?? new CodeModeHooks();
        _fetch = fetch;
        _fullMode = fullMode;
        _agentsFactory = agentsFactory ?? CodeModeAgentsResolver.ForContext;
    }

    public string Name => "execute";
    public bool IsReadOnly => false;
    public string Description => _fullMode
        ? "Run JavaScript in a confined Code Mode runtime to work with files and data, script tool calls and HTTP requests, and compose results."
        : "Run JavaScript in a confined Code Mode runtime to script tool calls and HTTP requests and compose their results.";

    public string ParametersJsonSchema => InputSchema;

    /// <summary>模型可见的完整指令（含动态工具目录）；供 PromptBuilder 注入。</summary>
    public string RenderInstructions(ToolContext context) =>
        CodeModeToolBridge.CreateRuntime(_registryFactory(), context, _limits, _hooks, _fetch, _fullMode,
            agents: _agentsFactory(context)).RenderInstructions();

    public async Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken)
    {
        string? code = null;
        int? timeout = null;
        if (args.ValueKind == JsonValueKind.Object)
        {
            if (args.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String) code = c.GetString();
            if (args.TryGetProperty("timeout", out var t) && t.ValueKind == JsonValueKind.Number && t.TryGetInt32(out var ms))
                timeout = ms;
        }
        if (string.IsNullOrWhiteSpace(code))
            return new ToolResult("execute 缺少必填参数 'code'", IsError: true);

        var limits = timeout is > 0 ? _limits with { TimeoutMs = timeout.Value } : _limits;
        var runtime = CodeModeToolBridge.CreateRuntime(_registryFactory(), context, limits, _hooks, _fetch, _fullMode,
            agents: _agentsFactory(context));
        var result = await runtime.ExecuteAsync(code, context.CallId, cancellationToken).ConfigureAwait(false);
        return new ToolResult(Format(result), IsError: !result.Ok);
    }

    private static string Format(CodeModeResult result)
    {
        using var doc = JsonSerializer.SerializeToDocument(new
        {
            ok = result.Ok,
            value = result.Value,
            error = result.Error,
            warnings = result.Warnings,
            logs = result.Logs,
            truncated = result.Truncated,
            toolCalls = result.ToolCalls?.Select(c => new { c.Key, c.Path, c.Status, c.Error }),
        }, new JsonSerializerOptions { WriteIndented = false });
        return doc.RootElement.GetRawText();
    }
}
