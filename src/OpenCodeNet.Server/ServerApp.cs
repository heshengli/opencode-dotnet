using System.Text.Json;
using OpenCodeNet.Core.Agents;
using OpenCodeNet.Core.Codemode;
using OpenCodeNet.Core.Config;
using OpenCodeNet.Core.Identity;
using OpenCodeNet.Core.Jobs;
using OpenCodeNet.Core.Media;
using OpenCodeNet.Core.Providers;
using OpenCodeNet.Core.Tools;
using OpenCodeNet.Core.Protocol;
using OpenCodeNet.Core.Services;
using OpenCodeNet.Persistence;
using OpenCodeNet.Server;

namespace OpenCodeNet.Server;

public static class ServerApp
{
    public static async Task RunAsync(string[] args, string? workspace = null, string? url = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        var ws = workspace ?? Environment.GetEnvironmentVariable("OPENCODE_NET_WORKSPACE");
        if (string.IsNullOrWhiteSpace(ws)) ws = Directory.GetCurrentDirectory();
        ws = Path.GetFullPath(ws);

        if (!string.IsNullOrWhiteSpace(url)) builder.WebHost.UseUrls(url);

        builder.Services.AddSingleton(new ServerWorkspace(ws));
        builder.Services.AddSingleton<AgentService>();
        builder.Services.AddSingleton<ModelService>();
        builder.Services.AddSingleton(sp => new SessionService(sp.GetRequiredService<ServerWorkspace>().Root));
        builder.Services.AddSingleton<ServerEventBus>();
        builder.Services.AddSingleton<WebSocketEventHub>();
        builder.Services.AddSingleton(sp =>
            StructuredDatabase.Open(StructuredDatabase.DefaultPath(sp.GetRequiredService<ServerWorkspace>().Root)));
        builder.Services.AddSingleton(sp =>
        {
            var bus = sp.GetRequiredService<ServerEventBus>();
            return new JobService(sp.GetRequiredService<StructuredDatabase>(),
                info => _ = bus.PublishAsync(EventEnvelope.Ephemeral("experimental.job.updated", new { info })));
        });
        builder.Services.AddSingleton<CompactionJobRunner>();
        builder.Services.AddSingleton<MediaJobRegistry>();
        builder.Services.AddSingleton<ServerAgentRunner>();
        builder.Services.AddSingleton<ICodeModeAgentTurnRunner>(sp =>
            new ServerCodeModeAgentTurnRunner(sp.GetRequiredService<ServerWorkspace>().Root));

        var app = builder.Build();
        app.UseWebSockets();

        CodeModeRuntime CodeModeRuntimeForLocal(string root, CodeModeLimits? limits = null, string? sessionId = null) =>
            CodeModeToolBridge.CreateRuntime(
                new ToolRegistry(BuiltInTools.CreateAll()),
                new ToolContext { WorkspaceRoot = root, SessionId = sessionId ?? "server", Services = app.Services },
                limits,
                extensions: ["builtin"],
                agents: CodeModeAgentsResolver.ForContext(new ToolContext
                {
                    WorkspaceRoot = root, SessionId = sessionId ?? "server", Services = app.Services,
                }));

        app.Map("/ws", async (HttpContext ctx, WebSocketEventHub hub, ServerEventBus bus) =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest)
            {
                ctx.Response.StatusCode = 400;
                return;
            }
            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            await hub.HandleConnectionAsync(ws, bus, ctx.RequestAborted);
        });

        app.MapGet("/api/info", (ServerWorkspace w) => Results.Json(new
        {
            name = "OpenCodeNet.Server",
            version = "1.1",
            protocolVersion = 1,
            workspace = w.Root,
        }));

        app.MapGet("/api/agent", (AgentService agents) => Results.Json(agents.List()));
        app.MapGet("/api/agent/{name}", (string name, AgentService agents) =>
        {
            var agent = agents.Get(name);
            return agent is null ? Results.NotFound() : Results.Json(agent);
        });

        app.MapGet("/api/model", (string? provider, ModelService models) => Results.Json(models.List(provider)));
        app.MapGet("/api/model/{id}", (string id, ModelService models) =>
        {
            var model = models.Get(id);
            return model is null ? Results.NotFound() : Results.Json(model);
        });

        app.MapGet("/api/session/stats", (SessionService sessions) => Results.Json(sessions.Stats()));
        app.MapGet("/api/session", (int? take, SessionService sessions) => Results.Json(sessions.List(take)));
        app.MapGet("/api/session/{id}", async (string id, SessionService sessions) =>
        {
            var session = await sessions.GetAsync(id);
            return session is null ? Results.NotFound() : Results.Json(session);
        });
        app.MapDelete("/api/session/{id}", async (string id, SessionService sessions, ServerEventBus bus) =>
        {
            var ok = sessions.Delete(id);
            if (ok) await bus.PublishAsync(EventEnvelope.Ephemeral("session.deleted", new { id }));
            return ok ? Results.Ok(new { deleted = id }) : Results.NotFound();
        });
        app.MapGet("/api/session/{id}/export", async (string id, SessionService sessions) =>
        {
            try { return Results.Text(await sessions.ExportAsync(id), "application/json"); }
            catch (FileNotFoundException) { return Results.NotFound(); }
        });
        app.MapPost("/api/session/import", async (HttpContext ctx, SessionService sessions, ServerEventBus bus) =>
        {
            var body = await ctx.Request.ReadFromJsonAsync<ImportRequest>();
            if (body is null || string.IsNullOrWhiteSpace(body.Json)) return Results.BadRequest(new { error = "json is required" });
            var session = await sessions.ImportAsync(body.Json);
            if (session is null) return Results.BadRequest(new { error = "invalid session" });
            await bus.PublishAsync(EventEnvelope.Ephemeral("session.imported", new { id = session.Id }));
            return Results.Json(session);
        });

        app.MapPost("/api/session", async (HttpContext ctx, SessionService sessions, ServerEventBus bus) =>
        {
            var body = await ctx.Request.ReadFromJsonAsync<CreateSessionRequest>();
            var kind = ParseAgent(body?.Agent) ?? AgentKind.Build;
            var session = sessions.Create(kind, body?.Model);
            await sessions.SaveAsync(session);
            await bus.PublishAsync(EventEnvelope.Ephemeral("session.created", new { id = session.Id }));
            return Results.Json(session, statusCode: StatusCodes.Status201Created);
        });

        app.MapPost("/api/session/{id}/prompt", async (string id, HttpContext ctx, SessionService sessions, ServerAgentRunner runner) =>
        {
            var body = await ctx.Request.ReadFromJsonAsync<PromptRequest>();
            if (body is null || string.IsNullOrWhiteSpace(body.Text))
                return Results.BadRequest(new { error = "text is required" });

            var session = await sessions.GetAsync(id);
            if (session is null) return Results.NotFound();

            var kind = ParseAgent(body.Agent) ?? session.AgentKind;
            try
            {
                var result = await runner.RunAsync(session, kind, body.Text, ctx.RequestAborted);
                await sessions.SaveAsync(session);
                return Results.Json(new
                {
                    result.FinalText,
                    result.Steps,
                    result.HitMaxSteps,
                    result.Failed,
                    result.TotalUsage,
                });
            }
            catch (Exception ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: 500);
            }
        });

        app.MapGet("/api/config", (ServerWorkspace w) =>
        {
            try { return Results.Json(ConfigLoader.Load(w.Root)); }
            catch (Exception ex) { return Results.Json(new { error = ex.Message }, statusCode: 500); }
        });

        app.MapGet("/api/debug/paths", (ServerWorkspace w, SessionService sessions) => Results.Json(new
        {
            workspace = w.Root,
            config = Path.Combine(w.Root, "opencode-net.json"),
            agentsMd = Path.Combine(w.Root, "AGENTS.md"),
            sessions = sessions.DirectoryPath,
        }));

        // Drizzle 结构化数据库迁移状态与导入（对齐 origin/dev database）
        app.MapGet("/api/debug/db", (ServerWorkspace w) =>
        {
            var path = Path.Combine(w.Root, ".opencode-net", "opencode.db");
            var st = DatabaseMigrationRunner.Apply(path);
            return Results.Json(new
            {
                path,
                st.Bootstrapped,
                tables = st.TableCount,
                indexes = st.IndexCount,
                applied = st.Applied.Count,
                pending = st.Pending,
            });
        });
        app.MapGet("/api/debug/db/schema", () => Results.Text(DatabaseMigrationRunner.SchemaGenSql, "application/sql"));
        app.MapPost("/api/debug/db/import", (ServerWorkspace w) =>
        {
            using var db = StructuredDatabase.Open(Path.Combine(w.Root, ".opencode-net", "opencode.db"));
            return Results.Json(new { imported = db.ImportFromWorkspace(w.Root) });
        });

        // ===== 对齐 origin/dev 的管理端点 =====
        app.MapGet("/api/session/search", (string? q, int? limit, ServerWorkspace w) =>
        {
            var store = new OpenCodeNet.Core.Sessions.SessionStore(w.Root);
            return Results.Json(string.IsNullOrWhiteSpace(q) ? store.List().Take(limit ?? 20) : store.Search(q, limit ?? 20));
        });
        app.MapPost("/api/session/{id}/fork", async (string id, int? upTo, ServerWorkspace w) =>
        {
            var store = new OpenCodeNet.Core.Sessions.SessionStore(w.Root);
            var fork = await store.ForkAsync(id, upTo);
            return fork is null ? Results.NotFound() : Results.Json(fork);
        });
        app.MapPost("/api/session/{id}/revert", async (string id, int to, ServerWorkspace w) =>
        {
            var store = new OpenCodeNet.Core.Sessions.SessionStore(w.Root);
            var s = await store.RevertAsync(id, to);
            return s is null ? Results.NotFound() : Results.Json(s);
        });
        app.MapPatch("/api/session/{id}", async (string id, HttpContext ctx, ServerWorkspace w) =>
        {
            var body = await JsonDocument.ParseAsync(ctx.Request.Body);
            var store = new OpenCodeNet.Core.Sessions.SessionStore(w.Root);
            if (body.RootElement.TryGetProperty("title", out var title) && title.ValueKind == JsonValueKind.String)
                return await store.RenameAsync(id, title.GetString() ?? "") ? Results.Ok() : Results.NotFound();
            return Results.BadRequest(new { error = "missing title" });
        });
        app.MapGet("/api/mcp", (ServerWorkspace w) => Results.Json(ConfigLoader.LoadMcpServers(w.Root)));
        app.MapGet("/api/instructions", (ServerWorkspace w) => Results.Json(ConfigLoader.LoadInstructions(w.Root)));
        app.MapGet("/api/policy", (ServerWorkspace w) => Results.Json(new
        {
            providerOpenai = OpenCodeNet.Core.Config.ProviderPolicy.Load(w.Root).IsProviderAllowed("openai"),
        }));
        app.MapGet("/api/automation", (ServerWorkspace w) => Results.Json(
            new OpenCodeNet.Core.Infrastructure.AutomationStore(w.Root).List()));
        app.MapPost("/api/automation", async (HttpContext ctx, ServerWorkspace w) =>
        {
            var body = await JsonDocument.ParseAsync(ctx.Request.Body);
            var store = new OpenCodeNet.Core.Infrastructure.AutomationStore(w.Root);
            var Get = (string n) => body.RootElement.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
            var a = store.Add(Get("name"), Get("prompt"), Get("trigger"), string.IsNullOrEmpty(Get("schedule")) ? null : Get("schedule"));
            return Results.Json(a, statusCode: 201);
        });
        app.MapGet("/api/worktree", (ServerWorkspace w) => Results.Json(
            new OpenCodeNet.Core.Infrastructure.WorktreeManager(w.Root).List()));

        // Code Mode 沙箱：目录、指令与脚本执行（对齐 origin/dev codemode）
        app.MapGet("/api/codemode/catalog", (ServerWorkspace w) => Results.Json(CodeModeRuntimeForLocal(w.Root).Catalog()));
        app.MapGet("/api/codemode/instructions", (ServerWorkspace w) =>
            Results.Json(new { instructions = CodeModeRuntimeForLocal(w.Root).RenderInstructions() }));
        app.MapPost("/api/codemode/execute", async (HttpContext ctx, ServerWorkspace w, CancellationToken ct) =>
        {
            var body = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ct);
            var code = body.RootElement.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String
                ? c.GetString() : null;
            if (string.IsNullOrWhiteSpace(code)) return Results.BadRequest(new { error = "missing code" });
            var runId = body.RootElement.TryGetProperty("runId", out var r) && r.ValueKind == JsonValueKind.String
                ? r.GetString() : null;
            var timeout = body.RootElement.TryGetProperty("timeout", out var t) && t.ValueKind == JsonValueKind.Number &&
                          t.TryGetInt32(out var ms) && ms > 0 ? ms : (int?)null;
            var limits = timeout is > 0 ? new CodeModeLimits(TimeoutMs: timeout.Value) : new CodeModeLimits();
            var result = await CodeModeRuntimeForLocal(w.Root, limits).ExecuteAsync(code!, runId, ct);
            return Results.Json(result, statusCode: result.Ok ? 200 : 400);
        });

        // Code Mode 挂起/恢复与持久化快照（对齐 origin/dev CodeModeRepl suspend/resume）
        app.MapPost("/api/codemode/suspend", async (HttpContext ctx, ServerWorkspace w, CancellationToken ct) =>
        {
            var body = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ct);
            var root = body.RootElement;
            var code = root.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
            if (string.IsNullOrWhiteSpace(code)) return Results.BadRequest(new { error = "missing code" });
            var sessionId = Str(root, "sessionId") ?? "server";
            var runId = Str(root, "runId") ?? Guid.NewGuid().ToString("N");
            var delayMs = Int(root, "delayMs") ?? 20;
            var maxBytes = Int(root, "maxBytes");
            var visibleSeq = root.TryGetProperty("visibleSeq", out var vs) && vs.ValueKind == JsonValueKind.Number && vs.TryGetInt64(out var v) ? v : 0;
            var runtime = CodeModeRuntimeForLocal(w.Root, sessionId: sessionId);
            var program = runtime.Program(code!, runId);
            var running = program.RunAsync(ct);
            try
            {
                if (delayMs > 0) await Task.Delay(delayMs, ct);
                var outcome = await program.SuspendAsync(new CodeModeSuspendOptions(maxBytes), TimeSpan.FromSeconds(10), ct);
                if (!outcome.Suspended)
                    return Results.Json(new { suspended = false, result = outcome.Result });
                using var db = StructuredDatabase.Open(StructuredDatabase.DefaultPath(w.Root));
                var hash = new CodeModeSnapshotStore(db).Save(sessionId, outcome.State!, visibleSeq);
                return Results.Json(new { suspended = true, hash, sessionId, runId, snapshot = outcome.State });
            }
            catch (CodeModeSuspendException ex)
            {
                var finished = await running;
                return Results.BadRequest(new { error = ex.Message, kind = ex.Kind.ToString(), result = finished.Result });
            }
        });

        app.MapPost("/api/codemode/resume", async (HttpContext ctx, ServerWorkspace w, CancellationToken ct) =>
        {
            var body = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ct);
            var root = body.RootElement;
            var sessionId = Str(root, "sessionId") ?? "server";
            CodeModeSnapshot? state = null;
            if (root.TryGetProperty("snapshot", out var snapEl) && snapEl.ValueKind == JsonValueKind.Object)
                state = CodeModeSnapshot.FromJson(snapEl);
            else
            {
                using var db = StructuredDatabase.Open(StructuredDatabase.DefaultPath(w.Root));
                state = new CodeModeSnapshotStore(db).Load(sessionId);
            }
            if (state is null) return Results.BadRequest(new { error = "no resumable snapshot" });
            try
            {
                var outcome = await CodeModeRuntimeForLocal(w.Root, sessionId: state.SessionId ?? sessionId)
                    .Resume(state).RunAsync(ct);
                return Results.Json(outcome.Suspended
                    ? (object)new { suspended = true, snapshot = outcome.State }
                    : new { suspended = false, result = outcome.Result });
            }
            catch (CodeModeSuspendException ex)
            {
                return Results.BadRequest(new { error = ex.Message, kind = ex.Kind.ToString() });
            }
        });

        app.MapGet("/api/codemode/snapshots", (ServerWorkspace w) =>
        {
            var path = StructuredDatabase.DefaultPath(w.Root);
            if (!File.Exists(path)) return Results.Json(Array.Empty<CodeModeSnapshotRecord>());
            using var db = StructuredDatabase.Open(path);
            return Results.Json(new CodeModeSnapshotStore(db).List());
        });

        // 媒体生成（对齐 origin/dev generate_image / generate_video / Job）
        app.MapGet("/api/generate/models", (string? kind, ServerWorkspace w) =>
        {
            var k = string.Equals(kind, "video", StringComparison.OrdinalIgnoreCase) ? MediaKind.Video : MediaKind.Image;
            return Results.Json(MediaModelCatalog.FromWorkspace(w.Root).Available(k).Select(m => new
            {
                m.ProviderId, m.Id, m.Ref, m.Variants, m.InputCapabilities, m.Order,
            }));
        });
        app.MapPost("/api/generate/image", async (HttpContext ctx, ServerWorkspace w, MediaJobRegistry jobs, CancellationToken ct) =>
        {
            var body = await ReadBodyAsync(ctx, ct);
            var tool = new GenerateImageTool(jobs);
            var res = await tool.ExecuteAsync(body, MediaContext(w, body, jobs), ct);
            return res.IsError ? Results.BadRequest(new { error = res.Output }) : Results.Json(new { output = res.Output });
        });
        app.MapPost("/api/generate/video", async (HttpContext ctx, ServerWorkspace w, MediaJobRegistry jobs, CancellationToken ct) =>
        {
            var body = await ReadBodyAsync(ctx, ct);
            var tool = new GenerateVideoTool(jobs);
            var res = await tool.ExecuteAsync(body, MediaContext(w, body, jobs), ct);
            return res.IsError ? Results.BadRequest(new { error = res.Output }) : Results.Json(new { output = res.Output });
        });
        app.MapGet("/api/generate/jobs", (MediaJobRegistry jobs) => Results.Json(jobs.List()));
        app.MapGet("/api/generate/jobs/{id}", (string id, MediaJobRegistry jobs) =>
        {
            var rec = jobs.Get(id);
            return rec is null ? Results.NotFound() : Results.Json(rec);
        });
        app.MapPost("/api/generate/jobs/{id}/cancel", (string id, MediaJobRegistry jobs) =>
            Results.Json(new { cancelled = jobs.Cancel(id) }));

        // 实验性后台作业管理面（对齐 packages/protocol/src/groups/job.ts）
        app.MapGet("/api/experimental/job", (HttpContext ctx, JobService jobs, StructuredDatabase db) =>
        {
            var q = ctx.Request.Query;
            var sessionID = q.TryGetValue("sessionID", out var s) ? s.ToString() : null;
            var kind = q.TryGetValue("kind", out var k) ? k.ToString() : null;
            var status = q.TryGetValue("status", out var st) ? st.ToString() : null;
            var descendants = q.TryGetValue("descendants", out var d) && d.ToString() == "true";
            var lookup = new FuncJobSessionLookup(id => db.GetSession(id) is { } row
                ? (row.ParentId, row.Agent, row.Title) : null);
            return Results.Json(new { data = jobs.List(sessionID, kind, status, descendants, lookup) });
        });
        app.MapPost("/api/experimental/job/{id}/cancel", (string id, HttpContext ctx, JobService jobs) =>
        {
            var quiet = ctx.Request.Query.TryGetValue("quiet", out var q) && q.ToString() == "true";
            jobs.Cancel(id, quiet);
            return Results.NoContent();
        });

        // 企业身份联合（对齐 specs/v2/identities.md）
        app.MapGet("/api/identity", (ServerWorkspace w) =>
        {
            var mgr = new IdentityManager(w.Root);
            return Results.Json(mgr.LoadConfigs().Values.Select(c => new
            {
                c.Id, c.Name, c.Type, c.Issuer, c.ClientId,
                connected = mgr.GetCredential(c.Id, c) is not null,
            }));
        });
        app.MapPost("/api/identity/{id}/signin", async (string id, ServerWorkspace w, CancellationToken ct) =>
        {
            var mgr = new IdentityManager(w.Root);
            var cfg = mgr.FindConfig(id);
            if (cfg.Type == IdentityKind.Oidc)
            {
                var pkce = IdentityCrypto.CreatePkce();
                var redirect = mgr.RedirectUri(cfg);
                var url = await mgr.BuildAuthorizationUrlAsync(cfg, redirect, IdentityCrypto.RandomState(), pkce.Challenge, ct);
                return Results.Json(new { authorizationUrl = url, redirectUri = redirect, codeVerifier = pkce.Verifier });
            }
            return Results.Json(await mgr.SignInCommandAsync(id, ct));
        });
        app.MapPost("/api/identity/{id}/signout", (string id, ServerWorkspace w) =>
            Results.Json(new { signedOut = new IdentityManager(w.Root).SignOut(id) }));

        // GitHub Copilot 设备码登录与模型发现
        app.MapPost("/api/copilot/device", async (ServerWorkspace w, CancellationToken ct) =>
            Results.Json(await new GitHubCopilotProvider().StartDeviceLoginAsync(ct)));
        app.MapPost("/api/copilot/token", async (HttpContext ctx, CancellationToken ct) =>
        {
            var body = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ct);
            var code = body.RootElement.TryGetProperty("deviceCode", out var d) && d.ValueKind == JsonValueKind.String
                ? d.GetString() : null;
            if (string.IsNullOrEmpty(code)) return Results.BadRequest(new { error = "missing deviceCode" });
            var interval = body.RootElement.TryGetProperty("interval", out var iv) && iv.TryGetInt32(out var i) ? i : 5;
            return Results.Json(await new GitHubCopilotProvider().PollDeviceTokenAsync(code!, interval, ct));
        });
        app.MapGet("/api/copilot/models", async (HttpContext ctx, CancellationToken ct) =>
        {
            var token = ctx.Request.Headers.Authorization.ToString().Replace("Bearer ", "", StringComparison.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(token)) return Results.BadRequest(new { error = "missing bearer token" });
            return Results.Json(await new GitHubCopilotProvider().DiscoverModelCatalogAsync(token, ct));
        });
        app.MapGet("/api/copilot/catalog", async (HttpContext ctx, CancellationToken ct) =>
        {
            var token = ctx.Request.Headers.Authorization.ToString().Replace("Bearer ", "", StringComparison.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(token)) return Results.BadRequest(new { error = "missing bearer token" });
            return Results.Json(await new GitHubCopilotProvider().DiscoverFullCatalogAsync(token, ct: ct));
        });
        app.MapGet("/api/copilot/tiers", async (HttpContext ctx, CancellationToken ct) =>
        {
            var token = ctx.Request.Headers.Authorization.ToString().Replace("Bearer ", "", StringComparison.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(token)) return Results.BadRequest(new { error = "missing bearer token" });
            return Results.Json(await new GitHubCopilotProvider().LoadTiersAsync(token, ct));
        });
        app.MapPost("/api/copilot/auto", async (HttpContext ctx, CancellationToken ct) =>
        {
            var token = ctx.Request.Headers.Authorization.ToString().Replace("Bearer ", "", StringComparison.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(token)) return Results.BadRequest(new { error = "missing bearer token" });
            using var body = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ct);
            var prompt = JsonHelper.S(body.RootElement, "prompt") ?? "";
            var hasImage = JsonHelper.B(body.RootElement, "hasImage") ?? false;
            var tier = JsonHelper.S(body.RootElement, "tier");
            return Results.Json(await new GitHubCopilotProvider().AutoRouteAsync(token, prompt, hasImage, tier, ct));
        });

        // models.dev 目录与 Console usage-limits
        app.MapGet("/api/models-dev", async (HttpContext ctx, CancellationToken ct) =>
        {
            var url = ctx.Request.Query["url"].FirstOrDefault();
            var file = ctx.Request.Query["file"].FirstOrDefault();
            return Results.Json(await ModelsDevCatalog.LoadAsync(url: url, file: file, ct: ct));
        });
        app.MapGet("/api/usage-limits", async (HttpContext ctx, CancellationToken ct) =>
        {
            var token = ctx.Request.Headers.Authorization.ToString().Replace("Bearer ", "", StringComparison.OrdinalIgnoreCase);
            var workspaceId = ctx.Request.Query["workspaceID"].FirstOrDefault() ?? ctx.Request.Query["workspaceId"].FirstOrDefault();
            if (string.IsNullOrEmpty(token) || string.IsNullOrEmpty(workspaceId))
                return Results.BadRequest(new { error = "missing bearer token or workspaceID" });
            try
            {
                var info = await new UsageLimitsService().GetAsync(token!, workspaceId!,
                    ctx.Request.Query["orgName"].FirstOrDefault(),
                    ctx.Request.Query["server"].FirstOrDefault(), ct);
                return Results.Json(info);
            }
            catch (UsageLimitsUnavailableException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: 503);
            }
        });

        app.MapGet("/api/event", async (HttpContext ctx, ServerEventBus bus, CancellationToken cancellationToken) =>
        {
            ctx.Response.Headers.ContentType = "text/event-stream";
            ctx.Response.Headers.CacheControl = "no-cache";
            ctx.Response.Headers.Connection = "keep-alive";

            await ctx.Response.WriteAsync(
                ServerEventBus.ToSse(EventEnvelope.Ephemeral(EventCatalog.ServerConnected, new { version = "1.1" })),
                cancellationToken);
            await ctx.Response.Body.FlushAsync(cancellationToken);

            var types = ctx.Request.Query["types"]
                .SelectMany(v => (v ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
                .Select(v => v.Trim())
                .Where(v => v.Length > 0)
                .ToList();

            await foreach (var ev in bus.SubscribeAsync(types, cancellationToken))
            {
                await ctx.Response.WriteAsync(ServerEventBus.ToSse(ev), cancellationToken);
                await ctx.Response.Body.FlushAsync(cancellationToken);
            }
        });

        app.Logger.LogInformation("OpenCodeNet.Server workspace: {Workspace}", ws);
        await app.RunAsync();
    }

    private static AgentKind? ParseAgent(string? value) => value?.ToLowerInvariant() switch
    {
        "build" => AgentKind.Build,
        "plan" => AgentKind.Plan,
        _ => null,
    };

    private static async Task<JsonElement> ReadBodyAsync(HttpContext ctx, CancellationToken ct)
    {
        if (ctx.Request.ContentLength == 0) return JsonDocument.Parse("{}").RootElement.Clone();
        return await ctx.Request.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
    }

    private static ToolContext MediaContext(ServerWorkspace w, JsonElement body, MediaJobRegistry jobs) => new()
    {
        WorkspaceRoot = w.Root,
        SessionId = Str(body, "sessionId") ?? "server",
        Services = MediaToolServices.CreateProvider(jobs: jobs, workspace: w.Root),
    };

    private static string? Str(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;

    private static int? Int(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var v) &&
        v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : null;

}

public sealed record ServerWorkspace(string Root);
public sealed record ImportRequest(string Json);
public sealed record CreateSessionRequest(string? Agent, string? Model);
public sealed record PromptRequest(string Text, string? Agent);
