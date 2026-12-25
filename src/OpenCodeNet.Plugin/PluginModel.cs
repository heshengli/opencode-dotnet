namespace OpenCodeNet.Plugin;

/// <summary>Application identity handed to plugins (upstream app.ts).</summary>
public sealed record PluginApp(string Name, string Version, string Channel);

/// <summary>Options controlling plugin loading (upstream options.ts).</summary>
public sealed record PluginOptions(
    string Directory,
    string? Name = null,
    PluginApp? App = null,
    IReadOnlyDictionary<string, string?>? Env = null);

public interface IRegistration : IDisposable;

public sealed class HookRegistration(Action dispose) : IRegistration
{
    public void Dispose() => dispose();
}

public readonly record struct HookKey(string Name, string? ProviderID = null);

/// <summary>Typed hook registration binder for a single capability facet.</summary>
public sealed class HookBinder<TSpec>
{
    private readonly PluginScope _scope;
    private readonly HookKey _key;

    internal HookBinder(PluginScope scope, HookKey key)
    {
        _scope = scope;
        _key = key;
    }

    public IRegistration Register(Func<TSpec, object?> handler) =>
        _scope.Register(_key, input => handler((TSpec)input!));
}

/// <summary>Typed transform binder for chained value editors.</summary>
public sealed class TransformBinder<TEditor>
{
    private readonly PluginScope _scope;
    private readonly HookKey _key;

    internal TransformBinder(PluginScope scope, HookKey key)
    {
        _scope = scope;
        _key = key;
    }

    public IRegistration Register(Func<TEditor, TEditor> editor) =>
        _scope.Register(_key, input => editor((TEditor)input!));
}

public sealed record StorageEntry(string Key, string Value, long? UpdatedAt = null);

public sealed record StorageScanOptions(string? Prefix = null, string? Cursor = null, int? Limit = null);

public sealed record StorageScanResult(IReadOnlyList<StorageEntry> Entries, string? NextCursor = null);

public interface IStorageDomain
{
    string Key(string key);
    StorageEntry? Read(string key);
    void Write(string key, string value);
    void Remove(string key);
    StorageScanResult Scan(StorageScanOptions? options = null);
}

public sealed class InMemoryStorageDomain : IStorageDomain
{
    private readonly Dictionary<string, StorageEntry> _entries = new(StringComparer.Ordinal);

    public string Key(string key) => key;

    public StorageEntry? Read(string key) => _entries.TryGetValue(key, out var entry) ? entry : null;

    public void Write(string key, string value) => _entries[key] = new StorageEntry(key, value);

    public void Remove(string key) => _entries.Remove(key);

    public StorageScanResult Scan(StorageScanOptions? options = null)
    {
        var prefix = options?.Prefix;
        var items = _entries.Values
            .Where(e => prefix is null || e.Key.StartsWith(prefix, StringComparison.Ordinal))
            .OrderBy(e => e.Key, StringComparer.Ordinal)
            .ToList();
        var start = 0;
        if (options?.Cursor is not null)
        {
            var index = items.FindIndex(e => string.CompareOrdinal(e.Key, options.Cursor) > 0);
            start = index < 0 ? items.Count : index;
        }
        var limit = options?.Limit ?? items.Count;
        var page = items.Skip(start).Take(Math.Max(0, limit)).ToList();
        var next = start + page.Count < items.Count ? page.LastOrDefault()?.Key : null;
        return new StorageScanResult(page, next);
    }
}

public sealed record PermissionAssertInput(
    string Permission,
    string Pattern,
    string? Directory = null,
    string? SessionID = null);

public sealed record PermissionEvaluation(bool Allowed, string? Reason = null);

public interface IPermissionDomain
{
    PermissionEvaluation Evaluate(PermissionAssertInput input);
    void Assert(PermissionAssertInput input);
}

public sealed class PluginPermissionDeniedException(string message) : Exception(message);

public sealed class PermissionDomain : IPermissionDomain
{
    private readonly Func<PermissionAssertInput, PermissionEvaluation> _evaluator;

    public PermissionDomain(Func<PermissionAssertInput, PermissionEvaluation>? evaluator = null)
    {
        _evaluator = evaluator ?? (_ => new PermissionEvaluation(true));
    }

    public PermissionEvaluation Evaluate(PermissionAssertInput input) => _evaluator(input);

    public void Assert(PermissionAssertInput input)
    {
        var result = Evaluate(input);
        if (!result.Allowed)
            throw new PluginPermissionDeniedException(result.Reason ?? $"Permission denied: {input.Permission} {input.Pattern}");
    }
}

public sealed record WorktreeCreateInput(string Directory, string? Branch = null, string? Base = null);

public sealed record WorktreeRemoveInput(string Directory, bool Force = false);

public record WorktreeResult(string Directory, string? Branch = null, bool Removed = false);

public sealed record WorktreeEntry(string Directory, string? Branch, string? Head) : WorktreeResult(Directory, Branch);

public sealed class WorktreeDomain
{
    private readonly Func<WorktreeCreateInput, WorktreeResult> _create;
    private readonly Func<WorktreeRemoveInput, WorktreeResult> _remove;
    private readonly Func<IReadOnlyList<WorktreeEntry>> _list;

    public WorktreeDomain(
        Func<WorktreeCreateInput, WorktreeResult>? create = null,
        Func<WorktreeRemoveInput, WorktreeResult>? remove = null,
        Func<IReadOnlyList<WorktreeEntry>>? list = null)
    {
        _create = create ?? (i => new WorktreeResult(i.Directory, i.Branch));
        _remove = remove ?? (i => new WorktreeResult(i.Directory, Removed: true));
        _list = list ?? (() => Array.Empty<WorktreeEntry>());
    }

    public WorktreeResult Create(WorktreeCreateInput input) => _create(input);
    public WorktreeResult Remove(WorktreeRemoveInput input) => _remove(input);
    public IReadOnlyList<WorktreeEntry> List() => _list();
}

// Hook payloads spanning the 22 capability facets of @opencode/plugin.
public sealed record ToolExecuteBefore(string Tool, string? SessionID, object? Args);
public sealed record ToolExecuteAfter(string Tool, string? SessionID, object? Args, object? Result, Exception? Error);
public sealed record ShellCreateBefore(string Command, string? Directory, string? SessionID);
public sealed record PushSend(string DeviceID, string Payload);
public sealed record PushNotification(string Title, string Body, string? URL);
public sealed record ModelHookInput(string ProviderID, string ModelID, object? Options);

/// <summary>
/// Plugin execution context exposing all 22 capability facets plus core domains (upstream app.ts / effect/*).
/// </summary>
public sealed class PluginContext
{
    public PluginContext(
        PluginOptions options,
        PluginScope scope,
        IStorageDomain? storage = null,
        IPermissionDomain? permission = null,
        WorktreeDomain? worktree = null)
    {
        Options = options;
        Scope = scope;
        Storage = storage ?? new InMemoryStorageDomain();
        Permission = permission ?? new PermissionDomain();
        Worktree = worktree ?? new WorktreeDomain();
    }

    public PluginOptions Options { get; }
    public PluginApp? App => Options.App;
    public PluginScope Scope { get; }
    public IStorageDomain Storage { get; }
    public IPermissionDomain Permission { get; }
    public WorktreeDomain Worktree { get; }

    // Core lifecycle hooks
    public HookBinder<ToolExecuteBefore> ToolExecuteBefore => new(Scope, new HookKey("tool.execute.before"));
    public HookBinder<ToolExecuteAfter> ToolExecuteAfter => new(Scope, new HookKey("tool.execute.after"));
    public HookBinder<ShellCreateBefore> ShellCreateBefore => new(Scope, new HookKey("shell.create.before"));
    public HookBinder<PushSend> PushSend => new(Scope, new HookKey("push.send"));
    public HookBinder<PushNotification> PushNotification => new(Scope, new HookKey("push.notification"));
    public HookBinder<ModelHookInput> ModelHook => new(Scope, new HookKey("model"));

    // 22 capability facets
    public HookBinder<object> Agent => new(Scope, new HookKey("agent"));
    public HookBinder<object> Artifact => new(Scope, new HookKey("artifact"));
    public HookBinder<object> Aisdk => new(Scope, new HookKey("aisdk"));
    public HookBinder<object> Command => new(Scope, new HookKey("command"));
    public HookBinder<object> Event => new(Scope, new HookKey("event"));
    public HookBinder<object> Integration => new(Scope, new HookKey("integration"));
    public HookBinder<object> Mcp => new(Scope, new HookKey("mcp"));
    public HookBinder<object> Provider => new(Scope, new HookKey("provider"));
    public HookBinder<object> Reference => new(Scope, new HookKey("reference"));
    public HookBinder<object> Rpc => new(Scope, new HookKey("rpc"));
    public HookBinder<object> Session => new(Scope, new HookKey("session"));
    public HookBinder<object> Skill => new(Scope, new HookKey("skill"));
    public HookBinder<object> Tool => new(Scope, new HookKey("tool"));
    public HookBinder<object> Vcs => new(Scope, new HookKey("vcs"));
    public HookBinder<object> Websearch => new(Scope, new HookKey("websearch"));
    public HookBinder<object> Registration => new(Scope, new HookKey("registration"));
    public TransformBinder<object> ChatMessage => new(Scope, new HookKey("chat.message"));
    public TransformBinder<object> ExperimentalChatMessage => new(Scope, new HookKey("experimental.chat.messages.transform"));
    public TransformBinder<object> ExperimentalChatSystemPrompt => new(Scope, new HookKey("experimental.chat.system.transform"));
    public TransformBinder<object> ExperimentalSessionCompact => new(Scope, new HookKey("experimental.session.compacting"));
    public TransformBinder<object> ExperimentalTextComplete => new(Scope, new HookKey("experimental.text.complete"));
}

/// <summary>
/// A plugin definition supporting both the Promise ({ id, setup }) and Effect ({ id, effect }) styles.
/// </summary>
public sealed record PluginDefinition(
    string Id,
    Func<PluginContext, Action?>? Setup = null,
    Action<PluginContext>? Effect = null)
{
    public static PluginDefinition Define(string id, Func<PluginContext, Action?> setup) =>
        new(id, Setup: setup);

    public static PluginDefinition Define(PluginDefinition definition) => definition;
}
