using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Media;
using Bearing.App.Input;
using Bearing.App.Results;
using Bearing.App.ViewModels;
using Bearing.Core.Workspace;
using static Bearing.App.Controls.Tokens;
using Avalonia.Controls.Primitives;

namespace Bearing.App.Controls;

public sealed partial class ResultView
{
    // Editable grids currently rendered (grid + its result) — used to re-tint rows after an in-place save.
    private readonly List<(DataGrid Grid, ResultSetViewModel Result)> _editableGrids = new();
    // Every rendered result set → its grid, so a grid command invoked without a keystroke (the command
    // palette) can find the grid owning the current selection. Rebuilt on every render.
    private readonly Dictionary<ResultSetViewModel, DataGrid> _gridsByResult = new();
    // One stats bar per rendered result set, re-synced whenever the selection changes.
    private readonly List<QuickStatsBar> _statsBars = new();

    /// <summary>
    /// The <see cref="ColumnLayout.Changed"/> handlers this render attached, so the next one can detach
    /// them. A layout outlives its grid — see the subscription site in <c>ResultView.Grid.cs</c>.
    /// </summary>
    private readonly List<(ColumnLayout Layout, Action Handler)> _layoutSubscriptions = new();

    /// <summary>Each grid's "filter or sort changed" handler, detached on rebuild like the layout's.</summary>
    private readonly List<(ResultFilterViewModel Filter, Action Handler)> _filterSubscriptions = new();
    // Result sets the user has collapsed in stacked view (keyed by VM reference; new runs reset it).
    private readonly HashSet<ResultSetViewModel> _collapsed = new();

    private void SyncStatsBars()
    {
        foreach (var bar in _statsBars) bar.Sync();
        foreach (var sync in _rowActionSyncs) sync();
    }

    /// <summary>Each edit toolbar's "show ＋ Add / Delete rows?" re-read, run on every selection change.</summary>
    private readonly List<Action> _rowActionSyncs = new();

    /// <summary>Re-render the whole dock: back bar, header, body, and the inspector pane beside them. Called
    /// on a new result assignment and on a view-mode flip — never merely to open/close the inspector or
    /// re-tint rows, both of which would lose the grids' scroll position.</summary>
    private void Rebuild()
    {
        // Detached before anything else: these point at grids this render is about to discard.
        foreach (var (layout, handler) in _layoutSubscriptions) layout.Changed -= handler;
        _layoutSubscriptions.Clear();
        foreach (var (filter, handler) in _filterSubscriptions) filter.ViewChanged -= handler;
        _filterSubscriptions.Clear();

        _editableGrids.Clear();
        _gridsByResult.Clear();
        _inlineLayout.Clear(ViewMode);
        _statsBars.Clear();
        _rowActionSyncs.Clear();
        _firstGrid = null;                    // re-captured as grids are built below (region-focus target)
        _selection.DropRestyleListeners();    // old cells are being discarded; they re-subscribe as they rebuild

        var results = _results;
        if (results is null || results.Count == 0) { Content = null; return; }

        if (IsInline)
        {
            Content = _inspector.Wrap(BuildInline(results));
            return;
        }

        var root = new DockPanel { LastChildFill = true };
        if (CanGoBack)
        {
            var back = ResultChrome.BackBar(() => GoBack?.Invoke());
            DockPanel.SetDock(back, Dock.Top);
            root.Children.Add(back);
        }

        // One toolbar row (docs/redesign SPEC §3.7): the pane's Layout dropdown and ✕ end the single result's
        // own meta row. Several sets each have a meta row of their own, so they get one slim row above them.
        var actions = ResultChrome.DockActions(
            ViewMode,
            mode =>
            {
                ViewMode = mode;               // triggers Rebuild (re-renders the dropdown's label)
                ViewModeChanged?.Invoke(mode); // persist on the VM
            },
            CloseRequested is null ? null : () => CloseRequested?.Invoke(),
            CloseTip(),
            ShowInlineRequested is null ? null : () => ShowInlineRequested?.Invoke());
        if (results.Count == 1)
        {
            root.Children.Add(BuildSetContainer(results[0], "Result", collapsible: false, capHeight: false, trailing: actions));
        }
        else
        {
            var header = ResultChrome.DockHeaderRow($"{results.Count} results", actions);
            DockPanel.SetDock(header, Dock.Top);
            root.Children.Add(header);
            root.Children.Add(BuildBody(results));
        }

        Content = _inspector.Wrap(root);
    }

    /// <summary>The ✕'s tooltip, naming whatever gesture is currently bound to view.toggleResults. Read from
    /// the live keymap so a user rebinding it in <c>keybindings.json</c> is told the truth; the dispatcher may
    /// not be wired yet (a bare ResultView in a test), in which case the button just says what it does.</summary>
    private string CloseTip()
        => _dispatcher?.Keymap.DisplayGesture(CommandIds.ViewToggleResults) is { } gesture
            ? $"Close results ({gesture})"
            : "Close results";

    /// <summary>An inline zone's layout (<see cref="InlineResultLayout.Build"/>).</summary>
    private Control BuildInline(IReadOnlyList<ResultSetViewModel> results) => InlineResultLayout.Build(results,
        new(CanGoBack ? () => GoBack?.Invoke() : null, ViewMode, mode => { ViewMode = mode; ViewModeChanged?.Invoke(mode); },
            _inlineLayout.ShowInPaneRequested is { } toPane ? () => toPane() : null,
            CloseRequested is null ? null : () => CloseRequested?.Invoke(), _inlineLayout.Caption, _inlineLayout.Notice),
        (set, label, collapsible, trailing) => BuildSetContainer(set, label, collapsible, capHeight: false, trailing: trailing),
        () => BuildBody(results));

    // ---- Body: single set, stacked, or tabbed ------------------------------------------------

    /// <summary>A tab's header: a grid's count is bound, so it follows a streamed batch and Load more instead of
    /// keeping the size the set had when the tab was built (0, for a set that was still being read).</summary>
    private static object TabHeader(int index, ResultSetViewModel result)
    {
        if (!result.Success || result.Columns.Count == 0) return ResultMetaText.TabHeader(index, result);
        var header = new TextBlock { DataContext = result };
        header.Bind(TextBlock.TextProperty,
            new Binding(nameof(ResultSetViewModel.CountBadge)) { StringFormat = ResultMetaText.TabHeaderFormat(index) });
        return header;
    }

    private Control BuildBody(IReadOnlyList<ResultSetViewModel> results)
    {
        if (results.Count == 1)
            return BuildSetContainer(results[0], "Result", collapsible: false, capHeight: false);

        if (ViewMode == ResultsViewMode.Tabbed)
        {
            var tabs = new TabControl { Padding = new Thickness(0) };
            for (var i = 0; i < results.Count; i++)
                tabs.Items.Add(new TabItem
                {
                    Header = TabHeader(i, results[i]),
                    Content = BuildSetContainer(results[i], null, collapsible: false, capHeight: false),
                });
            tabs.SelectedIndex = 0;
            return tabs;
        }

        // Stacked: every set vertically, with a draggable divider between them (#81). No outer ScrollViewer —
        // the sets share the pane through star rows and each grid scrolls internally, which is what lets one
        // set be given the space and the others a sliver.
        var built = new List<(ResultSetViewModel Result, Control Container)>(results.Count);
        ResultStackView? stack = null;
        for (var i = 0; i < results.Count; i++)
        {
            var result = results[i];
            built.Add((result, BuildSetContainer(
                result, $"Result {i + 1}", collapsible: true, capHeight: false,
                // Deferred: the stack does not exist until every container is built, and a chevron cannot be
                // clicked before then either.
                onCollapsed: collapsed => stack?.SetCollapsed(result, collapsed))));
        }
        stack = new ResultStackView(built);
        // Sets the user had already collapsed keep their space released across a re-render (a view-mode flip).
        foreach (var (result, _) in built)
            if (_collapsed.Contains(result)) stack.SetCollapsed(result, true);
        return stack;
    }

    /// <summary>"· Done · 157 ms" after the set's own meta — the run's total, bound because the meta row is built
    /// when the first set arrives and the run finishes later.</summary>
    private static void AddRunSummary(StackPanel left, ResultSetViewModel result)
    {
        var done = new TextBlock
        {
            Foreground = Res("Text.Dim"),
            FontSize = Metric("Font.Body"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 0, 0),
            DataContext = result,
        };
        done.Bind(TextBlock.TextProperty,
            new Binding(nameof(ResultSetViewModel.RunSummary)) { StringFormat = "· {0}" });
        done.Bind(Visual.IsVisibleProperty, new Binding(nameof(ResultSetViewModel.RunSummary))
        {
            Converter = Avalonia.Data.Converters.ObjectConverters.IsNotNull,
        });
        left.Children.Add(done);
    }

    /// <summary>A result set = meta row (Result · N rows · ms, optional collapse chevron) + its body.</summary>
    /// <param name="onCollapsed">Told whenever the chevron flips, so the stacked layout can release the
    /// set's share of the pane (#81). Null where nothing needs to know — a single set or a tab.</param>
    /// <param name="trailing">Inline: the zone's actions, put at the end of this meta row so a single-set zone
    /// has one header bar, not two.</param>
    private Control BuildSetContainer(
        ResultSetViewModel result, string? label, bool collapsible, bool capHeight,
        Action<bool>? onCollapsed = null, Control? trailing = null)
    {
        var body = BuildResultSet(result, out var grid);
        if (capHeight)
            body = new Border { Child = body, MaxHeight = 360 };

        var (chevron, chevronGlyph) = ResultChrome.Chevron(_collapsed.Contains(result), collapsible);

        var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(chevron);
        if (result.HasGrid)
            AddLiveMeta(left, result, label);
        else
        {
            left.Children.Add(new TextBlock
            {
                Text = ResultMetaText.Meta(label, result),
                Foreground = Res("Text.Dim"),
                FontSize = Metric("Font.Body"),
                VerticalAlignment = VerticalAlignment.Center,
            });
            AddRunSummary(left, result);
        }

        // Right of the meta row: Export (any grid result), then subtle edit controls for an editable result or
        // a read-only lock chip + reason for a locked one (design RESULTS_GRID §8). A non-grid result
        // (statement message / error) shows none of it.
        // Height reserved for the tallest state the row can take, so the commit group appearing cannot
        // re-measure the grid under the cell being edited (#60 — see ResultChrome.MetaRowContentHeight).
        var metaRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            MinHeight = ResultChrome.MetaRowContentHeight,
        };
        Grid.SetColumn(left, 0);
        // The Auto column is measured first, so on a narrow pane the meta text is what gives way — clipped at
        // its column instead of drawing on under Export / ＋ Add / Delete rows.
        left.ClipToBounds = true;
        metaRow.Children.Add(left);
        var right = InlineResultLayout.WithTrailing(BuildMetaActions(result, grid), trailing);
        if (right is not null)
        {
            Grid.SetColumn(right, 1);
            metaRow.Children.Add(right);
        }

        if (_collapsed.Contains(result)) body.IsVisible = false;

        if (collapsible)
            chevron.PointerPressed += (_, _) =>
            {
                var collapsed = !_collapsed.Remove(result);
                if (collapsed) _collapsed.Add(result);
                body.IsVisible = !collapsed;
                chevronGlyph.Data = ResultChrome.ChevronGeometry(collapsed);
                onCollapsed?.Invoke(collapsed);
            };

        var bar = new Border
        {
            Background = Res("Bg.Chrome"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            BorderBrush = SeparatorBrush,
            Padding = new Thickness(10, 5),
            Child = metaRow,
        };
        DockPanel.SetDock(bar, Dock.Top);

        var dock = new DockPanel { LastChildFill = true };
        dock.Children.Add(bar);
        if (result.HasGrid && grid is not null)
        {
            // The client-side filter bar (#106): collapsed until asked for, docked between the meta row and
            // the grid so it reads as part of this set.
            var filterBar = new ResultFilterBar(result.Filter);
            DockPanel.SetDock(filterBar, Dock.Top);
            dock.Children.Add(filterBar);
            body = WithEmptyState(body, result);
        }
        dock.Children.Add(body);
        return dock;
    }

    /// <summary>"Result · " (static) + a live "N rows · ms" bound to <see cref="ResultSetViewModel.MetaDetail"/>
    /// so the header count tracks infinite-scroll loads / count-on-demand, matching the status bar. A pageable
    /// set whose total is still unknown also gets a ∑ count button.</summary>
    private void AddLiveMeta(StackPanel left, ResultSetViewModel result, string? label)
    {
        left.Children.Add(new TextBlock
        {
            Text = $"{label ?? "Result"} · ",
            Foreground = Res("Text.Dim"),
            FontSize = Metric("Font.Body"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        var detail = new TextBlock
        {
            Foreground = Res("Text.Dim"),
            FontSize = Metric("Font.Body"),
            VerticalAlignment = VerticalAlignment.Center,
            DataContext = result,
        };
        detail.Bind(TextBlock.TextProperty, new Binding(nameof(ResultSetViewModel.MetaDetail)));
        left.Children.Add(detail);
        AddRunSummary(left, result);   // "· Done · 157 ms", right after the set's own count and time

        // "· 4 shown (filtered locally)" while a client-side filter is narrowing the rows (#106).
        var filtered = new TextBlock
        {
            Foreground = Res("Syntax.Func"),
            FontSize = Metric("Font.Body"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0),
            DataContext = result.Filter,
        };
        filtered.Bind(TextBlock.TextProperty,
            new Binding(nameof(ResultFilterViewModel.FooterText)) { StringFormat = "· {0}" });
        filtered.Bind(Visual.IsVisibleProperty,
            new Binding(nameof(ResultFilterViewModel.IsFiltered)));
        left.Children.Add(filtered);

        // Before the pageable-only buttons: a result that cannot be paged can still have hidden columns.
        AddHiddenColumnsMarker(left, result);

        if (result.IsPageable) AddPagingButtons(left, result);

        // ⌕ Filter, after ⤓ all (design v4 §2). Hidden while the bar is open — the bar is its own control.
        var filterBtn = ResultChrome.SubtleIconButton("Icon.Search", "Filter", "Filter and sort the loaded rows (Ctrl+F in the grid)");
        filterBtn.Margin = new Thickness(4, 0, 0, 0);
        filterBtn.DataContext = result.Filter;
        filterBtn.Bind(Visual.IsVisibleProperty, new Binding(nameof(ResultFilterViewModel.IsFilterOpen))
        {
            Converter = Avalonia.Data.Converters.BoolConverters.Not,
        });
        filterBtn.Click += (_, _) => result.Filter.Open();
        left.Children.Add(filterBtn);
    }

    private void AddPagingButtons(StackPanel left, ResultSetViewModel result)
    {
        var countBtn = ResultChrome.SubtleButton("∑ count", "Count all rows");
        countBtn.Margin = new Thickness(6, 0, 0, 0);
        countBtn.DataContext = result;
        countBtn.Bind(Visual.IsVisibleProperty, new Binding(nameof(ResultSetViewModel.CanCount)));
        countBtn.Click += async (_, _) => { if (CountTotal is { } f) await f(result); };
        left.Children.Add(countBtn);

        // ↓ all pages the result to the end in one action instead of scrolling for it. Bound to CanFetchAll, so it
        // retires by itself the moment the last page lands (whether it got there by scrolling or by this), and
        // never shows on a cut-short batch set, which has more rows but cannot page to them.
        var fetchAllBtn = ResultChrome.SubtleDownArrowButton("all", "Fetch every remaining row (Esc to stop)");
        fetchAllBtn.Margin = new Thickness(4, 0, 0, 0);
        fetchAllBtn.DataContext = result;
        fetchAllBtn.Bind(Visual.IsVisibleProperty, new Binding(nameof(ResultSetViewModel.CanFetchAll)));
        fetchAllBtn.Click += async (_, _) => { if (FetchAll is { } f) await f(result); };
        left.Children.Add(fetchAllBtn);
    }

    /// <summary>
    /// The grid with the "no loaded rows match" state laid over it (design v4 §6): shown only while filters
    /// leave no loaded row, pinned at the left under the header, with the way out next to it.
    /// </summary>
    private static Control WithEmptyState(Control body, ResultSetViewModel result)
    {
        var clear = ResultChrome.SubtleButton("Clear filters", "Clear every filter on this result");
        clear.Click += (_, _) => result.Filter.ClearAndClose();
        var message = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(ResultGridChrome.GutterWidth + 12, 36, 0, 0),
            DataContext = result.Filter,
        };
        message.Children.Add(new TextBlock
        {
            Text = "No loaded rows match these filters.",
            FontSize = Metric("Font.Body"),   // follows the chrome dial like the rest of the set's text
            Foreground = Res("Text.Muted"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        message.Children.Add(clear);
        message.Bind(Visual.IsVisibleProperty, new Binding(nameof(ResultFilterViewModel.IsEmptyResult)));

        var overlay = new Panel();
        overlay.Children.Add(body);
        overlay.Children.Add(message);
        return overlay;
    }

    /// <summary>
    /// "· 2 columns hidden" on the meta row (#118), visible only while something is hidden.
    /// <para>
    /// Not optional chrome. Exports and full copies deliberately carry hidden columns, so without this a
    /// grid narrowed an hour ago would produce a file with columns its own author had never seen — a hidden
    /// column may be an omission, but it must never be a silent one.
    /// </para>
    /// </summary>
    private static void AddHiddenColumnsMarker(StackPanel left, ResultSetViewModel result)
    {
        var marker = new TextBlock
        {
            Foreground = Res("Text.Faint"),
            FontSize = Metric("Font.Body"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0),
            DataContext = result,
        };
        marker.Bind(
            TextBlock.TextProperty,
            new Binding(nameof(ResultSetViewModel.HiddenColumnsText)) { StringFormat = "· {0}" });
        marker.Bind(
            Visual.IsVisibleProperty,
            new Binding(nameof(ResultSetViewModel.HiddenColumnsText))
            {
                Converter = Avalonia.Data.Converters.ObjectConverters.IsNotNull,
            });
        left.Children.Add(marker);
    }

    /// <summary>The meta row's right-hand actions: Export for every grid result, plus either the edit toolbar
    /// or the read-only lock chip. Null for a non-grid result.</summary>
    private Control? BuildMetaActions(ResultSetViewModel result, DataGrid? grid)
    {
        if (!result.HasGrid) return null;
        // Spacing, not margins: Export / ＋ Add / Delete rows touched each other once labels widened.
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
        actions.Children.Add(ResultExportButton.Build(format => Export?.Invoke(result, format) ?? Task.CompletedTask));
        // Edit controls last, so the commit group (Discard · Save) stays the rightmost thing on the row.
        if (result.IsEditable && grid is not null) actions.Children.Add(BuildEditToolbar(result, grid));
        else if (result.LockReason is { } lockReason) actions.Children.Add(ResultChrome.LockChip(lockReason));
        return actions;
    }

    private Control BuildEditToolbar(ResultSetViewModel result, DataGrid grid)
    {
        var toolbar = ResultEditToolbar.Build(
            result,
            onAddRow: () => AddRowTo(grid, result),
            onDelete: () => _selection.DeleteSelectedRows(grid, result),
            // Each of the three commits the open cell editor first (#147). The press that reaches these
            // buttons already moved focus off the grid, which commits on its own — but the same callbacks
            // are reached from the command palette, where nothing moved, and a save that reads a stale row
            // is the one outcome this path may not have.
            onSave: async () => { CommitOpenEdit(result); if (SaveChanges is { } f) await f(result); },
            onDiscard: async () => { CommitOpenEdit(result); if (DiscardChanges is { } f) await f(result); },
            onShowSql: async () => { CommitOpenEdit(result); if (ShowPendingSql is { } f) await f(result); },
            // With a selection only (SPEC §3.7) — except on a result with no rows, where nothing can be
            // selected and ＋ Add would otherwise be keyboard-only. Alt+Insert / Delete work either way.
            rowActionsVisible: () => _selection.HasSelection(result) || result.Rows.Count == 0,
            out var sync);
        _rowActionSyncs.Add(sync);
        return toolbar;
    }
}
