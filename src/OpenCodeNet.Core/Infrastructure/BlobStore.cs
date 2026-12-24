using System.Security.Cryptography;
using System.Text;

namespace OpenCodeNet.Core.Infrastructure;

/// <summary>
/// 对齐 origin/dev packages/core/src/blob-store/sql.ts：内容寻址二进制存储（SHA-256）。
/// 用于工具大输出、媒体文件与会话附件的冗余去重持久化。
/// </summary>
public sealed class BlobStore
{
    private readonly string _dir;

    public BlobStore(string workspaceRoot)
    {
        _dir = Path.Combine(workspaceRoot, ".opencode-net", "blobs");
        Directory.CreateDirectory(_dir);
    }

    public string DirectoryPath => _dir;

    public string Put(byte[] data)
    {
        var hash = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
        var path = Path.Combine(_dir, hash);
        if (!File.Exists(path))
        {
            var tmp = path + ".tmp";
            File.WriteAllBytes(tmp, data);
            File.Move(tmp, path, overwrite: true);
        }
        return hash;
    }

    public string PutText(string text) => Put(Encoding.UTF8.GetBytes(text));

    public byte[]? Get(string hash)
    {
        if (!IsSafeHash(hash)) return null;
        var path = Path.Combine(_dir, hash);
        return File.Exists(path) ? File.ReadAllBytes(path) : null;
    }

    public string? GetText(string hash)
    {
        var data = Get(hash);
        return data is null ? null : Encoding.UTF8.GetString(data);
    }

    public bool Exists(string hash) => IsSafeHash(hash) && File.Exists(Path.Combine(_dir, hash));

    public bool Delete(string hash)
    {
        if (!IsSafeHash(hash)) return false;
        var path = Path.Combine(_dir, hash);
        if (!File.Exists(path)) return false;
        File.Delete(path);
        return true;
    }

    private static bool IsSafeHash(string hash) =>
        hash.Length == 64 && hash.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}
