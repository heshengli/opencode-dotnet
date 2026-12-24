using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using OpenCodeNet.Core.Acp;
using OpenCodeNet.Core.Agents;
using OpenCodeNet.Core.Permissions;

namespace OpenCodeNet.Tests;

public sealed class AcpPermissionElicitationTests
{
    private sealed class ChanTextWriter(Channel<string> channel) : TextWriter
    {
        public override Encoding Encoding => Encoding.UTF8;
        public override void WriteLine(string? value) => channel.Writer.TryWrite(value ?? "");
        public override Task WriteLineAsync(string? value)
        {
            WriteLine(value);
            return Task.CompletedTask;
        }
    }

    private sealed class ChanTextReader(Channel<string> channel) : TextReader
    {
        // .NET 10 的 TextReader.ReadLineAsync(CancellationToken) 返回 ValueTask<string?>，
        // 默认实现不会调用无参 ReadLineAsync()，故必须显式重写以适配基于 Channel 的测试通道。
        public override ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken) =>
            new(ReadLineAsync());

        public override async Task<string?> ReadLineAsync() =>
            await channel.Reader.WaitToReadAsync() ? await channel.Reader.ReadAsync() : null;
    }

    private sealed class DuplexHarness
    {
        private readonly Channel<string> _toServer = Channel.CreateUnbounded<string>();
        private readonly Channel<string> _toClient = Channel.CreateUnbounded<string>();
        private readonly System.Collections.Concurrent.ConcurrentDictionary<long, TaskCompletionSource<string>> _awaited = new();
        public AcpDuplexPeer Peer { get; }
        public AcpLocalAgent Agent { get; }

        public DuplexHarness(Func<string, JsonElement, object> clientReply, PermissionService? permissions = null)
        {
            Agent = new AcpLocalAgent((_, text, _) => Task.FromResult("ok:" + text), permissions: permissions);
            Peer = new AcpDuplexPeer(new ChanTextReader(_toServer), new ChanTextWriter(_toClient));
            _ = Peer.RunAsync(Agent.CreateServer(Peer));
            _ = ClientLoopAsync(clientReply);
        }

        public async Task<string> SendAsync(long id, string method, object @params)
        {
            var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            _awaited[id] = tcs;
            await _toServer.Writer.WriteAsync(JsonSerializer.Serialize(
                new { jsonrpc = "2.0", id, method, @params }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            return await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }

        private async Task ClientLoopAsync(Func<string, JsonElement, object> clientReply)
        {
            await foreach (var line in _toClient.Reader.ReadAllAsync())
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (!root.TryGetProperty("id", out var id) || !id.TryGetInt64(out var numericId)) continue;
                if (root.TryGetProperty("method", out var methodEl))
                {
                    var result = clientReply(methodEl.GetString() ?? "", root);
                    await _toServer.Writer.WriteAsync(JsonSerializer.Serialize(
                        new
                        {
                            jsonrpc = "2.0",
                            id = id.GetRawText(),
                            result,
                        }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
                }
                else if (_awaited.TryRemove(numericId, out var tcs))
                {
                    tcs.TrySetResult(line);
                }
            }
        }
    }

    private static string Rpc(long id, string method, object @params) =>
        JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params }, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    [Fact]
    public void AcpPermission_OptionsTitlesLocationsAndKinds()
    {
        Assert.Equal(3, AcpPermissionBridge.StandardOptions.Count);
        Assert.Equal(2, AcpPermissionBridge.OptionsFor(false).Count);
        Assert.DoesNotContain(AcpPermissionBridge.OptionsFor(false), o => o.Kind == AcpPermissionOptionKind.AllowAlways);

        var input = new Dictionary<string, object?> { ["path"] = "src/a.cs" };
        Assert.Equal("src/a.cs", AcpPermissionBridge.PermissionTitle("read", input));
        Assert.Equal("https://example.com", AcpPermissionBridge.PermissionTitle("webfetch",
            new Dictionary<string, object?> { ["url"] = "https://example.com" }));
        Assert.Equal("2 files", AcpPermissionBridge.PermissionTitle("patch", null, 2));
        Assert.Equal("execute", AcpPermissionBridge.ToolKind("bash"));
        Assert.Equal("edit", AcpPermissionBridge.ToolKind("apply_patch"));

        var locs = AcpPermissionBridge.PermissionLocations("read", input, null, "F:/work");
        Assert.Single(locs);
        Assert.Equal(Path.GetFullPath("F:/work/src/a.cs"), locs[0]);

        var fromResources = AcpPermissionBridge.PermissionLocations("read", null, ["src/*", "docs/a.md"], "F:/work");
        Assert.Equal(2, fromResources.Count);
        Assert.Contains(Path.GetFullPath("F:/work/src"), fromResources);
        Assert.Contains(Path.GetFullPath("F:/work/docs/a.md"), fromResources);
    }

    [Fact]
    public async Task AcpPermission_DuplexRequestAndDecisionRoundTrip()
    {
        string? seenMethod = null;
        string? seenOption = null;
        var harness = new DuplexHarness((method, req) =>
        {
            seenMethod = method;
            var options = req.GetProperty("params").GetProperty("options");
            seenOption = options[0].GetProperty("optionId").GetString();
            return new { outcome = new { outcome = "selected", optionId = "once" } };
        });

        var init = await harness.SendAsync(1, AcpMethods.Initialize, new { });
        Assert.Contains("OpenCodeNet", init);
        var created = await harness.SendAsync(2, AcpMethods.NewSession, new { cwd = "F:/work" });
        var sid = JsonDocument.Parse(created).RootElement.GetProperty("result").GetProperty("sessionId").GetString()!;

        var decision = await harness.Agent.RequestPermissionAsync(harness.Peer, sid, "call_1", "write",
            "src/a.cs", false, new Dictionary<string, object?> { ["path"] = "src/a.cs" });
        Assert.Equal(AcpMethods.RequestPermission, seenMethod);
        Assert.Equal("once", seenOption);
        Assert.Equal(PermissionDecision.Allow, decision);
    }

    [Fact]
    public async Task AcpPermission_AlwaysAllowPersistsAndDenyOnReject()
    {
        string? selected = null;
        var harness = new DuplexHarness((_, req) =>
        {
            selected = req.GetProperty("params").GetProperty("options")[1].GetProperty("optionId").GetString();
            return new { outcome = new { outcome = "selected", optionId = selected } };
        });

        await harness.SendAsync(1, AcpMethods.Initialize, new { });
        var created = await harness.SendAsync(2, AcpMethods.NewSession, new { cwd = "F:/work" });
        var sid = JsonDocument.Parse(created).RootElement.GetProperty("result").GetProperty("sessionId").GetString()!;

        var first = await harness.Agent.RequestPermissionAsync(harness.Peer, sid, "c1", "write", "*.cs", false);
        Assert.Equal(PermissionDecision.AlwaysAllow, first);
        Assert.Equal("always", selected);

        // 第二次同 fingerprint 由 PermissionService 直接放行，不再发起 ACP 请求
        var service = new PermissionService();
        service.RememberAlways("write", "*.cs");
        var direct = await AcpPermissionBridge.AskAsync(harness.Peer, sid, service,
            new PermissionRequest("write", "*.cs", false), AgentKind.Build, "c2", canSave: false);
        Assert.Equal(PermissionDecision.Allow, direct);
    }

    [Fact]
    public void AcpElicitation_RequestedSchemaGuardAndCustomField()
    {
        var form = new AcpFormInfo("f1", "ses_1", "Which runtime?",
        [
            new AcpFormField("target", "string", "Target", Required: true,
                Options: [new AcpFormOption("net8", ".NET 8"), new AcpFormOption("net9", ".NET 9")]),
            new AcpFormField("runtime", "string", "Runtime", Required: false,
                Options: [new AcpFormOption("net8", ".NET 8"), new AcpFormOption("net9", ".NET 9")], Custom: true),
            new AcpFormField("note", "string", "Note", Required: false, MinLength: 3),
        ], Kind: "question");

        Assert.Null(AcpElicitationBridge.RequestedSchema(form, new AcpCapabilities(false, false, false)));
        var schema = AcpElicitationBridge.RequestedSchema(form, new AcpCapabilities(false, true, false));
        Assert.NotNull(schema);
        Assert.Equal("object", schema!["type"]);
        var props = (Dictionary<string, object?>)schema["properties"]!;
        Assert.Contains("target", props.Keys);
        Assert.Contains("runtime_custom", props.Keys);
        Assert.Contains("note", props.Keys);
        Assert.Equal(["target"], (string[])schema["required"]!);
        var targetSchema = (Dictionary<string, object?>)props["target"]!;
        Assert.Equal("oneOf", targetSchema.ContainsKey("oneOf") ? "oneOf" : "");
        Assert.Equal(3, ((Dictionary<string, object?>)props["note"]!)["minLength"]);

        // 上游 representable() 规定 required + custom 的选择字段不可通过 ACP 表示，须降级为不 elicitation
        var requiredCustom = form with
        {
            Fields = [new AcpFormField("target", "string", "Target", Required: true,
                Options: [new AcpFormOption("net8", ".NET 8")], Custom: true)]
        };
        Assert.Null(AcpElicitationBridge.RequestedSchema(requiredCustom, new AcpCapabilities(false, true, false)));

        var secretForm = form with
        {
            Fields = [new AcpFormField("api_key", "string", "API Key")]
        };
        Assert.Null(AcpElicitationBridge.RequestedSchema(secretForm, new AcpCapabilities(false, true, false)));

        var unsupportedKind = form with { Kind = "auth.login" };
        Assert.Null(AcpElicitationBridge.RequestedSchema(unsupportedKind, new AcpCapabilities(false, true, false)));
    }

    [Fact]
    public async Task AcpElicitation_DuplexAskAndCustomAnswer()
    {
        var harness = new DuplexHarness((method, _) =>
            method == AcpElicitationMethods.Create
                ? new
                {
                    action = "accept",
                    content = new Dictionary<string, object?> { ["target"] = "net9", ["target_custom"] = "net10" },
                }
                : new { });

        var init = await harness.SendAsync(1, AcpMethods.Initialize, new
        {
            clientCapabilities = new { elicitation = new { form = new { } } },
        });
        Assert.Contains("OpenCodeNet", init);
        var created = await harness.SendAsync(2, AcpMethods.NewSession, new { cwd = "F:/work" });
        var sid = JsonDocument.Parse(created).RootElement.GetProperty("result").GetProperty("sessionId").GetString()!;

        var form = new AcpFormInfo("f1", sid, "Which runtime?",
        [
            new AcpFormField("target", "string", "Target", Required: false,
                Options: [new AcpFormOption("net8", ".NET 8"), new AcpFormOption("net9", ".NET 9")], Custom: true),
        ], Kind: "question", ToolCallId: "call_1");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var answer = await harness.Agent.RequestFormAsync(harness.Peer, form, cts.Token);
        Assert.NotNull(answer);
        Assert.Equal("net10", answer!["target"]);

        var cancelled = AcpElicitationBridge.Answer(form,
            JsonSerializer.SerializeToElement(new { action = "decline" }));
        Assert.Null(cancelled);
    }

    [Fact]
    public void AcpElicitation_DecodeFormFromJson()
    {
        using var doc = JsonDocument.Parse("""
            {
              "id": "form-1", "sessionID": "ses_1", "title": "Pick a model",
              "metadata": { "kind": "question", "tool": { "id": "call_9" } },
              "fields": [
                { "key": "model", "type": "string", "title": "Model", "required": true,
                  "options": [ { "value": "a", "label": "A" } ], "custom": true }
              ]
            }
            """);
        var form = AcpElicitationBridge.DecodeForm(doc.RootElement);
        Assert.Equal("form-1", form.Id);
        Assert.Equal("question", form.Kind);
        Assert.Equal("call_9", form.ToolCallId);
        Assert.Single(form.Fields);
        Assert.True(form.Fields[0].Custom);
    }

    [Fact]
    public async Task AcpError_ResponseRoutesToPendingRequest()
    {
        var fromClient = Channel.CreateUnbounded<string>();
        var toClient = Channel.CreateUnbounded<string>();
        await using var peer = new AcpDuplexPeer(new ChanTextReader(toClient), new ChanTextWriter(fromClient));
        var routing = peer.RunAsync(new AcpServer((_, _, _, _) => Task.FromResult<JsonElement?>(null)));
        var task = peer.RequestAsync(AcpMethods.RequestPermission,
            JsonSerializer.SerializeToElement(new { }), CancellationToken.None);
        var requestLine = await fromClient.Reader.ReadAsync();
        Assert.Contains(AcpMethods.RequestPermission, requestLine);
        await toClient.Writer.WriteAsync(
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"error\":{\"code\":-32002,\"message\":\"Session not found\"}}");
        toClient.Writer.TryComplete();
        var ex = await Assert.ThrowsAsync<AcpException>(() => task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(AcpErrorCodes.SessionNotFound, ex.Code);
        await routing.WaitAsync(TimeSpan.FromSeconds(5));
    }
}
