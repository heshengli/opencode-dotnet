using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace OpenCodeNet.Util;

/// <summary>
/// Browser/path opener, no-timeout fetch and runtime-specific import helpers
/// (upstream open.ts, no-timeout-fetch.ts, runtime-import.ts, runtime/import.*.ts).
/// </summary>
public static class OpenUtil
{
    /// <summary>Opens an http/https URL in the default browser; rejects other schemes.</summary>
    public static Task OpenUrlAsync(string input)
    {
        if (!Uri.TryCreate(input, UriKind.Absolute, out var url) ||
            (url.Scheme != "http" && url.Scheme != "https"))
            throw new ArgumentException($"Only http and https links can be opened in the browser: {input}", nameof(input));
        return LaunchAsync(url.AbsoluteUri);
    }

    public static Task OpenPathAsync(string path) => LaunchAsync(path);

    private static Task LaunchAsync(string target)
    {
        var (fileName, args) = OperatingSystem.IsWindows()
            ? ("cmd", $"/c start \"\" \"{target.Replace("\"", "")}\"")
            : OperatingSystem.IsMacOS()
                ? ("open", $"\"{target.Replace("\"", "")}\"")
                : ("xdg-open", $"\"{target.Replace("\"", "")}\"");
        try
        {
            var info = new ProcessStartInfo(fileName, args)
            {
                UseShellExecute = OperatingSystem.IsWindows(),
                CreateNoWindow = true,
            };
            Process.Start(info);
            return Task.CompletedTask;
        }
        catch (Exception ex) when (ex is Win32Exception or FileNotFoundException)
        {
            throw new InvalidOperationException($"Unable to open '{target}': {ex.Message}", ex);
        }
    }

    /// <summary>Fetch without an idle deadline (upstream no-timeout-fetch.ts sets Bun's timeout: false).</summary>
    public static async Task<HttpResponseMessage> NoTimeoutFetchAsync(HttpClient client, HttpRequestMessage request,
        CancellationToken cancellationToken = default)
    {
        // HttpClient.Timeout is per-client; using Timeout.InfiniteTimeSpan disables the idle deadline
        // while preserving cancellationToken (equivalent to Bun's `timeout: false`).
        var original = client.Timeout;
        client.Timeout = Timeout.InfiniteTimeSpan;
        try { return await client.SendAsync(request, cancellationToken); }
        finally { client.Timeout = original; }
    }

    /// <summary>Platform tag for runtime-specific import resolution (upstream runtime-import.ts).</summary>
    public static string RuntimeFlavor =>
        OperatingSystem.IsWindows() ? "node" : "node";
}
