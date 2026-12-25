using Xunit;
using static OpenCodeNet.PluginBrowser.BrowserConnectionMachine;
using static OpenCodeNet.PluginBrowser.BrowserMachine;

namespace OpenCodeNet.PluginBrowser.Test;

public class BrowserConnectionMachineTests
{
    private const string Ses = "ses_browser";
    private const string Other = "ses_other";
    private static readonly BrowserCommand Command = new("tabs.list");

    private static (ConnectionState State, List<ConnectionEffect> Effects) Run(
        ConnectionState state, params ConnectionEvent[] events)
    {
        var effects = new List<ConnectionEffect>();
        foreach (var @event in events)
        {
            var next = TransitionConnection(state, @event);
            state = next.State;
            effects.AddRange(next.Effects);
        }
        return (state, effects);
    }

    private static AttachStarted Attach(ConnectionState state, string connectionID, string sessionID = Ses) =>
        new(sessionID, SelectNextAttempt(state), connectionID);

    private static PermissionsSynced Synced(int attempt, string sessionID = Ses) => new(sessionID, attempt);

    private static List<SyncPermissionsEffect> Syncs(IEnumerable<ConnectionEffect> effects) =>
        effects.OfType<SyncPermissionsEffect>().ToList();

    private static SyncPermissionsEffect LastSync(IEnumerable<ConnectionEffect> effects) =>
        Syncs(effects).LastOrDefault() ?? throw new InvalidOperationException("expected a permission sync");

    private static List<BrowserControl> Controls(IEnumerable<ConnectionEffect> effects) =>
        effects.OfType<EmitControlEffect>().Select(e => e.Control).ToList();

    private static List<SettleRequestEffect> Settlements(IEnumerable<ConnectionEffect> effects) =>
        effects.OfType<SettleRequestEffect>().ToList();

    private static ConnectionState AttachedState(string connectionID = "conn_1")
    {
        var initial = CreateConnectionState();
        var started = Run(initial, Attach(initial, connectionID));
        return Run(started.State, Synced(LastSync(started.Effects).Attempt)).State;
    }

    private static RequestStarted Started(string requestID, string connectionID = "conn_1") =>
        new(Ses, connectionID, requestID, Command);

    [Fact]
    public void AReplacedAttachmentNeverRevokesItsReplacementGrant()
    {
        var first = AttachedState();
        var replace = Run(first, Attach(first, "conn_2"));
        Assert.Contains(replace.Effects, e => e is CloseAttachmentEffect { Attempt: 1, Outcome: "replaced" });
        Assert.IsType<AttachedSession>(first.Sessions[Ses]);
        Assert.IsType<AttachingSession>(replace.State.Sessions[Ses]);

        var closed = TransitionConnection(replace.State, new AttachClosed(Ses, 1));
        Assert.Same(replace.State, closed.State);
        Assert.Empty(closed.Effects);

        var done = Run(replace.State, Synced(LastSync(replace.Effects).Attempt));
        Assert.Equal([new AttachedControl("conn_2", 4)], Controls(done.Effects));
        Assert.All(Syncs([.. replace.Effects, .. done.Effects]), s => Assert.True(s.Allow));
        var entry = Assert.IsType<AttachedSession>(done.State.Sessions[Ses]);
        Assert.Equal("conn_2", entry.ConnectionID);
    }

    [Fact]
    public void AReAttachWaitsForTheRevokeInFlightThenGrants()
    {
        var closed = Run(AttachedState(), new AttachClosed(Ses, 1));
        var revoke = LastSync(closed.Effects);
        Assert.False(revoke.Allow);

        var reattach = Run(closed.State, Attach(closed.State, "conn_2"));
        Assert.Empty(reattach.Effects);
        var attaching = Assert.IsType<AttachingSession>(reattach.State.Sessions[Ses]);
        Assert.Equal(new PermissionSync(revoke.Attempt, revoke.Allow), attaching.Sync);

        var revoked = Run(reattach.State, Synced(revoke.Attempt));
        var grant = LastSync(revoked.Effects);
        Assert.True(grant.Allow);
        Assert.Empty(Controls(revoked.Effects));

        var done = Run(revoked.State, Synced(grant.Attempt));
        Assert.Equal([new AttachedControl("conn_2", 4)], Controls(done.Effects));
    }

    [Fact]
    public void AReplaceWhileAttachingReusesTheGrantInFlight()
    {
        var initial = CreateConnectionState();
        var first = Run(initial, Attach(initial, "conn_1"));
        var grant = LastSync(first.Effects);
        var replace = Run(first.State, Attach(first.State, "conn_2"));
        Assert.Equal([new CloseAttachmentEffect(1, "replaced")], replace.Effects);

        var done = Run(replace.State, Synced(grant.Attempt));
        Assert.Equal([new AttachedControl("conn_2", 4)], Controls(done.Effects));
        Assert.Equal("conn_2", Assert.IsType<AttachedSession>(done.State.Sessions[Ses]).ConnectionID);
    }

    [Fact]
    public void NoToolReachesAnAttachmentBeforeItsGrantSucceeds()
    {
        var initial = CreateConnectionState();
        var started = Run(initial, Attach(initial, "conn_1"));
        Assert.False(SelectConnection(started.State, Ses).Ok);
        Assert.Contains("still connecting", SelectConnection(started.State, Ses).Error!.Message);

        var beforeGrant = TransitionConnection(started.State, Started("req_1", "conn_1"));
        var settlement = Assert.Single(Settlements(beforeGrant.Effects));
        Assert.False(settlement.Settlement.Ok);
        Assert.Contains("[browser.disconnected]", settlement.Settlement.Error!.Message);
        Assert.DoesNotContain(beforeGrant.Effects, e => e is DispatchCommandEffect);

        var done = Run(started.State, Synced(LastSync(started.Effects).Attempt));
        Assert.True(SelectConnection(done.State, Ses).Ok);
        Assert.Equal("conn_1", SelectConnection(done.State, Ses).ConnectionID);
    }

    [Fact]
    public void ARequestForAClosedAttachmentIsNotSent()
    {
        var attached = AttachedState();
        var closed = Run(attached, new AttachClosed(Ses, 1));
        var transition = TransitionConnection(closed.State, Started("req_1", "conn_1"));
        Assert.Same(closed.State, transition.State);
        var settlement = Assert.Single(Settlements(transition.Effects));
        Assert.False(settlement.Settlement.Ok);
        Assert.Contains("before this action was sent", settlement.Settlement.Error!.Message);
    }

    [Fact]
    public void AFailedRevokeBeforeReAttachStillGrantsTheNewAttachment()
    {
        var closed = Run(AttachedState(), new AttachClosed(Ses, 1));
        var revoke = LastSync(closed.Effects);
        var failed = Run(closed.State, new PermissionsFailed(Ses, revoke.Attempt, "boom"));
        Assert.Contains(failed.Effects, e => e is WarnEffect { Message: "Browser permission revoke failed" });

        var reattach = Run(failed.State, Attach(failed.State, "conn_2"));
        var grant = LastSync(reattach.Effects);
        Assert.True(grant.Allow);

        var done = Run(reattach.State, Synced(grant.Attempt));
        Assert.Equal([new AttachedControl("conn_2", 4)], Controls(done.Effects));
    }

    [Fact]
    public void StaleSyncResultsAndStaleAttachEventsChangeNothing()
    {
        var initial = CreateConnectionState();
        var started = Run(initial, Attach(initial, "conn_1"), new AttachStarted(Ses, 999, "conn_9"));
        var syncedStale = TransitionConnection(started.State, Synced(999));
        Assert.Same(started.State, syncedStale.State);
        Assert.Empty(syncedStale.Effects);

        var done = Run(started.State, Synced(LastSync(started.Effects).Attempt));
        var staleAttachClosed = TransitionConnection(done.State, new AttachClosed(Ses, 999));
        Assert.Same(done.State, staleAttachClosed.State);
        Assert.Empty(staleAttachClosed.Effects);
    }

    [Fact]
    public void ReconcileBrowserPermissionsIsIdempotentAndKeepsUserRules()
    {
        var user = new PermissionRule("read", "*.txt", "deny");
        var grant = new PermissionRule("browser", "*", "allow");
        var skill = new PermissionRule("skill", "browser", "allow");
        var allowed = ReconcileBrowserPermissions([user, grant, grant], true)!;
        Assert.Equal([user, grant, skill], allowed);
        Assert.Null(ReconcileBrowserPermissions(allowed, true));

        var revoked = ReconcileBrowserPermissions(allowed, false)!;
        Assert.Equal([user], revoked);
        Assert.Null(ReconcileBrowserPermissions(revoked, false));

        var partial = new PermissionRule("browser", "*", "deny");
        Assert.Equal([user, partial, grant, skill], ReconcileBrowserPermissions([user, partial], true));
    }

    [Fact]
    public void SelectBrowserRuleFollowsLastMatchAndLiteralRegex()
    {
        var grant = new PermissionRule("browser", "*", "allow");
        var deny = new PermissionRule("browser", "snapshot", "deny");
        var regexChars = new PermissionRule("browser", "a+b.c", "deny");
        Assert.Equal(deny, SelectBrowserRule([grant, deny], "snapshot"));
        Assert.Equal(grant, SelectBrowserRule([grant, deny], "click"));
        Assert.Equal(grant, SelectBrowserRule([grant, regexChars], "aXbc"));
        Assert.Equal(regexChars, SelectBrowserRule([grant, regexChars], "a+b.c"));
        Assert.Null(SelectBrowserRule([deny], "click"));
    }

    [Fact]
    public void AStartedRequestDispatchesOnceAndKeepsItsCommand()
    {
        var attached = AttachedState();
        var started = TransitionConnection(attached, Started("req_1"));
        Assert.Equal([new DispatchCommandEffect(Ses, "conn_1", "req_1")], started.Effects);
        Assert.Equal(Command, SelectPendingCommand(started.State, Ses, "conn_1", "req_1"));
        Assert.Null(SelectPendingCommand(started.State, Ses, "conn_2", "req_1"));

        var duplicate = TransitionConnection(started.State, Started("req_1"));
        Assert.Same(started.State, duplicate.State);
        Assert.Empty(duplicate.Effects);
    }

    [Fact]
    public void AFailedDispatchSettlesWithoutCancel()
    {
        var started = Run(AttachedState(), Started("req_1"));
        var failed = TransitionConnection(started.State, new RequestDispatchFailed(Ses, "conn_1", "req_1", "io"));
        Assert.Null(SelectPendingCommand(failed.State, Ses, "conn_1", "req_1"));
        var settlement = Assert.Single(Settlements(failed.Effects));
        Assert.False(settlement.Settlement.Ok);
        Assert.Contains("Could not dispatch browser.tabs.list", settlement.Settlement.Error!.Message);
        Assert.DoesNotContain(failed.Effects, e => e is EmitControlEffect);
    }

    [Fact]
    public void ATimeoutSettlesAndCancelsOnTheDesktop()
    {
        var started = Run(AttachedState(), Started("req_1"));
        var timedOut = TransitionConnection(started.State, new RequestTimedOut(Ses, "conn_1", "req_1"));
        Assert.Equal([new CancelControl("conn_1", "req_1")], Controls(timedOut.Effects));
        var settlement = Assert.Single(Settlements(timedOut.Effects));
        Assert.False(settlement.Settlement.Ok);
        Assert.StartsWith("[browser.timeout]", settlement.Settlement.Error!.Message);
    }

    [Fact]
    public void AnInterruptedCallerCancelsWithoutSettlement()
    {
        var started = Run(AttachedState(), Started("req_1"));
        var cancelled = TransitionConnection(started.State, new RequestCancelled(Ses, "conn_1", "req_1"));
        Assert.Equal([new CancelControl("conn_1", "req_1")], Controls(cancelled.Effects));
        Assert.Empty(Settlements(cancelled.Effects));
    }

    [Fact]
    public void ASuccessfulOutcomeSettlesWithResultAndFailureOutcomeCarriesCode()
    {
        var started = Run(AttachedState(), Started("req_1"), Started("req_2"));
        var ok = TransitionConnection(started.State, new RequestSettled(Ses, "conn_1", "req_1", new BrowserOutcome(true, "data")));
        Assert.Equal("data", Assert.Single(Settlements(ok.Effects)).Settlement.Result);
        Assert.Empty(Controls(ok.Effects));

        var fail = TransitionConnection(ok.State, new RequestSettled(Ses, "conn_1", "req_2",
            new BrowserOutcome(false, Code: "navigation", Message: "Blocked")));
        var settlement = Assert.Single(Settlements(fail.Effects));
        Assert.Equal("[browser.navigation] Blocked", settlement.Settlement.Error!.Message);
        Assert.Equal("navigation", settlement.Settlement.Error.Code);
    }

    [Fact]
    public void ACloseFailsPendingRequestsAsPossiblyRunWithoutCancel()
    {
        var started = Run(AttachedState(), Started("req_1"), Started("req_2"));
        var closed = TransitionConnection(started.State, new AttachClosed(Ses, 1));
        var settlements = Settlements(closed.Effects);
        Assert.Equal(2, settlements.Count);
        Assert.All(settlements, s =>
        {
            Assert.False(s.Settlement.Ok);
            Assert.Contains("may already have run", s.Settlement.Error!.Message);
        });
        Assert.Empty(Controls(closed.Effects));
    }

    [Fact]
    public void LateResultsAfterSettlementChangeNothing()
    {
        var started = Run(AttachedState(), Started("req_1"));
        var settled = Run(started.State, new RequestSettled(Ses, "conn_1", "req_1", new BrowserOutcome(true)));
        var late = TransitionConnection(settled.State, new RequestTimedOut(Ses, "conn_1", "req_1"));
        Assert.Same(settled.State, late.State);
        Assert.Empty(late.Effects);
    }

    [Fact]
    public void ReportedInventoryResolvesTabTargetsAndForeignConnectionIsIgnored()
    {
        var attached = AttachedState();
        var tab = new BrowserTabState("tab_1", "https://example.com/");
        var state = new BrowserState([tab], "tab_1");
        var updated = TransitionConnection(attached, new StateUpdated(Ses, "conn_1", state));
        Assert.True(SelectTarget(updated.State, Ses, Command, "tab_1").Ok);
        Assert.Equal(tab, SelectTarget(updated.State, Ses, Command, "tab_1").Tab);

        var foreign = TransitionConnection(updated.State, new StateUpdated(Ses, "conn_9", new BrowserState([], null)));
        Assert.Same(updated.State, foreign.State);
        Assert.Empty(foreign.Effects);
    }

    [Fact]
    public void AClosedOrForeignTabIDFailsWithOpenTabsBoundedToTen()
    {
        var attached = AttachedState();
        var tabs = Enumerable.Range(1, 12)
            .Select(i => new BrowserTabState($"tab_{i}", new string('x', 120) + i))
            .ToArray();
        var updated = Run(attached, new StateUpdated(Ses, "conn_1", new BrowserState(tabs, null)));
        var target = SelectTarget(updated.State, Ses, Command, "tab_missing");
        Assert.False(target.Ok);
        Assert.Contains("[browser.tab_unavailable]", target.Error!.Message);
        Assert.Contains("and 2 more from browser.tabs.list({})", target.Error.Message);
        Assert.Contains("tab_1 (", target.Error.Message);
        Assert.Contains("tab_10 (", target.Error.Message);
        Assert.DoesNotContain("tab_11 (", target.Error.Message);
        Assert.Contains("…", target.Error.Message);

        var empty = SelectTarget(attached, Ses, Command, "tab_1");
        Assert.False(empty.Ok);
        Assert.Contains("This session has no open tabs", empty.Error!.Message);
    }

    [Fact]
    public void DeletingAnAttachedSessionClosesWithoutRevoke()
    {
        var attached = AttachedState();
        var deleted = TransitionConnection(attached, new SessionDeleted(Ses));
        Assert.False(HasSession(deleted.State, Ses));
        Assert.Equal([new CloseAttachmentEffect(1, "closed")], deleted.Effects);
        Assert.DoesNotContain(deleted.Effects, e => e is SyncPermissionsEffect);
    }

    [Fact]
    public void DeletingAnAttachingSessionEndsAfterGrantSettlesWithoutRevoke()
    {
        var initial = CreateConnectionState();
        var started = Run(initial, Attach(initial, "conn_1"));
        var grant = LastSync(started.Effects);
        var deleted = Run(started.State, new SessionDeleted(Ses));
        Assert.Equal([new CloseAttachmentEffect(1, "closed")], deleted.Effects);
        var revoking = Assert.IsType<RevokingSession>(deleted.State.Sessions[Ses]);
        Assert.True(revoking.Deleted);
        Assert.Equal(new PermissionSync(grant.Attempt, true), revoking.Sync);

        var settled = TransitionConnection(deleted.State, Synced(grant.Attempt));
        Assert.False(HasSession(settled.State, Ses));
        Assert.Empty(Settlements(settled.Effects));
        Assert.DoesNotContain(settled.Effects, e => e is SyncPermissionsEffect);
    }

    [Fact]
    public void MovingAnAttachedSessionRevokesItsGrant()
    {
        var attached = AttachedState();
        var moved = Run(attached, new SessionMoved(Ses));
        Assert.False(SelectConnection(moved.State, Ses).Ok);
        Assert.False(LastSync(moved.Effects).Allow);
        Assert.Contains(moved.Effects, e => e is CloseAttachmentEffect { Attempt: 1, Outcome: "closed" });
    }

    [Fact]
    public void AnIdlePluginDrainsAtOnce()
    {
        var transition = TransitionConnection(CreateConnectionState(), new Disposed());
        Assert.True(IsConnectionDisposed(transition.State));
        Assert.Equal([new NotifyDrainedEffect()], transition.Effects);
        Assert.Same(transition.State, TransitionConnection(transition.State, new Disposed()).State);
    }

    [Fact]
    public void DisposalClosesEveryAttachmentAndDrainsWhenLastRevokeSettles()
    {
        var first = AttachedState();
        var withOther = Run(first, Attach(first, "conn_other", Other));
        var otherGrant = LastSync(withOther.Effects);

        var disposed = TransitionConnection(withOther.State, new Disposed());
        Assert.True(IsConnectionDisposed(disposed.State));
        Assert.Contains(disposed.Effects, e => e is CloseAttachmentEffect { Attempt: 1, Outcome: "closed" });
        Assert.Contains(disposed.Effects, e => e is CloseAttachmentEffect { Attempt: 3, Outcome: "closed" });
        Assert.DoesNotContain(disposed.Effects, e => e is NotifyDrainedEffect);
        Assert.False(SelectTarget(disposed.State, Ses, Command, null).Ok);
        Assert.Null(SelectAttachment(disposed.State, Ses, "conn_1"));

        var revoke = LastSync(disposed.Effects);
        var firstDone = TransitionConnection(disposed.State, new PermissionsSynced(Ses, revoke.Attempt));
        Assert.Empty(firstDone.Effects);

        // The other session's grant was still in flight; it is revoked before the plugin drains.
        var otherSettled = Run(firstDone.State, new PermissionsSynced(Other, otherGrant.Attempt));
        var otherRevoke = LastSync(otherSettled.Effects);
        Assert.Equal(Other, otherRevoke.SessionID);
        Assert.False(otherRevoke.Allow);
        Assert.DoesNotContain(otherSettled.Effects, e => e is NotifyDrainedEffect);

        var drained = TransitionConnection(otherSettled.State, new PermissionsSynced(Other, otherRevoke.Attempt));
        Assert.Equal([new NotifyDrainedEffect()], drained.Effects);
        Assert.Empty(drained.State.Sessions);
    }

    [Fact]
    public void ADisposedPluginRejectsRequestsAndIgnoresAttachments()
    {
        var disposed = TransitionConnection(CreateConnectionState(), new Disposed()).State;
        var attach = TransitionConnection(disposed, new AttachStarted(Ses, SelectNextAttempt(disposed), "conn_1"));
        Assert.Same(disposed, attach.State);
        Assert.Empty(attach.Effects);

        var request = TransitionConnection(disposed, Started("req_1"));
        var settlement = Assert.Single(Settlements(request.Effects));
        Assert.False(settlement.Settlement.Ok);
        Assert.Equal(DisconnectedBeforeDispatch().Message, settlement.Settlement.Error!.Message);
    }

    [Fact]
    public void SelectorsReflectAttachmentAndPendingState()
    {
        var initial = CreateConnectionState();
        Assert.Equal(1, SelectNextAttempt(initial));
        var started = Run(initial, Attach(initial, "conn_1"));
        Assert.Equal(1, SelectAttachment(started.State, Ses, "conn_1"));
        Assert.Null(SelectAttachment(started.State, Ses, "conn_9"));
        Assert.False(IsAttachedConnection(started.State, Ses, "conn_1"));
        var grant = LastSync(started.Effects);
        var attached = Run(started.State, Synced(grant.Attempt), Started("req_1"));
        Assert.True(IsAttachedConnection(attached.State, Ses, "conn_1"));
        Assert.Equal(1, SelectAttachment(attached.State, Ses, "conn_1"));
        Assert.Null(SelectAttachment(attached.State, Ses, "conn_9"));
        Assert.Equal(Command, SelectPendingCommand(attached.State, Ses, "conn_1", "req_1"));
        Assert.Null(SelectPendingCommand(attached.State, Ses, "conn_1", "req_9"));
    }
}
