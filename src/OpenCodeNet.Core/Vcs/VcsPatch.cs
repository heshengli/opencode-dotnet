using System.Text;
using System.Text.RegularExpressions;
using DiffPlex;
using DiffPlex.DiffBuilder;
using DiffPlex.DiffBuilder.Model;

namespace OpenCodeNet.Core.Vcs;

/// <summary>对齐 packages/core/src/vcs/patch.ts 的 Patch 与 splitGitPatch 输出。</summary>
public sealed record Patch(string Text, bool Truncated);
public sealed record PatchCounts(int Additions, int Deletions);

/// <summary>
/// 对齐 origin/dev packages/core/src/vcs/patch.ts：
/// 使用 DiffPlex 复刻 jsdiff 的 structuredPatch/formatPatch 输出格式，
/// 并提供 git diff 分块、文件路径解析与变更行统计。
/// </summary>
public static partial class VcsPatch
{
    /// <summary>Git 在 Windows 上以 C 的 32 位 long 合并邻近 hunk，2^30 起溢出，故取远低于此值。</summary>
    public const int PatchContextLines = 1_000_000;
    public const int MaxPatchBytes = 10_000_000;
    public const int MaxTotalPatchBytes = 10_000_000;

    private static readonly Differ Differ = new();

    [GeneratedRegex(@"^\+\+\+ (.+)$", RegexOptions.Multiline)]
    private static partial Regex PlusHeader();

    [GeneratedRegex(@"^--- (.+)$", RegexOptions.Multiline)]
    private static partial Regex MinusHeader();

    [GeneratedRegex(@"^diff --git (.+)$", RegexOptions.Multiline)]
    private static partial Regex DiffGitHeader();

    [GeneratedRegex(@"(?:^|\n)diff --git ")]
    private static partial Regex DiffGitStart();

    public static string EmptyPatch(string file) => FormatPatch(file, file, "", "");

    public static string AddPatch(string file, string content) => FormatPatch(file, file, "", content);

    public static string DeletePatch(string file, string content) => FormatPatch(file, file, content, "");

    /// <summary>对齐 formatPatch(structuredPatch(file, file, oldText, newText, "", "", { context: 0 }))。</summary>
    public static string FormatPatch(string file, string oldText, string newText) =>
        FormatPatch(file, file, oldText, newText);

    public static string FormatPatch(string oldFile, string newFile, string oldText, string newText)
    {
        // DiffPlex 会把末尾换行再解析成一个空行；jsdiff 的 structuredPatch 不会，故先规整。
        var model = new SideBySideDiffBuilder(Differ).BuildDiffModel(
            NormalizeText(oldText), NormalizeText(newText));
        var left = model.OldText.Lines;
        var right = model.NewText.Lines;

        // 先展开为带行号的 diff 行序列。
        var rows = new List<DiffRow>();
        var oldNo = 0;
        var newNo = 0;
        for (var i = 0; i < Math.Max(left.Count, right.Count); i++)
        {
            var l = i < left.Count ? left[i] : null;
            var r = i < right.Count ? right[i] : null;
            var lt = l?.Type ?? ChangeType.Imaginary;
            var rt = r?.Type ?? ChangeType.Imaginary;
            if (lt is ChangeType.Unchanged or ChangeType.Deleted or ChangeType.Modified)
            {
                oldNo++;
                rows.Add(new DiffRow(lt is ChangeType.Unchanged ? ' ' : '-', l?.Text ?? "", oldNo, null));
            }
            if (rt is ChangeType.Unchanged or ChangeType.Inserted or ChangeType.Modified)
            {
                newNo++;
                rows.Add(new DiffRow(rt is ChangeType.Unchanged ? ' ' : '+', r?.Text ?? "", null, newNo));
            }
            else if (lt is ChangeType.Imaginary && rt is ChangeType.Imaginary)
            {
                // 不应出现；保险起见按双方当前行号推进。
                oldNo++;
                newNo++;
            }
        }

        // context=0：连续变更行归为一个 hunk，Unchanged 行作为边界。
        var sb = new StringBuilder();
        sb.Append("Index: ").Append(oldFile).Append('\n');
        sb.Append("===================================================================\n");
        sb.Append("--- ").Append(oldFile).Append('\n');
        sb.Append("+++ ").Append(newFile).Append('\n');

        var hunk = new List<DiffRow>();
        var prevOld = 0;
        var prevNew = 0;
        void Flush()
        {
            if (hunk.Count == 0) return;
            var changed = hunk.Where(r => r.Prefix != ' ').ToList();
            var oldCount = changed.Count(r => r.Prefix == '-');
            var newCount = changed.Count(r => r.Prefix == '+');
            var oldStart = oldCount > 0 ? changed.First(r => r.Prefix == '-').OldLine!.Value : prevOld;
            var newStart = newCount > 0 ? changed.First(r => r.Prefix == '+').NewLine!.Value : prevNew;
            if (oldCount == 0) oldStart = prevOld;
            if (newCount == 0) newStart = prevNew;
            sb.Append("@@ -").Append(oldStart).Append(',').Append(oldCount)
              .Append(" +").Append(newStart).Append(',').Append(newCount).Append(" @@\n");
            foreach (var row in changed) sb.Append(row.Prefix).Append(row.Text).Append('\n');
            hunk.Clear();
        }

        foreach (var row in rows)
        {
            if (row.Prefix == ' ')
            {
                Flush();
                prevOld = row.OldLine ?? prevOld;
                prevNew = row.NewLine ?? prevNew;
                continue;
            }
            hunk.Add(row);
        }
        Flush();
        return sb.ToString();
    }

    private static string NormalizeText(string text)
    {
        var normalized = text.Replace("\r\n", "\n");
        return normalized.EndsWith('\n') ? normalized[..^1] : normalized;
    }

    private sealed record DiffRow(char Prefix, string Text, int? OldLine, int? NewLine);

    /// <summary>Count changed lines in a unified diff, ignoring +++/--- file headers.</summary>
    public static PatchCounts CountPatch(string patch)
    {
        var additions = 0;
        var deletions = 0;
        foreach (var line in patch.Split('\n'))
        {
            if (line.StartsWith("+", StringComparison.Ordinal) && !line.StartsWith("+++", StringComparison.Ordinal))
                additions++;
            else if (line.StartsWith("-", StringComparison.Ordinal) && !line.StartsWith("---", StringComparison.Ordinal))
                deletions++;
        }
        return new PatchCounts(additions, deletions);
    }

    private static (string Value, int End)? ParseQuotedPath(string value)
    {
        var outText = new StringBuilder();
        for (var idx = 1; idx < value.Length; idx++)
        {
            var ch = value[idx];
            if (ch == '"') return (outText.ToString(), idx + 1);
            if (ch != '\\') { outText.Append(ch); continue; }
            var next = idx + 1 < value.Length ? value[++idx] : '\0';
            outText.Append(next switch
            {
                't' => '\t',
                'n' => '\n',
                'r' => '\r',
                '"' => '"',
                '\\' => '\\',
                _ => next,
            });
        }
        return null;
    }

    private static string ParsePathToken(string value) =>
        !value.StartsWith('"') ? value.Split('\t')[0] : (ParseQuotedPath(value)?.Value ?? value);

    private static string? FileFromDiffPath(string? value)
    {
        if (string.IsNullOrEmpty(value) || value == "/dev/null") return null;
        var file = ParsePathToken(value);
        if (file.StartsWith("a/", StringComparison.Ordinal) || file.StartsWith("b/", StringComparison.Ordinal))
            return file[2..];
        return file;
    }

    private static string? FileFromGitHeader(string header)
    {
        if (header.StartsWith('"'))
        {
            var first = ParseQuotedPath(header);
            var second = first is null ? null : header[first.Value.End..].TrimStart();
            if (string.IsNullOrEmpty(second)) return null;
            return second.StartsWith('"')
                ? FileFromDiffPath(ParseQuotedPath(second)?.Value)
                : FileFromDiffPath(second);
        }
        var separator = header.IndexOf(" b/", StringComparison.Ordinal);
        return separator == -1 ? null : FileFromDiffPath(header[(separator + 1)..]);
    }

    private static string? FileFromPatchChunk(string chunk)
    {
        var next = PlusHeader().Match(chunk);
        var before = MinusHeader().Match(chunk);
        var file = next.Success ? FileFromDiffPath(next.Groups[1].Value)
            : before.Success ? FileFromDiffPath(before.Groups[1].Value) : null;
        if (!string.IsNullOrEmpty(file)) return file;
        var header = DiffGitHeader().Match(chunk);
        return FileFromGitHeader(header.Success ? header.Groups[1].Value : "");
    }

    /// <summary>Split `git diff`-format output into per-file chunks, dropping a trailing partial chunk when truncated.</summary>
    public static IReadOnlyList<string> SplitGitPatch(Patch patch)
    {
        var starts = new List<int>();
        foreach (Match match in DiffGitStart().Matches(patch.Text))
            starts.Add(match.Index + (match.Value[0] == '\n' ? 1 : 0));
        var chunks = new List<string>(starts.Count);
        for (var i = 0; i < starts.Count; i++)
            chunks.Add(patch.Text[starts[i]..(i + 1 < starts.Count ? starts[i + 1] : patch.Text.Length)]);
        if (patch.Truncated && chunks.Count > 0) chunks.RemoveAt(chunks.Count - 1);
        return chunks;
    }

    /// <summary>Map per-file chunks by the file they touch, concatenating chunks for the same file.</summary>
    public static Dictionary<string, string> ChunksByFile(Patch patch, Func<int, string?> fallback)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var chunks = SplitGitPatch(patch);
        for (var i = 0; i < chunks.Count; i++)
        {
            var file = FileFromPatchChunk(chunks[i]) ?? fallback(i);
            if (string.IsNullOrEmpty(file)) continue;
            result[file] = (result.TryGetValue(file, out var existing) ? existing : "") + chunks[i];
        }
        return result;
    }
}
