using System.Text.Json;
using OpenCodeNet.Cli.Commands;

namespace OpenCodeNet.Tests;

/// <summary>T3：GenerateCommand 子命令与参数解析边界（models / jobs / image / video / usage）。</summary>
public sealed class GenerateCommandBoundaryTests : IDisposable
{
    private readonly TempDir _ws = new();
    public void Dispose() => _ws.Dispose();

    private async Task<(int Code, string Out, string Err)> Run(params string[] args)
    {
        var o = new StringWriter(); var e = new StringWriter();
        var code = await GenerateCommand.ExecuteAsync(args, _ws.Root, o, e);
        return (code, o.ToString(), e.ToString());
    }

    [Fact]
    public async Task NoArgs_And_UnknownSubcommand_PrintUsage()
    {
        var empty = await Run();
        Assert.Equal(1, empty.Code);
        Assert.Contains("用法: generate", empty.Err);

        var bad = await Run("bogus");
        Assert.Equal(1, bad.Code);
        Assert.Contains("用法: generate", bad.Err);
    }

    [Fact]
    public async Task Models_ReturnsJsonArrayForImageAndVideoKinds()
    {
        foreach (var kind in new[] { "image", "video" })
        {
            var r = await Run("models", "--kind=" + kind);
            Assert.Equal(0, r.Code);
            using var doc = JsonDocument.Parse(r.Out);
            Assert.Equal(JsonValueKind.Array, doc.RootElement.ValueKind);
        }
    }

    [Fact]
    public async Task Jobs_ListCancelAndWaitMissing()
    {
        var empty = await Run("jobs");
        Assert.Equal(0, empty.Code);
        Assert.Equal("[]", empty.Out.Trim());

        var cancel = await Run("jobs", "--cancel=no-such-job");
        Assert.Equal(0, cancel.Code);
        Assert.Contains("\"cancelled\":false", cancel.Out);

        var wait = await Run("jobs", "--wait=no-such-job");
        Assert.Equal(1, wait.Code);
        Assert.Contains("未知媒体任务", wait.Err);
    }

    [Fact]
    public async Task Image_And_Video_RequirePrompt()
    {
        var img = await Run("image", "--aspect=16:9");
        Assert.Equal(1, img.Code);
        Assert.Contains("用法: generate image", img.Err);

        var vid = await Run("video", "--duration=5");
        Assert.Equal(1, vid.Code);
        Assert.Contains("用法: generate video", vid.Err);
    }

    [Fact]
    public async Task Image_WithMissingProvider_ReportsError()
    {
        var r = await Run("image", "a red apple", "--model=openai/gpt-image-1");
        Assert.Equal(1, r.Code);
        Assert.Contains("is not an available", r.Out, StringComparison.OrdinalIgnoreCase);
    }
}
