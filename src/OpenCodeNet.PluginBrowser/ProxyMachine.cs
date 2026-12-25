namespace OpenCodeNet.PluginBrowser;

/// <summary>
/// Port of packages/plugin-browser/src/proxy-machine.ts: the desktop proxy's listener and the
/// read side of each tunnel socket it hands to Chromium.
/// </summary>
public static class BrowserProxyMachine
{
    public sealed record State(string Status);
    public sealed record Event(string Type);
    public sealed record TransitionResult(State State, IReadOnlyList<string> Effects);

    public static readonly State OpenState = new("open");
    public static readonly State ClosedState = new("closed");

    public static State Initial() => OpenState;

    public static TransitionResult Transition(State state, Event @event)
    {
        if (state.Status == "closed") return new TransitionResult(state, Array.Empty<string>());
        return @event.Type switch
        {
            "close" => new TransitionResult(ClosedState, ["shutdown"]),
            _ => new TransitionResult(state, Array.Empty<string>()),
        };
    }

    public static bool Admits(State state) => state.Status == "open";

    public static string TransitionRead(string state, string @event)
    {
        if (state == "destroyed") return state;
        if (@event == "destroyed") return "destroyed";
        if (@event == "pull") return state == "idle" ? "reading" : state;
        if (state != "reading") return state;
        return @event == "eof" ? "ended" : "idle";
    }
}
