using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Bearing.App.Controls;

/// <summary>
/// The one way an in-place rename box gets the keyboard: tab headers, script rows, connection rows and
/// connection folders all swap a label for a <see cref="TextBox"/> that is already in their template, hidden.
/// <para>
/// Setting <c>IsRenaming</c> only shows the box. Without the caret in it, keys stay wherever focus was — after a
/// context menu, the tree row — so typing and Ctrl+A went to the tree's type-ahead search instead of the name
/// (#210). The box can only take focus once a layout pass has made it visible, hence the posted lookup.
/// </para>
/// </summary>
internal static class InlineRename
{
    /// <summary>Once the next layout pass has shown it, focus the visible rename box whose DataContext is
    /// <paramref name="item"/> under any of <paramref name="hosts"/>, and select its text.</summary>
    public static void FocusBoxWhenShown(object item, params Visual[] hosts)
    {
        Dispatcher.UIThread.Post(() =>
        {
            var box = hosts
                .SelectMany(host => host.GetVisualDescendants().OfType<TextBox>())
                .FirstOrDefault(b => ReferenceEquals(b.DataContext, item) && b.IsVisible);
            if (box is null) return;
            box.Focus();
            box.SelectAll();
        }, DispatcherPriority.Loaded);
    }

    /// <summary>True when a key is on its way to a text box — an inline rename, say — rather than to the
    /// control whose tunnel handler is looking at it. A tree's own keys (type-ahead search, match cycling) must
    /// leave those alone, or Backspace in the box shortens the search instead of the name.</summary>
    public static bool IsForTextBox(RoutedEventArgs e)
        => (e.Source as Visual)?.FindAncestorOfType<TextBox>(includeSelf: true) is not null;
}
