using System.Net;
using System.Text;
using OpenCodeNet.Core.Chat;
using OpenCodeNet.Core.Providers;

namespace OpenCodeNet.Tests;

public sealed class ModelErrorTests
{
    [Fact]
    public async Task FreeUsageLimitError_NoRetryAndCapturesErrorCode()
    {
        var calls = 0;
        const string body = """{"type":"error","error":{"type":"FreeUsageLimitError","message":"Free usage limit reached."}}""";
        var handler = new StubHandler(_ =>
        {
            calls++;
            return new HttpResponseMessage((HttpStatusCode)429)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
        });
        using var http = new HttpClient(handler);
        var model = new OpenAiCompatibleModel(http, new OpenAiModelOptions
        {
            BaseUrl = "https://opencode.ai/inference/openai/v1",
            ApiKey = "public",
            Model = "big-pickle",
        });

        var ex = await Assert.ThrowsAsync<ModelHttpException>(
            () => model.CompleteAsync([ChatMessage.User("hi")], []));

        Assert.Equal(429, ex.StatusCode);
        Assert.Equal("FreeUsageLimitError", ex.ErrorCode);
        // 确定性错误不应重试
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Generic429_StillRetries()
    {
        var calls = 0;
        var handler = new StubHandler(_ =>
        {
            calls++;
            return new HttpResponseMessage((HttpStatusCode)429)
            {
                Content = new StringContent("""{"error":{"message":"rate limited"}}""", Encoding.UTF8, "application/json"),
            };
        });
        using var http = new HttpClient(handler);
        var model = new OpenAiCompatibleModel(http, new OpenAiModelOptions
        {
            BaseUrl = "https://api.example.com/v1",
            ApiKey = "k",
            Model = "m",
        });

        var ex = await Assert.ThrowsAsync<ModelHttpException>(
            () => model.CompleteAsync([ChatMessage.User("hi")], []));

        Assert.Equal(429, ex.StatusCode);
        Assert.Null(ex.ErrorCode);
        Assert.Equal(3, calls);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
