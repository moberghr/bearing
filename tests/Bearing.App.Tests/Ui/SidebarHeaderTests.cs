using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Path = Avalonia.Controls.Shapes.Path;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using Xunit;

namespace Bearing.App.Tests.Ui;

/// <summary>
/// The connections header's outlined buttons (docs/redesign SPEC §3.3). <c>LineIcon</c> sets no stroke of its
/// own, so a button class without a stroke style draws a blank square — which shipped once. Asserts each glyph
/// has a stroke; whether it reads well is eyeball QA (§4.3).
/// </summary>
[Collection(UiTestCollection.Name)]
public class SidebarHeaderTests
{
    private readonly UiTestSession _ui;

    public SidebarHeaderTests(UiTestSession ui) => _ui = ui;

    [Theory]
    [InlineData("ConnectionFilterButton")]
    [InlineData("ConnectionViewButton")]
    [InlineData("AddConnectionButton")]
    public Task Each_header_button_draws_its_icon(string name) => _ui.Run(async () =>
    {
        using var shell = await ShellHarness.ShowAsync($"{nameof(Each_header_button_draws_its_icon)}-{name}");
        var button = shell.Window.GetLogicalDescendants().OfType<Button>().Single(b => b.Name == name);

        var path = Assert.Single(button.GetVisualDescendants().OfType<Path>());
        Assert.NotNull(path.Stroke);
        Assert.NotNull(path.Data);
    });
}
