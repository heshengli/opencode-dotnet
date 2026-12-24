using System.Text.Json;

namespace OpenCodeNet.Core.Tools;

/// <summary>对齐 origin/dev opencode.ts：重命名当前或指定会话。</summary>
public sealed class OpenCodeRenameTool : IAgentTool
{
    public string Name => "opencode.rename";
    public bool IsReadOnly => false;
    public string Description => "Rename a session, or omit sessionID to rename the current session. Use a short, specific title.";
    public string ParametersJsonSchema => """
    {
      "type": "object",
      "properties": {
        "sessionID": { "type": "string", "description": "Omit to rename the current session." },
        "title": { "type": "string", "minLength": 1, "description": "New session title." }
      },
      "required": ["title"],
      "additionalProperties": false
    }
    """;

    public Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken)
    {
        var title = JsonArgs.RequireString(args, "title").Trim();
        if (title.Length == 0) return Task.FromResult(new ToolResult("Session title must not be empty", true));
        var sessionId = JsonArgs.OptionalString(args, "sessionID") ?? context.SessionId;
        var host = ParityToolServices.Resolve(context.Services)?.SessionAdmin
                   ?? new LocalSessionAdminHost(context.WorkspaceRoot);
        if (!host.Rename(sessionId, title, out var error))
            return Task.FromResult(new ToolResult($"Unable to rename session {sessionId}: {error}", true));
        return Task.FromResult(new ToolResult($"Renamed session {sessionId} to {title}."));
    }
}

/// <summary>对齐 origin/dev opencode.ts：把会话移动到另一个目录。</summary>
public sealed class OpenCodeMoveTool : IAgentTool
{
    public string Name => "opencode.session.move";
    public bool IsReadOnly => false;
    public string Description =>
        "Move a session to another directory, or omit sessionID to move the current session. " +
        "The current session moves at the next safe boundary.";
    public string ParametersJsonSchema => """
    {
      "type": "object",
      "properties": {
        "sessionID": { "type": "string", "description": "Omit to move the current session." },
        "directory": { "type": "string", "minLength": 1, "description": "Destination directory, relative or absolute." }
      },
      "required": ["directory"],
      "additionalProperties": false
    }
    """;

    public Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken)
    {
        var directory = JsonArgs.RequireString(args, "directory").Trim();
        var sessionId = JsonArgs.OptionalString(args, "sessionID") ?? context.SessionId;
        var host = ParityToolServices.Resolve(context.Services)?.SessionAdmin
                   ?? new LocalSessionAdminHost(context.WorkspaceRoot);
        var full = Path.IsPathRooted(directory)
            ? Path.GetFullPath(directory)
            : Path.GetFullPath(Path.Combine(context.WorkspaceRoot, directory));
        if (!host.Move(sessionId, full, out var error))
            return Task.FromResult(new ToolResult($"Unable to move session to {directory}: {error}", true));
        return Task.FromResult(new ToolResult($"Moved session {sessionId} to {full}."));
    }
}

/// <summary>对齐 origin/dev opencode.ts worktree_create / worktree_list / worktree_remove。</summary>
public sealed class OpenCodeWorktreeTools
{
    public sealed class Create : IAgentTool
    {
        public string Name => "opencode.worktree_create";
        public bool IsReadOnly => false;
        public string Description => "Create a named worktree. Returns its directory.";
        public string ParametersJsonSchema => """
        {
          "type": "object",
          "properties": { "name": { "type": "string", "minLength": 1, "description": "Worktree name." } },
          "required": ["name"],
          "additionalProperties": false
        }
        """;

        public Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken)
        {
            var name = JsonArgs.RequireString(args, "name").Trim();
            if (name.Length == 0) return Task.FromResult(new ToolResult("Worktree name must not be empty", true));
            var host = ParityToolServices.Resolve(context.Services)?.SessionAdmin ?? new LocalSessionAdminHost(context.WorkspaceRoot);
            var (ok, dir, error) = host.WorktreeCreate(name);
            return Task.FromResult(ok
                ? new ToolResult($"Created worktree in {dir}.")
                : new ToolResult($"Unable to create worktree {name}: {error}", true));
        }
    }

    public sealed class List : IAgentTool
    {
        public string Name => "opencode.worktree_list";
        public bool IsReadOnly => true;
        public string Description => "List a repository's worktrees.";
        public string ParametersJsonSchema => """{"type":"object","properties":{},"additionalProperties":false}""";

        public Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken)
        {
            var host = ParityToolServices.Resolve(context.Services)?.SessionAdmin ?? new LocalSessionAdminHost(context.WorkspaceRoot);
            var (ok, worktrees, error) = host.WorktreeList();
            return Task.FromResult(ok
                ? new ToolResult(JsonSerializer.Serialize(new { worktrees }, new JsonSerializerOptions(JsonSerializerDefaults.Web)))
                : new ToolResult($"Unable to list worktrees: {error}", true));
        }
    }

    public sealed class Remove : IAgentTool
    {
        public string Name => "opencode.worktree_remove";
        public bool IsReadOnly => false;
        public string Description => "Remove a worktree. The directory identifies the worktree to remove.";
        public string ParametersJsonSchema => """
        {
          "type": "object",
          "properties": {
            "directory": { "type": "string", "minLength": 1, "description": "Absolute path of the worktree to remove." },
            "force": { "type": "boolean", "description": "Discard modified and untracked files. Only when user confirmed." }
          },
          "required": ["directory"],
          "additionalProperties": false
        }
        """;

        public Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken)
        {
            var directory = JsonArgs.RequireString(args, "directory").Trim();
            var force = JsonArgs.OptionalBool(args, "force");
            var host = ParityToolServices.Resolve(context.Services)?.SessionAdmin ?? new LocalSessionAdminHost(context.WorkspaceRoot);
            var (ok, error) = host.WorktreeRemove(directory, force);
            return Task.FromResult(ok
                ? new ToolResult($"Removed worktree {directory}.")
                : new ToolResult($"Unable to remove worktree {directory}: {error}", true));
        }
    }
}

/// <summary>
/// 对齐 origin/dev opencode.ts models：按 query/provider/type 搜索模型、分页与 own provider 优先，
/// 浏览时默认只列出每个 family 的最新版本，搜索时列出全部匹配。
/// </summary>
public sealed class OpenCodeModelsTool : IAgentTool
{
    public string Name => "opencode.models";
    public bool IsReadOnly => true;
    public string Description =>
        "Search the models available to use. Use this to turn a model name the user mentions into an exact reference. " +
        "Check your own provider first. Use the listed pricing to compare costs when available; missing pricing does not mean free.";
    public string ParametersJsonSchema => """
    {
      "type": "object",
      "properties": {
        "query": { "type": "string", "description": "Text to search for in model names and IDs." },
        "provider": { "type": "string", "description": "Provider ID or name to filter by." },
        "type": { "type": "string", "enum": ["chat", "image", "video", "decision"], "description": "Defaults to chat." },
        "all": { "type": "boolean", "description": "Include older versions of each model family." },
        "limit": { "type": "integer", "minimum": 1, "maximum": 100, "description": "Defaults to 20." },
        "offset": { "type": "integer", "minimum": 0, "description": "Number of models to skip." }
      },
      "additionalProperties": false
    }
    """;

    public Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken)
    {
        var host = ParityToolServices.Resolve(context.Services)?.SessionAdmin ?? new LocalSessionAdminHost(context.WorkspaceRoot);
        var offset = Math.Max(0, JsonArgs.OptionalInt(args, "offset") ?? 0);
        var limit = Math.Clamp(JsonArgs.OptionalInt(args, "limit") ?? 20, 1, 100);
        var type = JsonArgs.OptionalString(args, "type") ?? "chat";
        var provider = JsonArgs.OptionalString(args, "provider")?.ToLowerInvariant();
        var all = JsonArgs.OptionalBool(args, "all");
        var terms = (JsonArgs.OptionalString(args, "query") ?? "")
            .ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var own = host.OwnProviderId;

        var sorted = host.Models(type)
            .Where(m => provider is null || m.ProviderId.Equals(provider, StringComparison.OrdinalIgnoreCase) ||
                        host.ProviderNames.GetValueOrDefault(m.ProviderId)?.Equals(provider, StringComparison.OrdinalIgnoreCase) == true)
            .Where(m =>
            {
                var text = $"{m.Ref} {m.Name}".ToLowerInvariant();
                return terms.All(text.Contains);
            })
            .OrderByDescending(m => m.ProviderId == own)
            .ThenBy(m => m.ProviderId, StringComparer.Ordinal)
            .ThenByDescending(m => m.Released)
            .ToList();

        if (!all && terms.Length == 0)
        {
            sorted = sorted.Where(m =>
            {
                if (m.Family is null) return true;
                var newest = sorted.FirstOrDefault(o => o.ProviderId == m.ProviderId && o.Family == m.Family);
                return newest?.Released == m.Released;
            }).ToList();
        }

        var page = sorted.Skip(offset).Take(limit).ToList();
        var providers = page.Select(m => m.ProviderId).Distinct().Select(id => new
        {
            id,
            name = host.ProviderNames.GetValueOrDefault(id) ?? id,
            models = page.Where(m => m.ProviderId == id).Select(m => new
            {
                id = m.Ref, m.Name, m.Released, m.Variants, m.Cost, m.Status,
            }),
        });
        var output = new
        {
            providers,
            total = sorted.Count,
            next = offset + limit < sorted.Count ? offset + limit : (int?)null,
        };
        return Task.FromResult(new ToolResult(JsonSerializer.Serialize(output, new JsonSerializerOptions(JsonSerializerDefaults.Web))));
    }
}
