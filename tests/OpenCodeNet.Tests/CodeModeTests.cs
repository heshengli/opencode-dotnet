using System.Text.Json;
using OpenCodeNet.Core.Codemode;
using OpenCodeNet.Core.Tools;

namespace OpenCodeNet.Tests;

/// <summary>对齐 @opencode/codemode 与 psychoscript 沙箱模型的测试。</summary>
public sealed class CodeModeTests
{
    private static CodeModeToolSpec Echo(string path = "orders.lookup") => new(
        Path: path,
        Description: "Look up an order by ID",
        InputJsonSchema: """
            { "type": "object", "properties": { "id": { "type": "string" } }, "required": ["id"] }
            """,
        OutputJsonSchema: """
            { "type": "object", "properties": { "id": { "type": "string" }, "status": { "type": "string" } }, "required": ["id", "status"] }
            """,
        Execute: (args, _, _) =>
        {
            var id = args.TryGetProperty("id", out var v) ? v.GetString() : "";
            return Task.FromResult<object?>(new Dictionary<string, object?>
            {
                ["id"] = id, ["status"] = id == "42" ? "open" : "missing",
            });
        });

    [Fact]
    public async Task Execute_ReplResultAndAwaitTools()
    {
        var runtime = new CodeModeRuntime([Echo()], sessionId: "s1");
        var r = await runtime.ExecuteAsync("""
            const order = await tools.orders.lookup({ id: "42" });
            ({ id: order.id, status: order.status })
            """, runId: "run-1");

        Assert.True(r.Ok, r.Error?.Message);
        var value = Assert.IsAssignableFrom<IDictionary<string, object?>>(r.Value);
        Assert.Equal("42", value["id"]);
        Assert.Equal("open", value["status"]);
        Assert.Single(r.ToolCalls!);
        Assert.StartsWith("run-1:", r.ToolCalls![0].Key);
        Assert.Equal("orders.lookup", r.ToolCalls![0].Path);
        Assert.Equal("completed", r.ToolCalls![0].Status);
    }

    [Fact]
    public async Task Execute_ExplicitReturnAndPromiseAllSettled()
    {
        var runtime = new CodeModeRuntime([Echo("orders.lookup"), Echo("orders.other")]);
        var r = await runtime.ExecuteAsync("""
            const results = await Promise.allSettled([
                tools.orders.lookup({ id: "42" }),
                tools.orders.other({ id: "99" }),
            ]);
            return results.map(x => x.status);
            """);

        Assert.True(r.Ok, r.Error?.Message);
        Assert.Equal(new object?[] { "fulfilled", "fulfilled" }, r.Value);
        Assert.Equal(2, r.ToolCalls!.Count);
    }

    [Fact]
    public async Task Sandbox_BlocksClrProcessAndEscape()
    {
        var runtime = new CodeModeRuntime([Echo()]);
        foreach (var code in new[] { "globalThis.process", "globalThis.require", "globalThis.System" })
        {
            var r = await runtime.ExecuteAsync(code);
            Assert.True(r.Value is null, code); // 宿主全局不可见
        }
        var escape = await runtime.ExecuteAsync("(function(){ return this.constructor.constructor('return process')() })()");
        Assert.False(escape.Ok);
        Assert.Equal(CodeModeDiagnosticKind.ExecutionFailure, escape.Error!.Kind);
    }

    [Fact]
    public async Task UnsupportedSyntax_ImportExportRejected()
    {
        var runtime = new CodeModeRuntime([Echo()]);
        var r = await runtime.ExecuteAsync("import fs from 'node:fs'; return 1;");
        Assert.False(r.Ok);
        Assert.Equal(CodeModeDiagnosticKind.UnsupportedSyntax, r.Error!.Kind);
    }

    [Fact]
    public async Task Diagnostics_ParseErrorAndUnknownTool()
    {
        var runtime = new CodeModeRuntime([Echo()]);
        var parse = await runtime.ExecuteAsync("const x = ;");
        Assert.False(parse.Ok);
        Assert.Equal(CodeModeDiagnosticKind.ParseError, parse.Error!.Kind);
        Assert.NotNull(parse.Error.Line);

        var empty = await runtime.ExecuteAsync("   ");
        Assert.Equal(CodeModeDiagnosticKind.ParseError, empty.Error!.Kind);

        var unknown = await runtime.ExecuteAsync("return await tools.nope.missing({});");
        Assert.False(unknown.Ok);
        Assert.Equal(CodeModeDiagnosticKind.ExecutionFailure, unknown.Error!.Kind);
    }

    [Fact]
    public async Task Limits_MaxToolCallsAndTimeoutAndOutputBytes()
    {
        var calls = new CodeModeRuntime([Echo()], new CodeModeLimits(MaxToolCalls: 2));
        var r = await calls.ExecuteAsync("""
            await tools.orders.lookup({ id: "1" });
            await tools.orders.lookup({ id: "2" });
            await tools.orders.lookup({ id: "3" });
            """);
        Assert.False(r.Ok);
        Assert.Equal(CodeModeDiagnosticKind.ToolCallLimitExceeded, r.Error!.Kind);
        Assert.Equal(2, r.ToolCalls!.Count);

        var time = new CodeModeRuntime([Echo()], new CodeModeLimits(TimeoutMs: 120));
        var t = await time.ExecuteAsync("while (true) {}");
        Assert.False(t.Ok);
        Assert.Equal(CodeModeDiagnosticKind.TimeoutExceeded, t.Error!.Kind);

        var bytes = new CodeModeRuntime([Echo()], new CodeModeLimits(MaxOutputBytes: 16));
        var b = await bytes.ExecuteAsync("return 'abcdefghijklmnopqrstuvwxyz';");
        Assert.True(b.Ok);
        Assert.True(b.Truncated);
        Assert.Contains(b.Warnings!, w => w.Kind == CodeModeDiagnosticKind.Truncated);
    }

    [Fact]
    public async Task Hooks_BeforeDeniesAndAfterSeesOutcome()
    {
        var before = new List<string>();
        var after = new List<string>();
        var hooks = new CodeModeHooks
        {
            BeforeTool = (ctx, _) =>
            {
                before.Add(ctx.Key + "|" + ctx.Path);
                if (ctx.Path == "orders.denied")
                    throw new InvalidOperationException("denied by policy");
                return Task.CompletedTask;
            },
            AfterTool = (ctx, call, _) =>
            {
                after.Add(call.Status);
                return Task.CompletedTask;
            },
        };
        var runtime = new CodeModeRuntime(
            [Echo("orders.lookup"), Echo("orders.denied")],
            hooks: hooks);

        var r = await runtime.ExecuteAsync("""
            try {
                await tools.orders.denied({ id: "1" });
                return "no-deny";
            } catch (e) {
                return await tools.orders.lookup({ id: "42" });
            }
            """, runId: "hook-run");

        Assert.True(r.Ok, r.Error?.Message);
        Assert.Contains("hook-run:1|orders.denied", before);
        Assert.Contains("hook-run:2|orders.lookup", before);
        Assert.Equal(["error", "completed"], after);
    }

    [Fact]
    public async Task Catalog_SignatureSearchAndInstructions()
    {
        var runtime = new CodeModeRuntime([Echo()]);
        var catalog = runtime.Catalog();
        Assert.Equal(2, catalog.Blocks.Count); // 1 namespace + 1 tool
        var tool = catalog.Blocks.First(b => b.Type == "tool");
        Assert.Equal("tools.orders.lookup({ id: string }): Promise<{ id: string; status: string }>", tool.Signature);
        Assert.Equal("tools.orders.lookup", CodeModeCatalogBuilder.ToolExpression("orders.lookup"));
        Assert.Equal("tools.context7[\"resolve-library-id\"]", CodeModeCatalogBuilder.ToolExpression("context7.resolve-library-id"));

        var found = CodeModeCatalogBuilder.Search(catalog, "lookup");
        Assert.Equal(1, found.Total);
        Assert.Contains("tools.orders.lookup", runtime.RenderInstructions());
    }

    [Fact]
    public async Task SearchBuiltin_DiscoversToolsAndCountsBudget()
    {
        var runtime = new CodeModeRuntime([Echo()], new CodeModeLimits(MaxToolCalls: 1));
        var r = await runtime.ExecuteAsync("""
            const s = search("lookup");
            return { total: s.total, path: s.results[0].path };
            """);
        Assert.True(r.Ok, r.Error?.Message);
        var value = Assert.IsAssignableFrom<IDictionary<string, object?>>(r.Value);
        Assert.Equal(1L, value["total"]);
        Assert.Equal("orders.lookup", value["path"]);
        Assert.Single(r.ToolCalls!);
        Assert.Equal("search", r.ToolCalls![0].Path);
    }

    [Fact]
    public async Task ConsoleLogs_Captured()
    {
        var runtime = new CodeModeRuntime([Echo()]);
        var r = await runtime.ExecuteAsync("""
            console.log("hello");
            console.warn("careful");
            return 7;
            """);
        Assert.True(r.Ok);
        Assert.Equal(7L, r.Value);
        Assert.Equal(["[log] hello", "[warn] careful"], r.Logs);
    }

    [Fact]
    public async Task ExecuteTool_OrchestratesRegisteredTools()
    {
        using var ws = new TempDir();
        ws.Write("hello.txt", "from-file");
        var registry = new ToolRegistry(BuiltInTools.CreateAll());
        var execute = Assert.IsType<CodeModeExecuteTool>(registry.Get("execute"));
        Assert.Contains("tools.read", execute.RenderInstructions(new ToolContext { WorkspaceRoot = ws.Root }));

        var args = JsonSerializer.SerializeToElement(new
        {
            code = "return await tools.read({ path: 'hello.txt' });",
        });
        var result = await execute.ExecuteAsync(args, new ToolContext { WorkspaceRoot = ws.Root }, default);
        Assert.False(result.IsError, result.Output);
        using var doc = JsonDocument.Parse(result.Output);
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Contains("from-file", doc.RootElement.GetProperty("value").GetString() ?? "");
    }

    [Fact]
    public async Task CliCommand_CatalogSearchAndExecute()
    {
        using var ws = new TempDir();
        ws.Write("note.txt", "cli-code-mode");
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        Assert.Equal(0, await OpenCodeNet.Cli.Commands.CodeModeCommand.ExecuteAsync(
            ["catalog"], ws.Root, stdout, stderr));
        Assert.Contains("tools.read", stdout.ToString());

        stdout.GetStringBuilder().Clear();
        Assert.Equal(0, await OpenCodeNet.Cli.Commands.CodeModeCommand.ExecuteAsync(
            ["search", "read"], ws.Root, stdout, stderr));
        Assert.Contains("read", stdout.ToString());

        stdout.GetStringBuilder().Clear();
        Assert.Equal(0, await OpenCodeNet.Cli.Commands.CodeModeCommand.ExecuteAsync(
            ["execute", "return await tools.read({ path: 'note.txt' });"], ws.Root, stdout, stderr));
        using var doc = JsonDocument.Parse(stdout.ToString());
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Contains("cli-code-mode", doc.RootElement.GetProperty("value").GetString() ?? "");
    }

    [Fact]
    public async Task Client_CodeModeApi_CallsEndpoints()
    {
        var handler = new RecordingHandler((req, _) => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent(req.Method == HttpMethod.Post
                ? "{\"ok\":true,\"value\":42}"
                : "{\"instructions\":\"Code Mode runtime\"}"),
        });
        var client = new OpenCodeNet.Client.OpenCodeClient("http://127.0.0.1:4096", new HttpClient(handler));
        _ = await client.CodeMode.CatalogAsync();
        var instr = await client.CodeMode.InstructionsAsync();
        Assert.Contains("Code Mode", instr.GetProperty("instructions").GetString() ?? "");
        var exec = await client.CodeMode.ExecuteAsync("return 42;", "r1", 5000);
        Assert.True(exec.GetProperty("ok").GetBoolean());
        Assert.Contains(handler.Requests, r => r.Method == "POST" &&
            r.Path == "/api/codemode/execute" && r.Body.Contains("\"code\"") && r.Body.Contains("\"timeout\""));
        Assert.Contains(handler.Requests, r => r.Path == "/api/codemode/catalog");
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, string, HttpResponseMessage> respond)
        : HttpMessageHandler
    {
        public List<(string Method, string Path, string Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            Requests.Add((request.Method.Method, request.RequestUri!.AbsolutePath, body));
            return respond(request, body);
        }
    }
}
