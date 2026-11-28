using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Threading;
using Bearing.App.Services;
using Bearing.App.ViewModels;
using Bearing.App.Views;
using Bearing.App.Workspace;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.VisualTree;
using Bearing.App.Theming;
using Bearing.Core.Data;
using Bearing.Core.Logging;
using Bearing.Core.Workspace;
using Bearing.Demo;
using Bearing.Sql;
using Xunit;
using Xunit.Abstractions;

namespace Bearing.App.Tests.Ui;

/// <summary>
/// Renders the screens that can only be judged by eye and writes them out as PNGs. Opt-in — set
/// <c>BEARING_UI_CAPTURE_DIR</c> to a directory and these run, otherwise they skip.
/// <para>
/// Not tests: they assert nothing, because what they are for is the part §4.3 says cannot be asserted. They
/// exist because "it builds and the tests pass" is no answer to a question about layout, and a picture is —
/// the stacked-results floor (#81) was wrong in a way only the capture showed.
/// </para>
/// </summary>
[Collection(UiTestCollection.Name)]
public class LookProbe
{
    private readonly UiTestSession _ui;
    private readonly ITestOutputHelper _out;

    public LookProbe(UiTestSession ui, ITestOutputHelper output)
    {
        _ui = ui;
        _out = output;
    }

    /// <summary>The directory to write into, or a skip when nobody asked for captures.</summary>
    private static string CaptureDir()
    {
        var dir = Environment.GetEnvironmentVariable("BEARING_UI_CAPTURE_DIR");
        Skip.If(string.IsNullOrWhiteSpace(dir), "set BEARING_UI_CAPTURE_DIR to render UI captures");
        Directory.CreateDirectory(dir!);
        return dir!;
    }

    /// <summary>Result sets of very different sizes — what the stack has to divide sensibly (#81).</summary>
    [SkippableFact]
    public Task StackedResults()
    {
        var dir = CaptureDir();
        return _ui.Run(() =>
        {
            var (window, _) = ResultsHarness.Show(Set("stores", 3), Set("payments", 240), Set("audit", 12));
            Write(window, dir, "stacked-results.png");
            window.Close();
        });
    }

    /// <summary>The divider between two result sets, at rest and under the pointer.</summary>
    [SkippableFact]
    public Task ResultDivider()
    {
        var dir = CaptureDir();
        return _ui.Run(() =>
        {
            var (window, view) = ResultsHarness.Show(Set("payments", 30), Set("stores", 30));
            Write(window, dir, "divider-rest.png");

            // Onto the seam, so the highlight and the grip are in the frame.
            var divider = view.GetVisualDescendants().OfType<Bearing.App.Controls.PaneDivider>().First();
            var at = divider.TranslatePoint(
                new Point(divider.Bounds.Width / 2, divider.Bounds.Height / 2), window);
            window.MouseMove(at!.Value);
            ResultsHarness.Pump(window);
            Write(window, dir, "divider-hover.png");

            // And mid-drag, where the accent is reserved for.
            window.MouseDown(at.Value, Avalonia.Input.MouseButton.Left);
            window.MouseMove(at.Value + new Vector(0, 30));
            ResultsHarness.Pump(window);
            Write(window, dir, "divider-drag.png");
            window.MouseUp(at.Value + new Vector(0, 30), Avalonia.Input.MouseButton.Left);
            window.Close();
        });
    }

    /// <summary>A whole demo run (#63): every result shape the view has to lay out, off the fixtures.</summary>
    [SkippableFact]
    public Task DemoRun()
    {
        var dir = CaptureDir();
        return _ui.Run(() =>
        {
            var sets = DemoRenderTests.Sets("select * from shop.store", [.. DemoCatalog.Run()]);
            var (window, _) = ResultsHarness.Show([.. sets]);
            Write(window, dir, "demo-run.png");
            window.Close();
        });
    }

    /// <summary>A demo session's first screen (#64): the connection, the welcome script, the empty state gone.</summary>
    [SkippableFact]
    public Task DemoSession()
    {
        var dir = CaptureDir();
        return _ui.Run(async () =>
        {
            using var shell = await ShellHarness.ShowAsync(nameof(DemoSession));
            // The real entry point, so the capture shows what a demo launch actually produces.
            await shell.Vm.StartDemoAsync(shell.ProjectDirectory, DemoMode.WelcomeScript);
            shell.Pump();
            Write(shell.Window, dir, "demo-session.png");
        });
    }

    /// <summary>
    /// The server activity panel (#101), off the demo's fixed backends: the two-line rows, the accent on the
    /// ones Bearing opened, and — in the second frame — the detail pane the 262px row could not carry.
    /// </summary>
    [SkippableFact]
    public Task ActivityPanel()
    {
        var dir = CaptureDir();
        return _ui.Run(async () =>
        {
            // The demo registry, exactly as App.axaml.cs builds it for a --demo launch: without it the demo
            // connection cannot resolve a provider, and the panel correctly reports a connection it never got.
            var providers = new DemoProvider(DemoExecutor.Default(
                sql => StatementSplitter.Split(sql).Select(span => span.Text).ToList()));
            using var shell = await ShellHarness.ShowAsync(nameof(ActivityPanel), providers);
            await shell.Vm.StartDemoAsync(shell.ProjectDirectory, DemoMode.WelcomeScript);
            shell.Pump();

            // The panel reads through an already-live session (§1.5) and never opens one itself, so the
            // capture has to connect the way a user does: by running something. The demo provider answers
            // without a socket.
            await shell.Vm.Execution.ExecuteAsync("select id, store_id, amount, note from shop.payment;");
            shell.Pump();

            shell.Vm.ShowPanel(SidePanel.Activity);
            await shell.Vm.Activity.RefreshAsync();
            shell.Pump();
            Write(shell.Window, dir, "activity-panel.png");

            // A row selected: the splitter and the detail pane appear, which is where everything the row
            // could not fit ends up.
            shell.Vm.Activity.Selected = shell.Vm.Activity.Backends.First(b => b.Backend.State == "idle in transaction");
            shell.Pump();
            Write(shell.Window, dir, "activity-panel-selected.png");
        });
    }

    /// <summary>The history panel's connection filter and its two groupings: by day, by connection, and
    /// narrowed to one connection.</summary>
    [SkippableFact]
    public Task HistoryPanel()
    {
        var dir = CaptureDir();
        return _ui.Run(async () =>
        {
            using var shell = await ShellHarness.ShowAsync(nameof(HistoryPanel));
            var prod = new ConnectionInfo
            {
                Id = Guid.NewGuid(), Name = "orders PROD", ProviderId = "postgres", Database = "orders",
                Environment = "prod", EnvironmentColor = "#E46876",
            };
            var staging = new ConnectionInfo
            {
                Id = Guid.NewGuid(), Name = "orders STAGING", ProviderId = "postgres", Database = "orders",
                Environment = "staging", EnvironmentColor = "#E6C384",
            };
            var local = new ConnectionInfo
            {
                Id = Guid.NewGuid(), Name = "local", ProviderId = "postgres", Database = "orders",
                Environment = "local", EnvironmentColor = "#7AA89F",
            };
            foreach (var c in new[] { prod, staging, local })
                await shell.Vm.Connections.AddOrUpdateConnectionAsync(c, null);

            var now = DateTimeOffset.Now;
            (ConnectionInfo On, double HoursAgo, string Sql, bool Ok)[] ran =
            [
                (local, 0.1, "select * from orders where status = 'open' order by created_at desc", true),
                (local, 0.4, "update orders set status = 'shipped' where id = 4211", true),
                (staging, 1.5, "select count(*) from order_lines group by order_id", true),
                (prod, 3, "select id, total from orders where customer_id = 77", true),
                (staging, 26, "alter table orders add column note text", true),
                (prod, 27, "select * from order where id = 1", false),
                (local, 50, "select version()", true),
                (prod, 75, "select status, count(*) from orders group by status", true),
            ];
            var log = shell.Vm.Context.QueryLog;
            var landed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var count = 0;
            log.Appended += _ => { if (Interlocked.Increment(ref count) == ran.Length) landed.TrySetResult(); };
            foreach (var r in ran.Reverse())   // oldest first, as a log fills
            {
                log.Append(new QueryLogEntry
                {
                    ExecutedAt = now.AddHours(-r.HoursAgo),
                    ProviderId = "postgres",
                    ConnectionName = r.On.Name,
                    ConnectionId = r.On.Id,
                    Database = "orders",
                    SqlText = r.Sql,
                    Duration = TimeSpan.FromMilliseconds(12),
                    RowCount = r.Ok ? 5 : 0,
                    Success = r.Ok,
                    ErrorMessage = r.Ok ? null : "syntax error at or near \"order\"",
                });
            }
            await landed.Task.WaitAsync(TimeSpan.FromSeconds(10));

            shell.Vm.ShowPanel(SidePanel.History);
            await shell.Vm.History.ReloadAsync(CancellationToken.None);
            shell.Pump();
            Write(shell.Window, dir, "history-by-day.png");

            shell.Vm.History.Grouping = HistoryGrouping.Connection;
            shell.Pump();
            Write(shell.Window, dir, "history-by-connection.png");

            shell.Vm.History.SelectedConnection = shell.Vm.History.ConnectionOptions.Single(o => o.Label == prod.Name);
            await shell.Vm.History.ReloadAsync(CancellationToken.None);
            shell.Pump();
            Write(shell.Window, dir, "history-one-connection.png");
        });
    }

    /// <summary>The confirmation for the two destructive actions (#101), which every one of them raises.</summary>
    [SkippableFact]
    public Task BackendConfirmations()
    {
        var dir = CaptureDir();
        return _ui.Run(() =>
        {
            var connection = DemoMode.Connection;
            var backend = DemoCatalog.Activity().First(b => b.State == "idle in transaction");

            foreach (var (kind, name) in new[]
                     {
                         (BackendActionKind.Cancel, "confirm-cancel-backend.png"),
                         (BackendActionKind.Terminate, "confirm-terminate-backend.png"),
                     })
            {
                var dialog = new ConfirmBackendActionDialog(new BackendAction(kind, connection, backend));
                dialog.Show();
                ResultsHarness.Pump(dialog);
                Write(dialog, dir, name);
                dialog.Close();
            }
        });
    }

    /// <summary>The connection dialog's safety group (#99 / #105): the write guard, read-only and the
    /// statement timeout read as one block under Encryption, with the note each combination produces.</summary>
    [SkippableFact]
    public Task ConnectionSafety()
    {
        var dir = CaptureDir();
        return _ui.Run(() =>
        {
            var dialog = new ConnectionDialog(existing: null, existingPassword: null,
                test: (_, _, _, _) => Task.FromResult(false));
            dialog.Show();
            ConnectionEditorProbe.Open(dialog, "Safety");
            Write(dialog, dir, "connection-safety-off.png");
            ConnectionEditorProbe.Open(dialog, "Environment");
            Write(dialog, dir, "connection-environment.png");

            // What the Production preset turns on, which is the state most connections that matter will be in.
            var production = dialog.GetVisualDescendants().OfType<Button>()
                .First(b => b.Content as string == "Production");
            production.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            ConnectionEditorProbe.Open(dialog, "Safety");
            Write(dialog, dir, "connection-safety-production.png");

            dialog.Close();
        });
    }

    /// <summary>The connection dialog's Test status row in each state it has: not tested, testing (with Stop),
    /// connected, and a failure with its wrapped error and Copy.</summary>
    [SkippableFact]
    public Task ConnectionTestStatusRow()
    {
        var dir = CaptureDir();
        return _ui.Run(() =>
        {
            var existing = new Bearing.Core.Data.ConnectionInfo
            {
                Id = Guid.NewGuid(), Name = "orders", ProviderId = "postgres",
                Host = "db.example", Port = 5432, Database = "orders", User = "app",
            };

            void Capture(string file, Action<TaskCompletionSource<bool>>? finish)
            {
                var answer = new TaskCompletionSource<bool>();
                var dialog = new ConnectionDialog(existing, "secret", test: (_, _, _, _) => answer.Task);
                dialog.Show();
                if (file != "connection-test-not-tested.png")
                {
                    dialog.FindControl<Button>("TestButton")!
                        .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                    if (finish is not null)
                    {
                        finish(answer);
                        // A result is held back for a moment before it shows; wait that out on real time.
                        var row = dialog.FindControl<Bearing.App.Controls.ConnectionTestStatusView>("TestStatus")!;
                        var deadline = DateTime.UtcNow.AddSeconds(5);
                        while (row.Status.Phase == Bearing.App.Connections.ConnectionTestPhase.Testing
                               && DateTime.UtcNow < deadline)
                        {
                            System.Threading.Thread.Sleep(20);
                            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                        }
                    }
                }
                Write(dialog, dir, file);
                dialog.Close();
            }

            Capture("connection-test-not-tested.png", null);
            Capture("connection-test-testing.png", null);
            Capture("connection-test-connected.png", a => a.SetResult(true));
            Capture("connection-test-failed.png", a => a.SetException(new InvalidOperationException(
                "28P01: password authentication failed for user \"app\". Failed to connect to 10.20.4.17:5432 "
                + "after trying the configured TLS mode; the server closed the connection during startup.")));
        });
    }

    /// <summary>
    /// The two schema-tree shapes (#132), off the demo's fixed catalog: simple mode with the long tail behind
    /// one bucket, and full mode with the schema level opened.
    /// </summary>
    [SkippableFact]
    public Task SchemaTreeShapes()
    {
        var dir = CaptureDir();
        return _ui.Run(async () =>
        {
            var providers = new DemoProvider(DemoExecutor.Default(
                sql => StatementSplitter.Split(sql).Select(span => span.Text).ToList()));
            using var shell = await ShellHarness.ShowAsync(nameof(SchemaTreeShapes), providers);
            await shell.Vm.StartDemoAsync(shell.ProjectDirectory, DemoMode.WelcomeScript);
            shell.Pump();

            var server = shell.Vm.Connections.ServerNodes.OfType<ServerNodeViewModel>().First();
            server.IsExpanded = true;
            await server.EnsureChildrenAsync();

            var database = server.Children.OfType<DatabaseNodeViewModel>().First();
            database.IsExpanded = true;
            await database.EnsureChildrenAsync();
            shell.Pump();
            Write(shell.Window, dir, "schema-tree-simple.png");

            shell.Vm.Connections.SchemaTreeMode = SchemaTreeMode.Full;
            shell.Pump();

            // Opened one level, which is the shape worth looking at: a schema and its groups.
            foreach (var node in database.Children.SelectMany(c => new[] { c }.Concat(c.Children)))
            {
                node.IsExpanded = true;
                await node.EnsureChildrenAsync();
            }
            shell.Pump();
            Write(shell.Window, dir, "schema-tree-full.png");
        });
    }

    /// <summary>The pinned row, selected and not — the two-row selection look (#67).</summary>
    [SkippableFact]
    public Task PinnedTabs()
    {
        var dir = CaptureDir();
        return _ui.Run(async () =>
        {
            using var shell = await ShellHarness.ShowAsync(nameof(PinnedTabs));
            var workspace = shell.Vm.Workspace;
            workspace.Tabs.Clear();
            var daily = workspace.NewTab("-- daily revenue");
            daily.DisplayName = "daily-revenue";
            var audit = workspace.NewTab("-- audit");
            audit.DisplayName = "audit-trail";
            foreach (var name in new[] { "scratch-1", "scratch-2", "scratch-3" })
                workspace.NewTab("-- x").DisplayName = name;

            workspace.SetPinned(daily, true);
            workspace.SetPinned(audit, true);
            workspace.SelectedTab = daily;
            shell.Pump();
            Write(shell.Window, dir, "pinned-selected.png");

            // The other row must stop drawing its own selection, which it cannot clear (a TabStrip is
            // always-selected) — so the `dormant` class is what has to do it.
            workspace.SelectedTab = workspace.UnpinnedTabs[1];
            shell.Pump();
            Write(shell.Window, dir, "pinned-unselected.png");
        });
    }

    /// <summary>Tagged and untagged tabs side by side, the active one untagged: their spacing has to match.</summary>
    [SkippableFact]
    public Task MixedTabs()
    {
        var dir = CaptureDir();
        return _ui.Run(async () =>
        {
            using var shell = await ShellHarness.ShowAsync(nameof(MixedTabs));
            var workspace = shell.Vm.Workspace;
            workspace.Tabs.Clear();
            async Task<Guid> Conn(string name, string hex)
            {
                var conn = new ConnectionInfo
                {
                    Id = Guid.NewGuid(), Name = name, ProviderId = "postgres", Database = "pagila",
                    Environment = name, EnvironmentColor = hex,
                };
                await shell.Vm.Connections.AddOrUpdateConnectionAsync(conn, password: null);
                return conn.Id;
            }
            var green = await Conn("dev", "#46A758");
            var amber = await Conn("staging", "#E3B457");
            var red = await Conn("prod", "#E5484D");
            Guid?[] tags = [green, amber, amber, null, null, null, red];
            EditorTabViewModel? active = null;
            for (var i = 0; i < tags.Length; i++)
            {
                var tab = workspace.NewTab("-- x");
                tab.DisplayName = $"scratch-{i + 1}";
                shell.Vm.Connections.SetTabConnection(tab, tags[i]);
                if (i == 4) active = tab;
            }
            shell.Vm.Context.SelectedTab = active;
            shell.Pump();
            Write(shell.Window, dir, "mixed-tabs.png");
        });
    }

    /// <summary>The schema tree, expanded onto a table's folders and its sizes (#46, #76, #71).</summary>
    [SkippableFact]
    public Task SchemaTree()
    {
        var dir = CaptureDir();
        return _ui.Run(async () =>
        {
            using var shell = await ShellHarness.ShowAsync(nameof(SchemaTree), new DemoProvider());
            await shell.Vm.StartDemoAsync(shell.ProjectDirectory, DemoMode.WelcomeScript);
            shell.Pump();

            // Server → database → payment, then its folders, which is the shape #46 added.
            var server = shell.Vm.Connections.ServerNodes.First();
            await Expand(server);
            var database = server.Children.First();
            await Expand(database);
            var payment = database.Children.First(n => n.Title.EndsWith("payment", StringComparison.Ordinal));
            await Expand(payment);
            foreach (var folder in payment.Children.Where(c => c.HasChildren || c.Children.Count > 0))
                folder.IsExpanded = true;
            shell.Pump();

            Write(shell.Window, dir, "schema-tree.png");
        });
    }

    /// <summary>Timestamps with their offsets, and a zone-less column badged (#77).</summary>
    [SkippableFact]
    public Task Timestamps()
    {
        var dir = CaptureDir();
        return _ui.Run(() =>
        {
            var (window, _) = ResultsHarness.Show(TimestampResult());
            Write(window, dir, "timestamps.png");
            window.Close();
        });
    }

    /// <summary>The same grid at two font sizes, which is what #52 made possible.</summary>
    [SkippableFact]
    public Task GridFontSize()
    {
        var dir = CaptureDir();
        return _ui.Run(() =>
        {
            Theming.FontScale.ApplyGrid(11);
            var (small, _) = ResultsHarness.Show(Set("payments", 12));
            Write(small, dir, "font-11.png");
            small.Close();

            Theming.FontScale.ApplyGrid(18);
            var (large, _) = ResultsHarness.Show(Set("payments", 12));
            Write(large, dir, "font-18.png");
            large.Close();

            Theming.FontScale.ApplyGrid(13);
        });
    }

    /// <summary>The connection dialog's encryption picker and what it warns about (#23).</summary>
    [SkippableFact]
    public Task ConnectionEncryption()
    {
        var dir = CaptureDir();
        return _ui.Run(() =>
        {
            var dialog = new Bearing.App.Views.ConnectionDialog(
                existing: null, existingPassword: null,
                test: (_, _, _, _) => Task.FromResult(false));
            dialog.Show();
            Pump(dialog);
            // A remote host, so the default is Require and the warning says what Require leaves open.
            if (dialog.FindControl<TextBox>("HostBox") is { } host) host.Text = "db.example.com";
            if (dialog.FindControl<TextBox>("DatabaseBox") is { } db) db.Text = "app";
            if (dialog.FindControl<TextBox>("UserBox") is { } user) user.Text = "reporting";
            Pump(dialog);
            Write(dialog, dir, "connection-general.png");

            ConnectionEditorProbe.Open(dialog, "Safety");
            Write(dialog, dir, "connection-tls.png");
            dialog.Close();
        });
    }

    /// <summary>The new settings rows: the two font dials, the display zone, and log redaction (#52, #77, #22).</summary>
    [SkippableFact]
    public Task Settings()
    {
        var dir = CaptureDir();
        return _ui.Run(async () =>
        {
            Bearing.Core.Workspace.SettingsCatalog.TimeZoneSuggestions = Bearing.App.Formatting.DisplayTimeZone.Available;
            Bearing.Core.Workspace.SettingsCatalog.TimeZoneValidator = Bearing.App.Formatting.DisplayTimeZone.IsKnown;
            Bearing.Core.Workspace.SettingsCatalog.TimeZoneDescriber = Bearing.App.Formatting.DisplayTimeZone.Describe;
            using var shell = await ShellHarness.ShowAsync(nameof(Settings));

            var settings = new Bearing.App.Views.SettingsWindow(shell.Vm.SettingsService);
            settings.Show();
            Pump(settings);

            // Searched rather than scrolled: the new rows are what this capture is for, and they sit below
            // the fold in a window that opens on "All".
            foreach (var (term, file) in new[]
                     {
                         ("font size", "settings-fonts.png"),
                         ("time zone", "settings-timezone.png"),
                         ("privacy", "settings-privacy.png"),
                     })
            {
                Search(settings, term);
                Pump(settings);
                Write(settings, dir, file);
            }

            // And the whole list, unfiltered, which is the only state that actually scrolls — the three
            // captures above narrow to a handful of rows, so the scrollbar never appears in them. Reported:
            // it sits on top of the rightmost text rather than beside it.
            Search(settings, "");
            Pump(settings);
            Write(settings, dir, "settings-full.png");
            settings.Close();
        });
    }

    /// <summary>A folded statement, and the gutter markers #74 was about.</summary>
    [SkippableFact]
    public Task FoldGutter()
    {
        var dir = CaptureDir();
        return _ui.Run(async () =>
        {
            using var shell = await ShellHarness.ShowAsync(nameof(FoldGutter));
            var editor = shell.Window.GetVisualDescendants().OfType<AvaloniaEdit.TextEditor>()
                .First(e => e.Name == "Editor");
            editor.Text = """
                select p.id, p.store_id, p.amount, p.note
                from shop.payment p
                join shop.store s on s.id = p.store_id
                where p.amount > 10
                order by p.amount desc;

                select id, name, active
                from shop.store
                where active;
                """;
            shell.Pump();
            Write(shell.Window, dir, "fold-gutter.png");
        });
    }

    /// <summary>Many tabs, so the strip's overflow scroller shows (#65).</summary>
    [SkippableFact]
    public Task TabStripOverflow()
    {
        var dir = CaptureDir();
        return _ui.Run(async () =>
        {
            using var shell = await ShellHarness.ShowAsync(nameof(TabStripOverflow));
            shell.Vm.Workspace.Tabs.Clear();
            foreach (var name in new[]
                     {
                         // One deliberately absurd name: the ellipsis is the thing to look at, and a strip of
                         // tidy short names would never show it. This is the shape that used to push every
                         // other tab off the edge on its own.
                         "quarterly-revenue-reconciliation-by-store-and-category-v7-FINAL",
                         "daily-revenue", "audit-trail", "store-health", "payment-recon", "customer-churn",
                         "index-bloat", "slow-queries", "scratch-1", "scratch-2", "scratch-3",
                     })
                shell.Vm.Workspace.NewTab($"-- {name}").DisplayName = name;
            shell.Vm.Workspace.SetPinned(shell.Vm.Workspace.Tabs[1], true);
            shell.Vm.Workspace.SelectedTab = shell.Vm.Workspace.Tabs[^1];
            // Narrow enough that the chevron is certainly in the picture, since the chevron and its count are
            // what this capture now exists to show.
            shell.Window.Width = 900;
            shell.Pump();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            shell.Pump();

            Write(shell.Window, dir, "tab-overflow.png");
        });
    }

    /// <summary>
    /// The same strip with the <b>first</b> tab selected, so it is at offset 0 and the long name is on screen.
    /// <para>
    /// A separate capture because <see cref="TabStripOverflow"/> selects the last tab — which is the honest
    /// thing for showing the chevron, and scrolls the long name off the left edge, so the ellipsis it exists
    /// to demonstrate is not in the picture. Two questions, two pictures.
    /// </para>
    /// </summary>
    [SkippableFact]
    public Task TabNameEllipsis()
    {
        var dir = CaptureDir();
        return _ui.Run(async () =>
        {
            using var shell = await ShellHarness.ShowAsync(nameof(TabNameEllipsis));
            shell.Vm.Workspace.Tabs.Clear();
            foreach (var name in new[]
                     {
                         "quarterly-revenue-reconciliation-by-store-and-category-v7-FINAL",
                         "daily-revenue", "audit-trail", "store-health", "payment-recon", "customer-churn",
                         "index-bloat", "slow-queries", "scratch-1", "scratch-2", "scratch-3",
                     })
                shell.Vm.Workspace.NewTab($"-- {name}").DisplayName = name;
            shell.Vm.Workspace.SelectedTab = shell.Vm.Workspace.Tabs[0];
            shell.Window.Width = 900;
            shell.Pump();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            shell.Pump();

            Write(shell.Window, dir, "tab-name-ellipsis.png");
        });
    }

    /// <summary>
    /// A grid with two columns frozen and one hidden (#118) — the state the header menu produces.
    /// <para>
    /// The menu itself is not in the frame: a <c>MenuFlyout</c> opens in its own popup top-level, which is
    /// not part of the window's visual tree and so not part of its captured frame. What is worth looking at
    /// anyway is the *outcome* — where the frozen seam falls, and whether the hidden column's absence is
    /// visible on the meta row rather than silent.
    /// </para>
    /// </summary>
    [SkippableFact]
    public Task FrozenAndHiddenColumns()
    {
        var dir = CaptureDir();
        return _ui.Run(() =>
        {
            var (window, view) = ResultsHarness.Show(WideResult());
            Write(window, dir, "columns-plain.png");

            var layout = view.Results![0].ColumnLayout;
            layout.Freeze(2);          // id + customer stay put
            layout.Hide(4);            // note goes away
            Pump(window);
            Write(window, dir, "columns-frozen-hidden.png");

            // Scrolled to the far right, which is the only state where freezing shows anything at all: the
            // unscrolled grid above cannot say whether the first two columns are pinned or merely first.
            // ScrollIntoView, not a ScrollViewer offset: the DataGrid owns its horizontal offset and
            // recomputes it during layout, so assigning the offset directly is undone before the frame is
            // captured (it was, and the capture showed an unscrolled grid).
            var grid = view.GetVisualDescendants().OfType<DataGrid>().First();
            var firstRow = grid.ItemsSource!.Cast<object>().First();
            grid.ScrollIntoView(firstRow, grid.Columns[^1]);
            Pump(window);
            Write(window, dir, "columns-frozen-scrolled.png");
            window.Close();
        });
    }

    /// <summary>
    /// The write confirmation with row counts on it (#112, #100) — the three states side by side, which is
    /// the whole point of the feature and the one screen a number that reads wrong would be worst on.
    /// </summary>
    [SkippableFact]
    public Task WriteConfirmationCounts()
    {
        var dir = CaptureDir();
        return _ui.Run(() =>
        {
            var dialog = new Bearing.App.Views.ConfirmWriteDialog(BatchConfirmation());
            dialog.Show();
            Pump(dialog);
            Write(dialog, dir, "write-confirm-counts.png");
            dialog.Close();
        });
    }

    /// <summary>The pending-edits SQL window (#114) and the audit export dialog (#113), both new windows.</summary>
    [SkippableFact]
    public Task NewWindows()
    {
        var dir = CaptureDir();
        return _ui.Run(() =>
        {
            var pending = new Bearing.App.Views.PendingEditsSqlWindow(EditsConfirmation());
            pending.Show();
            Pump(pending);
            Write(pending, dir, "pending-edits-sql.png");
            pending.Close();

            var export = new Bearing.App.Views.AuditExportDialog(
                ["production", "staging", "local"], ["Production", "Staging", "Local"]);
            export.Show();
            Pump(export);
            Write(export, dir, "audit-export.png");
            export.Close();
        });
    }

    /// <summary>A submitted batch carrying all three impact states, plus a read that shares the batch.</summary>
    private static Bearing.App.Services.WriteConfirmation BatchConfirmation()
    {
        const string sql = """
            select count(*) from shop.rental where returned_at is null;
            delete from shop.rental where returned_at < '2019-01-01';
            update shop.store set active = false;
            delete from shop.payment p using shop.rental r where r.id = p.rental_id and r.id > 10;
            """;
        var statements = WriteGuard.Describe(sql);
        var impacts = new Dictionary<int, Bearing.App.Services.RowImpact>
        {
            // A count that came back, #100's whole-table warning, and a count nobody could take — the
            // multi-table DELETE is declined by the reducer, so it carries no impact at all.
            [1] = new("DELETE", "shop.rental", 3412, EveryRow: false),
            [2] = new("UPDATE", "shop.store", null, EveryRow: true),
            [3] = new("DELETE", "shop.payment", null, EveryRow: false),
        };
        return Bearing.App.Services.WriteConfirmation.ForBatch(Production(), statements, impacts);
    }

    /// <summary>The generated DML for a couple of inline edits, as a grid save would build it.</summary>
    private static Bearing.App.Services.WriteConfirmation EditsConfirmation()
        => Bearing.App.Services.WriteConfirmation.ForEdits(Production(), [
            new("UPDATE", "update shop.store set name = 'Riverside', active = true where id = 4;", true),
            new("UPDATE", "update shop.store set name = 'Hilltop' where id = 7;", true),
            new("INSERT", "insert into shop.store (name, active) values ('Docklands', true);", true),
            new("DELETE", "delete from shop.store where id = 12;", true),
        ]);

    /// <summary>A guarded connection, so the extra warning line is in the frame too.</summary>
    private static ConnectionInfo Production() => new()
    {
        Id = Guid.NewGuid(),
        Name = "production",
        ProviderId = "postgres",
        Database = "app",
        Environment = "Production",
        EnvironmentColor = "#C4746E",
        RequireWriteConfirmation = true,
    };

    /// <summary>
    /// A result too wide for the window, which is what freezing is for — a grid whose columns all fit shows
    /// nothing whether they are frozen or not.
    /// </summary>
    private static ResultSetViewModel WideResult()
    {
        var columns = new[]
        {
            new ColumnDescriptor("id", "int4", typeof(int)),
            new ColumnDescriptor("customer", "text", typeof(string)),
            new ColumnDescriptor("store", "text", typeof(string)),
            new ColumnDescriptor("amount", "numeric", typeof(decimal)),
            new ColumnDescriptor("note", "text", typeof(string)),
            new ColumnDescriptor("clerk", "text", typeof(string)),
            new ColumnDescriptor("channel", "text", typeof(string)),
            new ColumnDescriptor("settled", "bool", typeof(bool)),
            new ColumnDescriptor("payment_reference", "text", typeof(string)),
            new ColumnDescriptor("billing_address", "text", typeof(string)),
            new ColumnDescriptor("shipping_address", "text", typeof(string)),
            new ColumnDescriptor("processor_response", "text", typeof(string)),
            new ColumnDescriptor("settlement_batch", "text", typeof(string)),
            new ColumnDescriptor("reconciled_by", "text", typeof(string)),
        };
        var rows = Enumerable.Range(1, 24).Select(i => new object?[]
        {
            i, $"customer-{i:00}", i % 2 == 0 ? "Riverside" : "Hilltop", 10.99m * i,
            i % 3 == 0 ? null : $"note for row {i}", $"clerk-{i % 4}", i % 2 == 0 ? "web" : "counter",
            i % 5 != 0,
            $"PAY-2026-{i:0000}-RIV", $"{100 + i} Riverside Terrace, Docklands",
            $"{200 + i} Hilltop Crescent, Northgate", i % 4 == 0 ? "declined: do not honour" : "approved",
            $"BATCH-{i / 5:00}", $"reconciler-{i % 3}",
        }).ToList();
        var result = new QueryResult(columns, rows, rows.Count, TimeSpan.FromMilliseconds(31), null, null, false);
        return new ResultSetViewModel(result, "select * from shop.payment_wide", pageable: false);
    }

    private static async Task Expand(Bearing.App.ViewModels.SchemaNodeViewModel node)
    {
        node.IsExpanded = true;
        await node.EnsureChildrenAsync();
    }

    /// <summary>Type into the settings window's search box, which is how its rows are filtered.</summary>
    private static void Search(Avalonia.Controls.Window settings, string term)
    {
        var box = settings.GetVisualDescendants().OfType<TextBox>()
            .First(t => t.PlaceholderText?.StartsWith("Search", StringComparison.Ordinal) == true);
        box.Text = term;
    }

    private static void Pump(Avalonia.Controls.Window window)
    {
        for (var i = 0; i < 3; i++)
        {
            window.UpdateLayout();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs(Avalonia.Threading.DispatcherPriority.Loaded);
        }
    }

    /// <summary>A result with a timestamptz, a zone-less timestamp and a timetz side by side.</summary>
    private static ResultSetViewModel TimestampResult()
    {
        var columns = new[]
        {
            new ColumnDescriptor("id", "int4", typeof(int)),
            new ColumnDescriptor("paid_at", "timestamp with time zone", typeof(DateTime)),
            new ColumnDescriptor("booked_on", "timestamp without time zone", typeof(DateTime)),
            new ColumnDescriptor("cutoff", "time with time zone", typeof(DateTimeOffset)),
        };
        var rows = new List<object?[]>();
        for (var i = 1; i <= 6; i++)
            rows.Add([
                i,
                new DateTime(2026, 8, 26, 12 + i, 15, 0, DateTimeKind.Utc).AddTicks(3_729_580),
                new DateTime(2026, 8, 26, 9, 0, 0, DateTimeKind.Unspecified).AddHours(i),
                new DateTimeOffset(1, 1, 2, 17, 30, 0, TimeSpan.FromHours(2)),
            ]);
        var result = new QueryResult(columns, rows, rows.Count, TimeSpan.FromMilliseconds(12), null, null, false);
        return new ResultSetViewModel(result, "select id, paid_at, booked_on, cutoff from shop.payment",
            pageable: false);
    }

    /// <summary>
    /// Where a script was last run: the Scripts panel's dim trailer and accent icon for a script a tab holds,
    /// and the server row's "Recent scripts" submenu. The menu frames are the popups' own surfaces — a
    /// headless popup is its own top level, so it is not in the window's frame.
    /// </summary>
    [SkippableFact]
    public Task ScriptUses()
    {
        var dir = CaptureDir();
        return _ui.Run(async () =>
        {
            var providers = new DemoProvider(DemoExecutor.Default(
                sql => StatementSplitter.Split(sql).Select(span => span.Text).ToList()));
            using var shell = await ShellHarness.ShowAsync(nameof(ScriptUses), providers);
            await shell.Vm.StartDemoAsync(shell.ProjectDirectory, DemoMode.WelcomeScript);
            shell.Pump();

            var scripts = shell.Vm.ScriptsDirectory!;
            async Task<string> Script(string name)
            {
                var path = Path.Combine(scripts, name);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllTextAsync(path, "select id, store_id, amount from shop.payment;");
                return path;
            }
            var daily = await Script("daily_totals.sql");
            var monthly = await Script(Path.Combine("Reports", "monthly_revenue.sql"));
            await Script("never_run_here.sql");
            shell.Vm.Scripts.RefreshScripts();

            // Run two of them the way a user does, so the log links each run to its file.
            foreach (var path in new[] { monthly, daily })
            {
                await shell.Vm.Workspace.OpenScriptInNewTabAsync(path);
                await shell.Vm.Execution.ExecuteAsync("select id, store_id, amount from shop.payment;");
            }
            // The log writes on its own thread and tells the panel afterwards.
            await Task.Delay(500);
            shell.Pump();
            // One left open, one closed: the two icon states.
            shell.Vm.Workspace.Tabs.Remove(shell.Vm.Workspace.Tabs.Single(t => t.ScriptPath == monthly));

            shell.Vm.ShowPanel(SidePanel.Scripts);
            shell.Pump();
            Write(shell.Window, dir, "script-uses-panel.png");
            // And with room for the whole trailer: the default width trims it.
            var width = shell.Vm.SidePaneWidth;
            shell.Vm.SidePaneWidth = 380;
            shell.Pump();
            Write(shell.Window, dir, "script-uses-panel-wide.png");
            shell.Vm.SidePaneWidth = width;

            // The server row's menu, asked for the way a user asks.
            shell.Vm.ShowPanel(SidePanel.Schema);
            shell.Pump();
            var server = shell.Vm.Connections.ServerNodes.First();
            var row = shell.Window.GetVisualDescendants().OfType<DockPanel>()
                .First(d => ReferenceEquals(d.DataContext, server) && d.ContextMenu is not null);
            var at = row.TranslatePoint(new Point(40, row.Bounds.Height / 2), shell.Window)!.Value;
            shell.Window.MouseDown(at, Avalonia.Input.MouseButton.Right);
            shell.Window.MouseUp(at, Avalonia.Input.MouseButton.Right);
            shell.Pump();
            await Task.Delay(300);
            shell.Pump();

            var menu = row.ContextMenu!;
            var recent = menu.Items.OfType<MenuItem>()
                .First(m => Equals(m.Tag, Bearing.App.Controls.SidebarView.RecentScriptsTag));
            _out.WriteLine($"menu open: {menu.IsOpen}; recent scripts: " +
                string.Join(" | ", recent.Items.OfType<MenuItem>().Select(m => (m.Header as TextBlock)?.Text ?? m.Header)));
            WritePopup(menu, dir, "script-uses-server-menu.png");
            recent.Open();
            shell.Pump();
            if (recent.Items.OfType<MenuItem>().FirstOrDefault() is { } first)
                WritePopup(first, dir, "script-uses-recent-menu.png");
            menu.Close();
        });
    }

    /// <summary>
    /// The right-click menus: the results grid's real <c>MenuFlyout</c> with its "Copy as" submenu open, and a
    /// XAML-style <c>ContextMenu</c> (the sidebar's kind) holding every row shape — gesture, tick icon, disabled,
    /// separator, danger — since the two use different presenters.
    /// </summary>
    [SkippableFact]
    public Task ContextMenus()
    {
        var dir = CaptureDir();
        return _ui.Run(() =>
        {
            var result = ResultsHarness.ForeignKeyResult([[1, 7, "one"], [2, 8, "two"]], editable: true);
            var (window, view) = ResultsHarness.Show(result);
            var grid = ResultsHarness.Grid(view);
            var flyout = Assert.IsType<MenuFlyout>(grid.ContextFlyout);
            flyout.ShowAt(grid);
            Pump(window);
            var items = flyout.Items.OfType<MenuItem>().ToList();
            if (items.FirstOrDefault() is { } first) WritePopup(first, dir, "menu-results.png");
            if (items.FirstOrDefault(i => (i.Header as string) == "Copy as") is { } copyAs)
            {
                copyAs.Open();
                Pump(window);
                if (copyAs.Items.OfType<MenuItem>().FirstOrDefault() is { } sub)
                    WritePopup(sub, dir, "menu-results-submenu.png");
            }
            flyout.Hide();

            var tick = new TextBlock { Text = "✓" };
            var danger = new MenuItem { Header = "Delete connection…" };
            danger.Classes.Add("danger");
            var menu = new ContextMenu
            {
                Items =
                {
                    new MenuItem { Header = "Connect" },
                    new MenuItem { Header = "New query tab", InputGesture = Avalonia.Input.KeyGesture.Parse("Ctrl+T") },
                    new MenuItem { Header = "Copy connection", InputGesture = Avalonia.Input.KeyGesture.Parse("Ctrl+Shift+C") },
                    new MenuItem { Header = "Paste connection", IsEnabled = false },
                    new Separator(),
                    new MenuItem { Header = "Simple layout", Icon = tick },
                    new MenuItem { Header = "Full layout" },
                    new MenuItem { Header = "Recent scripts", Items = { new MenuItem { Header = "daily_totals.sql" } } },
                    new Separator(),
                    danger,
                },
            };
            menu.Open(grid);
            Pump(window);
            if (menu.Items.OfType<MenuItem>().FirstOrDefault() is { } top) WritePopup(top, dir, "menu-context.png");
            // The hover row and the danger row's hover, under a real pointer.
            foreach (var (row, name) in new[] { (menu.Items[1], "menu-context-hover.png"), (danger, "menu-context-danger.png") })
            {
                if (row is not MenuItem item || item.TranslatePoint(new Point(40, item.Bounds.Height / 2), window) is not { } at)
                    continue;
                window.MouseMove(at, Avalonia.Input.RawInputModifiers.None);
                Pump(window);
                WritePopup(item, dir, name);
            }
            menu.Close();
            window.Close();
        });
    }

    /// <summary>Write the frame of the popup a visual lives in.</summary>
    private void WritePopup(Visual inside, string dir, string name)
    {
        if (TopLevel.GetTopLevel(inside) is not { } popup) { _out.WriteLine($"{name}: no popup surface"); return; }
        popup.UpdateLayout();
        using var frame = popup.CaptureRenderedFrame();
        if (frame is null) { _out.WriteLine($"{name}: nothing rendered"); return; }
        var path = Path.Combine(dir, name);
        frame.Save(path);
        _out.WriteLine($"wrote {path}");
    }

    private void Write(Avalonia.Controls.Window window, string dir, string name)
    {
        var path = Path.Combine(dir, name);
        FrameCapture.Dump(window, path);
        _out.WriteLine($"wrote {path}");
    }

    private static ResultSetViewModel Set(string column, int rows)
    {
        var data = Enumerable.Range(1, rows).Select(i => new object?[] { i, $"{column}-{i}" }).ToList();
        var result = new QueryResult(
            [new ColumnDescriptor("id", "int4", typeof(int)), new ColumnDescriptor(column, "text", typeof(string))],
            data, data.Count, TimeSpan.FromMilliseconds(9), null, null, false);
        return new ResultSetViewModel(result, $"select * from {column}", pageable: false);
    }
}
