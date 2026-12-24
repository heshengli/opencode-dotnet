using System;
using System.IO;
using System.Reflection;

namespace OpenCodeNet.Desktop;

/// <summary>
/// 应用版本号单一来源：读取仓库根目录 VERSION 文件（作为内嵌资源），
/// 三段式 vMAJOR.MINOR.PATCH。每次提交默认只递增最后一位 PATCH，
/// 前两位 MAJOR.MINOR 由用户控制。
/// </summary>
public static class AppVersion
{
    private const string Fallback = "0.4.29";

    public static string Current { get; } = Load();

    public static string Display => "v" + Current;

    private static string Load()
    {
        try
        {
            var asm = typeof(AppVersion).Assembly;
            using var stream = asm.GetManifestResourceStream("OpenCodeNet.Desktop.VERSION");
            if (stream is not null)
            {
                using var reader = new StreamReader(stream);
                var value = reader.ReadToEnd().Trim();
                if (!string.IsNullOrEmpty(value)) return value;
            }
        }
        catch (Exception) { }
        // 回退：从输出目录或源码根目录查找
        foreach (var candidate in new[]
        {
            Path.Combine(AppContext.BaseDirectory, "VERSION"),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "VERSION")),
        })
        {
            try
            {
                if (File.Exists(candidate))
                {
                    var value = File.ReadAllText(candidate).Trim();
                    if (!string.IsNullOrEmpty(value)) return value;
                }
            }
            catch (Exception) { }
        }
        return Fallback;
    }
}
