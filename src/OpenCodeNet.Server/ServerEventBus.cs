using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using OpenCodeNet.Core.Protocol;

namespace OpenCodeNet.Server;

/// <summary>
/// 单条 SSE 事件流 + 多订阅者扇出，对应 OpenCode client/shared-events.ts 的 Lite 版。
/// 使用有界 Channel，慢消费者会被主动断开，避免无限缓冲。
/// </summary>
public sealed class ServerEventBus
{
    private readonly Channel<EventEnvelope> _channel = Channel.CreateBounded<EventEnvelope>(
        new BoundedChannelOptions(4096)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = false,
            SingleWriter = false,
        });

    public ValueTask PublishAsync(EventEnvelope ev) => _channel.Writer.WriteAsync(ev);

    public async IAsyncEnumerable<EventEnvelope> SubscribeAsync(
        IReadOnlyList<string>? types,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var filter = types is { Count: > 0 } ? new HashSet<string>(types, StringComparer.Ordinal) : null;

        await foreach (var ev in _channel.Reader.ReadAllAsync(cancellationToken))
        {
            if (filter is not null && !filter.Contains(ev.Type) && ev.Type != EventCatalog.ServerConnected)
                continue;
            yield return ev;
        }
    }

    public static string ToSse(EventEnvelope ev) =>
        "data: " + JsonSerializer.Serialize(ev, JsonOptions) + "\n\n";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
}
