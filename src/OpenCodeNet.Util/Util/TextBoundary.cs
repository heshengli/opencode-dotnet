using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OpenCodeNet.Util;

/// <summary>
/// Surrogate-aware UTF-16 clipping and display helpers (upstream text-boundary.ts, execute-output.ts,
/// activity-calendar.ts).
/// </summary>
public static partial class TextBoundary
{
    /// <summary>First `limit` UTF-16 code units, without a high surrogate whose pair the limit cut off.</summary>
    public static string Head(string text, int limit)
    {
        if (text.Length <= limit) return text;
        if (limit <= 0) return "";
        var code = text[limit - 1];
        return char.IsHighSurrogate(code) ? text[..(limit - 1)] : text[..limit];
    }

    /// <summary>Last `limit` UTF-16 code units, without a low surrogate whose pair the limit cut off.</summary>
    public static string Tail(string text, int limit)
    {
        if (text.Length <= limit) return text;
        if (limit <= 0) return "";
        var start = text.Length - limit;
        var code = text[start];
        return char.IsLowSurrogate(code) ? text[(start + 1)..] : text[start..];
    }

    /// <summary>
    /// Formats Code Mode `execute` output: splits trailing "Warnings:"/"Logs:" sections and pretty-prints a
    /// leading JSON object/array.
    /// </summary>
    public static ExecuteOutputResult FormatExecuteOutput(string output)
    {
        var match = ExecuteSections().Match(output);
        var result = match.Success ? output[..match.Index] : output;
        var rest = match.Success ? output[match.Index..].Trim() : null;
        var json = IndentedJson(result);
        var body = json ?? result;
        return new ExecuteOutputResult(json, rest, rest is null ? body : $"{body}\n\n{rest}");
    }

    private static string? IndentedJson(string text)
    {
        var trimmed = text.TrimStart();
        if (!trimmed.StartsWith('{') && !trimmed.StartsWith('[')) return null;
        try
        {
            using var document = JsonDocument.Parse(trimmed);
            return JsonSerializer.Serialize(document.RootElement, new JsonSerializerOptions { WriteIndented = true });
        }
        catch (JsonException)
        {
            return null;
        }
    }

    [GeneratedRegex(@"\n\n(Warnings|Logs):\n")]
    private static partial Regex ExecuteSections();

    /// <summary>
    /// Builds a GitHub-style activity calendar of at most 53 Monday-aligned weeks (upstream activity-calendar.ts).
    /// </summary>
    public static ActivityCalendarResult ActivityCalendar(
        IReadOnlyDictionary<string, int> activity,
        long from,
        long to,
        int maxWeeks)
    {
        static long Ordinal(long time)
        {
            var dt = DateTimeOffset.FromUnixTimeMilliseconds(time).ToLocalTime().DateTime;
            return new DateTime(dt.Year, dt.Month, dt.Day).Ticks / TimeSpan.TicksPerDay;
        }

        var fromDay = Ordinal(from);
        var toDay = Ordinal(to - 1);
        var monday = fromDay - (((int)(new DateTime(fromDay * TimeSpan.TicksPerDay).DayOfWeek) + 6) % 7);
        var total = to <= from ? 0 : (int)Math.Floor((toDay - monday) / 7.0) + 1;
        var count = Math.Min(total, Math.Min(53, Math.Max(1, maxWeeks)));
        var start = monday + Math.Max(0, total - count) * 7;

        var levels = activity.Values.Where(v => v > 0).Distinct().OrderBy(v => v).ToArray();
        var weeks = new List<ActivityWeek>();
        for (var week = 0; week < count; week++)
        {
            var days = new List<ActivityDay>();
            for (var day = 0; day < 7; day++)
            {
                var date = start + week * 7 + day;
                var key = new DateTime(date * TimeSpan.TicksPerDay).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                var steps = activity.TryGetValue(key, out var value) ? value : 0;
                var level = date < fromDay || date > toDay
                    ? -1
                    : steps == 0
                        ? 0
                        : Math.Max(1, (int)Math.Ceiling((Array.IndexOf(levels, steps) + 1) / (double)levels.Length * 4));
                days.Add(new ActivityDay(key, steps, level));
            }
            weeks.Add(new ActivityWeek(days));
        }

        var months = new List<(int Week, string Label)>();
        for (var week = 0; week < count; week++)
        {
            var thursday = Math.Clamp(start + week * 7 + 3, fromDay, toDay);
            var label = new DateTime(thursday * TimeSpan.TicksPerDay).ToString("MMM", CultureInfo.GetCultureInfo("en-US"));
            if (months.Count == 0 || months[^1].Label != label) months.Add((week, label));
        }
        var monthSpans = months.Select((m, i) => new ActivityMonth(m.Week, m.Label,
            (i + 1 < months.Count ? months[i + 1].Week : count) - m.Week)).ToArray();

        return new ActivityCalendarResult(weeks, monthSpans, count < total);
    }
}

public sealed record ExecuteOutputResult(string? Json, string? Rest, string Text);
public sealed record ActivityDay(string Date, int Steps, int Level);
public sealed record ActivityWeek(IReadOnlyList<ActivityDay> Days);
public sealed record ActivityMonth(int Week, string Label, int Span);
public sealed record ActivityCalendarResult(
    IReadOnlyList<ActivityWeek> Weeks,
    IReadOnlyList<ActivityMonth> Months,
    bool Clipped);
