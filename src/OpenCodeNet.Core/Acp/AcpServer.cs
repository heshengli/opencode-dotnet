using System.Text.Json;

namespace OpenCodeNet.Core.Acp;

public sealed record AcpError(int Code, string Message, object? Data = null);

/// <summary>ACP 双向连接：服务端向客户端发送 session/update 或请求权限。</summary>
public interface IAcpPeer
{
    Task NotifyAsync(string method, object parameters, CancellationToken ct = default);
    Task<JsonElement> RequestAsync(string method, JsonElement parameters, CancellationToken ct = default);
}

/// <summary>
/// ACP JSON-RPC 2.0 传输层（对齐 @agentclientprotocol/sdk 的 stdio JSONL）：
/// - 请求带 id 时逐一写响应，通知无 id 不写响应；
/// - 解析/方法/参数/内部错误按标准 JSON-RPC 错误码返回。
/// </summary>
public sealed class AcpServer
{
    private readonly Func<string, JsonElement, IAcpPeer, CancellationToken, Task<JsonElement?>> _dispatch;

    public AcpServer(Func<string, JsonElement, IAcpPeer, CancellationToken, Task<JsonElement?>> dispatch) =>
        _dispatch = dispatch;

    /// <summary>处理一行 JSON-RPC；返回响应 JSON，若是通知则返回 null。</summary>
    public async Task<string?> HandleLineAsync(string line, IAcpPeer peer, CancellationToken ct = default)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(line); }
        catch (JsonException) { return Error(null, AcpErrorCodes.ParseError, "Parse error"); }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Error(null, AcpErrorCodes.InvalidRequest, "Invalid Request");
            var jsonrpc = AcpJson.S(root, "jsonrpc");
            var method = AcpJson.S(root, "method");
            if (jsonrpc != "2.0" || string.IsNullOrEmpty(method))
                return Error(Id(root), AcpErrorCodes.InvalidRequest, "Invalid Request");

            long? id = Id(root);
            var @params = AcpJson.Prop(root, "params");
            try
            {
                var result = await _dispatch(method!, @params, peer, ct);
                if (id is null) return null;
                using var resp = JsonSerializer.SerializeToDocument(new
                {
                    jsonrpc = "2.0",
                    id = id.Value,
                    result = result ?? (object)new { },
                }, AcpJson.Opts);
                return resp.RootElement.GetRawText();
            }
            catch (AcpException ex)
            {
                return id is null ? null : Error(id, ex.Code, ex.Message, ex.ErrorData);
            }
            catch (Exception ex)
            {
                return id is null ? null : Error(id, AcpErrorCodes.InternalError, ex.Message);
            }
        }
    }

    public async Task ServeAsync(TextReader input, TextWriter output, IAcpPeer peer, CancellationToken ct = default)
    {
        while (!ct.IsCancellationRequested)
        {
            var line = await input.ReadLineAsync(ct);
            if (line is null) break;
            if (string.IsNullOrWhiteSpace(line)) continue;
            var response = await HandleLineAsync(line, peer, ct);
            if (response is not null)
            {
                await output.WriteLineAsync(response);
                await output.FlushAsync(ct);
            }
        }
    }

    private static long? Id(JsonElement root)
    {
        if (!root.TryGetProperty("id", out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n)) return n;
        if (v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), out var s)) return s;
        return null;
    }

    private static string Error(long? id, int code, string message, object? data = null)
    {
        var payload = new Dictionary<string, object?>
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["error"] = data is null ? new { code, message } : new { code, message, data },
        };
        return JsonSerializer.Serialize(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    }
}
