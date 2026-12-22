using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace OpenCodeNet.Desktop.Services;

/// <summary>
/// 注册自定义 URL 协议（opencodenet://），使浏览器在 Console 批准设备码登录后
/// 能通过「打开 OpenCodeNet Desktop」回调唤起本应用（对齐 OpenCode desktop 协议注册）。
/// 仅写入 HKCU\Software\Classes，不需管理员权限；失败时静默忽略。
/// </summary>
public static class ProtocolRegistrar
{
    public const string Scheme = OpenCodeFreeClient.UrlScheme;

    public static void EnsureRegistered()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return;
        try
        {
            var exe = Process.GetCurrentProcess().MainModule?.FileName;
            if (string.IsNullOrWhiteSpace(exe) || !exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                return;
            // .NET apphost 直接运行；开发态 dotnet run 时主模块为 dotnet.exe，跳过注册
            if (Path.GetFileName(exe).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
                return;

            var command = $"\"{exe}\" \"%1\"";
            var root = $"Software\\Classes\\{Scheme}";
            WriteKey(root, "URL:" + Scheme);
            WriteKey(root + "\\DefaultIcon", $"\"{exe},0\"");
            WriteKey(root + "\\shell\\open\\command", command);
        }
        catch (Exception)
        {
            // 注册表写入失败不影响主流程
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void WriteKey(string subKey, string defaultValue)
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(subKey);
        key?.SetValue("", defaultValue);
    }
}
