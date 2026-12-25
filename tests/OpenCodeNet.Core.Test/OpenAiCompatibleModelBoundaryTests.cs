using System.Net;
using System.Text;
using OpenCodeNet.Core.Chat;
using OpenCodeNet.Core.Providers;

namespace OpenCodeNet.Tests;

/// <summary>对齐上游 provider 的鉴权刷新、确定性错误码、重试策略与 SSE 容错边界。</summary>
public sealed class OpenAiCompatibleModelBoundaryTests
{
    private sealed class ScriptedHandler(Func<HttpRequestMessage, int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public List<string?> Authorizations { get; } = [];
        public List<string?> DynamicHeaders { get; } = [];
        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Authorizations.Add(request.Headers.Authorization?.ToString());
            DynamicHeaders.Add(request.Headers.TryGetValues("X-Identity", out var vals) ? string.Join(",", vals) : null);
            LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return respond(request, Calls);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static OpenAiCompatibleModel Create(HttpMessageHandler handler, OpenAiModelOptions? options = null) =>
        new(new HttpClient(handler), options ?? new OpenAiModelOptions
        {
            BaseUrl = "http://fake.local/v1",
            ApiKey = "static",
            Model = "m",
        });

    private static readonly IReadOnlyList<ChatMessage> Prompt = [ChatMessage.User("hi")];

    [Fact]
    public async Task BearerTokenProvider_ResolvesFreshTokenPerRequest()
    {
        var tokens = new Queue<string>(["t1", "t2"]);
        var handler = new ScriptedHandler((_, _) => Json(HttpStatusCode.OK,
            """{"choices":[{"message":{"content":"ok"}}]}"""));
        var model = Create(handler, new OpenAiModelOptions
        {
            BaseUrl = "http://fake.local/v1",
            Model = "m",
            BearerTokenProvider = _ => Task.FromResult<string?>(tokens.Dequeue()),
        });

        await model.CompleteAsync(Prompt, []);
        await model.CompleteAsync(Prompt, []);

        Assert.Equal(["Bearer t1", "Bearer t2"], handler.Authorizations);
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task DynamicHeaders_SuppressAuthorization_AndResolvePerRequest()
    {
        var n = 0;
        var handler = new ScriptedHandler((_, _) => Json(HttpStatusCode.OK,
            """{"choices":[{"message":{"content":"ok"}}]}"""));
        var model = Create(handler, new OpenAiModelOptions
        {
            BaseUrl = "http://fake.local/v1",
            Model = "m",
            ApiKey = "should-not-be-sent",
            DynamicHeaders = new Dictionary<string, Func<CancellationToken, Task<string>>>
            {
                ["X-Identity"] = _ => Task.FromResult($"identity:{(++n)}"),
            },
        });

        await model.CompleteAsync(Prompt, []);
        Assert.Equal(["identity:1"], handler.DynamicHeaders);
        Assert.All(handler.Authorizations, Assert.Null);
    }

    [Theory]
    [InlineData("""{"error":{"type":"FreeUsageLimitError","message":"limit"}}""", "FreeUsageLimitError")]
    [InlineData("""{"error":{"code":"quota_exceeded"}}""", "quota_exceeded")]
    [InlineData("""{"type":"InsufficientCredits"}""", "InsufficientCredits")]
    public async Task Deterministic429_ErrorCodes_SkipRetry(string body, string expectedCode)
    {
        var handler = new ScriptedHandler((_, _) => Json((HttpStatusCode)429, body));
        var ex = await Assert.ThrowsAsync<ModelHttpException>(() => Create(handler).CompleteAsync(Prompt, []));
        Assert.Equal(429, ex.StatusCode);
        Assert.Equal(expectedCode, ex.ErrorCode);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task Server500_RetriesThenSucceeds()
    {
        var attempts = 0;
        var handler = new ScriptedHandler((_, _) => ++attempts < 3
            ? Json(HttpStatusCode.InternalServerError, """{"error":{"message":"boom"}}""")
            : Json(HttpStatusCode.OK, """{"choices":[{"message":{"content":"recovered"}}]}"""));

        var turn = await Create(handler).CompleteAsync(Prompt, []);

        Assert.Equal("recovered", turn.Text);
        Assert.Equal(3, handler.Calls);
    }

    [Fact]
    public async Task Client400_FailsImmediatelyWithoutRetry()
    {
        var handler = new ScriptedHandler((_, _) => Json(HttpStatusCode.BadRequest, """{"error":{"code":"bad_request"}}"""));
        var ex = await Assert.ThrowsAsync<ModelHttpException>(() => Create(handler).CompleteAsync(Prompt, []));
        Assert.Equal(400, ex.StatusCode);
        Assert.Equal("bad_request", ex.ErrorCode);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task ResponseWithoutChoices_ThrowsModelHttpException()
    {
        var handler = new ScriptedHandler((_, _) => Json(HttpStatusCode.OK, """{"usage":{"prompt_tokens":1}}"""));
        var ex = await Assert.ThrowsAsync<ModelHttpException>(() => Create(handler).CompleteAsync(Prompt, []));
        Assert.Equal(500, ex.StatusCode);
    }

    [Fact]
    public async Task StreamResponse_WithNonJsonHeartbeat_StillParsesDeltasAndToolCalls()
    {
        const string sse = """
            : keep-alive
            data: :heartbeat

            data: {"choices":[{"delta":{"content":"A"}}]}

            data: {"choices":[{"delta":{"tool_calls":[{"index":1,"id":"call_b","function":{"name":"b","arguments":"{\"x\":1}"}}]}}]}

            data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_a","function":{"name":"a","arguments":""}}]}}]}

            data: [DONE]

            """;
        var handler = new ScriptedHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
        });
        var deltas = new List<string>();

        var turn = await Create(handler).StreamAsync(Prompt, [], deltas.Add);

        Assert.Equal("A", turn.Text);
        Assert.Equal(["A"], deltas);
        Assert.Equal(["call_a", "call_b"], turn.ToolCalls.Select(c => c.Id).ToArray());
        Assert.Equal("{}", turn.ToolCalls[0].ArgumentsJson);
        Assert.Equal("""{"x":1}""", turn.ToolCalls[1].ArgumentsJson);
    }

    [Fact]
    public async Task StreamResponse_Deterministic429_DoesNotRetry()
    {
        var handler = new ScriptedHandler((_, _) => Json((HttpStatusCode)429,
            """{"error":{"type":"FreeUsageLimitError"}}"""));
        var ex = await Assert.ThrowsAsync<ModelHttpException>(
            () => Create(handler).StreamAsync(Prompt, [], _ => { }));
        Assert.Equal("FreeUsageLimitError", ex.ErrorCode);
        Assert.Equal(1, handler.Calls);
    }
}
