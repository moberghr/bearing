using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Xunit;

namespace Bearing.App.Tests.Ui;

/// <summary>
/// The results toolbar row (docs/redesign SPEC §3.7): ＋ Add and Delete rows show only while rows are selected,
/// and a single result has one row, not a RESULTS header above it. These assert visibility and presence on a
/// realized view; spacing and alignment are eyeball QA (§4.3).
/// </summary>
[Collection(UiTestCollection.Name)]
public class ResultToolbarRowTests
{
    private readonly UiTestSession _ui;

    public ResultToolbarRowTests(UiTestSession ui) => _ui = ui;

    private static Button Labelled(Visual view, string word)
        => view.GetVisualDescendants().OfType<Button>()
            .Single(b => b.Content is StackPanel p && p.Children.OfType<TextBlock>().Any(t => t.Text == word));

    [Fact]
    public Task Add_and_delete_appear_with_a_selection_and_leave_without_one() => _ui.Run(() =>
    {
        var result = ResultsHarness.ForeignKeyResult([[1, 7, "one"], [2, 8, "two"]], editable: true);
        var (window, view) = ResultsHarness.Show(result);
        var grid = ResultsHarness.Grid(view);
        var add = Labelled(view, "Add");
        var delete = Labelled(view, "Delete");
        Assert.False(add.IsVisible);
        Assert.False(delete.IsVisible);

        view.Selection.MoveActive(grid, result, result.Rows[0], col: 0, extend: false);
        ResultsHarness.Pump(window);
        Assert.True(add.IsVisible);
        Assert.True(delete.IsVisible);

        view.Selection.ClearAndNotify();   // what Escape does; Clear() is the silent form
        ResultsHarness.Pump(window);
        Assert.False(add.IsVisible);
        Assert.False(delete.IsVisible);
        window.Close();
    });

    /// <summary>Nothing to select in an empty result, so ＋ Add stays — or adding the first row would be
    /// keyboard-only.</summary>
    [Fact]
    public Task An_empty_editable_result_still_offers_add() => _ui.Run(() =>
    {
        var result = ResultsHarness.ForeignKeyResult([], editable: true);
        var (window, view) = ResultsHarness.Show(result);

        Assert.True(Labelled(view, "Add").IsVisible);
        window.Close();
    });

    [Fact]
    public Task A_single_result_has_no_results_header_row() => _ui.Run(() =>
    {
        var result = ResultsHarness.ForeignKeyResult([[1, 7, "one"]]);
        var (window, view) = ResultsHarness.Show(result);

        Assert.DoesNotContain(view.GetVisualDescendants().OfType<TextBlock>(), t => t.Text is "RESULTS" or "1 results");
        window.Close();
    });
}
