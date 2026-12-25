using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace OpenCodeNet.Core.Codemode;

/// <summary>挂起失败或恢复被拒绝的原因（对齐 @opencode/codemode SuspendError / SnapshotError）。</summary>
public enum CodeModeSuspendErrorKind
{
    /// <summary>有不可中断的宿主调用正在进行（plain 工具、search、fetch 或 durable.start）。</summary>
    WhileCallRunning,
    /// <summary>序列化后的状态超过 maxBytes，挂起失败，运行继续。</summary>
    SnapshotTooLarge,
    /// <summary>快照来自另一个构建版本，拒绝恢复。</summary>
    VersionMismatch,
    /// <summary>快照需要的扩展在恢复运行时不可用。</summary>
    ExtensionsMismatch,
    /// <summary>快照结构损坏或字段无效。</summary>
    InvalidState,
    /// <summary>快照中已启动的 durable 调用对应的工具已移除或不再是 durable。</summary>
    ToolUnavailable,
    /// <summary>当前运行不支持挂起。</summary>
    Unsupported,
}

public sealed class CodeModeSuspendException(CodeModeSuspendErrorKind kind, string message)
    : Exception(message)
{
    public CodeModeSuspendErrorKind Kind { get; } = kind;
}

/// <summary>挂起选项（对齐 SuspendOptions）。</summary>
public sealed record CodeModeSuspendOptions(int? MaxBytes = null)
{
    public CodeModeSuspendOptions Validate()
    {
        if (MaxBytes is <= 0) throw new ArgumentOutOfRangeException(nameof(MaxBytes));
        return this;
    }
}

/// <summary>一次已准入的宿主调用记录（run.metadata.calls）。</summary>
public sealed record CodeModeAdmittedCall(string Name, string Key);

/// <summary>
/// 挂起运行的可持久化状态（对齐 Language.Suspended.state / Snapshot）。
/// 保存 run 身份、源码、限制、累计活跃时间、调用预算与幂等键、before 钩子完成集合、
/// durable 调用的 start 数据与已完成输出，以及挂起时被中断的幂等调用。
/// </summary>
public sealed record CodeModeSnapshot(
    string Version,
    string RunId,
    string Code,
    string? SessionId,
    IReadOnlyList<string> Extensions,
    CodeModeLimits Limits,
    int ActiveTimeMs,
    int CallSeq,
    int ResumeCount,
    IReadOnlyList<CodeModeAdmittedCall> Calls,
    IReadOnlyList<string> Before,
    IReadOnlyDictionary<string, JsonElement> DurableStarted,
    IReadOnlyDictionary<string, JsonElement> DurableCompleted,
    IReadOnlyDictionary<string, JsonElement> CompletedOutputs,
    IReadOnlyList<string> PendingIdempotent,
    IReadOnlyList<string> Logs,
    long TimeUpdated)
{
    public static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    /// <summary>当前构建指纹：Core 程序集版本 + 引擎标识，用于拒绝跨构建恢复。</summary>
    public static string BuildFingerprint(string? build = null) =>
        build ?? "codemode-v1:" + (typeof(CodeModeSnapshot).Assembly.GetName().Version?.ToString() ?? "1.0.0.0");

    public byte[] ToBytes() => JsonSerializer.SerializeToUtf8Bytes(this, JsonOpts);

    public static CodeModeSnapshot? FromBytes(ReadOnlySpan<byte> bytes)
    {
        try
        {
            using var doc = JsonDocument.Parse(bytes.ToArray());
            return FromJson(doc.RootElement);
        }
        catch (JsonException) { return null; }
    }

    public static CodeModeSnapshot? FromJson(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object) return null;
        var version = Str("version", e);
        var runId = Str("runId", e);
        var code = Str("code", e);
        if (version is null || runId is null || code is null) return null;

        var limitsEl = Prop(e, "limits");
        var limits = new CodeModeLimits(
            TimeoutMs: Int("timeoutMs", 30_000, limitsEl),
            MaxToolCalls: limitsEl.TryGetProperty("maxToolCalls", out var mtc) && mtc.ValueKind == JsonValueKind.Number ? mtc.GetInt32() : null,
            MaxOutputBytes: limitsEl.TryGetProperty("maxOutputBytes", out var mob) && mob.ValueKind == JsonValueKind.Number ? mob.GetInt32() : null,
            MaxDepth: Int("maxDepth", 32, limitsEl));

        var calls = new List<CodeModeAdmittedCall>();
        if (e.TryGetProperty("calls", out var ca) && ca.ValueKind == JsonValueKind.Array)
            foreach (var c in ca.EnumerateArray())
                if (c.ValueKind == JsonValueKind.Object)
                {
                    var name = Str("name", c);
                    var key = Str("key", c);
                    if (name is not null && key is not null) calls.Add(new CodeModeAdmittedCall(name, key));
                }

        return new CodeModeSnapshot(
            version, runId, code, Str("sessionId", e), StrArray(e, "extensions"), limits,
            Int("activeTimeMs", 0, e), Int("callSeq", 0, e), Int("resumeCount", 0, e), calls,
            StrArray(e, "before"), ObjMap(e, "durableStarted"), ObjMap(e, "durableCompleted"),
            ObjMap(e, "completedOutputs"), StrArray(e, "pendingIdempotent"), StrArray(e, "logs"),
            Long("timeUpdated", 0, e));
    }

    private static JsonElement Prop(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : default;

    private static string? Str(string name, JsonElement e) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;

    private static int Int(string name, int fallback, JsonElement e) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) &&
        v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : fallback;

    private static long Long(string name, long fallback, JsonElement e) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) &&
        v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : fallback;

    private static IReadOnlyList<string> StrArray(JsonElement root, string name) =>
        root.TryGetProperty(name, out var arr) && arr.ValueKind == JsonValueKind.Array
            ? arr.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToArray()
            : [];

    private static IReadOnlyDictionary<string, JsonElement> ObjMap(JsonElement root, string name)
    {
        var map = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (root.TryGetProperty(name, out var obj) && obj.ValueKind == JsonValueKind.Object)
            foreach (var p in obj.EnumerateObject()) map[p.Name] = p.Value.Clone();
        return map;
    }

    public string Sha256() => Convert.ToHexString(SHA256.HashData(ToBytes())).ToLowerInvariant();
}

/// <summary>一次运行的结束方式：结果，或已保存的挂起状态（对齐 CodeMode.Outcome）。</summary>
public sealed record CodeModeOutcome(
    bool Suspended,
    CodeModeResult? Result = null,
    CodeModeSnapshot? State = null)
{
    public static CodeModeOutcome FromResult(CodeModeResult result) => new(false, Result: result);
    public static CodeModeOutcome FromSuspended(CodeModeSnapshot state) => new(true, State: state);
}

/// <summary>
/// 协作式挂起句柄：允许另一线程在安全点请求挂起。
/// - plain 调用与 durable.start 进行中会拒绝挂起（WhileCallRunning），运行继续；
/// - 进行中的幂等调用可在挂起时中断，且保留在快照中待恢复时以相同 key 重跑；
/// - durable 在 start 完成后即可安全挂起，等待 work 以 JSON data 在恢复时重连。
/// </summary>
public sealed class CodeModeSuspendHandle
{
    private readonly object _gate = new();
    private readonly TaskCompletionSource<CodeModeOutcome> _done =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentDictionary<string, byte> _blocking = new(StringComparer.Ordinal);
    private CancellationTokenSource _suspendCts = new();
    private int _started;
    private bool _suspendRequested;
    private bool _settled;
    private CodeModeSuspendOptions? _options;

    public string RunId { get; }
    public bool IsSuspending => Volatile.Read(ref _suspendRequested);
    /// <summary>挂起请求触发时取消，供幂等/等待中的工具调用 cooperative 中断。</summary>
    public CancellationToken SuspendToken
    {
        get { lock (_gate) return _suspendCts.Token; }
    }
    public int BlockingCallCount => _blocking.Count;
    public IReadOnlyCollection<string> BlockingCalls => _blocking.Keys.ToArray();

    public CodeModeSuspendHandle(string runId) => RunId = runId;

    /// <summary>标记运行开始；返回 false 表示已在运行（一次运行不可重复）。</summary>
    public bool MarkStarted()
    {
        lock (_gate)
        {
            if (_started != 0) return false;
            _started = 1;
            return true;
        }
    }

    public void EnterBlocking(string key) => _blocking[key] = 0;
    public void ExitBlocking(string key) => _blocking.TryRemove(key, out _);

    /// <summary>请求在运行开始后挂起，等待运行到达安全点并产生快照。</summary>
    public async Task<CodeModeOutcome> SuspendAsync(
        CodeModeSuspendOptions? options = null,
        TimeSpan? waitForStart = null,
        CancellationToken ct = default)
    {
        options = (options ?? new CodeModeSuspendOptions()).Validate();
        bool alreadySettled;
        lock (_gate)
        {
            alreadySettled = _settled;
            if (!alreadySettled)
            {
                if (_blocking.Count > 0)
                    throw new CodeModeSuspendException(CodeModeSuspendErrorKind.WhileCallRunning,
                        "Cannot suspend while a host call is running: " + string.Join(", ", _blocking.Keys));
                if (!_suspendRequested)
                {
                    _suspendRequested = true;
                    _options = options;
                    // 带 maxBytes 时先不在工具中途中断，交由下一个安全点 CheckSuspend 预判快照大小，
                    // 超限则挂起失败且运行继续（对齐上游 SuspendError 语义）。
                    if (options.MaxBytes is null) _suspendCts.Cancel();
                }
            }
        }
        if (alreadySettled) return await _done.Task.ConfigureAwait(false);
        try
        {
            return await _done.Task.WaitAsync(waitForStart ?? TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new CodeModeSuspendException(CodeModeSuspendErrorKind.Unsupported, "Execution did not start before suspend");
        }
    }

    /// <summary>撤销挂起请求（如快照超过 maxBytes 时让运行继续），并清除等待者。</summary>
    public void ClearSuspendRequest()
    {
        lock (_gate)
        {
            _suspendRequested = false;
            _options = null;
            _suspendCts.Dispose();
            _suspendCts = new CancellationTokenSource();
        }
    }

    /// <summary>挂起无法完成（如快照超 maxBytes）：向等待者报错，并允许运行继续。</summary>
    public void FailSuspend(Exception error)
    {
        lock (_gate)
        {
            if (_settled) return;
            _settled = true;
        }
        _done.TrySetException(error);
    }

    public CodeModeSuspendOptions? Options
    {
        get { lock (_gate) return _options; }
    }

    /// <summary>在安全点完成挂起；若已结束则忽略。</summary>
    public bool TrySuspend(CodeModeSnapshot state)
    {
        lock (_gate)
        {
            if (_settled || !_suspendRequested) return false;
            _settled = true;
        }
        _done.TrySetResult(CodeModeOutcome.FromSuspended(state));
        return true;
    }

    /// <summary>运行正常结束（含异常/超时/真实取消），解除挂起等待。</summary>
    public void Finish(CodeModeResult result)
    {
        lock (_gate)
        {
            if (_settled) return;
            _settled = true;
        }
        _done.TrySetResult(CodeModeOutcome.FromResult(result));
    }
}

/// <summary>
/// 一次可挂起运行的句柄（对齐 @opencode/codemode Program）：
/// <see cref="RunAsync"/> 运行至结束或挂起；<see cref="SuspendAsync"/> 从另一线程在安全点保存状态。
/// 一个 Program 只能运行一次；挂起后以 <c>CodeModeRuntime.Resume(state)</c> 构造新的 Program 继续。
/// </summary>
public sealed class CodeModeProgram
{
    private readonly Func<CodeModeSuspendHandle, CancellationToken, Task<CodeModeOutcome>> _runner;
    private readonly Lazy<CodeModeSuspendHandle> _handle;
    private int _ran;

    public CodeModeProgram(
        string runId,
        Func<CodeModeSuspendHandle, CancellationToken, Task<CodeModeOutcome>> runner)
    {
        RunId = runId;
        _runner = runner;
        _handle = new Lazy<CodeModeSuspendHandle>(() => new CodeModeSuspendHandle(runId));
    }

    public string RunId { get; }
    public CodeModeSuspendHandle Handle => _handle.Value;
    public bool IsRunning => Volatile.Read(ref _ran) == 1;

    public Task<CodeModeOutcome> RunAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _ran, 1) != 0)
            throw new InvalidOperationException("A Code Mode program can only run once.");
        if (!_handle.Value.MarkStarted())
            throw new InvalidOperationException("A Code Mode program can only run once.");
        return _runner(_handle.Value, cancellationToken);
    }

    /// <summary>在安全点请求挂起；若正有不可中断的宿主调用则返回 WhileCallRunning，运行继续。</summary>
    public Task<CodeModeOutcome> SuspendAsync(
        CodeModeSuspendOptions? options = null,
        TimeSpan? waitForStart = null,
        CancellationToken cancellationToken = default) =>
        _handle.Value.SuspendAsync(options, waitForStart, cancellationToken);
}
