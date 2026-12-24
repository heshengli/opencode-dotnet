using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using OpenCodeNet.Core.Protocol;

namespace OpenCodeNet.Server;

/// <summary>Push 通知消息（对齐 specs/v2/push.md 的 envelope）。</summary>
public sealed record PushMessage(
    int V,
    string Type,
    string Id,
    long Time,
    string? SessionID = null,
    string? Directory = null,
    bool? Attention = null,
    string? Title = null,
    string? Body = null,
    JsonElement? Data = null);

public static class PushMessageFactory
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    public static PushMessage? FromEvent(EventEnvelope ev)
    {
        var type = ev.Type ?? "";
        var sessionId = ev.AggregateId;
        var id = ev.Seq.HasValue ? $"{sessionId ?? "global"}:{ev.Seq}" : Guid.NewGuid().ToString("N");
        var time = ev.At.ToUnixTimeMilliseconds();

        if (type.Contains("permission", StringComparison.OrdinalIgnoreCase))
            return new PushMessage(1, "permission", id, time, sessionId,
                Attention: true, Title: "OpenCodeNet", Body: "Needs permission",
                Data: JsonSerializer.SerializeToElement(new { requestID = id, replySessionID = sessionId }, JsonOpts));
        if (type.Contains("form", StringComparison.OrdinalIgnoreCase) ||
            type.Contains("elicitation", StringComparison.OrdinalIgnoreCase))
            return new PushMessage(1, "form", id, time, sessionId,
                Attention: true, Title: "OpenCodeNet", Body: "Needs input",
                Data: JsonSerializer.SerializeToElement(new { requestID = id, replySessionID = sessionId }, JsonOpts));
        if (type.Contains("idle", StringComparison.OrdinalIgnoreCase) ||
            type.Contains("cleared", StringComparison.OrdinalIgnoreCase))
            return new PushMessage(1, "clear", id, time, sessionId, Title: "OpenCodeNet", Body: "");
        if (type.Contains("update", StringComparison.OrdinalIgnoreCase) ||
            type.Contains("delta", StringComparison.OrdinalIgnoreCase) ||
            type.Contains("turn", StringComparison.OrdinalIgnoreCase))
            return new PushMessage(1, "turn", id, time, sessionId,
                Title: "OpenCodeNet", Body: "Session updated",
                Data: JsonSerializer.SerializeToElement(new { type, payload = ev.Payload }, JsonOpts));
        return null;
    }
}

/// <summary>
/// WebSocket 实时事件推送（替代/补充 SSE，对齐 specs/v2/push.md）：
/// 客户端可发送 {"type":"subscribe","sessionID":"..."} / {"type":"unsubscribe"} / {"type":"ping"}；
/// 服务端按订阅过滤并推送 EventEnvelope JSON 与 push 通知。
/// </summary>
public sealed class WebSocketEventHub
{
    private readonly ConcurrentDictionary<WebSocket, WsClient> _clients = new();
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    public int ClientCount => _clients.Count;

    public async Task HandleConnectionAsync(WebSocket ws, ServerEventBus bus, CancellationToken ct = default)
    {
        var client = new WsClient();
        _clients[ws] = client;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var receiveTask = ReceiveLoopAsync(ws, client, cts.Token);
            var publishTask = PublishLoopAsync(ws, client, bus, cts.Token);
            var done = await Task.WhenAny(receiveTask, publishTask);
            cts.Cancel();
            await Task.WhenAll(receiveTask, publishTask).ContinueWith(_ => { });
        }
        catch (WebSocketException) { /* 客户端断开 */ }
        catch (OperationCanceledException) { /* 正常关闭 */ }
        finally { _clients.TryRemove(ws, out _); }
    }

    private static async Task ReceiveLoopAsync(WebSocket ws, WsClient client, CancellationToken ct)
    {
        var buffer = new byte[8192];
        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            using var ms = new MemoryStream();
            WebSocketReceiveResult result;
            do
            {
                result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, null, ct);
                    return;
                }
                ms.Write(buffer, 0, result.Count);
            } while (!result.EndOfMessage);

            var text = Encoding.UTF8.GetString(ms.ToArray());
            try
            {
                using var doc = JsonDocument.Parse(text);
                var root = doc.RootElement;
                var type = root.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
                if (type == "subscribe")
                {
                    if (root.TryGetProperty("sessionID", out var s) && s.ValueKind == JsonValueKind.String)
                        client.Sessions.Add(s.GetString()!);
                    if (root.TryGetProperty("eventType", out var e) && e.ValueKind == JsonValueKind.String)
                        client.Types.Add(e.GetString()!);
                }
                else if (type == "unsubscribe")
                {
                    if (root.TryGetProperty("sessionID", out var s) && s.ValueKind == JsonValueKind.String)
                        client.Sessions.Remove(s.GetString()!);
                    else { client.Sessions.Clear(); client.Types.Clear(); }
                }
                else if (type == "ping")
                    await SendAsync(ws, "{\"type\":\"pong\"}", ct);
            }
            catch (JsonException) { /* 忽略非法控制消息 */ }
        }
    }

    private async Task PublishLoopAsync(WebSocket ws, WsClient client, ServerEventBus bus, CancellationToken ct)
    {
        await foreach (var ev in bus.SubscribeAsync(null, ct))
        {
            if (client.Sessions.Count > 0 && (ev.AggregateId is null || !client.Sessions.Contains(ev.AggregateId)))
                continue;
            if (client.Types.Count > 0 && !client.Types.Contains(ev.Type))
                continue;
            var json = JsonSerializer.Serialize(ev, JsonOpts);
            await SendAsync(ws, json, ct);
            var push = PushMessageFactory.FromEvent(ev);
            if (push is not null)
                await SendAsync(ws, JsonSerializer.Serialize(new { type = "push", message = push }, JsonOpts), ct);
        }
    }

    private static async Task SendAsync(WebSocket ws, string text, CancellationToken ct)
    {
        if (ws.State != WebSocketState.Open) return;
        var bytes = Encoding.UTF8.GetBytes(text);
        await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct);
    }

    private sealed class WsClient
    {
        public HashSet<string> Sessions { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Types { get; } = new(StringComparer.Ordinal);
    }
}
