using System.Net;
using System.Text;
using System.Text.Json;
using OpenCodeNet.Core.Codemode;

namespace OpenCodeNet.Codemode.Tests;

/// <summary>对齐 @opencode/codemode openapi/{spec,runtime} 的边界测试。</summary>
public sealed class OpenApiTests
{
    private static JsonElement Spec(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static HttpClient Stub(Func<HttpRequestMessage, HttpResponseMessage> handler) =>
        new(new StubHandler(handler));

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(handler(request));
    }

    private sealed class EchoHandler(List<string> urls, List<string?> auths, List<string?> bodies) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            urls.Add(request.RequestUri!.ToString());
            auths.Add(request.Headers.Authorization?.ToString());
            bodies.Add(request.Content?.ReadAsStringAsync(ct).GetAwaiter().GetResult());
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"ok":true}""", Encoding.UTF8, "application/json"),
            };
            return Task.FromResult(response);
        }
    }

    [Fact]
    public void FromSpec_RejectsTransportsAndUnsupportedParameters()
    {
        var spec = Spec("""
        {
          "openapi": "3.1.0",
          "servers": [{"url": "https://api.example.test"}],
          "paths": {
            "/ws": {"get": {"operationId": "ws", "x-websocket": true, "responses": {"200": {"description": "ok"}}}},
            "/sse": {"get": {"operationId": "sse", "responses": {"200": {"description": "ok", "content": {"text/event-stream": {}}}}}},
            "/bin": {"get": {"operationId": "bin", "responses": {"200": {"description": "ok", "content": {"application/octet-stream": {}}}}}},
            "/cookie": {"get": {"operationId": "cookie", "parameters": [{"name": "sid", "in": "cookie", "schema": {"type": "string"}}], "responses": {"204": {"description": "ok"}}}},
            "/ok": {"get": {"operationId": "ok", "responses": {"204": {"description": "ok"}}}}
          }
        }
        """);
        var result = CodeModeOpenApi.FromSpec(spec);
        Assert.Single(result.Tools);
        Assert.Equal("ok", result.Tools[0].Path);
        Assert.Equal(4, result.Skipped.Count);
        Assert.Contains(result.Skipped, s => s.Reason.Contains("WebSocket"));
        Assert.Contains(result.Skipped, s => s.Reason.Contains("SSE"));
        Assert.Contains(result.Skipped, s => s.Reason.Contains("binary"));
        Assert.Contains(result.Skipped, s => s.Reason.Contains("cookie"));
    }

    [Fact]
    public void FromSpec_ProjectsDirectionalSchemasAndFlattensRequestBody()
    {
        var spec = Spec("""
        {
          "openapi": "3.1.0",
          "servers": [{"url": "https://api.example.test"}],
          "paths": {
            "/users": {
              "post": {
                "operationId": "users.create",
                "requestBody": {
                  "required": true,
                  "content": {"application/json": {"schema": {
                    "type": "object", "additionalProperties": false,
                    "properties": {"name": {"type": "string"}, "id": {"type": "string", "readOnly": true}},
                    "required": ["name", "id"]
                  }}}
                },
                "responses": {"200": {"description": "ok", "content": {"application/json": {"schema": {
                  "type": "object", "properties": {"id": {"type": "string"}, "secret": {"type": "string", "writeOnly": true}},
                  "required": ["id", "secret"]
                }}}}}
              }
            }
          }
        }
        """);
        var tool = Assert.Single(CodeModeOpenApi.FromSpec(spec).Tools);
        Assert.Equal("users.create", tool.Path);
        Assert.Equal("object", tool.Body?.Mode);
        Assert.Contains(tool.Fields, f => f.Name == "name" && f.Location == "body" && f.Required);
        Assert.DoesNotContain(tool.Fields, f => f.Name == "id");
        Assert.NotNull(tool.OutputJsonSchema);
        Assert.Contains("id", tool.OutputJsonSchema!);
        Assert.DoesNotContain("secret", tool.OutputJsonSchema!);
    }

    [Fact]
    public async Task Invoke_BindsPathQueryHeaderAndBody()
    {
        var spec = Spec("""
        {
          "openapi": "3.1.0",
          "servers": [{"url": "https://api.example.test/v1"}],
          "paths": {
            "/users/{userId}": {
              "post": {
                "operationId": "users.update",
                "parameters": [
                  {"name": "userId", "in": "path", "required": true, "schema": {"type": "string"}},
                  {"name": "tags", "in": "query", "style": "form", "explode": true, "schema": {"type": "array", "items": {"type": "string"}}},
                  {"name": "X-Trace", "in": "header", "schema": {"type": "string"}}
                ],
                "requestBody": {"required": true, "content": {"application/json": {"schema": {"type": "object", "additionalProperties": false, "properties": {"name": {"type": "string"}}, "required": ["name"]}}}},
                "responses": {"200": {"description": "ok", "content": {"application/json": {"schema": {"type": "object"}}}}}
              }
            }
          }
        }
        """);
        var tool = Assert.Single(CodeModeOpenApi.FromSpec(spec, headers: new Dictionary<string, string> { ["X-Static"] = "s" }).Tools);
        var urls = new List<string>();
        var auths = new List<string?>();
        var bodies = new List<string?>();
        var result = await CodeModeOpenApi.InvokeAsync(tool, new Dictionary<string, object?>
        {
            ["userId"] = "a/b", ["tags"] = new List<object?> { "x", "y" },
            ["X-Trace"] = "t1", ["name"] = "Ada",
        }, new HttpClient(new EchoHandler(urls, auths, bodies)));

        Assert.True(result.Ok, result.Error);
        Assert.Equal("https://api.example.test/v1/users/a%2Fb?tags=x&tags=y", Assert.Single(urls));
        Assert.Equal("""{"name":"Ada"}""", Assert.Single(bodies));
        var parsed = Assert.IsAssignableFrom<JsonElement>(result.Value);
        Assert.True(parsed.GetProperty("ok").GetBoolean());
    }

    [Fact]
    public async Task Invoke_AppliesBearerAndApiKeyAuthAndRejectsMissingCredential()
    {
        var spec = Spec("""
        {
          "openapi": "3.1.0",
          "servers": [{"url": "https://api.example.test"}],
          "components": {"securitySchemes": {
            "Bearer": {"type": "http", "scheme": "bearer"},
            "ApiKey": {"type": "apiKey", "in": "header", "name": "X-Api-Key"}
          }},
          "paths": {
            "/a": {"get": {"operationId": "a", "security": [{"Bearer": []}], "responses": {"204": {"description": "ok"}}}},
            "/b": {"get": {"operationId": "b", "security": [{"ApiKey": []}], "responses": {"204": {"description": "ok"}}}}
          }
        }
        """);
        var tools = CodeModeOpenApi.FromSpec(spec, authResolver: ctx => ctx.Name switch
        {
            "Bearer" => new CodeModeOpenApi.Credential("bearer", Token: "tok"),
            "ApiKey" => new CodeModeOpenApi.Credential("apiKey", Value: "key123"),
            _ => null,
        }).Tools;
        var urls = new List<string>();
        var auths = new List<string?>();
        var bodies = new List<string?>();
        var client = new HttpClient(new EchoHandler(urls, auths, bodies));

        Assert.True((await CodeModeOpenApi.InvokeAsync(tools[0], null, client)).Ok);
        Assert.Equal("Bearer tok", auths[0]);
        Assert.True((await CodeModeOpenApi.InvokeAsync(tools[1], null, client)).Ok);
        Assert.Equal("https://api.example.test/b", urls[^1]);

        var noAuth = CodeModeOpenApi.FromSpec(spec).Tools;
        var failed = await CodeModeOpenApi.InvokeAsync(noAuth[0], null, client);
        Assert.False(failed.Ok);
        Assert.Contains("requires authentication", failed.Error!);
    }

    [Fact]
    public async Task Invoke_TruncatesErrorBodyAndCapsResponseSize()
    {
        var longError = new string('e', 2000);
        var errorClient = Stub(_ => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent(longError, Encoding.UTF8, "text/plain"),
        });
        var spec = Spec("""
        {"openapi":"3.1.0","servers":[{"url":"https://api.example.test"}],
         "paths":{"/x":{"get":{"operationId":"x","responses":{"200":{"description":"ok"}}}}}}
        """);
        var tool = Assert.Single(CodeModeOpenApi.FromSpec(spec).Tools);
        var failed = await CodeModeOpenApi.InvokeAsync(tool, null, errorClient);
        Assert.False(failed.Ok);
        Assert.Contains("HTTP 400", failed.Error!);
        Assert.Contains("...", failed.Error!);
        Assert.Equal(new string('e', 1024) + "...", failed.Error!.Split("HTTP 400: ").Last());

        var hugeClient = Stub(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(new byte[CodeModeOpenApi.MaxResponseBodyBytes + 1]),
        });
        var tooBig = await CodeModeOpenApi.InvokeAsync(tool, null, hugeClient);
        Assert.False(tooBig.Ok);
        Assert.Contains("50 MiB", tooBig.Error!);
    }

    [Fact]
    public async Task Invoke_RejectsMalformedJsonAndMissingRequiredInput()
    {
        var spec = Spec("""
        {"openapi":"3.1.0","servers":[{"url":"https://api.example.test"}],
         "paths":{"/x/{id}":{"get":{"operationId":"x",
           "parameters":[{"name":"id","in":"path","required":true,"schema":{"type":"string"}}],
           "responses":{"200":{"description":"ok","content":{"application/json":{"schema":{"type":"object"}}}}}}}}}
        """);
        var tool = Assert.Single(CodeModeOpenApi.FromSpec(spec).Tools);
        var missing = await CodeModeOpenApi.InvokeAsync(tool, null, Stub(_ => new HttpResponseMessage(HttpStatusCode.OK)));
        Assert.False(missing.Ok);
        Assert.Contains("Missing required path parameter", missing.Error!);

        var malformed = await CodeModeOpenApi.InvokeAsync(tool,
            new Dictionary<string, object?> { ["id"] = "1" },
            Stub(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{not-json", Encoding.UTF8, "application/json"),
            }));
        Assert.False(malformed.Ok);
        Assert.Contains("malformed JSON", malformed.Error!);
    }
}
