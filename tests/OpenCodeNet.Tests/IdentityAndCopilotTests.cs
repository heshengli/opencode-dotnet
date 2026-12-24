using System.Net;
using System.Text;
using System.Text.Json;
using OpenCodeNet.Core.Identity;
using OpenCodeNet.Core.Providers;

namespace OpenCodeNet.Tests;

public sealed class IdentityAndCopilotTests
{
    private sealed class MockHandler(Func<HttpRequestMessage, string, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(string Method, string Url, string Body, string Auth)> Requests { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            Requests.Add((request.Method.Method, request.RequestUri!.ToString(), body,
                request.Headers.Authorization?.ToString() ?? ""));
            return respond(request, body);
        }
    }

    private static HttpResponseMessage Json(object value, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };

    [Fact]
    public void IdentityConfig_LoadsOidcAndCommand()
    {
        var configs = IdentityConfig.LoadFromJson("""
            {
              "identities": {
                "acme": { "type": "oidc", "name": "Acme SSO", "issuer": "https://acme.okta.com/oauth2/default",
                          "client_id": "0oa123", "scope": "openid profile offline_access" },
                "cli": { "type": "command", "command": ["acme-auth", "token"] }
              }
            }
            """);
        Assert.Equal(2, configs.Count);
        Assert.Equal(IdentityKind.Oidc, configs["acme"].Type);
        Assert.Equal("https://acme.okta.com/oauth2/default", configs["acme"].Issuer);
        Assert.Equal(IdentityKind.Command, configs["cli"].Type);
        Assert.Equal(["acme-auth", "token"], configs["cli"].Command);
    }

    [Fact]
    public void Pkce_AndJwtExpiry()
    {
        var pkce = IdentityCrypto.CreatePkce();
        Assert.Equal(43, pkce.Verifier.Length);
        Assert.Equal(43, pkce.Challenge.Length);
        Assert.DoesNotContain('+', pkce.Challenge);
        Assert.DoesNotContain('=', pkce.Challenge);

        // exp = 2000000000 (2033-05-18)
        var header = IdentityCrypto.Base64Url(Encoding.UTF8.GetBytes("{\"alg\":\"RS256\"}"));
        var payload = IdentityCrypto.Base64Url(Encoding.UTF8.GetBytes("{\"sub\":\"alice\",\"exp\":2000000000}"));
        var jwt = header + "." + payload + ".sig";
        Assert.Equal(2000000000L * 1000, IdentityCrypto.JwtExpiryMs(jwt));
        Assert.Equal("alice", IdentityCrypto.JwtSubject(jwt));
        Assert.Null(IdentityCrypto.JwtExpiryMs("opaque-token"));
    }

    [Fact]
    public async Task Identity_OidcSignInRefreshAndBinding()
    {
        using var ws = new TempDir();
        ws.Write("opencode-net.json", """
            { "identities": { "acme": { "type": "oidc", "name": "Acme SSO",
                "issuer": "https://idp.test", "client_id": "cid-1", "scope": "openid offline_access" } } }
            """);
        var tokenCalls = 0;
        var handler = new MockHandler((req, body) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/.well-known/openid-configuration"))
                return Json(new { authorization_endpoint = "https://idp.test/authorize", token_endpoint = "https://idp.test/token", issuer = "https://idp.test" });
            if (req.RequestUri.AbsolutePath == "/token")
            {
                tokenCalls++;
                return Json(tokenCalls == 1
                    ? new { access_token = "access-1", id_token = "id-1", refresh_token = "refresh-1", expires_in = 3600 }
                    : new { access_token = "access-2", expires_in = 3600 });
            }
            return Json(new { }, HttpStatusCode.NotFound);
        });
        string? authUrlSeen = null;
        var manager = new IdentityManager(ws.Root, new HttpClient(handler),
            codeReceiver: (_, url, _) => { authUrlSeen = url.ToString(); return Task.FromResult("auth-code"); });

        var cred = await manager.SignInOidcAsync("acme");
        Assert.Equal("access-1", cred.AccessToken);
        Assert.Equal("cid-1", cred.ClientId);
        Assert.Equal("https://idp.test", cred.Issuer);
        Assert.Contains("code_challenge_method=S256", authUrlSeen);
        Assert.Contains("grant_type=authorization_code", handler.Requests.Last().Body);
        Assert.Contains("code_verifier=", handler.Requests.Last().Body);

        Assert.Equal("access-1", await manager.GetTokenAsync("acme"));
        Assert.Equal("access-1", await manager.ResolveHeaderValueAsync("{identity:acme}"));
        Assert.Equal("plain", await manager.ResolveHeaderValueAsync("plain"));

        await manager.RefreshAsync("acme");
        Assert.Equal("access-2", await manager.GetTokenAsync("acme"));
        Assert.Contains("grant_type=refresh_token", handler.Requests.Last().Body);

        // 凭证绑定：issuer 变更则视为未登录
        ws.Write("opencode-net.json", """
            { "identities": { "acme": { "type": "oidc", "issuer": "https://other-idp", "client_id": "cid-1" } } }
            """);
        Assert.Null(manager.GetCredential("acme", manager.FindConfig("acme")));
        await Assert.ThrowsAsync<IdentitySignInRequiredException>(() => manager.GetTokenAsync("acme"));
    }

    [Fact]
    public async Task Identity_CommandCachingAndSignOut()
    {
        using var ws = new TempDir();
        ws.Write("opencode-net.json", """{ "identities": { "cli": { "type": "command", "command": ["acme-auth", "token"] } } }""");
        var runs = 0;
        var manager = new IdentityManager(ws.Root, new HttpClient(),
            commandRunner: (_, _) => Task.FromResult("cmd-token-" + (++runs)));

        Assert.Equal("cmd-token-1", await manager.GetTokenAsync("cli"));
        Assert.Equal("cmd-token-1", await manager.GetTokenAsync("cli")); // 5 分钟缓存
        Assert.Equal(1, runs);
        Assert.True(manager.SignOut("cli"));
        Assert.Equal("cmd-token-2", await manager.GetTokenAsync("cli"));
        Assert.Equal(2, runs);
    }

    [Fact]
    public async Task Copilot_DeviceLoginAndModelDiscovery()
    {
        var pollCount = 0;
        var handler = new MockHandler((req, body) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/login/device/code")
                return Json(new { verification_uri = "https://github.com/login/device", user_code = "ABCD-1234",
                    device_code = "dev-1", interval = 1, expires_in = 900 });
            if (path == "/login/oauth/access_token")
            {
                pollCount++;
                return pollCount == 1 ? Json(new { error = "authorization_pending" })
                    : Json(new { access_token = "ghu_test" });
            }
            if (path == "/user")
                return Json(new { chat_enabled = true, endpoints = new { api = "https://api.githubcopilot.com" } });
            if (path == "/models")
            {
                Assert.Equal("Bearer ghu_test", req.Headers.Authorization?.ToString());
                Assert.Contains("Copilot-Integration-Id", req.Headers.Select(h => h.Key));
                return Json(new
                {
                    data = new object[]
                    {
                        new {
                            id = "gpt-4.1", name = "GPT-4.1", version = "2025-04-14", model_picker_enabled = true,
                            capabilities = new {
                                family = "gpt-4.1",
                                limits = new { max_context_window_tokens = 1047576, max_prompt_tokens = 1047576, max_output_tokens = 32768 },
                                supports = new { streaming = true, tool_calls = true },
                            },
                            supported_endpoints = new[] { "/chat/completions" },
                            billing = new { token_prices = new { batch_size = 10000, @default = new { input_price = 2.0, output_price = 8.0 } } },
                        },
                        new { id = "hidden", name = "Hidden", model_picker_enabled = false, capabilities = new { family = "x" } },
                    },
                });
            }
            return Json(new { }, HttpStatusCode.NotFound);
        });
        var provider = new GitHubCopilotProvider(new HttpClient(handler));

        var device = await provider.StartDeviceLoginAsync();
        Assert.Equal("ABCD-1234", device.UserCode);
        var token = await provider.PollDeviceTokenAsync(device.DeviceCode, intervalSeconds: 1);
        Assert.Equal("ghu_test", token.AccessToken);
        Assert.True(token.ChatEnabled);

        var models = await provider.DiscoverModelsAsync(token.AccessToken);
        Assert.Single(models);
        Assert.Equal("gpt-4.1", models[0].Id);
        Assert.Equal(1_047_576, models[0].ContextWindow);
        Assert.Equal(2.0, models[0].InputPrice);
        Assert.True(models[0].SupportsToolCalls);
    }
}
