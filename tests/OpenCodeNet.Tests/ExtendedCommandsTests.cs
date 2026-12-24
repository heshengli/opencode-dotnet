using OpenCodeNet.Cli.Commands;

namespace OpenCodeNet.Tests;

public sealed class ExtendedCommandsTests : IDisposable
{
    private readonly TempDir _ws = new();
    public void Dispose() => _ws.Dispose();

    private async Task<(int Code, string Out, string Err)> Run(string cmd, params string[] args)
    {
        var o = new StringWriter(); var e = new StringWriter();
        var code = await ExtendedCommands.ExecuteAsync(cmd, args, _ws.Root, o, e);
        return (code, o.ToString(), e.ToString());
    }

    [Fact]
    public async Task Config_And_Debug_And_Auth_Status()
    {
        var cfg = await Run("config", "list");
        Assert.Equal(0, cfg.Code);
        Assert.Contains("Model", cfg.Out);

        var dbg = await Run("debug", "paths");
        Assert.Equal(0, dbg.Code);
        Assert.Contains(".opencode-net", dbg.Out);

        var auth = await Run("auth", "status");
        Assert.Equal(0, auth.Code);
        Assert.Contains("匿名", auth.Out);
    }

    [Fact]
    public async Task Session_And_Automation_Commands()
    {
        var auto = await Run("automation", "add", "每日构建", "dotnet build", "cron", "0 9 * * *");
        Assert.Equal(0, auto.Code);
        var list = await Run("automation", "list");
        Assert.Contains("每日构建", list.Out);
        Assert.Contains(auto.Out.Trim(), list.Out);

        var sl = await Run("session", "list");
        Assert.Equal(0, sl.Code);
    }

    [Fact]
    public async Task UnknownCommand_ReturnsMinusOne()
    {
        var r = await Run("non-existent-command");
        Assert.Equal(-1, r.Code);
    }
}
