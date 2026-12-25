namespace OpenCodeNet.PluginBrowser;

/// <summary>
/// Port of packages/plugin-browser/src/machine.ts: the pure connection state machine that owns
/// session attachments, permission syncs, request settlement and disposal. No I/O is performed here.
/// </summary>
public static class BrowserConnectionMachine
{
    public sealed record BrowserTabState(string Id, string Url);
    public sealed record BrowserState(IReadOnlyList<BrowserTabState> Tabs, string? FocusedTabID = null);
    public sealed record BrowserCommand(string Action, object? Input = null);
    public sealed record BrowserToolFailure(string Message, string? Code = null);
    public sealed record RequestSettlement(bool Ok, object? Result = null, BrowserToolFailure? Error = null)
    {
        public static RequestSettlement Success(object? result) => new(true, result);
        public static RequestSettlement Fail(BrowserToolFailure error) => new(false, null, error);
    }
    public sealed record BrowserOutcome(bool Success, object? Result = null, string? Code = null, string Message = "");

    public sealed record PermissionSync(int Attempt, bool Allow);

    public abstract record SessionState;
    public sealed record AttachingSession(int Attempt, string ConnectionID, PermissionSync Sync) : SessionState
    {
        public string Status => "attaching";
    }
    public sealed record AttachedSession(
        int Attempt,
        string ConnectionID,
        BrowserState BrowserState,
        IReadOnlyDictionary<string, BrowserCommand> Pending) : SessionState
    {
        public string Status => "attached";
    }
    public sealed record RevokingSession(PermissionSync Sync, bool Deleted) : SessionState
    {
        public string Status => "revoking";
    }

    public sealed record ConnectionState(string Status, int NextAttempt, IReadOnlyDictionary<string, SessionState> Sessions)
    {
        public static ConnectionState Active(IReadOnlyDictionary<string, SessionState>? sessions = null, int nextAttempt = 1) =>
            new("active", nextAttempt, sessions ?? new Dictionary<string, SessionState>());
        public static ConnectionState Disposed(IReadOnlyDictionary<string, SessionState>? sessions = null, int nextAttempt = 1) =>
            new("disposed", nextAttempt, sessions ?? new Dictionary<string, SessionState>());
    }

    public abstract record ConnectionEvent(string SessionID = "");
    public sealed record AttachStarted(string SessionID, int Attempt, string ConnectionID) : ConnectionEvent(SessionID);
    public sealed record AttachClosed(string SessionID, int Attempt) : ConnectionEvent(SessionID);
    public sealed record PermissionsSynced(string SessionID, int Attempt) : ConnectionEvent(SessionID);
    public sealed record PermissionsFailed(string SessionID, int Attempt, object? Error) : ConnectionEvent(SessionID);
    public sealed record PermissionsTimedOut(string SessionID, int Attempt) : ConnectionEvent(SessionID);
    public sealed record StateUpdated(string SessionID, string ConnectionID, BrowserState BrowserState) : ConnectionEvent(SessionID);
    public sealed record RequestStarted(string SessionID, string ConnectionID, string RequestID, BrowserCommand Command) : ConnectionEvent(SessionID);
    public sealed record RequestDispatchFailed(string SessionID, string ConnectionID, string RequestID, object? Error) : ConnectionEvent(SessionID);
    public sealed record RequestSettled(string SessionID, string ConnectionID, string RequestID, BrowserOutcome Outcome) : ConnectionEvent(SessionID);
    public sealed record RequestTimedOut(string SessionID, string ConnectionID, string RequestID) : ConnectionEvent(SessionID);
    public sealed record RequestCancelled(string SessionID, string ConnectionID, string RequestID) : ConnectionEvent(SessionID);
    public sealed record SessionMoved(string SessionID) : ConnectionEvent(SessionID);
    public sealed record SessionDeleted(string SessionID) : ConnectionEvent(SessionID);
    public sealed record Disposed() : ConnectionEvent();

    public abstract record BrowserControl;
    public sealed record AttachedControl(string ConnectionID, int Version) : BrowserControl;
    public sealed record CancelControl(string ConnectionID, string RequestID) : BrowserControl;
    public sealed record CommandControl(string ConnectionID, string RequestID, BrowserCommand Command) : BrowserControl;

    public abstract record ConnectionEffect;
    public sealed record SyncPermissionsEffect(string SessionID, int Attempt, bool Allow) : ConnectionEffect;
    public sealed record CloseAttachmentEffect(int Attempt, string Outcome) : ConnectionEffect;
    public sealed record EmitControlEffect(BrowserControl Control) : ConnectionEffect;
    public sealed record DispatchCommandEffect(string SessionID, string ConnectionID, string RequestID) : ConnectionEffect;
    public sealed record SettleRequestEffect(string RequestID, RequestSettlement Settlement) : ConnectionEffect;
    public sealed record WarnEffect(string Message, object? Error) : ConnectionEffect;
    public sealed record NotifyDrainedEffect() : ConnectionEffect;

    public sealed record ConnectionTransition(ConnectionState State, IReadOnlyList<ConnectionEffect> Effects);

    private sealed record Step(SessionState? Entry, int NextAttempt, IReadOnlyList<ConnectionEffect> Effects);

    public static ConnectionState CreateConnectionState() => ConnectionState.Active();

    public static ConnectionTransition TransitionConnection(ConnectionState state, ConnectionEvent @event)
    {
        if (@event is Disposed) return Dispose(state);

        // A request whose attachment closed or was replaced after the tool picked it was never sent.
        if (@event is RequestStarted started &&
            !IsAttachedConnection(state, started.SessionID, started.ConnectionID))
            return new ConnectionTransition(state,
            [
                new SettleRequestEffect(started.RequestID, RequestSettlement.Fail(DisconnectedBeforeDispatch())),
            ]);

        state.Sessions.TryGetValue(@event.SessionID, out var entry);
        if (state.Status == "disposed")
        {
            if (entry is not RevokingSession revoking) return new ConnectionTransition(state, []);
            var step = TransitionRevoking(revoking, @event, state.NextAttempt);
            if (step is null) return new ConnectionTransition(state, []);
            var sessions = new Dictionary<string, SessionState>(state.Sessions);
            if (step.Entry is null) sessions.Remove(@event.SessionID);
            else sessions[@event.SessionID] = step.Entry;
            var effects = sessions.Count == 0
                ? [.. step.Effects, new NotifyDrainedEffect()]
                : step.Effects;
            return new ConnectionTransition(ConnectionState.Disposed(sessions, step.NextAttempt), effects);
        }

        var activeStep = TransitionSession(entry, @event, state.NextAttempt);
        if (activeStep is null) return new ConnectionTransition(state, []);
        var activeSessions = new Dictionary<string, SessionState>(state.Sessions);
        if (activeStep.Entry is null) activeSessions.Remove(@event.SessionID);
        else activeSessions[@event.SessionID] = activeStep.Entry;
        return new ConnectionTransition(ConnectionState.Active(activeSessions, activeStep.NextAttempt), activeStep.Effects);
    }

    private static Step? TransitionSession(SessionState? entry, ConnectionEvent @event, int nextAttempt)
    {
        if (@event is AttachStarted attach) return Attach(entry, attach, nextAttempt);
        if (entry is null) return null;
        return entry switch
        {
            RevokingSession revoking => TransitionRevoking(revoking, @event, nextAttempt),
            AttachingSession attaching => TransitionAttaching(attaching, @event, nextAttempt),
            AttachedSession attached => TransitionAttached(attached, @event, nextAttempt),
            _ => null,
        };
    }

    private static Step? Attach(SessionState? entry, AttachStarted @event, int nextAttempt)
    {
        if (@event.Attempt != nextAttempt) return null;
        var attaching = (PermissionSync sync) => (SessionState)new AttachingSession(@event.Attempt, @event.ConnectionID, sync);

        // A sync already in flight finishes first; the grant waits for it, so two writes never interleave.
        if (entry is AttachingSession a)
            return new Step(attaching(a.Sync), nextAttempt + 1,
                [new CloseAttachmentEffect(a.Attempt, "replaced")]);

        if (entry is RevokingSession r)
            return new Step(attaching(r.Sync), nextAttempt + 1, []);

        var sync = new PermissionSync(nextAttempt + 1, true);
        var effects = new List<ConnectionEffect>();
        if (entry is AttachedSession attached)
        {
            effects.AddRange(FailPending(attached));
            effects.Add(new CloseAttachmentEffect(attached.Attempt, "replaced"));
        }
        effects.Add(new SyncPermissionsEffect(@event.SessionID, sync.Attempt, sync.Allow));
        return new Step(attaching(sync), nextAttempt + 2, effects);
    }

    private static Step? TransitionAttaching(AttachingSession entry, ConnectionEvent @event, int nextAttempt)
    {
        if (@event is PermissionsSynced or PermissionsFailed or PermissionsTimedOut)
        {
            var attempt = @event switch
            {
                PermissionsSynced s => s.Attempt,
                PermissionsFailed f => f.Attempt,
                PermissionsTimedOut t => t.Attempt,
                _ => -1,
            };
            if (attempt != entry.Sync.Attempt) return null;
            var warning = SyncWarning(@event, entry.Sync);

            // The revoke that ran before this attachment settled; now grant.
            if (!entry.Sync.Allow)
            {
                var sync = new PermissionSync(nextAttempt, true);
                return new Step(entry with { Sync = sync }, nextAttempt + 1,
                    [.. warning, new SyncPermissionsEffect(@event.SessionID, sync.Attempt, sync.Allow)]);
            }

            if (@event is PermissionsSynced)
                return new Step(
                    new AttachedSession(entry.Attempt, entry.ConnectionID, new BrowserState([], null),
                        new Dictionary<string, BrowserCommand>()),
                    nextAttempt,
                    [new EmitControlEffect(new AttachedControl(entry.ConnectionID, 4))]);

            // A grant that timed out may still have written its rules; revoke them.
            var revoked = new PermissionSync(nextAttempt, false);
            return new Step(new RevokingSession(revoked, false), nextAttempt + 1,
            [
                .. warning,
                new CloseAttachmentEffect(entry.Attempt, "unavailable"),
                new SyncPermissionsEffect(@event.SessionID, revoked.Attempt, revoked.Allow),
            ]);
        }

        if ((@event is AttachClosed closed && closed.Attempt == entry.Attempt) ||
            @event is SessionMoved or SessionDeleted)
            return new Step(
                new RevokingSession(entry.Sync, @event is SessionDeleted),
                nextAttempt,
                [new CloseAttachmentEffect(entry.Attempt, "closed")]);

        return null;
    }

    private static Step? TransitionAttached(AttachedSession entry, ConnectionEvent @event, int nextAttempt)
    {
        if (@event is StateUpdated updated) return UpdateBrowserState(entry, updated, nextAttempt);

        if (@event is RequestStarted started)
        {
            if (entry.Pending.ContainsKey(started.RequestID)) return null;
            var pending = new Dictionary<string, BrowserCommand>(entry.Pending) { [started.RequestID] = started.Command };
            return new Step(entry with { Pending = pending }, nextAttempt,
                [new DispatchCommandEffect(started.SessionID, entry.ConnectionID, started.RequestID)]);
        }

        if (@event is RequestDispatchFailed or RequestSettled or RequestTimedOut or RequestCancelled)
        {
            var requestID = @event switch
            {
                RequestDispatchFailed f => f.RequestID,
                RequestSettled s => s.RequestID,
                RequestTimedOut t => t.RequestID,
                RequestCancelled c => c.RequestID,
                _ => "",
            };
            var connectionID = @event switch
            {
                RequestDispatchFailed f => f.ConnectionID,
                RequestSettled s => s.ConnectionID,
                RequestTimedOut t => t.ConnectionID,
                RequestCancelled c => c.ConnectionID,
                _ => "",
            };
            BrowserCommand? command = connectionID == entry.ConnectionID && entry.Pending.TryGetValue(requestID, out var found)
                ? found
                : null;
            if (command is null) return null;
            var pending = new Dictionary<string, BrowserCommand>(entry.Pending);
            pending.Remove(requestID);
            return new Step(entry with { Pending = pending }, nextAttempt, SettleRequest(entry, @event, command));
        }

        if (@event is SessionDeleted)
            return new Step(null, nextAttempt,
            [
                .. FailPending(entry),
                new CloseAttachmentEffect(entry.Attempt, "closed"),
            ]);

        if ((@event is AttachClosed closed && closed.Attempt == entry.Attempt) || @event is SessionMoved)
            return RevokeAttached(entry, @event.SessionID, nextAttempt);

        return null;
    }

    private static Step? TransitionRevoking(RevokingSession entry, ConnectionEvent @event, int nextAttempt)
    {
        if (@event is SessionDeleted)
            return entry.Deleted
                ? null
                : new Step(entry with { Deleted = true }, nextAttempt, []);

        if (@event is not (PermissionsSynced or PermissionsFailed or PermissionsTimedOut)) return null;
        var attempt = @event switch
        {
            PermissionsSynced s => s.Attempt,
            PermissionsFailed f => f.Attempt,
            PermissionsTimedOut t => t.Attempt,
            _ => -1,
        };
        if (attempt != entry.Sync.Attempt) return null;
        var warning = SyncWarning(@event, entry.Sync);

        // A grant settled after its attachment closed, or timed out and may still have written: revoke it.
        if (entry.Sync.Allow && !entry.Deleted)
        {
            var sync = new PermissionSync(nextAttempt, false);
            return new Step(new RevokingSession(sync, false), nextAttempt + 1,
                [.. warning, new SyncPermissionsEffect(@event.SessionID, sync.Attempt, sync.Allow)]);
        }
        return new Step(null, nextAttempt, warning);
    }

    private static ConnectionTransition Dispose(ConnectionState state)
    {
        if (state.Status == "disposed") return new ConnectionTransition(state, []);
        var effects = new List<ConnectionEffect>();
        var sessions = new Dictionary<string, SessionState>();
        var nextAttempt = state.NextAttempt;
        foreach (var (sessionID, entry) in state.Sessions)
        {
            if (entry is RevokingSession revoking)
            {
                sessions[sessionID] = revoking;
                continue;
            }
            if (entry is AttachingSession attaching)
            {
                sessions[sessionID] = new RevokingSession(attaching.Sync, false);
                effects.Add(new CloseAttachmentEffect(attaching.Attempt, "closed"));
                continue;
            }
            var attached = (AttachedSession)entry;
            var step = RevokeAttached(attached, sessionID, nextAttempt);
            if (step.Entry is not null) sessions[sessionID] = step.Entry;
            effects.AddRange(step.Effects);
            nextAttempt = step.NextAttempt;
        }
        if (sessions.Count == 0) effects.Add(new NotifyDrainedEffect());
        return new ConnectionTransition(ConnectionState.Disposed(sessions, nextAttempt), effects);
    }

    private static Step RevokeAttached(AttachedSession entry, string sessionID, int nextAttempt)
    {
        var sync = new PermissionSync(nextAttempt, false);
        return new Step(new RevokingSession(sync, false), nextAttempt + 1,
        [
            .. FailPending(entry),
            new CloseAttachmentEffect(entry.Attempt, "closed"),
            new SyncPermissionsEffect(sessionID, sync.Attempt, sync.Allow),
        ]);
    }

    private static Step? UpdateBrowserState(AttachedSession entry, StateUpdated @event, int nextAttempt)
    {
        if (entry.ConnectionID != @event.ConnectionID || ReferenceEquals(entry.BrowserState, @event.BrowserState))
            return null;
        return new Step(entry with { BrowserState = @event.BrowserState }, nextAttempt, []);
    }

    private static List<ConnectionEffect> SettleRequest(AttachedSession entry, ConnectionEvent @event, BrowserCommand command)
    {
        var cancel = new EmitControlEffect(new CancelControl(entry.ConnectionID, RequestId(@event)));
        if (@event is RequestCancelled) return [cancel];

        var settle = (RequestSettlement settlement) => (ConnectionEffect)new SettleRequestEffect(RequestId(@event), settlement);
        if (@event is RequestTimedOut) return [settle(RequestSettlement.Fail(TimedOut(command.Action))), cancel];
        if (@event is RequestDispatchFailed failed)
            return [settle(RequestSettlement.Fail(DispatchFailed(command.Action, failed.Error)))];
        var settled = (RequestSettled)@event;
        if (settled.Outcome.Success) return [settle(RequestSettlement.Success(settled.Outcome.Result))];
        return [settle(RequestSettlement.Fail(new BrowserToolFailure(
            $"[browser.{settled.Outcome.Code}] {settled.Outcome.Message}", settled.Outcome.Code)))];
    }

    private static string RequestId(ConnectionEvent @event) => @event switch
    {
        RequestDispatchFailed f => f.RequestID,
        RequestSettled s => s.RequestID,
        RequestTimedOut t => t.RequestID,
        RequestCancelled c => c.RequestID,
        _ => "",
    };

    private static List<ConnectionEffect> FailPending(AttachedSession entry) =>
        entry.Pending.Keys
            .Select(requestID => (ConnectionEffect)new SettleRequestEffect(requestID,
                RequestSettlement.Fail(DisconnectedAfterDispatch())))
            .ToList();

    private static List<ConnectionEffect> SyncWarning(ConnectionEvent @event, PermissionSync sync)
    {
        var action = sync.Allow ? "grant" : "revoke";
        if (@event is PermissionsFailed failed)
            return [new WarnEffect($"Browser permission {action} failed", failed.Error)];
        if (@event is PermissionsTimedOut)
            return [new WarnEffect($"Browser permission {action} timed out after {BrowserMachine.PermissionSyncTimeoutMs} ms", null)];
        return [];
    }

    public static bool IsConnectionDisposed(ConnectionState state) => state.Status == "disposed";
    public static bool HasSession(ConnectionState state, string sessionID) => state.Sessions.ContainsKey(sessionID);
    public static int SelectNextAttempt(ConnectionState state) => state.NextAttempt;

    public static int? SelectAttachment(ConnectionState state, string sessionID, string connectionID)
    {
        if (state.Status == "disposed") return null;
        if (!state.Sessions.TryGetValue(sessionID, out var entry)) return null;
        if (entry is RevokingSession) return null;
        return entry is AttachingSession a
            ? (a.ConnectionID == connectionID ? a.Attempt : null)
            : entry is AttachedSession attached && attached.ConnectionID == connectionID ? attached.Attempt : null;
    }

    public static bool IsAttachedConnection(ConnectionState state, string sessionID, string connectionID)
    {
        if (state.Status == "disposed") return false;
        return state.Sessions.TryGetValue(sessionID, out var entry) &&
               entry is AttachedSession attached && attached.ConnectionID == connectionID;
    }

    public static BrowserCommand? SelectPendingCommand(
        ConnectionState state, string sessionID, string connectionID, string requestID)
    {
        if (state.Status == "disposed") return null;
        if (!state.Sessions.TryGetValue(sessionID, out var entry)) return null;
        return entry is AttachedSession attached && attached.ConnectionID == connectionID &&
               attached.Pending.TryGetValue(requestID, out var command)
            ? command
            : null;
    }

    public sealed record ConnectionSelection(
        bool Ok,
        string? ConnectionID = null,
        IReadOnlyList<BrowserTabState>? Tabs = null,
        BrowserToolFailure? Error = null);
    public sealed record TargetSelection(
        bool Ok,
        string? ConnectionID = null,
        BrowserTabState? Tab = null,
        BrowserToolFailure? Error = null);

    public static ConnectionSelection SelectConnection(ConnectionState state, string sessionID)
    {
        var entry = state.Status == "active" && state.Sessions.TryGetValue(sessionID, out var found) ? found : null;
        if (entry is null or RevokingSession)
            return new ConnectionSelection(false, Error: new BrowserToolFailure(
                "No browser is attached to this session. It attaches when the session is open in the OpenCode desktop app. No action ran. Continue without the browser; retry only after it attaches."));
        if (entry is AttachingSession)
            return new ConnectionSelection(false, Error: new BrowserToolFailure(
                "The desktop browser is still connecting to this session. No action ran. Retry only after it attaches."));
        var attached = (AttachedSession)entry;
        return new ConnectionSelection(true, attached.ConnectionID, attached.BrowserState.Tabs);
    }

    public static TargetSelection SelectTarget(ConnectionState state, string sessionID, BrowserCommand action, string? tabID)
    {
        var connection = SelectConnection(state, sessionID);
        if (!connection.Ok)
            return new TargetSelection(false, Error: connection.Error);
        var tab = tabID is null ? null : connection.Tabs?.FirstOrDefault(t => t.Id == tabID);
        if (tabID is not null && tab is null)
            return new TargetSelection(false, Error: TabUnavailable(tabID, connection.Tabs ?? []));
        return new TargetSelection(true, connection.ConnectionID, tab);
    }

    public static BrowserToolFailure TabUnavailable(string tabID, IReadOnlyList<BrowserTabState> tabs)
    {
        var listed = tabs.Take(10)
            .Select(tab => $"{tab.Id} ({(tab.Url.Length > 100 ? tab.Url[..100] + "…" : tab.Url)})")
            .ToArray();
        var more = tabs.Count > listed.Length
            ? $", and {tabs.Count - listed.Length} more from browser.tabs.list({{}})"
            : "";
        return new BrowserToolFailure(listed.Length > 0
            ? $"[browser.tab_unavailable] No open tab in this session has the ID {tabID}; it was closed or came from another session. Open tabs: {string.Join(", ", listed)}{more}. Use one of these IDs. Never use a request ID, file ID, or element ref as a tabID."
            : $"[browser.tab_unavailable] No open tab in this session has the ID {tabID}; it was closed or came from another session. This session has no open tabs. Open one with browser.tabs.open({{ url }}). Never use a request ID, file ID, or element ref as a tabID.");
    }

    public static BrowserToolFailure DisconnectedBeforeDispatch() => new(
        "[browser.disconnected] The desktop app disconnected before this action was sent; no action ran. Call browser.tabs.list({}) to check whether it has reconnected before you try again.");
    public static BrowserToolFailure DisconnectedAfterDispatch() => new(
        "[browser.disconnected] The desktop app disconnected while this action ran; the action may already have run. Once browser.tabs.list({}) succeeds again, inspect the tab with browser.snapshot({tabID}) before you repeat a click, submission, upload, or evaluation.");
    public static BrowserToolFailure DispatchFailed(string action, object? error) => new(
        $"Could not dispatch browser.{action}. Check the desktop connection and call browser.tabs.list({{}}) before deciding whether to retry.");
    public static BrowserToolFailure TimedOut(string action) => new(
        $"[browser.timeout] browser.{action} did not finish within {BrowserMachine.RequestTimeoutMs / 1000} seconds; its outcome is unknown. Check the desktop connection, call browser.tabs.list({{}}), and inspect the tab or browser.files.list({{tabID}}) for completed work. Do not blindly repeat a mutating action or start another recording.");
}
