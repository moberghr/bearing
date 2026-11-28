using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Bearing.App.Controls;
using Bearing.App.Theming;
using Bearing.Core.Data;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using Xunit;

namespace Bearing.App.Tests.Ui;

/// <summary>
/// The editor's action rail (#130), on the real shell: present, labelled with the live keymap's gestures from the
/// first frame, the one Run in the window, and the run-something-more forms kept off the click. Whether the
/// column looks right beside the gutter is eyeball QA (§4.3).
/// </summary>
[Collection(UiTestCollection.Name)]
public class EditorActionRailTests
{
    private readonly UiTestSession _ui;

    public EditorActionRailTests(UiTestSession ui) => _ui = ui;

    private static Control Named(ShellHarness shell, string name)
        => shell.Window.GetLogicalDescendants().OfType<Control>().Single(c => c.Name == name);

    [Fact]
    public Task The_rail_tooltips_carry_the_keymaps_gestures_from_the_start() => _ui.Run(async () =>
    {
        using var shell = await ShellHarness.ShowAsync(nameof(The_rail_tooltips_carry_the_keymaps_gestures_from_the_start));

        Assert.StartsWith("Run statement (Ctrl+Enter)", ToolTip.GetTip(Named(shell, "RailRunButton")) as string);
        Assert.StartsWith("Explain plan (", ToolTip.GetTip(Named(shell, "RailExplainButton")) as string);
        Assert.StartsWith("Format SQL", ToolTip.GetTip(Named(shell, "RailFormatButton")) as string);
    });

    /// <summary>Run lives only in the rail (DECISIONS #8); Run all, which has no button, is on its right-click.</summary>
    [Fact]
    public Task Run_all_is_on_the_rails_run_button_and_the_bar_has_no_run() => _ui.Run(async () =>
    {
        using var shell = await ShellHarness.ShowAsync(nameof(Run_all_is_on_the_rails_run_button_and_the_bar_has_no_run));

        var run = (Button)Named(shell, "RailRunButton");
        var items = Assert.IsType<ContextMenu>(run.ContextMenu).Items.OfType<MenuItem>().Select(i => i.Header as string);
        Assert.Contains("Run all statements", items);
        Assert.DoesNotContain(shell.Window.GetLogicalDescendants().OfType<SplitButton>(), b => b.Name == "RunButton");
    });

    /// <summary>The measured form executes the statement, so it is only on the right-click menu.</summary>
    [Fact]
    public Task Explain_and_analyse_is_a_right_click_away_not_the_click() => _ui.Run(async () =>
    {
        using var shell = await ShellHarness.ShowAsync(nameof(Explain_and_analyse_is_a_right_click_away_not_the_click));

        var explain = (Button)Named(shell, "RailExplainButton");
        var items = Assert.IsType<ContextMenu>(explain.ContextMenu).Items.OfType<MenuItem>().Select(i => i.Header as string);
        Assert.Contains("Explain and analyse (runs the statement)", items);
    });

    /// <summary>
    /// The editor's action rail carries the active tab's environment wash, like the tab itself (DECISIONS #10), and
    /// none when the tab's connection has no colour. Asserts the brush, not how it reads (§4.3).
    /// </summary>
    [Fact]
    public Task The_editor_rail_is_washed_with_the_active_tabs_environment() => _ui.Run(async () =>
    {
        using var shell = await ShellHarness.ShowAsync(nameof(The_editor_rail_is_washed_with_the_active_tabs_environment));
        var wash = shell.Window.GetLogicalDescendants().OfType<Border>().Single(b => b.Name == "RailWash");
        Assert.Equal(Colors.Transparent, Assert.IsAssignableFrom<ISolidColorBrush>(wash.Background).Color);

        var conn = new ConnectionInfo
        {
            Id = Guid.NewGuid(),
            Name = "prod",
            ProviderId = "postgres",
            Database = "pagila",
            Environment = "Production",
            EnvironmentColor = "#E5484D",
        };
        await shell.Vm.Connections.AddOrUpdateConnectionAsync(conn, password: null);
        var tab = shell.Vm.Workspace.Tabs[0];
        shell.Vm.Context.SelectedTab = tab;
        shell.Vm.Connections.SetTabConnection(tab, conn.Id);   // the picker's route
        shell.Pump();

        var expected = EnvironmentPalette.Tint(Color.Parse("#E5484D"), EnvironmentPalette.SurfaceTint);
        Assert.Equal(expected, Assert.IsAssignableFrom<ISolidColorBrush>(wash.Background).Color);
    });

    /// <summary>
    /// The rail runs up beside the connection bar to the tab strip, a line in the environment colour tops them
    /// both (DECISIONS #12), and the active tab opens into it (#13). Asserts geometry and brushes; whether the frame
    /// reads as one is eyeball QA.
    /// </summary>
    [Fact]
    public Task The_rail_reaches_the_bars_top_under_an_environment_line() => _ui.Run(async () =>
    {
        using var shell = await ShellHarness.ShowAsync(nameof(The_rail_reaches_the_bars_top_under_an_environment_line));
        var conn = new ConnectionInfo
        {
            Id = Guid.NewGuid(), Name = "prod", ProviderId = "postgres", Database = "pagila",
            Environment = "Production", EnvironmentColor = "#E5484D",
        };
        await shell.Vm.Connections.AddOrUpdateConnectionAsync(conn, password: null);
        var tab = shell.Vm.Workspace.Tabs[0];
        shell.Vm.Context.SelectedTab = tab;
        shell.Vm.Connections.SetTabConnection(tab, conn.Id);
        shell.Pump();

        Control Named(string name) => shell.Window.GetLogicalDescendants().OfType<Control>().Single(c => c.Name == name);
        var rail = Named("EditorRail");
        var bar = Named("ConnectionBar");
        var railAt = rail.TranslatePoint(default, shell.Window)!.Value;
        var barAt = bar.TranslatePoint(default, shell.Window)!.Value;
        Assert.Equal(barAt.Y, railAt.Y, 1);
        Assert.True(barAt.X >= railAt.X + rail.Bounds.Width - 1, $"bar at x={barAt.X} overlaps the rail ending at {railAt.X + rail.Bounds.Width}");

        var edge = shell.Window.GetVisualDescendants().OfType<FrameEdge>().Single(e => e.Name == "EditorPaneEdge");
        Assert.Equal(2, edge.Bounds.Height);
        Assert.Equal(Color.Parse("#E5484D"), Assert.IsAssignableFrom<ISolidColorBrush>(edge.Brush).Color);
        var edgeAt = edge.TranslatePoint(default, shell.Window)!.Value;
        Assert.Equal(edgeAt.Y + 2, railAt.Y, 1);   // the line sits directly on top of the rail and the bar

        // The active tab: filled in the colour, no outline (DECISIONS #13; option B, owner 2026-11-27)…
        TabStripItem ActiveTab() => shell.Window.GetVisualDescendants().OfType<TabStripItem>()
            .Single(t => t.IsSelected && t.DataContext == tab);
        Border Part(TabStripItem t, string name) => t.GetVisualDescendants().OfType<Border>().Single(b => b.Name == name);
        Assert.Equal(Colors.Transparent, Assert.IsAssignableFrom<ISolidColorBrush>(ActiveTab().BorderBrush).Color);
        var fade = Assert.IsAssignableFrom<ILinearGradientBrush>(Part(ActiveTab(), "PART_Tint").Background);
        Assert.Equal(EnvironmentPalette.FadeTop(Color.Parse("#E5484D")), fade.GradientStops[0].Color);
        Assert.Equal(Color.Parse("#E5484D"), fade.GradientStops[^1].Color);   // the foot meets the line in its colour
        var title = ActiveTab().GetVisualDescendants().OfType<TextBlock>().First(t => t.Classes.Contains("title"));
        Assert.Equal(EnvironmentPalette.OnFill(Color.Parse("#E5484D")),
            Assert.IsAssignableFrom<ISolidColorBrush>(title.Foreground).Color);

        // The pin and ✕ take the title's colour on the fill; grey vanished on it.
        foreach (var glyph in ActiveTab().GetVisualDescendants().OfType<Shape>().Where(g => g.Classes.Contains("glyph")))
        {
            var brush = glyph.Classes.Contains("stroke") ? glyph.Stroke : glyph.Fill;
            Assert.Equal(EnvironmentPalette.OnFill(Color.Parse("#E5484D")), Assert.IsAssignableFrom<ISolidColorBrush>(brush).Color);
        }

        // …standing on an unbroken line: fill and line are one shape.
        Assert.Null(edge.Gap);

        // An inactive tab on the same connection keeps a muted wash.
        var other = shell.Vm.Workspace.NewTab("-- other");
        shell.Vm.Connections.SetTabConnection(other, conn.Id);
        shell.Vm.Context.SelectedTab = tab;
        shell.Pump();
        var inactive = shell.Window.GetVisualDescendants().OfType<TabStripItem>().Single(t => t.DataContext == other);
        Assert.Equal(EnvironmentPalette.Tint(Color.Parse("#E5484D"), EnvironmentPalette.InactiveTabTint),
            Assert.IsAssignableFrom<ISolidColorBrush>(Part(inactive, "PART_Tint").Background).Color);

        shell.Vm.Connections.SetTabConnection(tab, null);
        shell.Pump();
        // Untagged: the same tab in grey (option B, owner 2026-11-27) — a grey line, a grey fade fill with a title
        // picked against it, and a grey wash on an inactive untagged tab, as visible as a coloured one.
        var neutral = Assert.IsAssignableFrom<ISolidColorBrush>(shell.Window.FindResource("Env.Neutral")).Color;
        Assert.Equal(neutral, Assert.IsAssignableFrom<ISolidColorBrush>(edge.Brush).Color);
        var greyFade = Assert.IsAssignableFrom<ILinearGradientBrush>(Part(ActiveTab(), "PART_Tint").Background);
        Assert.Equal(EnvironmentPalette.FadeTop(neutral), greyFade.GradientStops[0].Color);
        Assert.Equal(neutral, greyFade.GradientStops[^1].Color);
        var untaggedTitle = ActiveTab().GetVisualDescendants().OfType<TextBlock>().First(t => t.Classes.Contains("title"));
        Assert.Equal(EnvironmentPalette.OnFill(neutral), Assert.IsAssignableFrom<ISolidColorBrush>(untaggedTitle.Foreground).Color);

        shell.Vm.Connections.SetTabConnection(other, null);
        shell.Pump();
        var muted = Assert.IsAssignableFrom<ISolidColorBrush>(shell.Window.FindResource("Text.Muted")).Color;
        Assert.Equal(EnvironmentPalette.Tint(muted, EnvironmentPalette.InactiveTabTint),
            Assert.IsAssignableFrom<ISolidColorBrush>(Part(inactive, "PART_Tint").Background).Color);
    });
}
