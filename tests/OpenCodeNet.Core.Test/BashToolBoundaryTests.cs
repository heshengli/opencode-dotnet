using System.Text.Json;
using OpenCodeNet.Core.Tools;

namespace OpenCodeNet.Tests;

/// <summary>T4：BashTool 边界契约（参数校验、退出码/stderr、超时、取消、工作目录、输出截断）。</summary>
public sealed class BashToolBoundaryTests : IDisposable
{
    private readonly TempDir _ws = new();
    private readonly ToolContext _ctx;
    private readonly BashTool _tool = new();

    public BashToolBoundaryTests() => _ctx = new ToolContext { WorkspaceRoot = _ws.Root };

    public void Dispose() => _ws.Dispose();

    private static JsonElement Args(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static string SleepCommand(int seconds) =>
        OperatingSystem.IsWindows()
            ? $"ping -n {seconds + 1} 127.0.0.1 >nul"
            : $"sleep {seconds}";

    [Fact]
    public void Schema_DeclaresCommandAndTimeout()
    {
        Assert.Equal("bash", _tool.Name);
        Assert.False(_tool.IsReadOnly);
        using var doc = JsonDocument.Parse(_tool.ParametersJsonSchema);
        Assert.Equal("object", doc.RootElement.GetProperty("type").GetString());
        Assert.Contains("command", doc.RootElement.GetProperty("required").EnumerateArray().Select(x => x.GetString()));
        Assert.True(doc.RootElement.GetProperty("properties").TryGetProperty("timeout_ms", out _));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"command":""}""")]
    [InlineData("""{"command":null}""")]
    [InlineData("""{"command":123}""")]
    public async Task MissingOrInvalidCommand_ThrowsArgumentException(string json)
    {
        await Assert.ThrowsAsync<ArgumentException>(
            () => _tool.ExecuteAsync(Args(json), _ctx, default));
    }

    [Fact]
    public async Task ReportsExitCode_Stdout_AndStderr()
    {
        var ok = await _tool.ExecuteAsync(Args("""{"command":"echo ocnet_bash_probe"}"""), _ctx, default);
        Assert.False(ok.IsError);
        Assert.Contains("exit code: 0", ok.Output);
        Assert.Contains("stdout:", ok.Output);
        Assert.Contains("ocnet_bash_probe", ok.Output);
        Assert.Contains("stderr:", ok.Output);
        Assert.Contains("(empty)", ok.Output);

        var fail = await _tool.ExecuteAsync(Args("""{"command":"exit 7"}"""), _ctx, default);
        Assert.True(fail.IsError);
        Assert.Contains("exit code: 7", fail.Output);

        var err = await _tool.ExecuteAsync(
            Args("""{"command":"echo ocnet_err_probe 1>&2"}"""), _ctx, default);
        Assert.Contains("ocnet_err_probe", err.Output);
    }

    [Fact]
    public async Task RunsInWorkspaceRoot()
    {
        if (OperatingSystem.IsWindows())
            await _tool.ExecuteAsync(Args("""{"command":"echo ocnet_ws_probe > bash_probe.txt"}"""), _ctx, default);
        else
            await _tool.ExecuteAsync(Args("""{"command":"printf ocnet_ws_probe > bash_probe.txt"}"""), _ctx, default);

        Assert.True(File.Exists(Path.Combine(_ws.Root, "bash_probe.txt")));
        Assert.Contains("ocnet_ws_probe", File.ReadAllText(Path.Combine(_ws.Root, "bash_probe.txt")));
    }

    [Fact]
    public async Task Timeout_KillsProcessAndReturnsError()
    {
        var json = JsonSerializer.Serialize(new { command = SleepCommand(10), timeout_ms = 1000 });
        var result = await _tool.ExecuteAsync(Args(json), _ctx, default);
        Assert.True(result.IsError);
        Assert.Contains("命令超时（1000 ms）", result.Output);
    }

    [Fact]
    public async Task Cancellation_PropagatesOperationCanceled()
    {
        using var cts = new CancellationTokenSource();
        var json = JsonSerializer.Serialize(new { command = SleepCommand(10), timeout_ms = 300_000 });
        var run = _tool.ExecuteAsync(Args(json), _ctx, cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
    }

    [Fact]
    public async Task OversizedOutput_IsTruncated()
    {
        // 生成超过 30_000 字符的稳定输出，验证 ToolInputs.Truncate 上限
        var command = OperatingSystem.IsWindows()
            ? "for /l %i in (1,1,500) do @echo 0123456789012345678901234567890123456789012345678901234567890123456789"
            : "for i in $(seq 1 500); do printf '0123456789012345678901234567890123456789012345678901234567890123456789\\n'; done";
        var result = await _tool.ExecuteAsync(
            Args(JsonSerializer.Serialize(new { command, timeout_ms = 30_000 })), _ctx, default);
        Assert.False(result.IsError);
        Assert.EndsWith("…", result.Output);
        Assert.True(result.Output.Length <= 30_001);
    }
}
