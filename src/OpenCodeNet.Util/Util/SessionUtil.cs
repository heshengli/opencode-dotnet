using System.Globalization;
using System.Text.RegularExpressions;

namespace OpenCodeNet.Util;

/// <summary>
/// Session mention parsing, fallback titles, turn metrics and Go model gating
/// (upstream session-mention.ts, session-title-fallback.ts, session-turn.ts, go-models.ts).
/// </summary>
public static partial class SessionUtil
{
    private static readonly Regex MentionPattern = new(
        @"(?<![\w/:@-])(?:@session:)?(ses_[A-Za-z0-9]{26})(?![\w/-])", RegexOptions.Compiled);

    private static readonly Regex FallbackTitlePattern = new(
        @"^(New session|Child session) - \d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z$",
        RegexOptions.Compiled);

    public static List<SessionMentionMatch> SessionMentions(string text) =>
        MentionPattern.Matches(text).Select(m => new SessionMentionMatch(
            m.Groups[1].Value, m.Value, m.Index, m.Index + m.Length)).ToList();

    public static string? ParseSessionMention(string text)
    {
        var matches = SessionMentions(text);
        return matches.Count == 1 && matches[0].Text == text ? matches[0].Id : null;
    }

    /// <summary>Parses a direct session ID query (raw `ses_...` or `@session:ses_...`).</summary>
    public static string? ParseSessionId(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0) return null;
        var mention = ParseSessionMention(trimmed);
        if (mention is not null) return mention;
        if (trimmed.Length > 20 && trimmed.StartsWith("ses_", StringComparison.Ordinal) &&
            !Regex.IsMatch(trimmed, @"\s")) return trimmed;
        return null;
    }

    public static string SerializeSessionMention(string id) => $"@session:{id}";

    private static string Fallback(string? parentId, long created) =>
        $"{(parentId is not null ? "Child" : "New")} session - " +
        DateTimeOffset.FromUnixTimeMilliseconds(created).ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'",
            CultureInfo.InvariantCulture);

    public static string WithTimestampedFallback(string? title, string? parentId, long created) =>
        title ?? Fallback(parentId, created);

    public static string DisplayLabel(string? title, string? parentId)
    {
        if (title is null) return parentId is not null ? "Child session" : "New session";
        var match = FallbackTitlePattern.Match(title);
        return match.Success ? match.Groups[1].Value : title;
    }

    public static bool IsFallbackTitle(string? title) => title is null || FallbackTitlePattern.IsMatch(title);

    public static bool IsExactRootFallback(string? title, long created) =>
        title is null || title == Fallback(null, created);

    // ---- Turn metrics (session-turn.ts) ----

    private const int MaxDecodeTokensPerSecond = 3000;
    private const int MinReasoningCharactersPerToken = 1;

    public sealed record TurnMessage(
        string Id,
        string Type,
        long Created,
        long? FirstToken = null,
        long? Streamed = null,
        long? Completed = null,
        int? InputTokens = null,
        int OutputTokens = 0,
        int ReasoningTokens = 0,
        int? CacheRead = null,
        int? CacheWrite = null,
        IReadOnlyList<(string Type, string? Text)>? Content = null);

    public sealed record TurnOptions(int? Index = null, bool? Legacy = null);

    /// <summary>Milliseconds from the prompt that started the turn until the message completed, or 0 while running.</summary>
    public static long Duration(IReadOnlyList<TurnMessage> messages, TurnMessage message, TurnOptions? options = null)
    {
        if (message.Completed is null) return 0;
        var index = options?.Index ?? FindIndex(messages, message.Id);
        var legacy = options?.Legacy ?? Legacy(messages);
        var inputIndex = InputIndex(messages, index == -1 ? messages.Count : index, legacy);
        var input = inputIndex >= 0 ? messages[inputIndex] : null;
        return Math.Max(0, message.Completed.Value - (input?.Created ?? message.Created));
    }

    /// <summary>Output and reasoning tokens per second while the provider streamed them.</summary>
    public static double? TokensPerSecond(IReadOnlyList<TurnMessage> messages, TurnMessage message,
        TurnOptions? options = null)
    {
        var steps = TurnSteps(messages, message, options);
        var durations = new List<long>();
        foreach (var step in steps)
        {
            if (step.Streamed is null) continue;
            var request = Math.Max(0, step.Streamed.Value - step.Created);
            if (step.FirstToken is null || HiddenReasoning(step))
            {
                durations.Add(request);
                continue;
            }
            var decode = Math.Max(0, step.Streamed.Value - step.FirstToken.Value);
            durations.Add(StepTokens(step) > (decode / 1000.0) * MaxDecodeTokensPerSecond ? request : decode);
        }
        if (steps.Count == 0 || durations.Count != steps.Count) return null;
        var output = steps.Sum(StepTokens);
        var total = durations.Sum();
        if (output <= 0 || total <= 0) return null;
        return output / (total / 1000.0);
    }

    /// <summary>Prompt cache hit percentage with one decimal between 99% and 100%.</summary>
    public static double? CacheHitPercent(int? input, int? cacheRead, int? cacheWrite)
    {
        if (cacheRead is null || cacheWrite is null) return null;
        var read = Math.Max(0, cacheRead.Value);
        var write = Math.Max(0, cacheWrite.Value);
        var inp = Math.Max(0, input ?? 0);
        var prompt = inp + read + write;
        if (prompt <= 0) return null;
        var raw = read / (double)prompt * 100;
        if (raw >= 99 && raw < 100) return Math.Floor(raw * 10) / 10;
        return Math.Round(raw);
    }

    public static bool Legacy(IReadOnlyList<TurnMessage> messages) => !messages.Any(m => m.Type == "idle");

    private static int FindIndex(IReadOnlyList<TurnMessage> messages, string id)
    {
        for (var i = 0; i < messages.Count; i++)
            if (messages[i].Id == id) return i;
        return -1;
    }

    private static bool HiddenReasoning(TurnMessage step)
    {
        var reasoning = step.ReasoningTokens;
        if (reasoning <= 0 || step.Content is null) return false;
        var streamed = step.Content.Where(c => c.Type == "reasoning").Sum(c => c.Text?.Length ?? 0);
        return streamed < reasoning * MinReasoningCharactersPerToken;
    }

    private static int StepTokens(TurnMessage step) => step.OutputTokens + step.ReasoningTokens;

    private static List<TurnMessage> TurnSteps(IReadOnlyList<TurnMessage> messages, TurnMessage message,
        TurnOptions? options)
    {
        var index = options?.Index ?? FindIndex(messages, message.Id);
        var end = index == -1 ? messages.Count : index + 1;
        var start = InputIndex(messages, end, options?.Legacy ?? Legacy(messages));
        return messages.Skip(start + 1).Take(end - start - 1).Where(m => m.Type == "assistant").ToList();
    }

    private static int InputIndex(IReadOnlyList<TurnMessage> messages, int end, bool legacy)
    {
        var input = -1;
        for (var i = end - 1; i >= 0; i--)
        {
            var message = messages[i];
            if (message.Type == "idle") return input;
            if (message.Type is not ("user" or "synthetic")) continue;
            if (legacy) return i;
            input = i;
        }
        return input;
    }

    private static readonly HashSet<string> GlobalRegionModels =
        new(StringComparer.Ordinal) { "deepseek-v4-pro", "deepseek-v4-flash", "deepseek-flash" };

    /// <summary>
    /// First Go model a workspace with default privacy regions can use, or null when none qualifies
    /// (upstream go-models.ts firstAllowedGoModel).
    /// </summary>
    public static T? FirstAllowedGoModel<T>(IEnumerable<T> models, Func<T, (string ProviderId, string ModelId, string? Status)> refSelector)
    {
        foreach (var model in models)
        {
            var value = refSelector(model);
            if (value.ProviderId == "opencode-go" && value.Status != "deprecated" &&
                !GlobalRegionModels.Contains(value.ModelId))
                return model;
        }
        return default;
    }
}

public sealed record SessionMentionMatch(string Id, string Text, int Start, int End);
