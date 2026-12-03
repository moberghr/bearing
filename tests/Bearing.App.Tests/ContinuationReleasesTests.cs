using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Bearing.App.Results;
using Bearing.App.Settings;
using Bearing.App.ViewModels;
using Bearing.Core.Data;
using Bearing.Core.Workspace;
using Bearing.Persistence;
using Bearing.Results;
using Xunit;
using static Bearing.App.Tests.ContinuationPagingTests;

namespace Bearing.App.Tests;

/// <summary>
/// The App releases the server paging token (an Elasticsearch / OpenSearch SQL cursor) of a result no tab holds
/// any more (spec 2026-12-03-close-search-cursors, D4; SC6, SC7), driven through the view models with
/// <see cref="TokenExecutor"/> recording every release — no live server, no grid.
/// <para>
/// The load-bearing claims: "no tab holds it" is reachability from every tab, parked ones included, so a set a
/// zone, a Back stack or a run's replaced frames still hold is not released; a release goes only to a session
/// that is already live, and never connects; and a released set can never be continued.
/// </para>
/// </summary>
public class ContinuationReleasesTests : IDisposable
{
    private const int Page = 10;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "bearing-releases", Guid.NewGuid().ToString("N"));

    public void Dispose() { try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { } }

    private Task<Harness> Run(int totalRows = 25)
        => RunOnce(_root, new TokenExecutor { TotalRows = totalRows, TokensNameTheRun = true });

    private static async Task Sweep(Harness h)
    {
        h.Ctx.Continuations.Sweep();
        await h.Ctx.Continuations.WhenReleased();
    }

    /// <summary>What the tab strip's close does to the context: the tab leaves the list, then a sweep.</summary>
    private static Task CloseTab(Harness h)
    {
        h.Ctx.Tabs.Remove(h.Tab);
        return Sweep(h);
    }

    // ---- a re-run ------------------------------------------------------------------------------

    /// <summary>A run's replaced frames are held until the inline coordinator has taken them (late edits are
    /// pushed back from them), so the run's own sweep releases nothing; once taken, the next sweep releases the
    /// replaced token — once, however many sweeps follow.</summary>
    [Fact]
    public async Task A_rerun_releases_the_replaced_results_token_exactly_once()
    {
        var h = await Run();
        var first = h.Result;
        Assert.Equal("r1t1", first.Continuation);

        await h.Exec.ExecuteAsync("select * from \"Items\"");
        Assert.Empty(h.Executor.Released);               // still in ReplacedByRun
        h.Tab.TakeReplacedByRun();                       // what InlineResultsCoordinator does once the run ends
        await Sweep(h);

        Assert.Equal(["r1t1"], h.Executor.Released);
        Assert.Equal("r2t1", h.Tab.LastResult!.Continuation);   // the run's own result is untouched

        await Sweep(h);
        await h.Exec.ExecuteAsync("select * from \"Items\"");
        h.Tab.TakeReplacedByRun();
        await Sweep(h);

        Assert.Equal(["r1t1", "r2t1"], h.Executor.Released);
    }

    /// <summary>A run sweeps when it ends: a set that nothing held any more by then is released by the run
    /// itself, with no other trigger. (In the app that sweep is posted behind the caller's settling of the tab;
    /// with no dispatcher loop it runs at once.)</summary>
    [Fact]
    public async Task A_run_sweeps_when_it_ends()
    {
        var h = await Run();
        await h.Exec.ExecuteAsync("select * from \"Items\"");
        h.Tab.TakeReplacedByRun();                       // r1t1 is held by nothing now; nobody has swept
        Assert.Empty(h.Executor.Released);

        await h.Exec.ExecuteAsync("select * from \"Items\"");
        await h.Ctx.Continuations.WhenReleased();

        Assert.Equal(["r1t1"], h.Executor.Released);     // r2t1 is in this run's ReplacedByRun: still held
    }

    /// <summary>SC7: a released set holds no token and is cut short — it still says there are more rows, and has
    /// no way to fetch them, so neither load more nor fetch all can send what was closed and it never reads as
    /// the whole answer (§5.8).</summary>
    [Fact]
    public async Task A_released_set_has_no_token_and_is_cut_short_never_complete()
    {
        var h = await Run();
        var first = h.Result;
        Assert.True(first.HasMore);
        Assert.False(first.IsCutShort);

        await CloseTab(h);

        Assert.Null(first.Continuation);
        Assert.True(first.HasMore);
        Assert.True(first.IsCutShort);
        Assert.False(first.CanFetchAll);
        Assert.Equal($"first {first.Loaded:N0} rows, more not loaded", first.RowCountText);
        await h.Exec.LoadMoreAsync(first);
        Assert.False(await h.Exec.FetchAllAsync(first));
        Assert.Empty(h.Executor.Continued);
        Assert.Equal(0, h.Executor.OffsetCalls);         // nor does either fall back to an offset read

        // Export refuses it with the cut-short sentence — alone and in the run's workbook — and writes nothing.
        var single = Path.Combine(_root, "released.csv");
        h.Dialogs.ExportPath = single;
        h.Ctx.SetStatus("");
        await h.Exec.ExportAsync(first, ExportFormat.Csv);
        Assert.Contains("Fetch all limit", h.Status());
        Assert.False(File.Exists(single));

        var workbook = Path.Combine(_root, "released.xlsx");
        h.Dialogs.ExportPath = workbook;
        h.Ctx.SetStatus("");
        await h.Exec.ExportRunAsync();
        Assert.Contains("Fetch all limit", h.Status());
        Assert.False(File.Exists(workbook));
        Assert.Empty(h.Executor.Continued);
        Assert.Equal(0, h.Executor.OffsetCalls);
    }

    /// <summary>
    /// The sweep a run ends with is handed to the coordinator's post (<see cref="ContinuationReleases.PostSettled"/>),
    /// not run there and then: when the run returns, its caller still has to settle the tab — take the replaced
    /// frames, push back any edited meanwhile — and until it has, the old result is held by
    /// <see cref="EditorTabViewModel.ReplacedByRun"/>. A sweep at the run's own end would release nothing; the posted
    /// one, run after the settling, releases the replaced token.
    /// </summary>
    [Fact]
    public async Task A_runs_sweep_is_posted_behind_the_callers_settling_of_the_tab()
    {
        var h = await Run();
        var posted = new List<Action>();
        h.Ctx.Continuations.PostSettled = posted.Add;

        await h.Exec.ExecuteAsync("select * from \"Items\"");
        await h.Ctx.Continuations.WhenReleased();

        var sweep = Assert.Single(posted);
        Assert.Empty(h.Executor.Released);               // posted, not run: r1t1 is still in ReplacedByRun

        h.Tab.TakeReplacedByRun();                       // what InlineResultsCoordinator does once the run returns
        sweep();                                         // the posted work runs after it
        await h.Ctx.Continuations.WhenReleased();

        Assert.Equal(["r1t1"], h.Executor.Released);
        Assert.Equal("r2t1", h.Tab.LastResult!.Continuation);
    }

    // ---- other holders -------------------------------------------------------------------------

    [Fact]
    public async Task A_set_an_inline_zone_still_holds_is_released_only_once_the_zone_is_gone_and_a_sweep_runs()
    {
        var h = await Run();
        var first = h.Result;
        var zone = new InlineResultZone(8, [first], null);
        h.Tab.ApplyInlineRun(new RunScope("select 1", [8], 0, 8, IsWholeBuffer: true), [zone]);

        await h.Exec.ExecuteAsync("select * from \"Items\"");
        h.Tab.TakeReplacedByRun();
        await Sweep(h);
        Assert.Empty(h.Executor.Released);               // the pane let it go; the zone did not
        Assert.Equal("r1t1", first.Continuation);

        Assert.True(h.Tab.RemoveInlineZone(zone.Id));
        Assert.Empty(h.Executor.Released);               // a zone's ✕ has no trigger of its own

        await Sweep(h);
        Assert.Equal(["r1t1"], h.Executor.Released);
    }

    /// <summary>
    /// A zone has a Back stack of its own: FK navigation inside it pushes the navigated frame over the run's. A set
    /// held only there — the pane and the run's replaced frames let it go — is still held, and so is the navigated
    /// set on top. Back in the zone pops the navigated frame: that set is now held by nothing and is the one
    /// released, while the set Back returned to keeps its token.
    /// </summary>
    [Fact]
    public async Task A_set_held_only_on_a_zones_back_stack_is_held_and_back_releases_the_popped_frame()
    {
        var h = await Run();
        var first = h.Result;
        var zone = new InlineResultZone(8, [first], null);
        h.Tab.ApplyInlineRun(new RunScope("select 1", [8], 0, 8, IsWholeBuffer: true), [zone]);

        await h.Exec.ExecuteAsync("select * from \"Items\"");
        h.Tab.TakeReplacedByRun();
        var navigated = h.Tab.LastResult!;
        Assert.Equal("r2t1", navigated.Continuation);
        zone.Push([navigated]);                          // FK navigation in the zone: first is on its Back stack

        await h.Exec.ExecuteAsync("select * from \"Items\"");
        h.Tab.TakeReplacedByRun();                       // the pane holds only r3t1 now
        await Sweep(h);
        Assert.DoesNotContain(first, h.Tab.AllSets);
        Assert.Equal([first], zone.StashedSets);         // held by the zone's Back stack and nothing else
        Assert.Empty(h.Executor.Released);
        Assert.Equal("r1t1", first.Continuation);
        Assert.Equal("r2t1", navigated.Continuation);    // the zone's current frame

        zone.GoBack();
        await Sweep(h);

        Assert.Equal(["r2t1"], h.Executor.Released);     // the popped frame, held by nothing now
        Assert.Null(navigated.Continuation);
        Assert.Equal("r1t1", first.Continuation);        // the frame Back returned to keeps its token
        Assert.Equal("r3t1", h.Tab.LastResult!.Continuation);
    }

    [Fact]
    public async Task A_set_on_the_back_stack_is_held_until_back_pops_it()
    {
        var h = await Run();
        var first = h.Result;
        h.Tab.PushResults([]);                           // an FK frame on top: first is on the Back stack

        h.Tab.TakeReplacedByRun();
        await Sweep(h);
        Assert.Empty(h.Executor.Released);
        Assert.Equal("r1t1", first.Continuation);

        h.Tab.GoBack();
        h.Tab.ReplaceResults([]);                        // the frame Back restored is replaced in turn
        await Sweep(h);
        Assert.Equal(["r1t1"], h.Executor.Released);
    }

    [Fact]
    public async Task Closing_the_tab_releases_its_token()
    {
        var h = await Run();
        var workspace = new WorkspaceViewModel(
            h.Ctx, new ScriptsViewModel(h.Ctx, () => { }), new ConnectionsViewModel(h.Ctx), h.Dialogs);

        Assert.True(await workspace.CloseTabAsync(h.Tab));
        await h.Ctx.Continuations.WhenReleased();

        Assert.Equal(["r1t1"], h.Executor.Released);
        Assert.Null(h.Result.Continuation);
    }

    /// <summary>A tab moved to another project is not ending: it keeps its results, so detaching it does not sweep
    /// and releases nothing. (It is in no tab list until it is adopted — see the next test for a sweep that runs
    /// meanwhile.)</summary>
    [Fact]
    public async Task Detaching_a_tab_for_another_project_releases_nothing()
    {
        var h = await Run();
        var workspace = new WorkspaceViewModel(
            h.Ctx, new ScriptsViewModel(h.Ctx, () => { }), new ConnectionsViewModel(h.Ctx), h.Dialogs);

        workspace.Detach(h.Tab);
        await h.Ctx.Continuations.WhenReleased();

        Assert.Empty(h.Executor.Released);
        Assert.Equal("r1t1", h.Result.Continuation);
    }

    /// <summary>
    /// Between <see cref="WorkspaceViewModel.Detach"/> and <see cref="WorkspaceViewModel.Adopt"/> the mover awaits
    /// opening the target project, and the tab is in no tab list — not the strip, not a parked list, not
    /// <c>AllTabs</c>. A sweep in that moment (another tab's run settling, a page landing, a tab closed) still counts
    /// it as holding its results: nothing is released, and once adopted the tab pages on with the same token. Adopted,
    /// it is an ordinary tab again: closing it releases.
    /// </summary>
    [Fact]
    public async Task A_tab_in_transit_keeps_its_tokens_through_a_sweep_and_releases_them_once_adopted_and_closed()
    {
        var h = await Run();
        var workspace = new WorkspaceViewModel(
            h.Ctx, new ScriptsViewModel(h.Ctx, () => { }), new ConnectionsViewModel(h.Ctx), h.Dialogs);

        workspace.Detach(h.Tab);
        Assert.DoesNotContain(h.Tab, h.Ctx.AllTabs);
        await Sweep(h);

        Assert.Empty(h.Executor.Released);
        Assert.Equal("r1t1", h.Result.Continuation);

        workspace.Adopt(h.Tab);
        Assert.Empty(h.Ctx.InTransit);                   // adopted: the transit is over
        await h.Exec.LoadMoreAsync(h.Result);
        Assert.Equal(["r1t1"], h.Executor.Continued);
        Assert.Equal(2 * Page, h.Result.Loaded);
        Assert.Empty(h.Executor.Released);

        Assert.True(await workspace.CloseTabAsync(h.Tab));
        await h.Ctx.Continuations.WhenReleased();
        Assert.Equal(["r1t2"], h.Executor.Released);
    }

    /// <summary>A project switch parks its tabs with their results: nothing is released, and the token still
    /// reads on once the project is back.</summary>
    [Fact]
    public async Task A_project_switch_releases_nothing_and_the_token_still_pages_after_restore()
    {
        var h = await Run();

        h.Ctx.Park(sidePaneOpen: true, sidePaneWidth: 260, ResultsViewMode.Stacked);
        await Sweep(h);
        Assert.Empty(h.Executor.Released);
        Assert.Equal("r1t1", h.Result.Continuation);

        h.Ctx.Restore(h.Ctx.Find(_root)!);
        await h.Exec.LoadMoreAsync(h.Result);

        Assert.Equal(["r1t1"], h.Executor.Continued);
        Assert.Equal(2 * Page, h.Result.Loaded);
        Assert.Empty(h.Executor.Released);
    }

    // ---- never connects ------------------------------------------------------------------------

    /// <summary>With no live session for the set's source, nothing is sent and nothing connects — the cursor is
    /// left to expire on the server, as it was before. The token is still taken: the set is gone.</summary>
    [Fact]
    public async Task With_no_live_session_nothing_is_sent_and_nothing_connects()
    {
        var h = await Run();
        await h.Ctx.Sessions.EvictConnectionAsync(h.Connection.Id);
        var factories = h.Provider.FactoriesCreated;

        await CloseTab(h);

        Assert.Empty(h.Executor.Released);
        Assert.Equal(factories, h.Provider.FactoriesCreated);
        Assert.Null(h.Ctx.Sessions.TryGet(h.Result.SourceSession!.Value));
        Assert.Null(h.Result.Continuation);
    }

    // ---- a page in flight ------------------------------------------------------------------------

    /// <summary>The tab is closed while load more is in flight: the close releases the token in hand, and the
    /// new token the page brings back lands on a set nobody holds — it is released when the page lands.</summary>
    [Fact]
    public async Task A_page_that_lands_on_a_closed_tab_has_its_new_token_released()
    {
        var h = await Run();
        h.Executor.BeforeContinuation = _ =>
        {
            h.Ctx.Tabs.Remove(h.Tab);
            h.Ctx.Continuations.Sweep();
        };

        await h.Exec.LoadMoreAsync(h.Result);
        await h.Ctx.Continuations.WhenReleased();

        Assert.Equal(["r1t1"], h.Executor.Continued);
        Assert.Equal(["r1t1", "r1t2"], h.Executor.Released);
        Assert.Null(h.Result.Continuation);
        Assert.True(h.Result.IsCutShort);
    }

    /// <summary>The same during fetch all, which then stops — it is not complete, and it does not read on with
    /// a token it no longer holds.</summary>
    [Fact]
    public async Task A_fetch_all_whose_tab_is_closed_mid_read_releases_the_token_and_is_not_complete()
    {
        var h = await Run(totalRows: 100);
        h.Executor.BeforeContinuation = call =>
        {
            if (call != 2) return;
            h.Ctx.Tabs.Remove(h.Tab);
            h.Ctx.Continuations.Sweep();
        };

        Assert.False(await h.Exec.FetchAllAsync(h.Result));
        await h.Ctx.Continuations.WhenReleased();

        Assert.Equal(["r1t1", "r1t2"], h.Executor.Continued);
        Assert.Equal(["r1t2", "r1t3"], h.Executor.Released);
        Assert.Null(h.Result.Continuation);
        Assert.Null(h.Result.TotalCount);
    }

    // ---- engines and failures ------------------------------------------------------------------

    /// <summary>DynamoDB's executor keeps the interface's default release (its token holds nothing on the
    /// server): the call is harmless, nothing throws, and the set is released all the same.</summary>
    [Fact]
    public async Task An_engine_on_the_default_release_is_called_harmlessly()
    {
        var inner = new TokenExecutor { TotalRows = 25, TokensNameTheRun = true };
        var h = await RunOnce(_root, new DefaultRelease(inner));

        await CloseTab(h);

        Assert.True(h.Ctx.Continuations.WhenReleased().IsCompletedSuccessfully);
        Assert.Empty(inner.Released);
        Assert.Null(h.Result.Continuation);
        Assert.True(h.Result.IsCutShort);
    }

    /// <summary>The real executor never throws from a release; the coordinator does not depend on that. A
    /// synchronous throw and a faulted task both end in the release, not in the caller.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_release_that_fails_does_not_surface(bool synchronously)
    {
        var h = await Run();
        if (synchronously) h.Executor.ReleaseThrows = new InvalidOperationException("boom");
        else h.Executor.ReleaseFaults = new InvalidOperationException("boom");

        await CloseTab(h);

        Assert.Equal(["r1t1"], h.Executor.Released);
        Assert.Null(h.Result.Continuation);
    }

    [Fact]
    public async Task A_result_without_a_token_is_never_released()
    {
        var h = await Run(totalRows: Page);   // one page, and the read ended
        Assert.Null(h.Result.Continuation);
        Assert.False(h.Ctx.Continuations.IsTracked(h.Result));   // nothing to release: never even remembered

        await CloseTab(h);

        Assert.Empty(h.Executor.Released);
    }

    /// <summary>A set that holds a token but no <see cref="ResultSetViewModel.SourceSession"/> (built anywhere but a
    /// single-statement run or FK navigation) has nowhere to send it back to: it is never tracked, so no sweep or
    /// quit sends anything for it or connects, and its token is left where it is — even with a session live.</summary>
    [Fact]
    public async Task A_set_holding_a_token_without_a_source_session_is_never_tracked_or_released()
    {
        var h = await Run();
        var orphan = Set("orphan");
        Assert.Null(orphan.SourceSession);
        var factories = h.Provider.FactoriesCreated;

        h.Ctx.Continuations.Track(orphan);
        Assert.False(h.Ctx.Continuations.IsTracked(orphan));
        await Sweep(h);                                  // no tab holds it

        Assert.Empty(h.Executor.Released);
        Assert.Equal("orphan", orphan.Continuation);
        Assert.Equal(factories, h.Provider.FactoriesCreated);
    }

    // ---- quit ----------------------------------------------------------------------------------

    /// <summary>
    /// Quit's first step starts a release for every token still tracked, held or not, and returns without waiting:
    /// each is asked for before the call returns and is still pending after it, each runs under a lease of its own on
    /// the session, and the lease is given back when the release ends.
    /// </summary>
    [Fact]
    public async Task Starting_all_releases_asks_for_held_and_unheld_tokens_and_does_not_wait_for_them()
    {
        var h = await Run();
        var first = h.Result;
        await h.Exec.ExecuteAsync("select * from \"Items\"");   // first is now held only by ReplacedByRun
        var session = h.Ctx.Sessions.TryGet(first.SourceSession!.Value)!;
        var leases = session.LeaseCount;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Executor.ReleaseGate = gate.Task;

        h.Ctx.Continuations.StartReleasingAll();

        Assert.Equal(["r1t1", "r2t1"], h.Executor.Released.Order());   // both asked for before the call returned
        Assert.False(h.Ctx.Continuations.WhenReleased().IsCompleted);   // started, not awaited
        Assert.Equal(leases + 2, session.LeaseCount);                   // each under a lease while it runs

        gate.SetResult();
        await h.Ctx.Continuations.WhenReleased().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(leases, session.LeaseCount);                       // given back once each ended
        Assert.Equal("r1t1", first.Continuation);              // read, not taken: quit may run off the UI thread

        await Sweep(h);
        Assert.Equal(2, h.Executor.Released.Count);            // forgotten: never released twice
    }

    // ---- through the shell -----------------------------------------------------------------------

    /// <summary>Quit sends the releases while the sessions they need are still live, then disposes them: each
    /// release went out before the session's pool was torn down.</summary>
    [Fact]
    public async Task Quit_sends_the_releases_before_it_disposes_the_sessions_they_need()
    {
        var (vm, tab, executor) = await ShellAsync();
        var factory = (FakeFactory)vm.Context.Sessions.TryGet(tab.LastResult!.SourceSession!.Value)!.Factory;
        var disposedWhenAsked = new List<int>();
        executor.WhenReleaseAsked = () => disposedWhenAsked.Add(factory.DisposeCount);

        await vm.DisposeSessionsAsync();

        Assert.Equal(["r1t1"], executor.Released);
        Assert.Equal([0], disposedWhenAsked);
        Assert.Equal(1, factory.DisposeCount);
    }

    /// <summary>
    /// Disposing the sessions is the cleanup quit must do; closing a cursor is best-effort and is not waited for. With
    /// a release that has not answered, the disposal has already happened by the time the quit call returns — in
    /// the same synchronous stretch, as before releases existed — and the quit completes with the release still
    /// pending. Cut off by the disposal, the release then ends quietly and gives back its lease.
    /// </summary>
    [Fact]
    public async Task Quit_disposes_the_sessions_at_once_without_waiting_for_a_pending_release()
    {
        var (vm, tab, executor) = await ShellAsync();
        var session = vm.Context.Sessions.TryGet(tab.LastResult!.SourceSession!.Value)!;
        var factory = (FakeFactory)session.Factory;
        var leases = session.LeaseCount;
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        executor.ReleaseGate = pending.Task;

        var quit = vm.DisposeSessionsAsync().AsTask();

        Assert.Equal(["r1t1"], executor.Released);
        Assert.Equal(1, factory.DisposeCount);           // disposed before the call returned: nothing waited first
        await quit.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(pending.Task.IsCompleted);          // quit is over and the release is still pending
        Assert.Equal(leases + 1, session.LeaseCount);

        pending.SetException(new ObjectDisposedException("factory"));   // what a disposed transport does to it
        await vm.Context.Continuations.WhenReleased().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(leases, session.LeaseCount);        // the lease is given back
    }

    /// <summary>The starting step is best-effort and cannot stand in front of the disposal: a release that throws
    /// as it is asked for still ends in the sessions being disposed, and the quit completes without throwing.</summary>
    [Fact]
    public async Task Quit_disposes_the_sessions_when_a_release_throws_as_it_starts()
    {
        var (vm, tab, executor) = await ShellAsync();
        var factory = (FakeFactory)vm.Context.Sessions.TryGet(tab.LastResult!.SourceSession!.Value)!.Factory;
        executor.ReleaseThrows = new InvalidOperationException("boom");

        await vm.DisposeSessionsAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(["r1t1"], executor.Released);
        Assert.Equal(1, factory.DisposeCount);
    }

    /// <summary>Back pops a frame the pane no longer holds; the view then asks the shell to release what nothing
    /// holds (<see cref="ShellViewModel.ReleaseUnheldContinuations"/>), and the popped frame's token goes.</summary>
    [Fact]
    public async Task Back_through_the_shell_releases_the_popped_frames_token()
    {
        var (vm, tab, executor) = await ShellAsync();
        var shown = tab.LastResult!;
        tab.TakeReplacedByRun();
        tab.ReplaceResults([]);                          // a frame under it…
        tab.PushResults([shown]);                        // …and the token's set on top, as FK navigation pushes one
        tab.GoBack();
        await vm.Context.Continuations.WhenReleased();
        Assert.Empty(executor.Released);                 // Back itself does not sweep

        vm.ReleaseUnheldContinuations();                 // what the view calls after Back (ResultViewWiring)
        await vm.Context.Continuations.WhenReleased();

        Assert.Equal(["r1t1"], executor.Released);
        Assert.Null(shown.Continuation);
    }

    /// <summary>Removing a project drops its tabs from every list for good: their tokens are released while the
    /// sessions are still live, before the switch to the next project closes them.</summary>
    [Fact]
    public async Task Removing_a_project_releases_the_tokens_its_tabs_held()
    {
        var (vm, tab, executor) = await ShellAsync();
        var result = tab.LastResult!;
        tab.TakeReplacedByRun();

        Assert.True(await vm.RemoveCurrentProjectAsync(deleteFromDisk: false));
        await vm.Context.Continuations.WhenReleased();

        Assert.Equal(["r1t1"], executor.Released);
        Assert.Null(result.Continuation);
    }

    /// <summary>
    /// A real shell over the fake provider, in <c>current</c> — the most recent of two listed projects, so it can be
    /// removed — whose first tab has run one statement whose read continues by token (<c>r1t1</c>).
    /// </summary>
    private async Task<(ShellViewModel Vm, EditorTabViewModel Tab, TokenExecutor Executor)> ShellAsync()
    {
        Directory.CreateDirectory(_root);
        var recent = new FileRecentProjects(Path.Combine(_root, "recent.json"));
        foreach (var name in new[] { "other", "current" })   // current last, so it is the most recent
        {
            var dir = Path.Combine(_root, name);
            await new JsonProjectStore().CreateAsync(dir, name, CancellationToken.None);
            await recent.AddAsync(dir, CancellationToken.None);
        }

        var executor = new TokenExecutor { TotalRows = 25, TokensNameTheRun = true };
        var vm = new ShellViewModel(
            new FakeProvider { Executor = executor },
            new JsonProjectStore(), new JsonSessionStore(),
            new SqliteQueryLog(Path.Combine(_root, "shell-log.sqlite")),
            recent, new FakeSecretStore(), dialogs: new FakeDialogs(),
            settings: SettingsService.InMemory(new AppSettings
            {
                AutosaveMode = AutosaveMode.Off,
                ResultPageSize = Page,
                ResultFetchAllMaxRows = AppSettings.Defaults.ResultFetchAllMaxRows,
            }));
        await vm.ResumeLastProjectAsync(Path.Combine(_root, "fallback"));

        var conn = new ConnectionInfo { Id = Guid.NewGuid(), Name = "c", ProviderId = "postgres", Database = "app" };
        await vm.Connections.AddOrUpdateConnectionAsync(conn, password: null);
        var tab = vm.Workspace.Tabs[0];
        tab.ConnectionId = conn.Id;
        vm.Context.SelectedTab = tab;
        await vm.Execution.ExecuteAsync("select * from \"Items\"");
        Assert.Equal("r1t1", tab.LastResult?.Continuation);

        return (vm, tab, executor);
    }

    // ---- the pure decision ---------------------------------------------------------------------

    [Fact]
    public void Only_a_set_no_tab_holds_that_still_has_a_token_is_released()
    {
        var held = Set("a");
        var unheld = Set("b");
        var exhausted = Set(null);

        var plan = ContinuationReleases.Plan([held, unheld, exhausted], [held, Set("a")]);

        Assert.Equal([unheld], plan.Release);
        Assert.Equal([held], plan.Keep);   // an equal-looking set is not the same set: identity decides
    }

    private static ResultSetViewModel Set(string? token)
    {
        var result = new QueryResult(
            [new ColumnDescriptor("n", "N", typeof(int))], [], 0, TimeSpan.Zero, null, null, Truncated: token is not null)
        {
            Continuation = token,
        };

        return new ResultSetViewModel(result, "select 1", pageable: true);
    }

    /// <summary>An executor that keeps the interface's default <see cref="IQueryExecutor.ReleaseContinuationAsync"/>
    /// — DynamoDB's arrangement — and delegates everything else to a <see cref="TokenExecutor"/>.</summary>
    private sealed class DefaultRelease(TokenExecutor inner) : IQueryExecutor, IWraps
    {
        public TokenExecutor Inner => inner;

        public Task<IReadOnlyList<QueryResult>> ExecuteAsync(string sql, QueryOptions options, CancellationToken ct)
            => inner.ExecuteAsync(sql, options, ct);

        public Task<QueryResult> ExecuteContinuationAsync(string continuation, int maxRows, CancellationToken ct)
            => inner.ExecuteContinuationAsync(continuation, maxRows, ct);

        public Task<QueryResult> ExecutePageAsync(string pageSql, IReadOnlyList<QueryParameter> parameters, CancellationToken ct)
            => inner.ExecutePageAsync(pageSql, parameters, ct);

        public IAsyncEnumerable<RowBatch> StreamRowsAsync(string sql, QueryOptions options, CancellationToken ct)
            => inner.StreamRowsAsync(sql, options, ct);

        public Task<long?> CountAsync(string countSql, IReadOnlyList<QueryParameter> parameters, CancellationToken ct)
            => inner.CountAsync(countSql, parameters, ct);

        public Task<IReadOnlyList<QueryResult>> ExecuteWriteAsync(IReadOnlyList<SqlWriteCommand> commands, CancellationToken ct)
            => inner.ExecuteWriteAsync(commands, ct);
    }
}
