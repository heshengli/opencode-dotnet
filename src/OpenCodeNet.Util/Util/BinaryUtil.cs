using System.Text;

namespace OpenCodeNet.Util;

/// <summary>Sorted-array binary search/insert and UTF-8 BOM helpers (upstream binary.ts, bom.ts).</summary>
public static class BinaryUtil
{
    public static BinarySearchResult<T> Search<T>(IReadOnlyList<T> array, string id, Func<T, string> compare)
    {
        var left = 0;
        var right = array.Count - 1;
        while (left <= right)
        {
            var middle = (int)Math.Floor((left + right) / 2.0);
            var value = compare(array[middle]);
            var cmp = string.CompareOrdinal(value, id);
            if (cmp == 0) return new BinarySearchResult<T>(true, middle);
            if (cmp < 0) left = middle + 1;
            else right = middle - 1;
        }
        return new BinarySearchResult<T>(false, left);
    }

    public static List<T> Insert<T>(List<T> array, T item, Func<T, string> compare)
    {
        var id = compare(item);
        var left = 0;
        var right = array.Count;
        while (left < right)
        {
            var middle = (int)Math.Floor((left + right) / 2.0);
            if (string.CompareOrdinal(compare(array[middle]), id) < 0) left = middle + 1;
            else right = middle;
        }
        array.Insert(left, item);
        return array;
    }
}

public sealed record BinarySearchResult<T>(bool Found, int Index);

public static class Bom
{
    public const char Code = '\uFEFF';
    private static readonly byte[] Utf8Bom = [0xEF, 0xBB, 0xBF];

    /// <summary>Removes leading U+FEFF characters and reports whether any were present.</summary>
    public static BomSplit Split(string text)
    {
        var stripped = text.TrimStart(Code);
        return new BomSplit(stripped.Length != text.Length, stripped);
    }

    public static string Join(string text, bool bom)
    {
        var stripped = Split(text).Text;
        return bom ? Code + stripped : stripped;
    }

    /// <summary>Whether a byte array starts with the UTF-8 BOM.</summary>
    public static bool Has(byte[] content) =>
        content.Length >= 3 && content[0] == 0xEF && content[1] == 0xBB && content[2] == 0xBF;

    /// <summary>Decodes UTF-8 with BOM preserved (ignoreBOM: true) and splits it.</summary>
    public static BomSplit DecodeBytes(byte[] content)
    {
        // UTF8Encoding(false, false) does not strip the BOM, matching TextDecoder("utf-8", { ignoreBOM: true }).
        return Split(new UTF8Encoding(false, false).GetString(content));
    }

    /// <summary>
    /// Returns the decoded text and canonicalized bytes (or null when already canonical) for a desired BOM state.
    /// </summary>
    public static BomSyncResult SyncBytes(byte[] content, bool bom)
    {
        var decoded = new UTF8Encoding(false, false).GetString(content);
        var current = Split(decoded);
        var canonical = bom ? Code + current.Text : current.Text;
        return new BomSyncResult(current.Text,
            string.Equals(decoded, canonical, StringComparison.Ordinal) ? null : Encoding.UTF8.GetBytes(canonical));
    }

    public static byte[] Encode(string text) => Encoding.UTF8.GetBytes(text);
}

public sealed record BomSplit(bool Bom, string Text);
public sealed record BomSyncResult(string Text, byte[]? Bytes);
