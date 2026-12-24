using System.Net.WebSockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using System.Text;
using System.Text.Json;
using OpenCodeNet.Core.Acp;
using OpenCodeNet.Core.Protocol;
using OpenCodeNet.Server;

namespace OpenCodeNet.Tests;

public sealed class AcpAndWebSocketTests
{
    private sealed class RecordingPeer : IAcpPeer
    {
        public List<(string Method, string Params)> Notifications { get; } = [];
        public Task NotifyAsync(string method, object parameters, CancellationToken ct = default)
        {
            Notifications.Add((method, JsonSerializer.Serialize(parameters, new JsonSerializerOptions(JsonSerializerDefaults.Web))));
            return Task.CompletedTask;
        }
        public Task<JsonElement> RequestAsync(string method, JsonElement parameters, CancellationToken ct = default) =>
            Task.FromResult(JsonSerializer.SerializeToElement(new { }));
    }

    private static string Rpc(long id, string method, object @params) =>
        JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params }, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    [Fact]
    public async Task Acp_InitializeAndCapabilities()
    {
        var peer = new RecordingPeer();
        var agent = new AcpLocalAgent((_, text, _) => Task.FromResult(text));
        var server = agent.CreateServer(peer);

        var resp = await server.HandleLineAsync(Rpc(1, AcpMethods.Initialize, new
        {
            protocolVersion = 1,
            clientCapabilities = new
            {
                _meta = new Dictionary<string, object> { [AcpCapabilities.ChildSessionUpdatesKey] = true },
                elicitation = new { form = new { } },
                session = new { compaction = new { } },
            },
        }), peer);
        Assert.NotNull(resp);
        using var doc = JsonDocument.Parse(resp!);
        Assert.Equal("OpenCodeNet", doc.RootElement.GetProperty("result").GetProperty("agentInfo").GetProperty("name").GetString());
        Assert.True(agent.ClientCapabilities.ChildSessionUpdates);
        Assert.True(agent.ClientCapabilities.FormElicitation);
        Assert.True(agent.ClientCapabilities.Compaction);
    }

    [Fact]
    public async Task Acp_SessionLifecyclePromptUpdatesAndErrors()
    {
        var peer = new RecordingPeer();
        var agent = new AcpLocalAgent((_, text, _) => Task.FromResult("reply:" + text));
        var server = agent.CreateServer(peer);

        var init = await server.HandleLineAsync(Rpc(1, AcpMethods.Initialize, new { }), peer);
        Assert.NotNull(init);

        var newResp = await server.HandleLineAsync(Rpc(2, AcpMethods.NewSession, new { cwd = "F:\\work" }), peer);
        using var newDoc = JsonDocument.Parse(newResp!);
        var sid = newDoc.RootElement.GetProperty("result").GetProperty("sessionId").GetString()!;
        Assert.StartsWith("ses_", sid);

        var list = await server.HandleLineAsync(Rpc(3, AcpMethods.ListSessions, new { }), peer);
        Assert.Contains(sid, list!);

        var prompt = await server.HandleLineAsync(Rpc(4, AcpMethods.Prompt, new
        {
            sessionId = sid,
            content = new object[]
            {
                new { type = "text", text = "hello" },
                new { type = "text", text = "hidden", annotations = new { audience = new[] { "user" } } },
            },
        }), peer);
        using var promptDoc = JsonDocument.Parse(prompt!);
        Assert.Equal("end_turn", promptDoc.RootElement.GetProperty("result").GetProperty("stopReason").GetString());
        Assert.Contains(peer.Notifications, n =>
            n.Method == AcpMethods.SessionUpdate && n.Params.Contains("reply:hello"));
        Assert.DoesNotContain("hidden", peer.Notifications.Last().Params);

        var mode = await server.HandleLineAsync(Rpc(5, AcpMethods.SetMode, new { sessionId = sid, modeId = "plan" }), peer);
        Assert.Contains("plan", mode!);

        var fork = await server.HandleLineAsync(Rpc(6, AcpMethods.ForkSession, new { sessionId = sid }), peer);
        Assert.Contains("sessionId", fork!);

        var missing = await server.HandleLineAsync(Rpc(7, AcpMethods.Prompt, new { sessionId = "ses_missing", content = Array.Empty<object>() }), peer);
        using var errDoc = JsonDocument.Parse(missing!);
        Assert.Equal(AcpErrorCodes.SessionNotFound, errDoc.RootElement.GetProperty("error").GetProperty("code").GetInt32());

        var unknown = await server.HandleLineAsync(Rpc(8, "unknown/method", new { }), peer);
        Assert.Equal(AcpErrorCodes.MethodNotFound, JsonDocument.Parse(unknown!).RootElement.GetProperty("error").GetProperty("code").GetInt32());

        var parseErr = await server.HandleLineAsync("not json", peer);
        Assert.Equal(AcpErrorCodes.ParseError, JsonDocument.Parse(parseErr!).RootElement.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal("null", JsonDocument.Parse(parseErr!).RootElement.GetProperty("id").GetRawText());

        // 通知无响应
        Assert.Null(await server.HandleLineAsync("{\"jsonrpc\":\"2.0\",\"method\":\"session/cancel\",\"params\":{}}", peer));
    }

    [Fact]
    public async Task Cli_AcpInitialize_OutputsJsonRpcResponse()
    {
        using var o = new StringWriter();
        using var e = new StringWriter();
        Assert.Equal(0, await OpenCodeNet.Cli.Commands.EnterpriseCommands.ExecuteAsync("acp", ["initialize"], "", o, e));
        using var doc = JsonDocument.Parse(o.ToString().Trim());
        Assert.Equal("2.0", doc.RootElement.GetProperty("jsonrpc").GetString());
        Assert.Equal("OpenCodeNet", doc.RootElement.GetProperty("result").GetProperty("agentInfo").GetProperty("name").GetString());
    }

    [Fact]
    public void AcpContent_ConvertsBlocksAndAudience()
    {
        using var doc = JsonDocument.Parse("""
            [
              { "type": "text", "text": "visible" },
              { "type": "text", "text": "synthetic", "annotations": { "audience": ["assistant"] } },
              { "type": "text", "text": "ignored", "annotations": { "audience": ["user"] } },
              { "type": "image", "mimeType": "image/png", "data": "AAA=" },
              { "type": "resource_link", "uri": "file:///a.txt", "name": "a.txt", "mimeType": "text/plain" }
            ]
            """);
        var parts = AcpContent.PromptContentToParts(doc.RootElement);
        Assert.Equal(5, parts.Count);
        Assert.True(parts[1].Synthetic);
        Assert.True(parts[2].Ignored);
        Assert.Equal("data:image/png;base64,AAA=", parts[3].Url);
        Assert.Equal("visible", AcpContent.ExtractText(parts));
    }

    [Fact]
    public void PushMessageFactory_MapsEvents()
    {
        var perm = PushMessageFactory.FromEvent(EventEnvelope.Ephemeral("permission.requested", new { }) with { AggregateId = "s1", Seq = 3 });
        Assert.NotNull(perm);
        Assert.Equal("permission", perm!.Type);
        Assert.Equal(1, perm.V);
        Assert.True(perm.Attention);
        Assert.Equal("s1:3", perm.Id);

        var form = PushMessageFactory.FromEvent(EventEnvelope.Ephemeral("form.requested", new { }));
        Assert.Equal("form", form!.Type);
        Assert.True(form.Attention);

        var clear = PushMessageFactory.FromEvent(EventEnvelope.Ephemeral("session.idle", new { }));
        Assert.Equal("clear", clear!.Type);
        Assert.Equal("", clear.Body);

        Assert.Null(PushMessageFactory.FromEvent(EventEnvelope.Ephemeral("internal.noop", new { })));
    }

    [Fact]
    public async Task WebSocketHub_SubscribePingAndBroadcast()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        app.UseWebSockets();
        var bus = new ServerEventBus();
        var hub = new WebSocketEventHub();
        app.Map("/ws", async (HttpContext ctx) =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 400; return; }
            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            await hub.HandleConnectionAsync(ws, bus, ctx.RequestAborted);
        });
        await app.StartAsync();
        try
        {
            using var client = new ClientWebSocket();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var url = app.Urls.First().Replace("http://", "ws://") + "/ws";
            await client.ConnectAsync(new Uri(url), cts.Token);

            async Task<string> ReceiveAsync()
            {
                var buf = new byte[8192];
                using var ms = new MemoryStream();
                WebSocketReceiveResult r;
                do
                {
                    r = await client.ReceiveAsync(new ArraySegment<byte>(buf), cts.Token);
                    ms.Write(buf, 0, r.Count);
                } while (!r.EndOfMessage);
                return Encoding.UTF8.GetString(ms.ToArray());
            }

            await client.SendAsync(Encoding.UTF8.GetBytes("{\"type\":\"ping\"}"), WebSocketMessageType.Text, true, cts.Token);
            Assert.Equal("{\"type\":\"pong\"}", await ReceiveAsync());

            await client.SendAsync(Encoding.UTF8.GetBytes("{\"type\":\"subscribe\",\"sessionID\":\"s1\"}"),
                WebSocketMessageType.Text, true, cts.Token);
            await bus.PublishAsync(EventEnvelope.Ephemeral("permission.requested", new { }) with { AggregateId = "s1", Seq = 1 });
            Assert.Contains("permission.requested", await ReceiveAsync());
            var pushText = await ReceiveAsync();
            Assert.Contains("\"type\":\"push\"", pushText);
            Assert.Contains("\"attention\":true", pushText);

            await client.CloseAsync(WebSocketCloseStatus.NormalClosure, null, cts.Token);
        }
        finally { await app.StopAsync(); }
    }
}
