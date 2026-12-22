using System.Net;
using System.Text;
using System.Text.Json;
using OpenCodeNet.Core.Chat;
using OpenCodeNet.Core.Providers;

namespace OpenCodeNet.Tests;

public sealed class ProviderTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly string _responseJson;
        public string? RequestBody { get; private set; }
        public string? Authorization { get; private set; }

        public StubHandler(string responseJson) => _responseJson = responseJson;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Authorization = request.Headers.Authorization?.ToString();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_responseJson, Encoding.UTF8, "application/json"),
            };
        }
    }

    private sealed class SseHandler : HttpMessageHandler
    {
        private readonly string _sse;
        public string? RequestBody { get; private set; }

        public SseHandler(string sse) => _sse = sse;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_sse, Encoding.UTF8, "text/event-stream"),
            };
        }
    }

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task CompleteAsync_MapsRequest_AndParsesToolCalls()
    {
        const string response = """
        {
          "choices": [{
            "message": {
              "role": "assistant",
              "content": null,
              "tool_calls": [{
                "id": "call_1",
                "type": "function",
                "function": { "name": "read", "arguments": "{\"path\":\"a.txt\"}" }
              }]
            }
          }],
          "usage": { "prompt_tokens": 12, "completion_tokens": 3 }
        }
        """;
        var handler = new StubHandler(response);
        var http = new HttpClient(handler);
        var model = new OpenAiCompatibleModel(http, new OpenAiModelOptions
        {
            BaseUrl = "http://fake.local/v1/",
            ApiKey = "sk-test",
            Model = "test-model",
        });

        IReadOnlyList<ChatMessage> messages =
        [
            ChatMessage.System("you are a test"),
            ChatMessage.User("read a.txt"),
        ];
        IReadOnlyList<ToolSpec> tools = [new ToolSpec("read", "read a file", """{"type":"object","properties":{"path":{"type":"string"}}}""")];

        var turn = await model.CompleteAsync(messages, tools);

        Assert.Equal("Bearer sk-test", handler.Authorization);
        Assert.Single(turn.ToolCalls);
        Assert.Equal("call_1", turn.ToolCalls[0].Id);
        Assert.Equal("read", turn.ToolCalls[0].Name);
        Assert.Contains("a.txt", turn.ToolCalls[0].ArgumentsJson);
        Assert.Equal(12, turn.Usage!.InputTokens);
        Assert.Equal(3, turn.Usage.OutputTokens);

        using var req = JsonDocument.Parse(handler.RequestBody!);
        var root = req.RootElement;
        Assert.Equal("test-model", root.GetProperty("model").GetString());
        Assert.False(root.GetProperty("stream").GetBoolean());
        Assert.Equal("auto", root.GetProperty("tool_choice").GetString());
        Assert.Equal("read", root.GetProperty("tools")[0].GetProperty("function").GetProperty("name").GetString());
        Assert.Equal("system", root.GetProperty("messages")[0].GetProperty("role").GetString());
        Assert.Equal("user", root.GetProperty("messages")[1].GetProperty("role").GetString());
    }

    [Fact]
    public async Task CompleteAsync_SerializesAssistantToolCalls_AndToolResults()
    {
        const string response = """
        { "choices": [{ "message": { "role": "assistant", "content": "final answer" } }] }
        """;
        var handler = new StubHandler(response);
        var model = new OpenAiCompatibleModel(new HttpClient(handler), new OpenAiModelOptions
        {
            BaseUrl = "http://fake.local/v1",
            Model = "test-model",
        });

        IReadOnlyList<ChatMessage> messages =
        [
            ChatMessage.System("sys"),
            ChatMessage.User("do it"),
            ChatMessage.Assistant("calling tool", [new ToolCall { Id = "call_9", Name = "glob", ArgumentsJson = """{"pattern":"**/*.cs"}""" }]),
            ChatMessage.ToolResult("call_9", "glob", "Program.cs"),
        ];

        var turn = await model.CompleteAsync(messages, []);

        Assert.Equal("final answer", turn.Text);
        Assert.Empty(turn.ToolCalls);
        Assert.Null(turn.Usage);

        using var req = JsonDocument.Parse(handler.RequestBody!);
        var msgs = req.RootElement.GetProperty("messages");
        var assistant = msgs[2];
        Assert.Equal("assistant", assistant.GetProperty("role").GetString());
        Assert.Equal("call_9", assistant.GetProperty("tool_calls")[0].GetProperty("id").GetString());
        Assert.Equal("function", assistant.GetProperty("tool_calls")[0].GetProperty("type").GetString());
        Assert.Equal("glob", assistant.GetProperty("tool_calls")[0].GetProperty("function").GetProperty("name").GetString());
        var tool = msgs[3];
        Assert.Equal("tool", tool.GetProperty("role").GetString());
        Assert.Equal("call_9", tool.GetProperty("tool_call_id").GetString());
        Assert.Equal("Program.cs", tool.GetProperty("content").GetString());
        // 没有工具时不应发送 tools / tool_choice
        Assert.False(req.RootElement.TryGetProperty("tools", out _));
    }

    [Fact]
    public async Task StreamAsync_ParsesSse_DeltasAndToolCalls()
    {
        const string sse = """
            data: {"choices":[{"delta":{"content":"我来"},"index":0}]}

            data: {"choices":[{"delta":{"content":"读取文件。"},"index":0}]}

            data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_s1","type":"function","function":{"name":"read","arguments":""}}]}}]}

            data: {"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":"{\"path\":\""}}]}}]}

            data: {"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":"a.txt\"}"}}]}}]}

            data: {"choices":[{"delta":{},"finish_reason":"tool_calls"}]}

            data: {"usage":{"prompt_tokens":8,"completion_tokens":4},"choices":[]}

            data: [DONE]

            """;

        var handler = new SseHandler(sse);
        var model = new OpenAiCompatibleModel(new HttpClient(handler), new OpenAiModelOptions
        {
            BaseUrl = "http://fake.local/v1",
            Model = "test-model",
        });

        IReadOnlyList<ChatMessage> messages = [ChatMessage.User("read a.txt")];
        IReadOnlyList<ToolSpec> tools = [new ToolSpec("read", "read a file", """{"type":"object","properties":{"path":{"type":"string"}}}""")];
        var deltas = new List<string>();

        var turn = await model.StreamAsync(messages, tools, deltas.Add);

        Assert.Equal("我来读取文件。", turn.Text);
        Assert.Equal(["我来", "读取文件。"], deltas);
        Assert.Single(turn.ToolCalls);
        Assert.Equal("call_s1", turn.ToolCalls[0].Id);
        Assert.Equal("read", turn.ToolCalls[0].Name);
        Assert.Contains("a.txt", turn.ToolCalls[0].ArgumentsJson);
        Assert.Equal(8, turn.Usage!.InputTokens);
        Assert.Equal(4, turn.Usage.OutputTokens);

        using var req = JsonDocument.Parse(handler.RequestBody!);
        Assert.True(req.RootElement.GetProperty("stream").GetBoolean());
    }
}
