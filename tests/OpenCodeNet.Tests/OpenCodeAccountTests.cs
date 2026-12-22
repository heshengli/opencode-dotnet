using System.Net;
using System.Text;
using OpenCodeNet.Desktop;
using OpenCodeNet.Desktop.Services;

namespace OpenCodeNet.Tests;

public sealed class OpenCodeAccountTests
{
    [Fact]
    public void AnonymousAccount_UsesPublicToken()
    {
        var account = new OpenCodeAccount();
        Assert.False(account.IsConnected);
        Assert.Equal("public", account.EffectiveToken);
        Assert.Contains("匿名", account.DisplayName);
    }

    [Fact]
    public void OAuthAndKeyAccounts_ExposeEffectiveToken()
    {
        var oauth = new OpenCodeAccount { Kind = "oauth", AccessToken = "tok-123", Email = "a@b.com" };
        Assert.True(oauth.IsConnected);
        Assert.Equal("tok-123", oauth.EffectiveToken);
        Assert.Equal("a@b.com", oauth.DisplayName);

        var key = new OpenCodeAccount { Kind = "key", ApiKey = "sk-xyz" };
        Assert.True(key.IsConnected);
        Assert.Equal("sk-xyz", key.EffectiveToken);
    }

    [Fact]
    public void AccountStore_RoundTripsAndClears()
    {
        using var ws = new TempDir();
        var store = new OpenCodeAccountStore(ws.Root);
        Assert.False(store.Load().IsConnected);

        store.Save(new OpenCodeAccount
        {
            Kind = "oauth",
            AccessToken = "access",
            RefreshToken = "refresh",
            Email = "dev@example.com",
        });
        var loaded = store.Load();
        Assert.True(loaded.IsConnected);
        Assert.Equal("dev@example.com", loaded.Email);
        Assert.Equal("access", loaded.EffectiveToken);

        store.Clear();
        Assert.False(store.Load().IsConnected);
    }

    [Fact]
    public void AccountStore_CorruptJson_FallsBackToAnonymous()
    {
        using var ws = new TempDir();
        Directory.CreateDirectory(Path.Combine(ws.Root, ".opencode-net"));
        File.WriteAllText(Path.Combine(ws.Root, ".opencode-net", "account.json"), "not json");
        var store = new OpenCodeAccountStore(ws.Root);
        Assert.False(store.Load().IsConnected);
    }

    [Fact]
    public void ParseModels_HandlesArrayAndFreeCost()
    {
        var json = """
        [
          { "id": "big-pickle", "name": "Big Pickle", "cost": { "input": 0, "output": 0 } },
          { "id": "paid-model", "name": "Paid", "cost": { "input": 3, "output": 15 } }
        ]
        """;
        var models = OpenCodeFreeClient.ParseModels(json);
        Assert.Equal(2, models.Count);
        Assert.True(models[0].Free);
        Assert.False(models[1].Free);
        Assert.Equal("Big Pickle", models[0].Name);
    }

    [Fact]
    public void ParseModels_HandlesWrappedObject()
    {
        var json = """{ "models": [ { "id": "m1" } ] }""";
        var models = OpenCodeFreeClient.ParseModels(json);
        Assert.Single(models);
        Assert.Equal("m1", models[0].Name);
        Assert.True(models[0].Free);
    }

    [Fact]
    public async Task DeviceLogin_ParsesCodeAndPollsAccount()
    {
        var handler = new StubHandler(req =>
        {
            if (req.RequestUri!.PathAndQuery.EndsWith("/auth/device/code"))
                return Json("""{"device_code":"d1","user_code":"ABCD","verification_uri_complete":"https://opencode.ai/console/device","interval":1,"expires_in":600}""");
            if (req.RequestUri.PathAndQuery.EndsWith("/auth/device/token"))
                return Json("""{"access_token":"tok-abc","refresh_token":"ref-abc","expires_in":3600}""");
            if (req.RequestUri.PathAndQuery.EndsWith("/api/user"))
                return Json("""{"email":"user@example.com"}""");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var http = new HttpClient(handler);
        var client = new OpenCodeFreeClient(http);

        var device = await client.StartDeviceLoginAsync();
        Assert.Equal("ABCD", device.UserCode);
        Assert.Equal("d1", device.DeviceCode);

        var account = await client.PollDeviceTokenAsync(device);
        Assert.NotNull(account);
        Assert.Equal("oauth", account!.Kind);
        Assert.Equal("tok-abc", account.EffectiveToken);
        Assert.Equal("user@example.com", account.Email);
    }

    [Fact]
    public void ProviderCatalog_UsesV2InferenceEndpointAndFreeModelsFallback()
    {
        var free = ProviderCatalog.Get("opencode-free");
        Assert.Equal("https://opencode.ai/inference/openai/v1", free.BaseUrl);
        Assert.False(free.RequiresApiKey);
        Assert.True(ProviderCatalog.FreeModels().Count >= 10);
        Assert.Equal("opencode-free", ProviderCatalog.Detect("https://opencode.ai/inference/openai/v1").Id);
        Assert.Equal("opencode-free", ProviderCatalog.Detect("https://opencode.ai/zen/v1").Id);
    }

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
