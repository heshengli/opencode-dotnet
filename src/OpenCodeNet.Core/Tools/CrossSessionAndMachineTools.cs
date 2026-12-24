using System.Text.Json;
using OpenCodeNet.Core.Media;

namespace OpenCodeNet.Core.Tools;

/// <summary>对齐 origin/dev cross-session.ts：创建独立会话。</summary>
public sealed class CrossSessionCreateTool : IAgentTool
{
    public string Name => "opencode.session.create";
    public bool IsReadOnly => false;
    public string Description =>
        "Create independent sessions in existing directories only when explicitly requested by the user. " +
        "Use the built-in subagent tool for ordinary delegation.";
    public string ParametersJsonSchema => """
    {
      "type": "object",
      "properties": {
        "title": { "type": "string", "minLength": 1 },
        "directory": { "type": "string", "minLength": 1, "description": "Existing directory for the new session, relative or absolute." },
        "agent": { "type": "string", "minLength": 1 },
        "model": { "type": "string", "description": "providerID/modelID or providerID/modelID#variant." },
        "prompt": { "type": "string", "minLength": 1 }
      },
      "additionalProperties": false
    }
    """;

    public async Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken)
    {
        var host = ParityToolServices.Resolve(context.Services)?.CrossSessions
                   ?? new LocalCrossSessionHost(context.WorkspaceRoot);
        if (!host.Local) return new ToolResult("Cross-session tools require a local server environment.", true);
        if (host.DepthOf(context.SessionId) >= host.MaxDepth)
            return new ToolResult($"Subagent depth limit reached ({host.MaxDepth}), so this session can't reach other sessions. Put the result in your final response instead.", true);

        var directory = JsonArgs.OptionalString(args, "directory")?.Trim() ?? ".";
        var full = Path.IsPathRooted(directory)
            ? Path.GetFullPath(directory)
            : Path.GetFullPath(Path.Combine(context.WorkspaceRoot, directory));
        if (!Directory.Exists(full)) return new ToolResult($"Directory does not exist: {full}", true);

        var model = JsonArgs.OptionalString(args, "model");
        if (model is not null && MediaModelRef.TryParse(model) is null)
            return new ToolResult($"Invalid model \"{model}\". Use \"providerID/modelID\" or \"providerID/modelID#variant\".", true);

        var prompt = JsonArgs.OptionalString(args, "prompt");
        var session = await host.CreateAsync(new CrossSessionCreate(
            context.SessionId, JsonArgs.OptionalString(args, "title"), full,
            JsonArgs.OptionalString(args, "agent"), model, prompt), cancellationToken);
        var text = $"Created session {session.Id} in {session.Directory}." + (prompt is null ? "" : " Initial prompt delivered.");
        return new ToolResult(text);
    }
}

/// <summary>对齐 origin/dev cross-session.ts：向另一个独立会话发送指令（steer/queue）。</summary>
public sealed class CrossSessionPromptTool : IAgentTool
{
    public string Name => "opencode.session.prompt";
    public bool IsReadOnly => false;
    public string Description =>
        "Send a user-requested instruction to another independent session, immediately or queued. " +
        "Use only when the user asks for cross-session communication.";
    public string ParametersJsonSchema => """
    {
      "type": "object",
      "properties": {
        "sessionID": { "type": "string", "minLength": 1 },
        "text": { "type": "string", "minLength": 1 },
        "queue": { "type": "boolean", "description": "Wait until the session's current work is done." }
      },
      "required": ["sessionID", "text"],
      "additionalProperties": false
    }
    """;

    public async Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken)
    {
        var host = ParityToolServices.Resolve(context.Services)?.CrossSessions
                   ?? new LocalCrossSessionHost(context.WorkspaceRoot);
        if (host.DepthOf(context.SessionId) >= host.MaxDepth)
            return new ToolResult($"Subagent depth limit reached ({host.MaxDepth}), so this session can't reach other sessions.", true);
        var sessionId = JsonArgs.RequireString(args, "sessionID");
        var text = JsonArgs.RequireString(args, "text");
        var target = await host.GetAsync(sessionId, cancellationToken);
        if (target is null) return new ToolResult($"Session not found: {sessionId}", true);
        await host.DeliverAsync(sessionId, text, JsonArgs.OptionalBool(args, "queue") ? "queue" : "steer",
            context.SessionId, cancellationToken);
        return new ToolResult($"Prompt delivered to session {sessionId}.");
    }
}

/// <summary>对齐 origin/dev machine.ts 的 machine 命名空间：list / copy / move / forward / unforward。</summary>
public sealed class MachineTools
{
    public sealed class List : IAgentTool
    {
        public string Name => "machine.list";
        public bool IsReadOnly => true;
        public string Description => "List the machines: each one's name (id), status (online/offline/unpaired/incompatible), os, arch and version.";
        public string ParametersJsonSchema => """{"type":"object","properties":{},"additionalProperties":false}""";

        public Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken)
        {
            var host = ParityToolServices.Resolve(context.Services)?.Machines ?? new EmptyMachineHost();
            return Task.FromResult(new ToolResult(JsonSerializer.Serialize(new { machines = host.List() },
                new JsonSerializerOptions(JsonSerializerDefaults.Web))));
        }
    }

    public sealed class Copy : IAgentTool
    {
        public string Name => "machine.copy";
        public bool IsReadOnly => false;
        public string Description => "Copy one file between two machines, or between a machine and this server. Only single files, not directories.";
        public string ParametersJsonSchema => FileSchema;

        public async Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken) =>
            await Transfer(args, context, false, cancellationToken);
    }

    public sealed class Move : IAgentTool
    {
        public string Name => "machine.move";
        public bool IsReadOnly => false;
        public string Description => "Move one file between two machines, or between a machine and this server. The source is removed once the copy is written.";
        public string ParametersJsonSchema => FileSchema;

        public async Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken) =>
            await Transfer(args, context, true, cancellationToken);
    }

    private static async Task<ToolResult> Transfer(JsonElement args, ToolContext context, bool move, CancellationToken ct)
    {
        var from = JsonArgs.RequireString(args, "from");
        var to = JsonArgs.RequireString(args, "to");
        var host = ParityToolServices.Resolve(context.Services)?.Machines ?? new EmptyMachineHost();
        if (!host.Enabled) return new ToolResult("Machine transfers are disabled: no machines are configured.", true);
        var (ok, error) = await host.CopyAsync(from, to, move, ct);
        return ok
            ? new ToolResult($"{(move ? "Moved" : "Copied")} {from} to {to}.")
            : new ToolResult($"Unable to {(move ? "move" : "copy")} {from} to {to}: {error}", true);
    }

    private const string FileSchema = """
    {
      "type": "object",
      "properties": {
        "from": { "type": "string", "description": "Source file: a machine path such as gpu:~/data.bin or a local path." },
        "to": { "type": "string", "description": "Destination file: a machine path such as pro:/srv/data.bin or a local path." }
      },
      "required": ["from", "to"],
      "additionalProperties": false
    }
    """;

    public sealed class Forward : IAgentTool
    {
        public string Name => "machine.forward";
        public bool IsReadOnly => false;
        public string Description => "Map a loopback port on one machine to a loopback port on another. Returns the forward's id.";
        public string ParametersJsonSchema => """
        {
          "type": "object",
          "properties": {
            "from": { "type": "object", "properties": { "machine": { "type": "string" }, "port": { "type": "integer", "minimum": 1, "maximum": 65535 } }, "required": ["machine", "port"] },
            "to": { "type": "object", "properties": { "machine": { "type": "string" }, "port": { "type": "integer", "minimum": 1, "maximum": 65535 } }, "required": ["machine", "port"] }
          },
          "required": ["from", "to"],
          "additionalProperties": false
        }
        """;

        public async Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken)
        {
            var host = ParityToolServices.Resolve(context.Services)?.Machines ?? new EmptyMachineHost();
            if (!host.Enabled) return new ToolResult("Machine port forwarding is disabled.", true);
            static MachinePort ReadPort(JsonElement e, string name)
            {
                var p = e.GetProperty(name);
                if (p.ValueKind != JsonValueKind.Object || !p.TryGetProperty("machine", out var m) ||
                    !p.TryGetProperty("port", out var port) || !port.TryGetInt32(out var n) || n < 1 || n > 65535)
                    throw new ArgumentException($"Invalid port spec '{name}'");
                return new MachinePort(m.GetString() ?? "", n);
            }
            try
            {
                var f = await host.ForwardAsync(ReadPort(args, "from"), ReadPort(args, "to"), cancellationToken);
                return new ToolResult($"Forwarding {f.From} to {f.To} ({f.Id}).");
            }
            catch (ArgumentException ex) { return new ToolResult(ex.Message, true); }
            catch (InvalidOperationException ex) { return new ToolResult($"Unable to forward the port: {ex.Message}", true); }
        }
    }

    public sealed class Unforward : IAgentTool
    {
        public string Name => "machine.unforward";
        public bool IsReadOnly => false;
        public string Description => "End a forward machine.forward started.";
        public string ParametersJsonSchema => """
        {
          "type": "object",
          "properties": { "id": { "type": "string", "minLength": 1 } },
          "required": ["id"],
          "additionalProperties": false
        }
        """;

        public Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken)
        {
            var id = JsonArgs.RequireString(args, "id");
            var host = ParityToolServices.Resolve(context.Services)?.Machines ?? new EmptyMachineHost();
            return Task.FromResult(new ToolResult(JsonSerializer.Serialize(new { removed = host.Unforward(id) },
                new JsonSerializerOptions(JsonSerializerDefaults.Web))));
        }
    }
}
