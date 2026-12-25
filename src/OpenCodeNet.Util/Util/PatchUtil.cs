using System.Text;
using System.Text.RegularExpressions;

namespace OpenCodeNet.Util;

/// <summary>
/// OpenCode `*** Begin Patch` parser and derivation with BOM preservation and progressive context matching
/// (upstream patch.ts).
/// </summary>
public static partial class PatchUtil
{
    public sealed class PatchException : Exception
    {
        public PatchException(string message) : base(message) { }
    }

    public sealed record UpdateFileChunk(
        IReadOnlyList<string> OldLines,
        IReadOnlyList<string> NewLines,
        string? ChangeContext = null,
        bool EndOfFile = false);

    public abstract record Hunk(string Path);
    public sealed record AddHunk(string Path, string Contents) : Hunk(Path);
    public sealed record DeleteHunk(string Path) : Hunk(Path);
    public sealed record UpdateHunk(string Path, string? MovePath, IReadOnlyList<UpdateFileChunk> Chunks) : Hunk(Path);

    public sealed record FileUpdate(string Content, bool Bom);

    private static readonly Regex Heredoc = new(@"^(?:cat\s+)?<<(['""]?)(\w+)\1\s*\n([\s\S]*?)\n\2\s*$", RegexOptions.Compiled);

    public static List<Hunk> Parse(string patchText)
    {
        var heredoc = Heredoc.Match(patchText.Trim());
        var text = heredoc.Success ? heredoc.Groups[3].Value : patchText.Trim();
        var lines = text.Split('\n').Select(l => l.EndsWith('\r') ? l[..^1] : l).ToArray();
        var begin = lines.Length > 0 && lines[0].Trim() == "*** Begin Patch" ? 0 : -1;
        var end = lines.Length > 0 && lines[^1].Trim() == "*** End Patch" ? lines.Length - 1 : -1;
        if (begin == -1) throw new PatchException("The first line of the patch must be '*** Begin Patch'");
        if (end == -1 || begin >= end) throw new PatchException("The last line of the patch must be '*** End Patch'");

        var hunks = new List<Hunk>();
        var index = begin + 1;
        while (index < end)
        {
            var line = lines[index];
            var header = line.Trim();
            if (index == begin + 1 && header.StartsWith("*** Environment ID:", StringComparison.Ordinal) &&
                header["*** Environment ID:".Length..].Trim().Length > 0)
            {
                index++;
                continue;
            }
            if (header.StartsWith("*** Add File: ", StringComparison.Ordinal))
            {
                var path = header["*** Add File: ".Length..].Trim();
                var (content, next) = ParseAdd(lines, index + 1, end, path);
                hunks.Add(new AddHunk(path, content));
                index = next;
                continue;
            }
            if (header.StartsWith("*** Delete File: ", StringComparison.Ordinal))
            {
                var path = header["*** Delete File: ".Length..].Trim();
                var next = index + 1 < end ? lines[index + 1].Trim() : null;
                if (index + 1 < end && next is not null && !IsBoundary(next))
                {
                    if (next.StartsWith("*** ", StringComparison.Ordinal))
                        throw InvalidHunk(next, index + 2);
                    throw InvalidHunk(next, index + 2,
                        $"Unexpected line after Delete File '{path}': '{next}'. Delete hunks do not contain body lines");
                }
                hunks.Add(new DeleteHunk(path));
                index++;
                continue;
            }
            if (header.StartsWith("*** Update File: ", StringComparison.Ordinal))
            {
                var path = header["*** Update File: ".Length..].Trim();
                var next = index + 1;
                string? movePath = null;
                while (next < lines.Length && lines[next].TrimEnd() == "*** End of File") next++;
                var move = next < lines.Length ? lines[next].TrimEnd() : null;
                if (move == "*** Move to:" || (move?.StartsWith("*** Move to: ", StringComparison.Ordinal) ?? false))
                {
                    movePath = move["*** Move to: ".Length..].Trim();
                    if (movePath.Length == 0)
                        throw InvalidHunk(lines[next].Trim(), next + 1, $"Move destination for '{path}' must not be empty");
                    next++;
                }
                var (chunks, after) = ParseUpdate(lines, next, end, path, index);
                hunks.Add(new UpdateHunk(path, movePath, chunks));
                index = after;
                continue;
            }
            throw InvalidHunk(header, index + 1);
        }
        return hunks;
    }

    public static FileUpdate Derive(string path, IReadOnlyList<UpdateFileChunk> chunks, string original)
    {
        var source = Bom.Split(original);
        var lines = source.Text.Split('\n').ToList();
        if (lines.Count > 0 && lines[^1] == "") lines.RemoveAt(lines.Count - 1);
        var replacements = ComputeReplacements(lines, path, chunks);
        foreach (var (start, remove, insert) in replacements.OrderByDescending(r => r.Start))
            lines.RemoveRange(start, remove);
        foreach (var (start, _, insert) in replacements.OrderByDescending(r => r.Start))
            lines.InsertRange(start, insert);
        lines.Add("");
        var next = Bom.Split(string.Join("\n", lines));
        return new FileUpdate(next.Text, source.Bom || next.Bom);
    }

    public static string JoinBom(string text, bool bom) => Bom.Join(text, bom);

    private static (string Content, int Next) ParseAdd(string[] lines, int start, int end, string path)
    {
        var content = new StringBuilder();
        var index = start;
        while (index < end && !IsBoundary(lines[index].Trim()))
        {
            if (!lines[index].StartsWith('+'))
            {
                var line = lines[index].Trim();
                throw InvalidHunk(line, index + 1,
                    $"Invalid Add File line for '{path}': expected a line starting with '+', got '{line}'");
            }
            content.Append(lines[index][1..]).Append('\n');
            index++;
        }
        return (content.ToString(), index);
    }

    private static (List<UpdateFileChunk> Chunks, int Next) ParseUpdate(
        string[] lines, int start, int end, string path, int hunk)
    {
        var chunks = new List<UpdateFileChunk>();
        var index = start;
        var afterEndOfFile = false;
        while (index < end)
        {
            var line = lines[index];
            var updateLine = line.TrimEnd();
            if (afterEndOfFile)
            {
                if (updateLine == "") { index++; continue; }
                if (updateLine == "@@" || updateLine.StartsWith("@@ ", StringComparison.Ordinal)) afterEndOfFile = false;
                else if (IsBoundary(updateLine)) break;
                else throw InvalidHunk(line, index + 1,
                    $"Expected update hunk to start with a @@ context marker, got: '{line}'");
            }
            if (updateLine == "*** End of File")
            {
                var chunk = chunks.LastOrDefault();
                if (chunk is not null && chunk.OldLines.Count == 0 && chunk.NewLines.Count == 0)
                    throw InvalidHunk(updateLine, index + 1, "Update hunk does not contain any lines");
                if (chunk is not null)
                {
                    chunks[^1] = chunk with { EndOfFile = true };
                    afterEndOfFile = true;
                }
                index++;
                continue;
            }
            if (IsBoundary(updateLine)) break;
            if (updateLine == "@@" || updateLine.StartsWith("@@ ", StringComparison.Ordinal))
            {
                var previous = chunks.LastOrDefault();
                if (previous is not null && previous.OldLines.Count == 0 && previous.NewLines.Count == 0)
                    throw InvalidHunk(line, index + 1,
                        $"Unexpected line found in update hunk: '{line}'. Every line should start with ' ' (context line), '+' (added line), or '-' (removed line)");
                chunks.Add(new UpdateFileChunk([], [],
                    updateLine == "@@" ? null : updateLine["@@ ".Length..]));
                index++;
                continue;
            }
            if (chunks.Count == 0) chunks.Add(new UpdateFileChunk([], []));
            var current = chunks[^1];
            if (line == "")
            {
                chunks[^1] = current with
                {
                    OldLines = [.. current.OldLines, ""],
                    NewLines = [.. current.NewLines, ""],
                };
                index++;
                continue;
            }
            if (line.StartsWith(' '))
            {
                chunks[^1] = current with
                {
                    OldLines = [.. current.OldLines, line[1..]],
                    NewLines = [.. current.NewLines, line[1..]],
                };
                index++;
                continue;
            }
            if (line.StartsWith('-'))
            {
                chunks[^1] = current with { OldLines = [.. current.OldLines, line[1..]] };
                index++;
                continue;
            }
            if (line.StartsWith('+'))
            {
                chunks[^1] = current with { NewLines = [.. current.NewLines, line[1..]] };
                index++;
                continue;
            }
            var populated = current.OldLines.Count > 0 || current.NewLines.Count > 0;
            throw InvalidHunk(line, index + 1, populated
                ? $"Expected update hunk to start with a @@ context marker, got: '{line}'"
                : $"Unexpected line found in update hunk: '{line}'. Every line should start with ' ' (context line), '+' (added line), or '-' (removed line)");
        }
        if (chunks.Count == 0)
            throw InvalidHunk(lines[hunk].Trim(), hunk + 1, $"Update file hunk for path '{path}' is empty");
        var last = chunks[^1];
        if (last.OldLines.Count == 0 && last.NewLines.Count == 0)
        {
            var line = lines[index].Trim();
            throw InvalidHunk(line, index + 1, line == "*** End Patch"
                ? "Update hunk does not contain any lines"
                : $"Unexpected line found in update hunk: '{line}'. Every line should start with ' ' (context line), '+' (added line), or '-' (removed line)");
        }
        return (chunks, index);
    }

    private static bool IsBoundary(string line) =>
        line is "*** End Patch" ||
        line.StartsWith("*** Add File: ", StringComparison.Ordinal) ||
        line.StartsWith("*** Delete File: ", StringComparison.Ordinal) ||
        line.StartsWith("*** Update File: ", StringComparison.Ordinal);

    private static PatchException InvalidHunk(string line, int lineNumber, string? reason = null) =>
        new(reason is not null
            ? $"Invalid hunk at line {lineNumber}: {reason}"
            : $"Invalid hunk at line {lineNumber}: '{line}' is not a valid hunk header. Valid hunk headers: '*** Add File: {{path}}', '*** Delete File: {{path}}', '*** Update File: {{path}}'");

    private sealed record Replacement(int Start, int Remove, IReadOnlyList<string> Insert);

    private static List<Replacement> ComputeReplacements(
        List<string> lines, string path, IReadOnlyList<UpdateFileChunk> chunks)
    {
        var replacements = new List<Replacement>();
        var lineIndex = 0;
        foreach (var chunk in chunks)
        {
            if (chunk.ChangeContext is not null)
            {
                var context = Seek(lines, [chunk.ChangeContext], lineIndex, false);
                if (context == -1) throw new PatchException($"Failed to find context '{chunk.ChangeContext}' in {path}");
                lineIndex = context + 1;
            }
            if (chunk.OldLines.Count == 0)
            {
                replacements.Add(new Replacement(lines.Count, 0, chunk.NewLines));
                continue;
            }
            var oldLines = chunk.OldLines.ToList();
            var newLines = chunk.NewLines.ToList();
            var found = Seek(lines, oldLines, lineIndex, chunk.EndOfFile);
            if (found == -1 && oldLines[^1] == "")
            {
                oldLines = oldLines[..^1];
                if (newLines[^1] == "") newLines = newLines[..^1];
                found = Seek(lines, oldLines, lineIndex, chunk.EndOfFile);
            }
            if (found == -1 && oldLines.All(l => l == ""))
            {
                var expected = oldLines.Count == 1 ? "an expected blank line" : $"{oldLines.Count} consecutive blank lines";
                throw new PatchException($"Failed to find {expected} in {path}");
            }
            if (found == -1)
                throw new PatchException($"Failed to find expected lines in {path}:\n{string.Join("\n", oldLines)}");
            replacements.Add(new Replacement(found, oldLines.Count, newLines));
            lineIndex = found + oldLines.Count;
        }
        return replacements.OrderBy(r => r.Start).ToList();
    }

    private static int Seek(IReadOnlyList<string> lines, IReadOnlyList<string> pattern, int start, bool eof = false)
    {
        if (pattern.Count == 0) return -1;
        Func<string, string, bool>[] compares = [Exact, RStrip, Trim, Normalized];
        if (eof)
        {
            var offset = lines.Count - pattern.Count;
            if (offset < start) return -1;
            foreach (var compare in compares)
                if (Matches(lines, pattern, offset, compare)) return offset;
            return -1;
        }
        foreach (var compare in compares)
            for (var offset = start; offset <= lines.Count - pattern.Count; offset++)
                if (Matches(lines, pattern, offset, compare)) return offset;
        return -1;
    }

    private static bool Matches(IReadOnlyList<string> lines, IReadOnlyList<string> pattern, int offset,
        Func<string, string, bool> compare)
    {
        for (var i = 0; i < pattern.Count; i++)
            if (!compare(lines[offset + i], pattern[i])) return false;
        return true;
    }

    private static bool Exact(string l, string r) => l == r;
    private static bool RStrip(string l, string r) => l.TrimEnd() == r.TrimEnd();
    private static bool Trim(string l, string r) => l.Trim() == r.Trim();
    private static bool Normalized(string l, string r) => Normalize(l.Trim()) == Normalize(r.Trim());

    private static string Normalize(string value) =>
        value.Normalize(System.Text.NormalizationForm.FormC)
            .Replace('‘', '\'').Replace('’', '\'').Replace('‚', '\'').Replace('‛', '\'')
            .Replace('“', '"').Replace('”', '"').Replace('„', '"').Replace('‟', '"')
            .Replace('‐', '-').Replace('‑', '-').Replace('‒', '-').Replace('–', '-')
            .Replace('—', '-').Replace('―', '-').Replace('−', '-')
            .Replace('\u00A0', ' ').Replace('\u2002', ' ').Replace('\u2003', ' ').Replace('\u2004', ' ')
            .Replace('\u2005', ' ').Replace('\u2006', ' ').Replace('\u2007', ' ').Replace('\u2008', ' ')
            .Replace('\u2009', ' ').Replace('\u200A', ' ').Replace('\u202F', ' ').Replace('\u205F', ' ')
            .Replace('\u3000', ' ');
}
