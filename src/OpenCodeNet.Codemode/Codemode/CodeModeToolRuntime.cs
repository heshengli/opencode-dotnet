using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OpenCodeNet.Core.Codemode;

/// <summary>
/// 字段加权 BM25 工具检索（对齐 @opencode/codemode tool-runtime.ts 的 buildWordIndex / rank / search）。
/// 常量与上游一致：fieldWeights name=3/namespace=2/description=1/namespaceDescription=0.4/parameters=0.3，
/// k1=1.2、b=0.75、brevityBoost=0.5、prefixWeight=0.3、前缀匹配最小词长 4、默认 limit=10。
/// </summary>
public static partial class CodeModeToolRuntime
{
    public const int DefaultSearchLimit = 10;
    public const double K1 = 1.2;
    public const double LengthNormalization = 0.75;
    public const double BrevityBoost = 0.5;
    public const double PrefixWeight = 0.3;
    public const int PrefixMinLength = 4;

    private static readonly string[] SearchFields =
        ["name", "namespace", "description", "parameters", "namespaceDescription"];

    private static readonly Dictionary<string, double> FieldWeights = new(StringComparer.Ordinal)
    {
        ["name"] = 3, ["namespace"] = 2, ["description"] = 1,
        ["namespaceDescription"] = 0.4, ["parameters"] = 0.3,
    };

    [GeneratedRegex("([a-z0-9])([A-Z])")]
    private static partial Regex CamelSplitRegex();

    [GeneratedRegex(@"[^a-z0-9]+")]
    private static partial Regex AsciiSplitRegex();

    [GeneratedRegex(@"[^\p{L}\p{M}\p{N}]+")]
    private static partial Regex UnicodeSplitRegex();

    [GeneratedRegex(@"\{[^{}]+\}")]
    private static partial Regex PathParamRegex();

    public sealed record ToolDescription(string Path, string Description, string Signature);

    public sealed record SearchItem(string Path, string Description, string Signature);

    public sealed record SearchOutput(
        IReadOnlyList<SearchItem> Items,
        int Remaining,
        int? NextOffset);

    /// <summary>词元化：拆驼峰、NFC 归一化、小写；纯 ASCII 按非字母数字切，非 ASCII 按 Unicode 字母/标记/数字切。</summary>
    public static IReadOnlyList<string> SplitWords(string text)
    {
        var lower = CamelSplitRegex().Replace(text, "$1 $2").Normalize(NormalizationForm.FormC).ToLowerInvariant();
        var isAscii = lower.All(c => c <= 0x7f);
        var parts = isAscii
            ? AsciiSplitRegex().Split(lower)
            : UnicodeSplitRegex().Split(lower);
        return parts.Where(w => w.Length > 0).ToList();
    }

    /// <summary>仅复数词尾词干化（对齐 stem）。</summary>
    public static string Stem(string word)
    {
        if (word.Length > 4 && word.EndsWith("ies", StringComparison.Ordinal))
            return word[..^3] + "y";
        if (word.Length > 4 && Regex.IsMatch(word, @"(?:ss|sh|ch|x|z|us)es$"))
            return word[..^2];
        if (word.Length > 2 && word.EndsWith('s') && !Regex.IsMatch(word, @"(?:ss|us|is)$"))
            return word[..^1];
        return word;
    }

    internal sealed class Entry
    {
        public required ToolDescription Description { get; init; }
        public required int Position { get; init; }
        public required Dictionary<string, string[]> Text { get; init; }
        public required int NameLength { get; init; }
        public required string[] InputParameterNames { get; init; }
    }

    internal sealed class WordIndex
    {
        public required Dictionary<string, (int[] Positions, float[] Weights)> Postings { get; init; }
        public required int Documents { get; init; }
        public required string[] Words { get; init; }
    }

    internal sealed class Index
    {
        public required Entry[] Entries { get; init; }
        public required WordIndex WordIndex { get; init; }
        public required Dictionary<string, Entry> ByPath { get; init; }
        public required Dictionary<string, Entry> ByExpression { get; init; }
    }

    private static Dictionary<string, string[]> TextFields(
        string path, IReadOnlyList<string> inputParameterNames, string description, string namespaceDescription)
    {
        var segments = path.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var name = segments.Length > 0 ? segments[^1] : "";
        return new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["namespace"] = segments.Length > 1 ? segments[..^1] : [],
            ["name"] = [name],
            ["description"] = [description],
            ["parameters"] = inputParameterNames.ToArray(),
            ["namespaceDescription"] = [namespaceDescription],
        };
    }

    private static Dictionary<string, string[]> BuildTexts(
        string path, string description, string? inputJsonSchema, string? namespaceDescription)
    {
        var names = new List<string>();
        try
        {
            if (!string.IsNullOrWhiteSpace(inputJsonSchema))
            {
                using var doc = JsonDocument.Parse(inputJsonSchema);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("properties", out var props) &&
                    props.ValueKind == JsonValueKind.Object)
                    foreach (var p in props.EnumerateObject()) names.Add(p.Name);
            }
        }
        catch (JsonException) { }
        return TextFields(path, names, description, namespaceDescription ?? "");
    }

    private static WordIndex BuildWordIndex(IReadOnlyList<Dictionary<string, string[]>> texts)
    {
        var cache = new Dictionary<string, string[]>(StringComparer.Ordinal);
        string[] Words(string[] parts) => parts.SelectMany(p =>
        {
            if (cache.TryGetValue(p, out var cached)) return cached;
            return cache[p] = CodeModeToolSchema.SearchWords(p).ToArray();
        }).ToArray();

        var fields = texts.Select(t => SearchFields.ToDictionary(f => f, f => Words(t[f]), StringComparer.Ordinal)).ToArray();
        var docs = texts.Count;
        var avgLen = SearchFields.ToDictionary(f => f,
            f => docs == 0 ? 1.0 : fields.Sum(entry => entry[f].Length) / (double)docs, StringComparer.Ordinal);

        var building = new Dictionary<string, (List<int> Positions, List<float> Weights)>(StringComparer.Ordinal);
        for (var position = 0; position < fields.Length; position++)
        {
            var entry = fields[position];
            var weights = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (var field in SearchFields)
            {
                var weight = FieldWeights[field] /
                    (1 - LengthNormalization + LengthNormalization * entry[field].Length / Math.Max(avgLen[field], 1e-9));
                foreach (var word in entry[field])
                    weights[word] = weights.GetValueOrDefault(word) + weight;
            }
            foreach (var (word, weight) in weights)
            {
                if (!building.TryGetValue(word, out var posting))
                    building[word] = posting = ([], []);
                posting.Positions.Add(position);
                posting.Weights.Add((float)weight);
            }
        }
        var postings = building.ToDictionary(kv => kv.Key,
            kv => (kv.Value.Positions.ToArray(), kv.Value.Weights.ToArray()), StringComparer.Ordinal);
        return new WordIndex
        {
            Postings = postings,
            Documents = docs,
            Words = postings.Keys.OrderBy(x => x, StringComparer.Ordinal).ToArray(),
        };
    }

    private static List<(string Word, double Factor)> PrefixMatches(WordIndex index, string term)
    {
        if (term.Length < PrefixMinLength) return [];
        var lo = 0;
        var hi = index.Words.Length;
        while (lo < hi)
        {
            var mid = (lo + hi) >> 1;
            if (string.CompareOrdinal(index.Words[mid], term) < 0) lo = mid + 1;
            else hi = mid;
        }
        var matches = new List<(string, double)>();
        for (var i = lo; i < index.Words.Length && index.Words[i].StartsWith(term, StringComparison.Ordinal); i++)
            if (index.Words[i] != term) matches.Add((index.Words[i], PrefixWeight));
        return matches;
    }

    private static List<Entry> Rank(Index index, string query, HashSet<int>? allowed)
    {
        var terms = CodeModeToolSchema.SearchWords(query)
            .Where(t => t.Length > 0).ToList();
        if (terms.Count == 0)
            return index.Entries
                .Where(e => allowed is null || allowed.Contains(e.Position))
                .OrderBy(e => e.Description.Path, StringComparer.Ordinal).ToList();

        var words = index.WordIndex;
        var scores = new Dictionary<int, double>();
        foreach (var term in terms)
        {
            var best = new Dictionary<int, double>();
            var candidates = new List<(string Word, double Factor)> { (term, 1.0) };
            candidates.AddRange(PrefixMatches(words, term));
            foreach (var (word, factor) in candidates)
            {
                if (!words.Postings.TryGetValue(word, out var posting)) continue;
                var df = posting.Positions.Length;
                var idf = Math.Log(1 + (words.Documents - df + 0.5) / (df + 0.5));
                for (var i = 0; i < df; i++)
                {
                    var pos = posting.Positions[i];
                    if (allowed is not null && !allowed.Contains(pos)) continue;
                    var weight = posting.Weights[i];
                    var score = factor * idf * weight * (K1 + 1) / (weight + K1);
                    if (score > best.GetValueOrDefault(pos)) best[pos] = score;
                }
            }
            foreach (var (pos, score) in best)
                scores[pos] = scores.GetValueOrDefault(pos) + score;
        }
        return scores
            .Select(kv => (Entry: index.Entries[kv.Key],
                Score: kv.Value * (1 + BrevityBoost / Math.Max(1, index.Entries[kv.Key].NameLength))))
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Entry.Description.Path, StringComparer.Ordinal)
            .Select(x => x.Entry)
            .ToList();
    }

    /// <summary>以工具规格构建一次性检索索引（BM25 词索引在此构建，供多次查询共享）。</summary>
    public static CodeModeToolIndex CreateIndex(IEnumerable<CodeModeToolSpec> tools)
    {
        var entries = tools
            .OrderBy(t => t.Path, StringComparer.Ordinal)
            .Select((t, position) =>
            {
                var texts = BuildTexts(t.Path, t.Description, t.InputJsonSchema, t.NamespaceDescription);
                return new Entry
                {
                    Description = new ToolDescription(t.Path, t.Description,
                        CodeModeCatalogBuilder.Signature(t)),
                    Position = position,
                    Text = texts,
                    NameLength = SplitWords(texts["name"][0]).Count,
                    InputParameterNames = texts["parameters"],
                };
            }).ToArray();
        var wordIndex = BuildWordIndex(entries.Select(e => e.Text).ToArray());
        return new CodeModeToolIndex(new Index
        {
            Entries = entries,
            WordIndex = wordIndex,
            ByPath = entries.ToDictionary(e => e.Description.Path, StringComparer.Ordinal),
            ByExpression = entries.ToDictionary(e => CodeModeCatalogBuilder.ToolExpression(e.Description.Path), StringComparer.Ordinal),
        });
    }

    /// <summary>search() 内置：精确路径优先、namespace 过滤、BM25 排序、分页与 next 游标。</summary>
    public static SearchOutput Search(
        CodeModeToolIndex toolIndex,
        string? query = null,
        string? ns = null,
        int offset = 0,
        int? limit = null)
    {
        var index = toolIndex.Core;
        if (offset < 0) offset = 0;
        var take = limit is > 0 ? limit.Value : DefaultSearchLimit;
        var q = query ?? "";
        var hasToolsPrefix = index.Entries.Any(e => e.Description.Path.StartsWith("tools.", StringComparison.Ordinal));
        if (!hasToolsPrefix)
        {
            if (ns == "tools") ns = null;
            else if (ns is not null && ns.StartsWith("tools.", StringComparison.Ordinal)) ns = ns["tools.".Length..];
        }
        bool InScope(Entry e) => ns is null || e.Description.Path == ns || e.Description.Path.StartsWith(ns + ".", StringComparison.Ordinal);
        var trimmed = q.Trim();
        var pathQuery = trimmed.StartsWith("tools.", StringComparison.Ordinal) ? trimmed["tools.".Length..] : trimmed;

        if (pathQuery.Length > 0)
        {
            var exact = new[] { index.ByPath.GetValueOrDefault(pathQuery), index.ByExpression.GetValueOrDefault(trimmed) }
                .Where(e => e is not null && InScope(e))
                .Cast<Entry>()
                .OrderBy(e => e.Position)
                .FirstOrDefault();
            if (exact is not null)
                return new SearchOutput([ToItem(exact)], 0, null);
        }

        HashSet<int>? allowed = ns is null ? null : index.Entries.Where(InScope).Select(e => e.Position).ToHashSet();
        var ranked = Rank(index, pathQuery, allowed);
        var slice = ranked.Skip(offset).Take(take).ToList();
        var remaining = Math.Max(0, ranked.Count - offset - slice.Count);
        return new SearchOutput(slice.Select(ToItem).ToList(), remaining, remaining > 0 ? offset + slice.Count : null);
    }

    private static SearchItem ToItem(Entry e) =>
        new(CodeModeCatalogBuilder.ToolExpression(e.Description.Path), e.Description.Description, e.Description.Signature);
}

/// <summary>一次构建的只读 BM25 工具检索索引，可跨多次 search() 调用共享。</summary>
public sealed class CodeModeToolIndex
{
    internal CodeModeToolRuntime.Index Core { get; }
    internal CodeModeToolIndex(CodeModeToolRuntime.Index core) => Core = core;
    public int Count => Core.Entries.Length;
}
