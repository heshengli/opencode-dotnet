using System.Net;
using System.Text;
using System.Text.Json;
using OpenCodeNet.Core.Providers;

namespace OpenCodeNet.Tests;

public sealed class CopilotCatalogAndUsageLimitsTests
{
    private sealed class MockHandler(Func<HttpRequestMessage, string, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(string Method, string Url, string Body)> Requests { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            Requests.Add((request.Method.Method, request.RequestUri!.ToString(), body));
            return respond(request, body);
        }
    }

    private static HttpResponseMessage Json(object value, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };

    private const string ModelsJson = """
        {
          "data": [
            {
              "id": "gpt-5", "name": "GPT-5", "version": "gpt-5-2026-01-01", "model_picker_enabled": true,
              "auto": true, "supported_endpoints": ["/responses"],
              "capabilities": {
                "type": "chat", "family": "gpt-5",
                "limits": { "max_context_window_tokens": 400000, "max_prompt_tokens": 300000, "max_output_tokens": 128000,
                            "vision": { "max_prompt_image_size": 20, "max_prompt_images": 10,
                                        "supported_media_types": ["image/png", "application/pdf"] } },
                "supports": { "streaming": true, "tool_calls": true, "vision": true,
                              "reasoning_effort": ["low", "high", "disabled"], "adaptive_thinking": false }
              },
              "billing": { "auto_discount": 0.1, "token_prices": { "batch_size": 100,
                  "default": { "input_price": 1.25, "output_price": 10.0, "cache_read_price": 0.125 } } }
            },
            {
              "id": "claude-opus", "name": "Claude Opus", "version": "2026-02-01", "model_picker_enabled": true, "auto": true,
              "supported_endpoints": ["/v1/messages"],
              "capabilities": {
                "type": "chat", "family": "claude",
                "limits": { "max_context_window_tokens": 200000, "max_prompt_tokens": 190000, "max_output_tokens": 64000 },
                "supports": { "tool_calls": true, "adaptive_thinking": true,
                              "reasoning_effort": ["low", "high"], "max_thinking_budget": 32000 }
              }
            },
            {
              "id": "dall-e", "name": "DALL-E", "version": "2026-01-01", "model_picker_enabled": false,
              "supported_endpoints": ["/v1/images/generations", "/v1/images/edits"],
              "capabilities": { "type": "image", "family": "dall-e",
                "limits": { "max_prompt_tokens": 4000, "max_output_tokens": 1000 }, "supports": {} }
            },
            {
              "id": "disabled-model", "name": "Disabled", "version": "1", "model_picker_enabled": true,
              "policy": { "state": "disabled" },
              "capabilities": { "type": "chat", "family": "x", "limits": { "max_prompt_tokens": 100, "max_output_tokens": 100 },
                                "supports": { "tool_calls": true } }
            }
          ]
        }
        """;

    [Fact]
    public void CopilotModels_RouteFallbackAndVariants()
    {
        Assert.Equal("chat", CopilotModelCatalog.FallbackEndpoint("gpt-5-mini-2026")); // gpt-5-mini 排除在 /responses 之外
        Assert.Equal("chat", CopilotModelCatalog.FallbackEndpoint("gpt-4.1"));
        Assert.Equal("responses", CopilotModelCatalog.FallbackEndpoint("grok-3"));
        Assert.Equal("responses", CopilotModelCatalog.FallbackEndpoint("mai-code-1"));

        var responses = CopilotModelCatalog.RouteFor("gpt-5", "responses", "https://api.githubcopilot.com");
        Assert.Equal("responses", responses.Endpoint);
        Assert.Equal("https://api.githubcopilot.com", responses.BaseUrl);
        var messages = CopilotModelCatalog.RouteFor("claude", "messages", "https://api.githubcopilot.com");
        Assert.Equal("https://api.githubcopilot.com/v1", messages.BaseUrl);
        Assert.Contains("anthropic", messages.Package);

        using var doc = JsonDocument.Parse(ModelsJson);
        var snapshot = CopilotModelCatalog.Parse(doc.RootElement);
        Assert.Equal(3, snapshot.Count); // disabled-model 被过滤
        Assert.True(CopilotModelCatalog.IsChat(snapshot["gpt-5"]));
        Assert.False(CopilotModelCatalog.IsChat(snapshot["dall-e"]));

        var vars = CopilotModelCatalog.Variants(snapshot["gpt-5"], messages: false);
        Assert.Equal(3, vars.Count);
        Assert.Equal("persistent", vars[2].Id);
        Assert.Equal("disabled", vars[2].Settings!["reasoningEffort"]);

        var claudeVars = CopilotModelCatalog.Variants(snapshot["claude-opus"], messages: true);
        Assert.Equal(2, claudeVars.Count);
        Assert.Equal("adaptive", ((Dictionary<string, object?>)claudeVars[0].Settings!["thinking"]!)["type"]);
    }

    [Fact]
    public void CopilotModels_BuildDeriveAutoAndTiers()
    {
        using var doc = JsonDocument.Parse(ModelsJson);
        var snapshot = CopilotModelCatalog.Parse(doc.RootElement);
        var built = CopilotModelCatalog.Derive("https://api.githubcopilot.com", snapshot, []);
        Assert.Equal(3, built.Count);
        var gpt = built.Single(m => m.Id == "gpt-5");
        Assert.Equal(400000, gpt.ContextWindow);
        Assert.Equal(125.0, gpt.InputPrice); // 1.25 * 10000/100
        Assert.Equal(1000.0, gpt.OutputPrice);
        Assert.Equal(12.5, gpt.CacheReadPrice);
        Assert.Equal("responses", gpt.Endpoint);
        Assert.True(gpt.SupportsVision);
        Assert.Contains("application/pdf", gpt.VisionMediaTypes!);
        Assert.Equal(3, gpt.Variants!.Count);
        Assert.False(gpt.SupportsAdaptiveThinking == false && gpt.ReasoningEfforts is null);

        var image = built.Single(m => m.Id == "dall-e");
        Assert.True(image.IsImage);
        Assert.Equal("images", image.Endpoint);
        Assert.Equal("https://api.githubcopilot.com/v1", image.BaseUrl);

        var auto = CopilotModelCatalog.AutoModel("https://api.githubcopilot.com", snapshot, ["balance", "intelligence"]);
        Assert.NotNull(auto);
        Assert.Equal("auto", auto!.Id);
        Assert.Equal(200000, auto.ContextWindow); // min(400000, 200000)
        Assert.Equal(2, auto.Variants!.Count);

        using var meta = JsonDocument.Parse("""
            { "auto": { "tiers": [
                { "id": "efficiency", "type": "auto", "status": { "enabled": true } },
                { "id": "balance", "type": "auto", "status": { "enabled": true } },
                { "id": "ultra", "type": "auto", "status": { "enabled": false } },
                { "id": "other", "type": "chat", "status": { "enabled": true } }
            ] } }
            """);
        Assert.Equal(["efficiency", "balance"], CopilotModelCatalog.ParseTiers(meta.RootElement));

        using var autoResp = JsonDocument.Parse("""
            { "session_token": "st-1", "expires_at": 1900000000, "selected_model": { "id": "gpt-5" } }
            """);
        var route = CopilotModelCatalog.ParseAutoRoute(autoResp.RootElement);
        Assert.NotNull(route);
        Assert.Equal("st-1", route!.SessionToken);
        Assert.Equal("gpt-5", route.SelectedModelId);
    }

    [Fact]
    public async Task CopilotProvider_TiersAutoAndFullCatalog()
    {
        var handler = new MockHandler((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/models") return Json(JsonDocument.Parse(ModelsJson).RootElement);
            if (path == "/meta") return Json(new
            {
                auto = new { tiers = new object[]
                {
                    new { id = "balance", type = "auto", status = new { enabled = true } },
                } },
            });
            if (path == "/auto") return Json(new
            {
                session_token = "session-tok", expires_at = 1900000000,
                selected_model = new { id = "gpt-5" },
            });
            return Json(new { }, HttpStatusCode.NotFound);
        });
        var provider = new GitHubCopilotProvider(new HttpClient(handler));

        var tiers = await provider.LoadTiersAsync("ghu_test");
        Assert.Equal(["balance"], tiers);
        var route = await provider.AutoRouteAsync("ghu_test", "hello", tier: "balance");
        Assert.Equal("gpt-5", route!.SelectedModelId);
        Assert.Contains("\"tier\":\"balance\"", handler.Requests.Last().Body);

        var catalog = await provider.DiscoverFullCatalogAsync("ghu_test");
        Assert.Contains(catalog, m => m.Id == "auto" && m.Variants!.Any(v => v.Id == "balance"));
        Assert.Contains(catalog, m => m.Id == "claude-opus" && m.Endpoint == "messages");
    }

    [Fact]
    public void CopilotRequestPolicy_EntitlementHeadersMetadataAndUtilityTitle()
    {
        Assert.Null(CopilotRequestPolicy.EntitlementError(true, false));
        Assert.Contains("Copilot Free", CopilotRequestPolicy.EntitlementError(false, true));
        Assert.Contains("active Copilot subscription", CopilotRequestPolicy.EntitlementError(false, false));
        Assert.Equal("conversation-background", CopilotRequestPolicy.InteractionType("title"));
        Assert.Equal("conversation-subagent", CopilotRequestPolicy.InteractionType("prompt", child: true));
        Assert.Equal("https://api.githubcopilot.com", CopilotRequestPolicy.BaseUrl());
        Assert.Equal("https://api.contoso.ghe.com/copilot_internal/user", CopilotRequestPolicy.UserUrl("https://contoso.ghe.com"));

        using var body = JsonDocument.Parse("""
            { "messages": [
                { "role": "system", "content": "sys" },
                { "role": "user", "content": [ { "type": "text", "text": "hi" } ] }
            ] }
            """);
        var meta = CopilotRequestPolicy.RequestMetadata("https://api.githubcopilot.com/chat/completions", body.RootElement);
        Assert.False(meta.Agent);
        Assert.False(meta.Vision);

        var headers = new Dictionary<string, string> { ["x-api-key"] = "old" };
        CopilotRequestPolicy.ApplyHeaders(headers, "new-token", new CopilotRequestMetadata(true, true));
        Assert.Equal("Bearer new-token", headers["Authorization"]);
        Assert.False(headers.ContainsKey("x-api-key"));
        Assert.Equal("agent", headers["x-initiator"]);
        Assert.Equal("true", headers["Copilot-Vision-Request"]);
        Assert.Equal(GitHubCopilotProvider.ApiVersion, headers["X-GitHub-Api-Version"]);
    }

    [Fact]
    public void VariantResolver_EffortToggleAndBudgetProtocols()
    {
        using var reasoning = JsonDocument.Parse("""
            { "supported": true, "toggle": true, "effort": ["low", "high", "default"],
              "budget": { "min": 1024, "max": 16000 }, "default": { "type": "effort", "value": "high" } }
            """);
        var supports = VariantResolver.Supports(reasoning.RootElement);
        Assert.Equal(3, supports.Count);

        var chat = VariantResolver.Resolve("chat-completions", reasoning.RootElement, 32000);
        Assert.Contains(chat, v => v.Id == "none");
        Assert.Contains(chat, v => v.Id == "high" && (string)v.Settings!["reasoningEffort"]! == "high");
        Assert.Equal("high", VariantResolver.DefaultVariant(reasoning.RootElement, chat));

        var responses = VariantResolver.Resolve("responses", reasoning.RootElement, 32000);
        Assert.Contains(responses, v => v.Id == "low" && (string)v.Settings!["reasoningSummary"]! == "auto");

        var gemini = VariantResolver.Resolve("generate-content", reasoning.RootElement, 32000);
        Assert.Contains(gemini, v => v.Id == "high" &&
            (bool)((Dictionary<string, object?>)v.Settings!["thinkingConfig"]!)["includeThoughts"]!);

        using var claudeReasoning = JsonDocument.Parse("""
            { "supported": true, "effort": ["none", "low", "high"] }
            """);
        var claude = VariantResolver.Resolve("messages", claudeReasoning.RootElement, 32000, "claude-sonnet-4-6");
        Assert.Contains(claude, v => v.Id == "none");
        Assert.Contains(claude, v => v.Id == "high" &&
            (string)((Dictionary<string, object?>)v.Settings!["thinking"]!)["type"]! == "adaptive");
    }

    [Fact]
    public void ModelsDev_NormalizeV2AndV1Catalogs()
    {
        var v2 = """
            {
              "openai": {
                "id": "openai", "name": "OpenAI", "env": ["OPENAI_API_KEY"],
                "models": {
                  "gpt-5": {
                    "id": "gpt-5", "type": "chat", "name": "GPT-5", "release_date": "2026-01-01",
                    "modalities": { "input": ["text", "application/pdf"], "output": ["text"] },
                    "capabilities": { "tools": { "supported": true },
                      "reasoning": { "supported": true, "effort": ["low", "high"],
                                     "default": { "type": "effort", "value": "high" } } },
                    "limit": { "context": 400000, "output": 128000 },
                    "cost": { "text": { "input": { "price": 1.25, "cache": { "read": 0.125, "write": 0.5 } },
                                        "output": { "price": 10.0 } } },
                    "api": { "responses": { "base_url": "https://api.openai.com/v1",
                                            "sdk": { "aisdk": "@ai-sdk/openai" } } }
                  }
                }
              }
            }
            """;
        var snapshots = ModelsDevCatalog.Normalize(v2);
        Assert.Single(snapshots);
        Assert.Equal("openai", snapshots[0].Info.Id);
        Assert.Single(snapshots[0].Models);
        var model = snapshots[0].Models[0];
        Assert.Equal("responses", model.Protocol);
        Assert.Equal("https://api.openai.com/v1", snapshots[0].Info.BaseUrl);
        Assert.Null(model.BaseUrl); // 与 provider 公共 BaseUrl 一致时不重复存储
        Assert.Contains("pdf", model.Input);
        Assert.Equal(1.25, model.InputPrice);
        Assert.Equal(10.0, model.OutputPrice);
        Assert.Equal(0.125, model.CacheReadPrice);
        Assert.Equal("high", model.DefaultVariant);
        Assert.Contains(model.Variants, v => v.Id == "high");

        var v1 = """
            {
              "anthropic": {
                "id": "anthropic", "name": "Anthropic", "npm": "@ai-sdk/anthropic", "env": ["ANTHROPIC_API_KEY"],
                "models": {
                  "claude-sonnet-4": {
                    "id": "claude-sonnet-4", "name": "Claude Sonnet 4", "release_date": "2025-05-01",
                    "reasoning": true, "reasoning_options": [ { "type": "effort", "values": ["low", "high"] } ],
                    "tool_call": true, "cost": { "input": 3, "output": 15, "cache_read": 0.3 },
                    "limit": { "context": 200000, "output": 64000 }
                  }
                }
              }
            }
            """;
        Assert.True(ModelsDevCatalog.IsV1(JsonDocument.Parse(v1).RootElement));
        var converted = ModelsDevCatalog.Normalize(v1);
        Assert.Single(converted);
        var c = converted[0].Models[0];
        Assert.Equal("chat-completions", c.Protocol);
        Assert.Equal(3, c.InputPrice);
        Assert.Equal(15, c.OutputPrice);
        Assert.Equal(0.3, c.CacheReadPrice);
        Assert.True(c.ReasoningSupported);
        Assert.Contains(c.Variants, v => v.Id == "high");
    }

    [Fact]
    public async Task UsageLimits_BudgetsGoAndForbidden()
    {
        var handler = new MockHandler((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/api/policies/current-budgets")
                return Json(new object[]
                {
                    new
                    {
                        ruleID = "rule-1", limitDollars = 100.0, spentDollars = 12.5,
                        scope = "organization", per = "month", coverage = "all",
                        models = new object[] { new { providerID = "openai", modelID = "gpt-5", name = "GPT-5", spentDollars = 12.5 } },
                        vendors = new object[] { new { id = "v1", name = "OpenAI" } },
                        picked = true, shared = false, resetsAt = "2026-12-31T00:00:00Z",
                    },
                });
            if (path == "/zen/go/v1/usage")
                return Json(new
                {
                    usage = new
                    {
                        rolling = new { status = "ok", percent = 10, resetsAt = "2026-12-25T00:00:00Z" },
                        weekly = new { status = "rate-limited", percent = 100, resetsAt = "2026-12-28T00:00:00Z" },
                        monthly = new { status = "ok", percent = 40, resetsAt = "2027-01-01T00:00:00Z" },
                    },
                });
            return Json(new { }, HttpStatusCode.NotFound);
        });
        var service = new UsageLimitsService(new HttpClient(handler));
        var info = await service.GetAsync("oc_tok", "org-42", "Acme", "https://opencode.ai");
        Assert.NotNull(info);
        Assert.Equal("org-42", info!.Workspace.Id);
        Assert.Equal("https://opencode.ai/org-42/activity/overview", info.Workspace.UsageUrl);
        Assert.Single(info.Budgets);
        Assert.Equal(100.0, info.Budgets[0].Limit);
        Assert.Equal("OpenAI", info.Budgets[0].Vendors[0]);
        Assert.NotNull(info.Go);
        Assert.True(info.Go!.Weekly.Limited);
        Assert.Equal(10, info.Go.Rolling.Percent);

        var forbidden = new UsageLimitsService(new HttpClient(new MockHandler((_, _) =>
            Json(new { }, HttpStatusCode.Forbidden))));
        var empty = await forbidden.GetAsync("tok", "org-1");
        Assert.NotNull(empty);
        Assert.Empty(empty!.Budgets);
        Assert.Null(empty.Go);
    }
}
