using System.Collections.Concurrent;
using System.Text.Json;

namespace OpenCodeNet.Core.Acp;

/// <summary>
/// 全双工 ACP JSON-RPC 2.0 通道（stdio JSONL）。
/// 与 <see cref="AcpServer.ServeAsync"/> 的单向请求循环不同，本通道同时支持：
/// - 客户端 → 服务端的方法请求与通知（交给 <see cref="AcpServer.HandleLineAsync"/>）；
/// - 服务端 → 客户端的双向请求（<c>session/request_permission</c>、<c>elicitation/create</c>），
///   按 id 把客户端响应路由回挂起的 <see cref="IAcpPeer.RequestAsync"/>。
/// 对齐 packages/cli/src/acp/connection.ts 的 responded / requestPermission / createElicitation。
/// </summary>
public sealed class AcpDuplexPeer : IAcpPeer, IAsyncDisposable
{
    private readonly TextReader _input;
    private readonly TextWriter _output;
    private readonly SemaphoreSlim _write = new(1, 1);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
    private long _nextId;

    public AcpDuplexPeer(TextReader input, TextWriter output)
    {
        _input = input;
        _output = output;
    }

    public Task NotifyAsync(string method, object parameters, CancellationToken ct = default) =>
        WriteAsync(new { jsonrpc = "2.0", method, @params = parameters }, ct);

    public async Task<JsonElement> RequestAsync(string method, JsonElement parameters, CancellationToken ct = default)
    {
        var id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        using var reg = ct.Register(() =>
        {
            if (_pending.TryRemove(id, out var pending))
                pending.TrySetCanceled(ct);
        });
        try
        {
            await WriteAsync(new { jsonrpc = "2.0", id, method, @params = parameters }, ct);
            return await tcs.Task.WaitAsync(ct);
        }
        finally { _pending.TryRemove(id, out _); }
    }

    /// <summary>持续读取客户端行，路由响应或交给服务端派发，直到 EOF 或取消。</summary>
    public async Task RunAsync(AcpServer server, CancellationToken ct = default)
    {
        while (!ct.IsCancellationRequested)
        {
            var line = await _input.ReadLineAsync(ct);
            if (line is null) break;
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (TryRouteResponse(line)) continue;
            var response = await server.HandleLineAsync(line, this, ct);
            if (response is not null) await WriteRawAsync(response, ct);
        }
    }

    private bool TryRouteResponse(string line)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(line); }
        catch (JsonException) { return false; }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (!root.TryGetProperty("id", out var idValue)) return false;
            long id;
            if (idValue.ValueKind == JsonValueKind.Number && idValue.TryGetInt64(out var n)) id = n;
            else if (idValue.ValueKind == JsonValueKind.String && long.TryParse(idValue.GetString(), out var s)) id = s;
            else return false;

            var isResponse = root.TryGetProperty("result", out _) || root.TryGetProperty("error", out _);
            if (!isResponse || !_pending.TryRemove(id, out var tcs)) return false;

            if (root.TryGetProperty("error", out var err))
            {
                var code = AcpJson.L(err, "code") ?? AcpErrorCodes.InternalError;
                var message = AcpJson.S(err, "message") ?? "ACP request failed";
                tcs.TrySetException(new AcpException((int)code, message, AcpJson.Prop(err, "data")));
            }
            else
            {
                tcs.TrySetResult(root.GetProperty("result").Clone());
            }
            return true;
        }
    }

    private Task WriteAsync(object payload, CancellationToken ct) =>
        WriteRawAsync(JsonSerializer.Serialize(payload, AcpJson.Opts), ct);

    private async Task WriteRawAsync(string json, CancellationToken ct)
    {
        await _write.WaitAsync(ct);
        try
        {
            await _output.WriteLineAsync(json);
            await _output.FlushAsync(ct);
        }
        finally { _write.Release(); }
    }

    public ValueTask DisposeAsync()
    {
        foreach (var (_, tcs) in _pending)
            tcs.TrySetCanceled();
        _pending.Clear();
        _write.Dispose();
        return ValueTask.CompletedTask;
    }
}
