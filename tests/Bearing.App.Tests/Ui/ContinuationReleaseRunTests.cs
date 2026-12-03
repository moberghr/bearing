using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using Bearing.App.Controls;
using Bearing.App.ViewModels;
using Bearing.Core.Data;
using Bearing.Core.Workspace;
using Xunit;
using static Bearing.App.Tests.ContinuationPagingTests;

namespace Bearing.App.Tests.Ui;

/// <summary>
/// A re-run through the real Run path releases the server paging token (an Elasticsearch / OpenSearch SQL cursor)
/// of the result it replaced (spec 2026-12-03-close-search-cursors, D4). The view-model tests drive that sweep by
/// hand; this is the one place the production arrangement runs whole: F5 → <c>InlineResultsCoordinator.RunAsync</c>,
/// which takes the run's replaced frames only after the run returns, and the run's sweep posted behind that at
/// <see cref="DispatcherPriority.ContextIdle"/> (<c>ContinuationReleases.PostBehindSettling</c>). A sweep at the
/// run's own end would find the replaced result still held and release nothing.
/// </summary>
[Collection(UiTestCollection.Name)]
public class ContinuationReleaseRunTests
{
    private readonly UiTestSession _ui;

    public ContinuationReleaseRunTests(UiTestSession ui) => _ui = ui;

    [Fact]
    public Task A_rerun_releases_the_replaced_results_token_and_keeps_its_own() => _ui.Run(async () =>
    {
        var executor = new TokenExecutor { TotalRows = 250, TokensNameTheRun = true };
        using var shell = await ShellHarness.ShowAsync(
            nameof(A_rerun_releases_the_replaced_results_token_and_keeps_its_own), new FakeProvider { Executor = executor });
        shell.Vm.SettingsService.Update(s => s with { ResultsPlacement = ResultsPlacement.Pane });
        var conn = new ConnectionInfo { Id = Guid.NewGuid(), Name = "search", ProviderId = "postgres", Database = "app" };
        await shell.Vm.Connections.AddOrUpdateConnectionAsync(conn, password: null);
        var tab = shell.Vm.Workspace.Tabs[0];
        tab.ConnectionId = conn.Id;
        shell.Vm.Context.SelectedTab = tab;
        shell.Pump();
        var editor = shell.Window.GetVisualDescendants().OfType<TextEditor>().First(e => e.Name == "Editor");
        editor.TextArea.Focus();
        editor.Text = "select * from items;";
        editor.CaretOffset = 3;
        shell.Pump();
        Assert.True(editor.TextArea.IsKeyboardFocusWithin);

        PressF5(shell);
        await WaitFor(shell, () => !tab.IsRunning && tab.LastResult?.Continuation == "r1t1");
        var first = tab.LastResult!;
        Assert.Equal("r1t1", first.Continuation);
        Assert.Empty(executor.Released);

        PressF5(shell);
        await WaitFor(shell, () => !tab.IsRunning && tab.LastResult?.Continuation == "r2t1");
        Assert.Equal(2, executor.ExecuteCalls);
        // The run is over and its caller has settled the tab; the posted sweep runs once the dispatcher is idle.
        await WaitFor(shell, () => executor.Released.Count > 0);
        await shell.Vm.Context.Continuations.WhenReleased().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(["r1t1"], executor.Released);
        Assert.Null(first.Continuation);
        Assert.Equal("r2t1", tab.LastResult!.Continuation);   // the run's own result keeps its token
    });

    /// <summary>
    /// Back clicked on the pane's Back bar — the control a user presses, which ends in the view's Back
    /// (<c>ResultViewWiring.GoBackAsync</c>) — pops a frame holding a token, and the view then asks the shell to
    /// release what nothing holds: the popped frame's token goes. The frames are put on the tab with the call FK
    /// navigation ends in (<see cref="EditorTabViewModel.PushResults"/>): real FK navigation needs a schema with
    /// foreign keys, which the fake provider does not have. A tab switch away and back redraws the pane, as it
    /// would be drawn after a navigation, so its Back bar is there to click.
    /// </summary>
    [Fact]
    public Task Back_on_the_panes_back_bar_releases_the_popped_frames_token() => _ui.Run(async () =>
    {
        var executor = new TokenExecutor { TotalRows = 250, TokensNameTheRun = true };
        using var shell = await ShellHarness.ShowAsync(
            nameof(Back_on_the_panes_back_bar_releases_the_popped_frames_token), new FakeProvider { Executor = executor });
        shell.Vm.SettingsService.Update(s => s with { ResultsPlacement = ResultsPlacement.Pane });
        var conn = new ConnectionInfo { Id = Guid.NewGuid(), Name = "search", ProviderId = "postgres", Database = "app" };
        await shell.Vm.Connections.AddOrUpdateConnectionAsync(conn, password: null);
        var tab = shell.Vm.Workspace.Tabs[0];
        tab.ConnectionId = conn.Id;
        shell.Vm.Context.SelectedTab = tab;
        shell.Pump();
        var editor = shell.Window.GetVisualDescendants().OfType<TextEditor>().First(e => e.Name == "Editor");
        editor.TextArea.Focus();
        editor.Text = "select * from items;";
        editor.CaretOffset = 3;
        shell.Pump();
        Assert.True(editor.TextArea.IsKeyboardFocusWithin);

        PressF5(shell);
        await WaitFor(shell, () => !tab.IsRunning && tab.LastResult?.Continuation == "r1t1");
        var navigated = tab.LastResult!;
        // The run's own sweep, posted at ContextIdle, runs here — before Back — and finds the set still held.
        Dispatcher.UIThread.RunJobs(DispatcherPriority.SystemIdle);
        shell.Pump();
        await shell.Vm.Context.Continuations.WhenReleased().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Empty(executor.Released);

        // The run also placed its set in a zone (kept while the pane shows): taken away, as a zone's ✕ does, so the
        // pane's frame is the set's only holder — as it is for a frame FK navigation pushed onto the pane.
        Assert.NotEmpty(tab.InlineZones);
        foreach (var zone in tab.InlineZones.ToList())
        {
            Assert.True(tab.RemoveInlineZone(zone.Id));
        }
        tab.ReplaceResults([]);                          // a frame under it…
        tab.PushResults([navigated]);                    // …and the token's set on top, as FK navigation pushes one
        shell.Vm.Workspace.NewTab("select 42;");
        shell.Pump();
        shell.Vm.Context.SelectedTab = tab;
        shell.Pump();
        var pane = InlineResultsTests.PaneResults(shell);
        Assert.True(pane.CanGoBack);
        Assert.Empty(executor.Released);

        InlineResultsTests.Click(BackBar(pane));
        await WaitFor(shell, () => executor.Released.Count > 0);
        await shell.Vm.Context.Continuations.WhenReleased().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(tab.CanGoBack);                     // Back ran: the navigated frame is popped
        Assert.Empty(tab.Results);
        Assert.Equal(["r1t1"], executor.Released);
        Assert.Null(navigated.Continuation);
    });

    /// <summary>The pane's Back bar button (<c>ResultChrome.BackBar</c>): the one whose label reads "Back".</summary>
    private static Button BackBar(ResultView pane)
        => pane.GetVisualDescendants().OfType<Button>()
            .Single(b => b.Content is StackPanel label && label.Children.OfType<TextBlock>().Any(t => t.Text == "Back"));

    private static void PressF5(ShellHarness shell)
    {
        shell.Window.KeyPress(Key.F5, RawInputModifiers.None, PhysicalKey.F5, null);
        shell.Window.KeyRelease(Key.F5, RawInputModifiers.None, PhysicalKey.F5, null);
    }

    /// <summary>Execution is async: let the dispatcher run every priority, idle ones included, until
    /// <paramref name="done"/> holds or about three seconds pass.</summary>
    private static async Task WaitFor(ShellHarness shell, Func<bool> done)
    {
        for (var i = 0; i < 150 && !done(); i++)
        {
            await Task.Delay(20);
            Dispatcher.UIThread.RunJobs(DispatcherPriority.SystemIdle);
            shell.Pump();
        }
        shell.Pump();
    }
}
