using System.Text.RegularExpressions;
using Acornima;

namespace OpenCodeNet.PluginBrowser;

/// <summary>A tool-level failure raised while normalizing browser inputs (upstream Tool.Error).</summary>
public sealed class BrowserToolException(string message, string? code = null) : Exception(message)
{
    public string? Code { get; } = code;
}

/// <summary>
/// Port of the pure normalization functions in packages/plugin-browser/src/tools.ts:
/// action normalization, wait plans, script wrapping and unmet wait messages.
/// </summary>
public static partial class BrowserTools
{
    public sealed record WaitPlanValue(
        string Kind,
        string Waited,
        int TimeoutMs,
        string? Url = null,
        string? ElementSelector = null,
        string? ElementRef = null,
        bool Gone = false,
        string? FrameID = null,
        IReadOnlyDictionary<string, object?>? DesktopAction = null);

    [GeneratedRegex(@"^(?:[\\/.~]|[a-zA-Z]:[\\/])")]
    private static partial Regex LocalPathPattern();

    [GeneratedRegex(@"^oc-preview:", RegexOptions.IgnoreCase)]
    private static partial Regex PreviewOriginPattern();

    [GeneratedRegex(@"^(?:file|workspace):", RegexOptions.IgnoreCase)]
    private static partial Regex WorkspaceAddressPattern();

    [GeneratedRegex(@"\b(?:return|await)\b")]
    private static partial Regex ReturnOrAwaitPattern();

    [GeneratedRegex(@";$")]
    private static partial Regex TrailingSemicolonPattern();

    private static string? Str(IReadOnlyDictionary<string, object?> input, string key) =>
        input.TryGetValue(key, out var value) ? value as string : null;

    private static bool Has(IReadOnlyDictionary<string, object?> input, string key) =>
        input.TryGetValue(key, out var value) && value is not null;

    private static Dictionary<string, object?> CopyWithout(IReadOnlyDictionary<string, object?> input, params string[] keys)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var kv in input)
            if (!keys.Contains(kv.Key, StringComparer.Ordinal)) result[kv.Key] = kv.Value;
        return result;
    }

    /// <summary>Resolve a value and its alias, rejecting conflicting or missing definitions.</summary>
    public static string Parameter(string? value, string? alternate, string name, string alias)
    {
        if (value is not null && alternate is not null && value != alternate)
            throw new BrowserToolException($"Conflicting {name} and {alias}. Pass only {name}.");
        var result = value ?? alternate;
        if (result is null) throw new BrowserToolException($"Missing {name}. Pass {name} or its alias {alias}.");
        return result;
    }

    public static Dictionary<string, object?> NormalizeAction(IReadOnlyDictionary<string, object?> action)
    {
        var type = Str(action, "type") ?? "";
        switch (type)
        {
            case "find":
            {
                var rest = CopyWithout(action, "query");
                rest["text"] = Parameter(Str(rest, "text"), Str(action, "query"), "text", "query");
                return rest;
            }
            case "fill":
            {
                var rest = CopyWithout(action, "value");
                rest["text"] = Parameter(Str(rest, "text"), Str(action, "value"), "text", "value");
                return rest;
            }
            case "files.get":
            {
                var rest = CopyWithout(action, "id");
                rest["fileID"] = Parameter(Str(rest, "fileID"), Str(action, "id"), "fileID", "id");
                return rest;
            }
            case "network.get":
            {
                var rest = CopyWithout(action, "requestID");
                rest["id"] = Parameter(Str(rest, "id"), Str(action, "requestID"), "id", "requestID");
                return rest;
            }
            case "evaluate":
                return EvaluateAction(action);
            case "navigate":
            case "tabs.open":
                return NormalizeNavigation(action, type);
            default:
                return new Dictionary<string, object?>(action, StringComparer.Ordinal);
        }
    }

    private static Dictionary<string, object?> EvaluateAction(IReadOnlyDictionary<string, object?> input)
    {
        var script = Str(input, "script") ?? Str(input, "expression") ?? Str(input, "code");
        var expression = Str(input, "expression");
        var code = Str(input, "code");
        if ((expression is not null && expression != script) || (code is not null && code != script))
            throw new BrowserToolException("Conflicting script, expression or code. Pass one script to evaluate.");
        if (script is null)
            throw new BrowserToolException(
                "browser.evaluate needs the JavaScript to run in script, for example browser.evaluate({ tabID, script: \"document.title\" }).");
        var result = CopyWithout(input, "expression", "code");
        result["script"] = !Has(input, "ref") ? AsyncBody(script) : script;
        return result;
    }

    private static Dictionary<string, object?> NormalizeNavigation(IReadOnlyDictionary<string, object?> action, string type)
    {
        var call = $"browser.{type}";
        var rest = CopyWithout(action, "path");
        var path = Str(action, "path");
        var url = Str(rest, "url");
        var byPath = type == "navigate" ? "browser.navigate({ tabID, path })" : "browser.tabs.open({ path })";
        if (url is not null && path is not null)
            throw new BrowserToolException($"{call} takes url or path, not both. Pass url for a web address, or path for a workspace file.");
        if (type == "tabs.open" && url is null && path is null) return rest;
        if (type == "navigate" && url is null && path is null)
            throw new BrowserToolException(
                "browser.navigate needs url or path, for example browser.navigate({ tabID, url: \"https://example.com\" }) or browser.navigate({ tabID, path: \"report.html\" }).");
        var value = (url ?? path)?.Trim() ?? "";
        if (value.Length == 0 && path is null) value = "about:blank";
        if (PreviewOriginPattern().IsMatch(value))
            throw new BrowserToolException(
                $"This is an internal address of a workspace file, which no call can open. Pass the file's own path to {byPath}, or click a link in the page.",
                BrowserFailureCode.PreviewUnavailable);
        if (path is not null || WorkspaceAddressPattern().IsMatch(value))
        {
            if (value.Length == 0 || (BrowserFiles.Address(value) && !WorkspaceAddressPattern().IsMatch(value)))
                throw new BrowserToolException(
                    $"{call} needs path to name a workspace file, for example \"report.html\". Pass a web address as url.",
                    "invalid_path");
            if (type == "navigate")
            {
                var nav = new Dictionary<string, object?>(rest, StringComparer.Ordinal);
                nav.Remove("url");
                nav["type"] = "navigate.path";
                nav["path"] = value;
                return nav;
            }
            var preview = new Dictionary<string, object?>(rest, StringComparer.Ordinal);
            preview.Remove("url");
            preview["type"] = "preview";
            preview["path"] = value;
            return preview;
        }
        if (LocalPathPattern().IsMatch(value))
            throw new BrowserToolException($"{JsonQuote(value)} is a local file, not a web address. Pass it as path: {byPath}.");
        if (BrowserRpc.ExtensionOrigin(value))
            throw new BrowserToolException(BrowserRpc.ExtensionPageRefusal(value));
        var candidate = value == "about:blank" || SchemeWithSlashesPattern().IsMatch(value)
            ? value
            : $"{(BrowserRpc.LoopbackAddress(value) ? "http" : "https")}://{value}";
        var parsed = Uri.TryCreate(candidate, UriKind.Absolute, out var uri) ? uri : null;
        if (parsed is null ||
            (parsed.AbsoluteUri != "about:blank" &&
             !string.Equals(parsed.Scheme, "http", StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(parsed.Scheme, "https", StringComparison.OrdinalIgnoreCase)) ||
            !string.IsNullOrEmpty(parsed.UserInfo))
            throw new BrowserToolException(
                $"{JsonQuote(value)} is not a browser URL. Use an http:// or https:// address, or about:blank, without a user name or password. The connected server must be able to reach it; localhost is that server.");
        var normalized = new Dictionary<string, object?>(rest, StringComparer.Ordinal);
        var href = parsed.AbsoluteUri;
        if (href.Length > 2048)
            throw new BrowserToolException("The URL is longer than 2048 characters once encoded. Open a shorter address.");
        normalized["url"] = href;
        return normalized;
    }

    [GeneratedRegex(@"^[a-z][a-z\d+.-]*://", RegexOptions.IgnoreCase)]
    private static partial Regex SchemeWithSlashesPattern();

    private static string JsonQuote(string value) => System.Text.Json.JsonSerializer.Serialize(value);

    /// <summary>What a wait call asks for; Playwright-style keys are read from whichever one is present.</summary>
    public static WaitPlanValue WaitPlan(IReadOnlyDictionary<string, object?> input)
    {
        var timeoutRaw = Num(input, "timeoutMs") ?? Num(input, "timeout") ?? 10_000;
        var timeoutMs = Math.Min(BrowserRpc.MaxWaitMs, (int)Math.Round(timeoutRaw));
        var delayMs = Num(input, "delayMs");
        var ms = Num(input, "ms");
        var time = Num(input, "time");
        double? pause = delayMs ?? ms ?? (time is null ? null : time <= 60 ? time * 1_000 : time);

        var given = new List<string>();
        foreach (var (key, present) in new (string, bool)[]
        {
            ("text", Has(input, "text")),
            ("textGone", Has(input, "textGone")),
            ("selector", Has(input, "selector")),
            ("ref", Has(input, "ref")),
            ("url", Has(input, "url")),
            ("delayMs", pause is not null),
        })
            if (present) given.Add(key);
        if (given.Count > 1)
            throw new BrowserToolException(
                $"browser.wait takes one condition, but got {string.Join(" and ", given)}. Wait for each in its own call, for example browser.wait({{ tabID, text: \"Saved\" }}).");

        var state = Str(input, "state");
        var gone = state is "hidden" or "detached";
        var condition = Str(input, "condition") ??
            (Has(input, "text") ? (gone ? "textGone" : "text")
            : Has(input, "textGone") ? "textGone"
            : Has(input, "selector") || Has(input, "ref") ? (gone ? "elementGone" : "element")
            : Has(input, "url") ? "url"
            : pause is not null || (state is null && (Has(input, "timeoutMs") || Has(input, "timeout"))) ? "delay"
            : "load");
        var frame = Str(input, "frameID");

        if (condition == "delay")
        {
            var duration = pause ?? Num(input, "timeoutMs") ?? Num(input, "timeout");
            if (duration is null)
                throw new BrowserToolException("browser.wait needs a duration to pause, for example browser.wait({ tabID, delayMs: 500 }).");
            return new WaitPlanValue("delay", "delay", Math.Min(BrowserRpc.MaxWaitMs, (int)Math.Round(duration.Value)));
        }
        if (condition == "url")
        {
            var url = Str(input, "url");
            if (url is null)
                throw new BrowserToolException("browser.wait needs url, for example browser.wait({ tabID, url: \"/dashboard\" }).");
            return new WaitPlanValue("url", "url", timeoutMs, Url: url);
        }
        if (condition is "element" or "elementGone")
        {
            var selector = Str(input, "selector");
            var elementRef = Str(input, "ref");
            if (selector is null && elementRef is null)
                throw new BrowserToolException("browser.wait needs selector or ref, for example browser.wait({ tabID, selector: \"#save\" }).");
            return new WaitPlanValue("element", condition, timeoutMs, ElementSelector: selector, ElementRef: elementRef,
                Gone: condition == "elementGone", FrameID: frame);
        }
        var text = Str(input, "text") ?? Str(input, "textGone");
        if (condition != "load" && text is null)
            throw new BrowserToolException(
                $"browser.wait needs the text to look for, for example browser.wait({{{tabIDExample(condition == "textGone" ? "textGone" : "text")}}}).");
        var desktopAction = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["type"] = "wait",
            ["tabID"] = Str(input, "tabID"),
            ["condition"] = condition,
            ["timeoutMs"] = Math.Max(1, timeoutMs),
        };
        if (frame is not null) desktopAction["frameID"] = frame;
        if (condition != "load") desktopAction["text"] = text;
        return new WaitPlanValue("desktop", condition, timeoutMs, FrameID: frame, DesktopAction: desktopAction);
    }

    private static string tabIDExample(string key) => $"tabID, {key}: \"Saved\"";

    private static double? Num(IReadOnlyDictionary<string, object?> input, string key)
    {
        if (!input.TryGetValue(key, out var value) || value is null) return null;
        return value switch
        {
            double d => d,
            float f => f,
            int i => i,
            long l => l,
            decimal m => (double)m,
            _ => null,
        };
    }

    public static string Unmet(IReadOnlyDictionary<string, object?> action)
    {
        var timeout = Num(action, "timeoutMs") ?? 10_000;
        var after = $"{timeout} ms";
        var condition = Str(action, "condition");
        if (condition == "load") return $"The page was still loading after {after}.";
        if (condition == "text") return $"Text \"{Str(action, "text")}\" did not appear within {after}.";
        return $"Text \"{Str(action, "text")}\" was still on the page after {after}.";
    }

    /// <summary>
    /// The page runs a script as a classic script where top-level return/await is a SyntaxError.
    /// Wrap only scripts that fail to compile that way, as an expression or an async body.
    /// </summary>
    public static string AsyncBody(string script)
    {
        if (!ReturnOrAwaitPattern().IsMatch(script) || Compiles(script)) return script;
        var expression = $"(async () => (\n{TrailingSemicolonPattern().Replace(script.Trim(), "")}\n))()";
        if (expression.Length <= BrowserRpc.MaxText && Compiles(expression)) return expression;
        var body = $"(async () => {{\n{script}\n}})()";
        return body.Length <= BrowserRpc.MaxText && Compiles(body) ? body : script;
    }

    private static readonly Parser ClassicScriptParser = new(new ParserOptions
    {
        AllowAwaitOutsideFunction = false,
        AllowReturnOutsideFunction = false,
    });

    public static bool Compiles(string source)
    {
        try
        {
            ClassicScriptParser.ParseScript(source);
            return true;
        }
        catch (ParseErrorException)
        {
            return false;
        }
    }
}
