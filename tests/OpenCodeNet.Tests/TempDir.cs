namespace OpenCodeNet.Tests;

/// <summary>测试用临时工作区目录。</summary>
internal sealed class TempDir : IDisposable
{
    public string Root { get; }

    public TempDir()
    {
        Root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "opencodenet-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
    }

    public string Write(string relative, string content)
    {
        var full = System.IO.Path.Combine(Root, relative);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        return full;
    }

    public void Dispose()
    {
        try { Directory.Delete(Root, recursive: true); } catch { /* 忽略清理失败 */ }
    }
}
