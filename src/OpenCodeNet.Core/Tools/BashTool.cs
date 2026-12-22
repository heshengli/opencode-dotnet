using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace OpenCodeNet.Core.Tools;

public sealed class BashTool : IAgentTool
{
    public string Name => "bash";
    public bool IsReadOnly => false;

    public string Description =>
        "在工作区根目录执行一条 shell 命令（Windows 用 cmd.exe，其他系统用 bash），返回退出码、stdout 与 stderr。用于构建、测试、git 等；读写/搜索文件请优先用专用工具。默认超时 30 秒（max 300000 毫秒）。";

    public string ParametersJsonSchema => """
    {
      "type": "object",
      "properties": {
        "command":    { "type": "string",  "description": "要执行的完整命令" },
        "timeout_ms": { "type": "integer", "description": "超时毫秒数，默认 30000，最大 300000" }
      },
      "required": ["command"],
      "additionalProperties": false
    }
    """;

    public async Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext context, CancellationToken cancellationToken)
    {
        var command = JsonArgs.RequireString(args, "command");
        var timeoutMs = Math.Clamp(JsonArgs.OptionalInt(args, "timeout_ms") ?? 30_000, 1_000, 300_000);

        var psi = new ProcessStartInfo
        {
            WorkingDirectory = context.WorkspaceRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        if (OperatingSystem.IsWindows())
        {
            psi.FileName = "cmd.exe";
            psi.ArgumentList.Add("/d");
            psi.ArgumentList.Add("/s");
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add(command);
        }
        else
        {
            psi.FileName = "/bin/bash";
            psi.ArgumentList.Add("-lc");
            psi.ArgumentList.Add(command);
        }

        using var proc = new Process { StartInfo = psi };
        try
        {
            proc.Start();
        }
        catch (Exception ex)
        {
            return new ToolResult($"启动 shell 失败: {ex.Message}", true);
        }

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderrTask = proc.StandardError.ReadToEndAsync(CancellationToken.None);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeoutMs);
        try
        {
            await proc.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { /* 进程可能已退出 */ }
            if (cancellationToken.IsCancellationRequested) throw;
            return new ToolResult($"命令超时（{timeoutMs} ms），已终止进程树。", true);
        }

        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        var sb = new StringBuilder();
        sb.Append("exit code: ").AppendLine(proc.ExitCode.ToString());
        sb.AppendLine("stdout:").AppendLine(string.IsNullOrEmpty(stdout) ? "(empty)" : stdout.TrimEnd());
        sb.AppendLine("stderr:").AppendLine(string.IsNullOrEmpty(stderr) ? "(empty)" : stderr.TrimEnd());

        var output = ToolInputs.Truncate(sb.ToString(), 30_000);
        return new ToolResult(output, proc.ExitCode != 0);
    }
}
