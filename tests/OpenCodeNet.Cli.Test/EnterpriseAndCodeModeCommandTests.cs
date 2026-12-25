using System.Text.Json;
using OpenCodeNet.Cli.Commands;

namespace OpenCodeNet.Tests;

/// <summary>T3：EnterpriseCommands（identity/copilot/models-dev/usage-limits/acp）与 CodeModeCommand 边界。</summary>
public sealed class EnterpriseAndCodeModeCommandTests : IDisposable
{
    private readonly TempDir _ws = new();
    public void Dispose() => _ws.Dispose();

    private async Task<(int Code, string Out, string Err)> RunEnt(string cmd, params string[] args)
    {
        var o = new StringWriter(); var e = new StringWriter();
        var code = await EnterpriseCommands.ExecuteAsync(cmd, args, _ws.Root, o, e);
        return (code, o.ToString(), e.ToString());
    }

    private async Task<(int Code, string Out, string Err)> RunCodeMode(params string[] args)
    {
        var o = new StringWriter(); var e = new StringWriter();
        var code = await CodeModeCommand.ExecuteAsync(args, _ws.Root, o, e);
        return (code, o.ToString(), e.ToString());
    }

    [Fact]
    public async Task Enterprise_UnknownCommand_ReturnsMinusOne()
    {
        Assert.Equal(-1, (await RunEnt("unknown")).Code);
    }

    [Fact]
    public async Task Identity_List_EmptyAndMissingIdUsage()
    {
        var list = await RunEnt("identity", "list");
        Assert.Equal(0, list.Code);
        Assert.Equal("[]", list.Out.Trim());

        foreach (var action in new[] { "token", "signin", "signout" })
        {
            var r = await RunEnt("identity", action);
            Assert.Equal(1, r.Code);
            Assert.Contains($"用法: identity {action} <id>", r.Err);
        }
        Assert.Equal(1, (await RunEnt("identity", "bogus")).Code);
    }

    [Fact]
    public async Task Identity_SignoutUnknownId_ReportsNotSignedIn()
    {
        var r = await RunEnt("identity", "signout", "absent");
        Assert.Equal(0, r.Code);
        Assert.Contains("未登录", r.Out);
    }

    [Fact]
    public async Task Copilot_CommandsWithoutLogin_RequireLogin()
    {
        foreach (var action in new[] { "models", "catalog", "tiers", "auto" })
        {
            var r = await RunEnt("copilot", action);
            Assert.Equal(1, r.Code);
            Assert.Contains("请先运行 copilot login", r.Err);
        }
        Assert.Equal(1, (await RunEnt("copilot", "bogus")).Code);
    }

    [Fact]
    public async Task ModelsDev_FileWithoutPath_And_UsageLimitsWithoutArgs_ReturnOne()
    {
        var file = await RunEnt("models-dev", "file");
        Assert.Equal(1, file.Code);
        Assert.Contains("用法: models-dev file <path>", file.Err);

        var limits = await RunEnt("usage-limits");
        Assert.Equal(1, limits.Code);
        Assert.Contains("用法: usage-limits", limits.Err);
    }

    [Fact]
    public async Task Acp_Initialize_ReturnsJsonRpcResponse_And_UnknownActionFails()
    {
        var init = await RunEnt("acp", "initialize");
        Assert.Equal(0, init.Code);
        Assert.Contains("\"jsonrpc\"", init.Out);
        Assert.Contains("\"protocolVersion\"", init.Out);

        var bad = await RunEnt("acp", "bogus");
        Assert.Equal(1, bad.Code);
        Assert.Contains("用法: acp", bad.Err);
    }

    [Fact]
    public async Task CodeMode_Catalog_Instructions_And_Search()
    {
        var catalog = await RunCodeMode("catalog");
        Assert.Equal(0, catalog.Code);
        using var doc = JsonDocument.Parse(catalog.Out);
        Assert.True(doc.RootElement.GetProperty("blocks").GetArrayLength() > 0);

        var instructions = await RunCodeMode("instructions");
        Assert.Equal(0, instructions.Code);
        Assert.Contains("JavaScript", instructions.Out);

        var search = await RunCodeMode("search", "read");
        Assert.Equal(0, search.Code);
        Assert.Contains("read", search.Out, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CodeMode_Execute_EvaluatesExpression_And_ReportsErrors()
    {
        var ok = await RunCodeMode("execute", "1 + 2");
        Assert.Equal(0, ok.Code);
        using var doc = JsonDocument.Parse(ok.Out);
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal(3, doc.RootElement.GetProperty("value").GetInt32());

        var eval = await RunCodeMode("eval", "'a' + 'b'");
        Assert.Equal(0, eval.Code);
        Assert.Contains("ab", eval.Out);

        var err = await RunCodeMode("execute", "throw new Error('boom')");
        Assert.Equal(1, err.Code);
        Assert.Contains("boom", err.Out);
    }

    [Fact]
    public async Task CodeMode_EmptyCode_And_MissingDb_ReturnOne()
    {
        Assert.Equal(1, (await RunCodeMode("execute", "")).Code);
        Assert.Equal(1, (await RunCodeMode("suspend", "")).Code);
        Assert.Equal(1, (await RunCodeMode("snapshots", "--db", Path.Combine(_ws.Root, "missing.db"))).Code);
        Assert.Equal(1, (await RunCodeMode("resume", "--db", Path.Combine(_ws.Root, "missing.db"))).Code);
        Assert.Equal(1, (await RunCodeMode("unknown")).Code);
    }
}
