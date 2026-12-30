using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;

namespace Bearing.App.Controls;

/// <summary>
/// The status bar's last message (refusals, failures, "Saved"), #211. It fills what the bar has left and ends
/// in an ellipsis at the bar's real edge; the whole message is always in its tooltip and behind "Copy
/// message" on right-click, because the part a long refusal loses to the edge is usually what to do about it.
/// <para>
/// A <see cref="TextBlock"/> to styles (<see cref="StyleKeyOverride"/>), so the bar's <c>TextBlock.status</c>
/// style still applies. It must sit in a panel that bounds its width (a filling <see cref="DockPanel"/> child
/// or a <c>*</c> column): a horizontal <see cref="StackPanel"/> measures it unbounded and nothing is trimmed.
/// </para>
/// </summary>
public sealed class StatusMessageText : TextBlock
{
    public StatusMessageText()
    {
        TextTrimming = TextTrimming.CharacterEllipsis;

        var copy = new MenuItem { Name = "CopyStatusMessage", Header = "Copy message" };
        copy.Click += OnCopyClick;
        ContextMenu = new ContextMenu { Items = { copy } };
    }

    protected override Type StyleKeyOverride => typeof(TextBlock);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TextProperty)
            ToolTip.SetTip(this, string.IsNullOrEmpty(Text) ? null : Text);
    }

    private async void OnCopyClick(object? sender, RoutedEventArgs e)
    {
        // Best-effort: a clipboard that refuses must not take the window down (async void). The message is
        // still in the tooltip.
        try
        {
            if (!string.IsNullOrEmpty(Text) && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
                await clipboard.SetTextAsync(Text);
        }
        catch (Exception)
        {
            // Nothing to report it on but the status bar itself, which still shows the message.
        }
    }
}
