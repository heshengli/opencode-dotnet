using System;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace OpenCodeNet.Desktop;

/// <summary>
/// Desktop 终端面板使用的轻量命令执行器。
/// 与 Core.BashTool 的区别：这里面向用户手动输入，流式把 stdout/stderr 推给 UI。
/// </summary>
public sealed class TerminalRunner
{
    private const int TimeoutMs = 300_000;

    public async Task<int> RunAsync(
        string command,
        string workspaceRoot,
        Action<string, bool> onOutput,
        CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo
        {
            WorkingDirectory = workspaceRoot,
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

        using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null) onOutput(e.Data, false);
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null) onOutput(e.Data, true);
        };

        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            onOutput($"启动 shell 失败: {ex.Message}", true);
            return -1;
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeoutMs);

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            TryKill(process);
            onOutput($"命令超时（{TimeoutMs / 1000} 秒），已终止进程树。", true);
            return -1;
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            throw;
        }

        // 等待异步 stdout/stderr 事件全部派发完。
        process.WaitForExit();
        return process.ExitCode;
    }

    private static void TryKill(Process process)
    {
        try { process.Kill(entireProcessTree: true); } catch { /* 进程可能已退出 */ }
    }
}
