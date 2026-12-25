using System.Text.Json;
using OpenCodeNet.Core.Codemode;

namespace OpenCodeNet.Codemode.Tests;

/// <summary>对齐 @opencode/codemode scan / tool-runtime(BM25) / runtime 的边界测试。</summary>
public sealed class RuntimeBoundaryTests
{
    private static CodeModeToolSpec Tool(string path, string description = "", string? props = null) => new(
        Path: path,
        Description: description,
        InputJsonSchema: props is null
            ? """{"type":"object","properties":{}}"""
            : $"{{\"type\":\"object\",\"properties\":{{{props}}}}}",
        OutputJsonSchema: """{"type":"object"}""",
        Execute: (args, _, _) => Task.FromResult<object?>(args));

    private static readonly CodeModeToolSpec[] Sample =
    [
        Tool("orders.lookup", "Look up an order by ID", "\"id\":{\"type\":\"string\"}"),
        Tool("orders.cancel", "Cancel an existing order", "\"id\":{\"type\":\"string\"}"),
        Tool("users.search", "Search users by name", "\"query\":{\"type\":\"string\"}"),
        Tool("calc.add", "Add two numbers", "\"a\":{\"type\":\"number\"},\"b\":{\"type\":\"number\"}"),
    ];

    [Fact]
    public void ScanTools_ExtractsStaticCallsAndRejectsDynamicOrImport()
    {
        var ok = Assert.IsType<CodeModeScanResult.Ok>(
            CodeModeScan.ScanTools("const a = tools.orders.lookup({id:'1'}); return tools.calc.add({a:1,b:2});"));
        Assert.Equal(["orders.lookup", "calc.add"], ok.Tools);

        var dynamic = Assert.IsType<CodeModeScanResult.Fail>(
            CodeModeScan.ScanTools("const name = 'lookup'; return tools.orders[name]({});"));
        Assert.Equal(CodeModeDiagnosticKind.UnsupportedSyntax, dynamic.Diagnostic.Kind);

        var alias = Assert.IsType<CodeModeScanResult.Fail>(
            CodeModeScan.ScanTools("const t = tools; return t.orders.lookup({});"));
        Assert.Equal(CodeModeDiagnosticKind.UnsupportedSyntax, alias.Diagnostic.Kind);

        var import = Assert.IsType<CodeModeScanResult.Fail>(
            CodeModeScan.ScanTools("import fs from 'fs'; return fs;"));
        Assert.Equal(CodeModeDiagnosticKind.UnsupportedSyntax, import.Diagnostic.Kind);
    }

    [Fact]
    public void Admit_ValidatesToolPathsAgainstRuntime()
    {
        var runtime = new CodeModeRuntime(Sample);
        Assert.IsType<CodeModeScanResult.Ok>(runtime.Admit("return tools.orders.lookup({id:'1'});"));
        var fail = Assert.IsType<CodeModeScanResult.Fail>(runtime.Admit("return tools.ghost.call({});"));
        Assert.Equal(CodeModeDiagnosticKind.InvalidToolInput, fail.Diagnostic.Kind);
    }

    [Fact]
    public void Bm25_RanksByFieldWeightAndSupportsPaging()
    {
        var index = CodeModeToolRuntime.CreateIndex(Sample);
        Assert.Equal(4, index.Count);
        var r = CodeModeToolRuntime.Search(index, "lookup");
        Assert.Equal("tools.orders.lookup", Assert.Single(r.Items).Path);
        Assert.Equal(0, r.Remaining);
        Assert.Null(r.NextOffset);

        var paged = CodeModeToolRuntime.Search(index, null, null, 0, 2);
        Assert.Equal(2, paged.Items.Count);
        Assert.Equal(2, paged.Remaining);
        Assert.Equal(2, paged.NextOffset);

        var scoped = CodeModeToolRuntime.Search(index, null, "orders");
        Assert.Equal(2, scoped.Items.Count);
        Assert.All(scoped.Items, i => Assert.StartsWith("tools.orders.", i.Path));
    }

    [Fact]
    public void SplitWordsAndStem_HandleCamelAndPlural()
    {
        Assert.Equal(["get", "user", "by", "id"], CodeModeToolRuntime.SplitWords("getUserById"));
        Assert.Equal("category", CodeModeToolRuntime.Stem("categories"));
        Assert.Equal("box", CodeModeToolRuntime.Stem("boxes"));
        Assert.Equal("status", CodeModeToolRuntime.Stem("status"));
    }

    [Fact]
    public async Task SearchBuiltin_ExposesBm25ItemsAndLegacyResults()
    {
        var runtime = new CodeModeRuntime(Sample);
        var r = await runtime.ExecuteAsync("""
            const s = search({ query: "cancel order", limit: 2 });
            return { path: s.results[0].path, items: s.items.length, remaining: s.remaining, hasNext: s.next !== null };
            """);
        Assert.True(r.Ok, r.Error?.Message);
        var value = Assert.IsAssignableFrom<IDictionary<string, object?>>(r.Value);
        Assert.Equal("orders.cancel", value["path"]);
        Assert.Equal(2L, value["items"]);
        Assert.Equal(value["remaining"] is long rem && rem > 0, value["hasNext"]);
    }

    [Fact]
    public async Task Runtime_RejectsEmptySourceAndEnforcesToolCallBudget()
    {
        var runtime = new CodeModeRuntime(Sample, new CodeModeLimits(MaxToolCalls: 1));
        var empty = await runtime.ExecuteAsync("   ");
        Assert.False(empty.Ok);
        Assert.Equal(CodeModeDiagnosticKind.ParseError, empty.Error!.Kind);

        var exceeded = await runtime.ExecuteAsync("""
            tools.orders.lookup({id:'1'});
            return tools.orders.cancel({id:'1'});
            """);
        Assert.False(exceeded.Ok);
        Assert.Equal(CodeModeDiagnosticKind.ToolCallLimitExceeded, exceeded.Error!.Kind);
    }
}
