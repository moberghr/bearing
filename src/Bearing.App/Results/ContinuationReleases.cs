using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Bearing.App.ViewModels;
using Bearing.Core.Data;
using Bearing.Sessions;

namespace Bearing.App.Results;

/// <summary>
/// Releases the server paging token (<see cref="ResultSetViewModel.Continuation"/> — an Elasticsearch / OpenSearch
/// SQL cursor) of a result no tab holds any more, through <see cref="IQueryExecutor.ReleaseContinuationAsync"/>,
/// so a dropped result does not keep a search context open on the cluster until it expires.
/// <para>
/// A result set is held in several places at once — the pane and its Back stack, a run's replaced frames, inline
/// zones and theirs — and there is no single point through which sets leave a tab. So "dropped" is decided by
/// <b>reachability</b> (<see cref="EditorTabViewModel.HeldSets"/> over every tab, parked ones included), not by
/// hooking each mutation: <see cref="Track"/> remembers a set that holds a token, and <see cref="Sweep"/> releases
/// the tracked sets no tab reaches. Sweeps run at a few named moments (a run settled, a continuation page landed, a
/// tab or project removed, Back); a route with no sweep of its own (a zone's ✕, a zone taken into the pane, a
/// script reload, a tab moved to another project) is released at the next one.
/// </para>
/// <para>
/// A release goes only to a session that is already live (<see cref="IConnectionSessionManager.TryGet"/>), under a
/// lease, and is not awaited by the sweep. With none live nothing is sent: releasing never connects and never
/// prompts, and the cursor then expires on the server as it did before. Not a discard, so never released: a
/// project switch (its tabs are parked with their results), and a disconnect, eviction, lost tunnel or connection
/// edit — the result stays on screen.
/// </para>
/// <para>
/// A tab on its way to another project (<c>WorkspaceViewModel.Detach</c> … <c>Adopt</c>) is in no tab list for the
/// moment between the two; the tab source handed in counts it as holding its results all the same
/// (<c>WorkspaceContext.TabsHoldingResults</c>), so a sweep in that moment does not take tokens the tab still pages
/// with. The mover ends that moment itself, on every path (<c>ExternalScripts.MoveToProjectAsync</c>).
/// </para>
/// <para>
/// Every caller but one is a view model or a view callback, on the UI thread. The exception is
/// <see cref="StartReleasingAll"/>, which quit can run from the process-exit path off the UI thread — so the tracked
/// set is read and written under a lock, and that path only reads tokens, never takes them. Nothing here is logged
/// and no text is built: a token never enters a message (§1.3).
/// </para>
/// </summary>
public sealed class ContinuationReleases
{
    private readonly IConnectionSessionManager _sessions;
    private readonly Func<IEnumerable<EditorTabViewModel>> _tabs;

    // Reference identity: two sets are the same result only if they are the same object. Locked by itself: quit
    // reads it from whichever thread runs the quit (StartReleasingAll).
    private readonly HashSet<ResultSetViewModel> _tracked = new(ReferenceEqualityComparer.Instance);

    // Releases started and not yet ended. Their completions may run off the UI thread, hence the lock.
    private readonly HashSet<Task> _inFlight = new();

    /// <param name="sessions">Asked only for a session already live — never to connect.</param>
    /// <param name="tabs">Every live tab, parked ones and ones in transit to another project included
    /// (<c>WorkspaceContext.TabsHoldingResults</c>).</param>
    public ContinuationReleases(IConnectionSessionManager sessions, Func<IEnumerable<EditorTabViewModel>> tabs)
    {
        _sessions = sessions;
        _tabs = tabs;
    }

    /// <summary>Remember <paramref name="set"/> if it holds a token it can be released through — one with a
    /// <see cref="ResultSetViewModel.SourceSession"/> and a <see cref="ResultSetViewModel.Continuation"/>. A set
    /// without a token (every PostgreSQL, SQL Server and MySQL result) is never tracked. Idempotent.</summary>
    public void Track(ResultSetViewModel set)
    {
        if (set.SourceSession is null || set.Continuation is null) return;
        lock (_tracked) _tracked.Add(set);
    }

    /// <summary>Track every set in <paramref name="sets"/> (see <see cref="Track"/>).</summary>
    public void Track(IEnumerable<ResultSetViewModel> sets)
    {
        foreach (var set in sets) Track(set);
    }

    /// <summary>
    /// Release the token of every tracked set no tab holds any more, and forget it; forget a tracked set whose
    /// token is gone (read to the end). A set still held stays tracked. The releases are started, not awaited.
    /// </summary>
    public void Sweep()
    {
        IReadOnlyList<ResultSetViewModel> release;
        lock (_tracked)
        {
            if (_tracked.Count == 0) return;   // nothing holds a token: no tab is walked
            var plan = Plan(_tracked, _tabs().SelectMany(tab => tab.HeldSets));
            _tracked.Clear();
            _tracked.UnionWith(plan.Keep);
            release = plan.Release;
        }

        // Outside the lock: taking a token raises the set's change notifications.
        foreach (var set in release) Release(set);
    }

    /// <summary>
    /// <see cref="Sweep"/> once the work queued now has run. A run's caller settles the tab after the run returns —
    /// the inline coordinator takes the replaced frames, pushes back the ones edited meanwhile, and replaces the
    /// zones — and until then the previous results are still held, so a sweep at the run's own end releases
    /// nothing. Handed to <see cref="PostSettled"/>, which by default posts it below background priority, behind
    /// that settling.
    /// </summary>
    public void SweepWhenSettled() => PostSettled(Sweep);

    /// <summary>
    /// How <see cref="SweepWhenSettled"/> puts its sweep off: <see cref="PostBehindSettling"/> unless a test hands
    /// it its own, to run the posted sweep at the moment it chooses.
    /// </summary>
    internal Action<Action> PostSettled { get; set; } = PostBehindSettling;

    /// <summary>
    /// The app's way to put a sweep off: posted to the UI thread at <see cref="DispatcherPriority.ContextIdle"/>,
    /// after everything the run's caller queued. Where the dispatcher is not running this code (view-model tests,
    /// which drive runs without a dispatcher loop) there is nothing to post behind, and it runs now.
    /// <para>
    /// "Running this code" is read from the synchronization context, not from <c>CheckAccess</c>: with no app
    /// running, a test's thread can own the dispatcher, pass that check, and queue work nobody pumps
    /// (<c>ExecutionViewModel.YieldToUiAsync</c> reads it the same way).
    /// </para>
    /// </summary>
    internal static void PostBehindSettling(Action sweep)
    {
        if (SynchronizationContext.Current is AvaloniaSynchronizationContext)
        {
            Dispatcher.UIThread.Post(sweep, DispatcherPriority.ContextIdle);
            return;
        }
        sweep();
    }

    /// <summary>
    /// Quit: start a release for every tracked token, held or not, and return without waiting for any of them — the
    /// sessions are disposed next, and nothing a close does may hold that up. Each request begins in this call, while
    /// its session is still live; one the disposal then cuts off ends quietly, gives back its lease, and leaves its
    /// cursor to expire on the server. An attempt, not a guarantee.
    /// <para>
    /// The tokens are read, not taken: quit can run off the UI thread (process exit), where a set's change
    /// notification must not be raised. Everything is forgotten, so nothing is released twice.
    /// </para>
    /// </summary>
    public void StartReleasingAll()
    {
        ResultSetViewModel[] tracked;
        lock (_tracked)
        {
            tracked = _tracked.ToArray();
            _tracked.Clear();
        }

        foreach (var set in tracked)
        {
            if (set.Continuation is { } token && set.SourceSession is { } source) Start(source, token);
        }
    }

    /// <summary>Whether <paramref name="set"/> is tracked — remembered as holding a token to release.</summary>
    internal bool IsTracked(ResultSetViewModel set)
    {
        lock (_tracked) return _tracked.Contains(set);
    }

    /// <summary>Completes when every release started so far has ended. Never faults: a release swallows its
    /// own failure.</summary>
    internal Task WhenReleased()
    {
        lock (_inFlight) return Task.WhenAll(_inFlight.ToArray());
    }

    /// <summary>Which tracked sets to release and which to keep, given the sets the tabs still hold (by reference
    /// identity). A tracked set whose token is gone is in neither: there is nothing left to release.</summary>
    internal static (IReadOnlyList<ResultSetViewModel> Release, IReadOnlyList<ResultSetViewModel> Keep) Plan(
        IEnumerable<ResultSetViewModel> tracked, IEnumerable<ResultSetViewModel> held)
    {
        var reachable = new HashSet<ResultSetViewModel>(held, ReferenceEqualityComparer.Instance);
        var release = new List<ResultSetViewModel>();
        var keep = new List<ResultSetViewModel>();
        foreach (var set in tracked.Where(set => set.Continuation is not null))
        {
            (reachable.Contains(set) ? keep : release).Add(set);
        }

        return (release, keep);
    }

    /// <summary>Take the set's token — it is never continued again — and send it back to the session it came from
    /// if that session is live.</summary>
    private void Release(ResultSetViewModel set)
    {
        if (set.SourceSession is not { } source || set.TakeContinuation() is not { } token) return;
        Start(source, token);
    }

    private void Start(SessionKey source, string token)
    {
        // Live or nothing: a release is not worth a connect, and a connect could prompt for a password.
        if (_sessions.TryGet(source) is not { } session) return;
        var release = ReleaseAsync(_sessions.Lease(session), token);
        lock (_inFlight) _inFlight.Add(release);
        _ = release.ContinueWith(
            ended => { lock (_inFlight) _inFlight.Remove(ended); },
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>One release under a lease, so an idle sweep or eviction cannot dispose the session under it (quit's
    /// disposal ignores leases on purpose; a release it cuts off ends here like any failure). The executor's
    /// contract is that a release never throws; a fake or a future engine that does (synchronously or as a faulted
    /// task) ends here, because a release is best-effort and has nobody to report to — the cursor then expires on
    /// the server, as it did before releases existed.</summary>
    private static async Task ReleaseAsync(SessionLease lease, string token)
    {
        using (lease)
        {
            try
            {
                await lease.Session.Executor.ReleaseContinuationAsync(token, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Best-effort by design (see the summary); nothing is logged, so the token never reaches text.
            }
        }
    }
}
