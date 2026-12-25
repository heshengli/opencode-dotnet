namespace OpenCodeNet.PluginBrowser;

/// <summary>
/// Port of packages/plugin-browser/src/tunnel-machine.ts: the server end of one desktop attachment's
/// TCP tunnels. A tunnel leaves the pool when the desktop closes it or once both directions finish.
/// </summary>
public static class BrowserTunnelMachine
{
    public const int MaxTunnels = 64;

    public abstract record Entry;
    public sealed record ConnectingEntry : Entry;
    public sealed record OpenEntry(
        bool Reading,
        bool Writing,
        bool ReadEnded,
        bool WriteEnded,
        Exception? Error) : Entry;

    public abstract record State;
    public sealed record ActiveState(IReadOnlyDictionary<string, Entry> Entries) : State;
    public sealed record DisposedState : State;

    public sealed record TunnelEvent(
        string Type,
        string? Id = null,
        string? Outcome = null,
        bool SocketClosed = false,
        bool End = false,
        Exception? Error = null);

    public sealed record SocketEffect(string Type, string Id);

    public sealed record TransitionResult(State State, IReadOnlyList<SocketEffect> Effects);

    public static State Initial() => new ActiveState(new Dictionary<string, Entry>(StringComparer.Ordinal));

    private static readonly State Disposed = new DisposedState();

    public static TransitionResult Transition(State state, TunnelEvent @event)
    {
        if (state is DisposedState)
        {
            if (@event.Type is "open.connected" or "open.failed" && @event.Id is not null)
                return Destroy(state, @event.Id);
            return Unchanged(state);
        }

        if (@event.Type == "disposed")
        {
            var active = (ActiveState)state;
            return new TransitionResult(Disposed,
                active.Entries.Keys.Select(id => new SocketEffect("destroy-socket", id)).ToArray());
        }

        var id2 = @event.Id!;
        var activeState = (ActiveState)state;
        activeState.Entries.TryGetValue(id2, out var entry);

        switch (@event.Type)
        {
            case "open.started":
                if (entry is not null || activeState.Entries.Count >= MaxTunnels) return Unchanged(state);
                return new TransitionResult(Put(activeState, id2, new ConnectingEntry()), []);
            case "open.connected":
                if (entry is null) return Destroy(state, id2);
                if (entry is not ConnectingEntry) return Unchanged(state);
                return new TransitionResult(Put(activeState, id2,
                    new OpenEntry(false, false, false, false, null)), []);
            case "open.failed":
            case "tunnel.closed":
                return entry is not null ? Evict(activeState, id2) : Unchanged(state);
        }

        if (entry is not OpenEntry open) return Unchanged(state);

        switch (@event.Type)
        {
            case "socket.errored":
                if (open.Error is not null) return Unchanged(state);
                return new TransitionResult(Put(activeState, id2, open with { Error = @event.Error }), []);
            case "socket.closed":
                if (open.Reading || open.Writing || !open.ReadEnded) return Unchanged(state);
                return Evict(activeState, id2);
            case "read.started":
                if (open.Reading) return Unchanged(state);
                return new TransitionResult(Put(activeState, id2, open with { Reading = true }), []);
            case "read.settled":
            {
                if (!open.Reading) return Unchanged(state);
                var readEnded = open.ReadEnded || @event.Outcome == "eof";
                if (@event.Outcome == "error" || (readEnded && (open.WriteEnded || @event.SocketClosed)))
                    return Evict(activeState, id2);
                return new TransitionResult(Put(activeState, id2, open with { Reading = false, ReadEnded = readEnded }), []);
            }
            case "write.started":
                if (open.Writing || open.WriteEnded || open.Error is not null) return Unchanged(state);
                return new TransitionResult(Put(activeState, id2, open with { Writing = true }), []);
            case "write.settled":
            {
                if (!open.Writing) return Unchanged(state);
                var writeEnded = open.WriteEnded || (@event.Outcome == "ok" && @event.End);
                if (@event.Outcome == "interrupted" || (open.ReadEnded && (writeEnded || @event.SocketClosed)))
                    return Evict(activeState, id2);
                return new TransitionResult(Put(activeState, id2, open with { Writing = false, WriteEnded = writeEnded }), []);
            }
            default:
                return Unchanged(state);
        }
    }

    public static string? OpenError(State state)
    {
        if (state is DisposedState) return "Browser attachment is closed.";
        if (((ActiveState)state).Entries.Count >= MaxTunnels)
            return $"Browser attachment has reached its {MaxTunnels}-connection limit.";
        return null;
    }

    public static bool IsOpen(State state, string id) =>
        state is ActiveState active && active.Entries.TryGetValue(id, out var entry) && entry is OpenEntry;

    public static string? ReadError(State state, string id)
    {
        var entry = state is ActiveState active && active.Entries.TryGetValue(id, out var e) ? e : null;
        if (entry is not OpenEntry open) return "Browser tunnel is closed or unknown.";
        if (open.Reading) return "Only one read may be pending per browser tunnel.";
        return null;
    }

    public static string? WriteError(State state, string id)
    {
        var entry = state is ActiveState active && active.Entries.TryGetValue(id, out var e) ? e : null;
        if (entry is not OpenEntry open || open.WriteEnded) return "Browser tunnel is not writable.";
        if (open.Error is not null) return open.Error.Message;
        if (open.Writing) return "Only one write may be pending per browser tunnel.";
        return null;
    }

    public static Exception? SocketError(State state, string id)
    {
        var entry = state is ActiveState active && active.Entries.TryGetValue(id, out var e) ? e : null;
        return entry is OpenEntry open ? open.Error : null;
    }

    private static State Put(ActiveState state, string id, Entry entry)
    {
        var copy = new Dictionary<string, Entry>(state.Entries, StringComparer.Ordinal) { [id] = entry };
        return new ActiveState(copy);
    }

    private static TransitionResult Evict(ActiveState state, string id)
    {
        var copy = new Dictionary<string, Entry>(state.Entries, StringComparer.Ordinal);
        copy.Remove(id);
        return new TransitionResult(new ActiveState(copy), [new SocketEffect("destroy-socket", id)]);
    }

    private static TransitionResult Destroy(State state, string id) =>
        new(state, [new SocketEffect("destroy-socket", id)]);

    private static TransitionResult Unchanged(State state) => new(state, []);
}
