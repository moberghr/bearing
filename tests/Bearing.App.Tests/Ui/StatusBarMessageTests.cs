using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Bearing.App.Controls;
using Xunit;

namespace Bearing.App.Tests.Ui;

/// <summary>
/// The status bar's message (#211): it was cut at a fixed 700px with no way to read the rest, and on a narrow
/// window clipped with no ellipsis. Asserts the tooltip, the copy and the measured widths; whether the bar
/// looks right is eyeball QA (§4.3).
/// </summary>
[Collection(UiTestCollection.Name)]
public class StatusBarMessageTests
{
    // The refusal the issue was filed for, made long enough that no test window fits it.
    private const string Refusal =
        "Local is in manual-commit mode — BEGIN TRANSACTION, COMMIT not run. Bearing holds the transaction on " +
        "this connection; use Commit or Rollback to end it.";

    private static readonly string LongMessage = string.Join(" ", Enumerable.Repeat(Refusal, 4));

    private readonly UiTestSession _ui;

    public StatusBarMessageTests(UiTestSession ui) => _ui = ui;

    [Fact]
    public Task The_tooltip_holds_the_whole_message() => _ui.Run(async () =>
    {
        using var shell = await ShellHarness.ShowAsync(nameof(The_tooltip_holds_the_whole_message));

        shell.Vm.StatusText = LongMessage;
        shell.Pump();

        var message = Message(shell);
        Assert.True(IsCut(message), "the test message was expected not to fit");
        Assert.Equal(LongMessage, ToolTip.GetTip(message));
    });

    [Fact]
    public Task An_empty_message_has_no_tooltip() => _ui.Run(async () =>
    {
        using var shell = await ShellHarness.ShowAsync(nameof(An_empty_message_has_no_tooltip));

        shell.Vm.StatusText = LongMessage;
        shell.Pump();
        shell.Vm.StatusText = "";
        shell.Pump();

        Assert.Null(ToolTip.GetTip(Message(shell)));
    });

    [Fact]
    public Task The_message_takes_the_width_the_window_gives_it() => _ui.Run(async () =>
    {
        using var shell = await ShellHarness.ShowAsync(nameof(The_message_takes_the_width_the_window_gives_it));
        shell.Vm.StatusText = LongMessage;

        shell.Window.Width = 1800;
        shell.Pump();
        var message = Message(shell);
        var wide = message.Bounds.Width;
        // The old cap: the message stopped at 700px whatever the window had.
        Assert.True(wide > 1000, $"the message was {wide}px wide in an 1800px window");
        Assert.True(IsCut(message));
        AssertEndsAtTheBarsEdge(shell, message);

        shell.Window.Width = 900;
        shell.Pump();
        var narrow = message.Bounds.Width;
        Assert.True(narrow < wide - 800, $"the message stayed {narrow}px wide after the window shrank by 900px");
        // Cut with an ellipsis at the edge, not clipped by the bar: trimming happened inside the message.
        Assert.True(IsCut(message));
        AssertEndsAtTheBarsEdge(shell, message);
    });

    [Fact]
    public Task Copy_message_puts_the_whole_message_on_the_clipboard() => _ui.Run(async () =>
    {
        using var shell = await ShellHarness.ShowAsync(nameof(Copy_message_puts_the_whole_message_on_the_clipboard));
        shell.Vm.StatusText = LongMessage;
        shell.Pump();

        var menu = Assert.IsType<ContextMenu>(Message(shell).ContextMenu);
        var copy = Assert.Single(menu.Items.OfType<MenuItem>(), i => i.Name == "CopyStatusMessage");
        Assert.Equal("Copy message", copy.Header);

        copy.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        shell.Pump();

        var clipboard = TopLevel.GetTopLevel(shell.Window)?.Clipboard;
        Assert.NotNull(clipboard);
        using var transfer = await clipboard!.TryGetDataAsync();
        Assert.NotNull(transfer);
        Assert.Equal(LongMessage, await transfer!.TryGetTextAsync());
    });

    private static StatusMessageText Message(ShellHarness shell)
        => shell.Window.GetVisualDescendants().OfType<StatusMessageText>().Single(t => t.Name == "StatusMessage");

    /// <summary>The text layout collapsed a line: the ellipsis is drawn.</summary>
    private static bool IsCut(TextBlock block) => block.TextLayout.TextLines.Any(l => l.HasCollapsed);

    /// <summary>The message's right edge is the segments' right edge — it fills what the bar has left, and
    /// nothing past it is clipped.</summary>
    private static void AssertEndsAtTheBarsEdge(ShellHarness shell, StatusMessageText message)
    {
        var segments = shell.Window.GetVisualDescendants().OfType<DockPanel>().Single(p => p.Name == "StatusSegments");
        var right = message.TranslatePoint(new Point(message.Bounds.Width, 0), segments);
        Assert.NotNull(right);
        Assert.InRange(right!.Value.X, segments.Bounds.Width - 1, segments.Bounds.Width + 1);
    }
}
