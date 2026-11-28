using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Bearing.App.Controls;
using Bearing.App.Services;
using static Bearing.App.Controls.Tokens;

namespace Bearing.App.Views;

/// <summary>
/// Confirmation shown before a write runs: a risky batch on a guarded connection, or any inline-edit save.
/// Names the target connection (in its environment color), says what the write does, and — the point of it —
/// <b>lists the statements about to run</b> (<see cref="SqlStatementList"/>), so "am I about to nuke prod" is
/// answerable without leaving the dialog. This replaced the separate manual [Preview SQL] step.
/// Returns true (proceed) or false (cancel) via <c>ShowDialog&lt;bool&gt;</c>. Code-built — no bindings.
/// </summary>
public sealed class ConfirmWriteDialog : Window
{
    public ConfirmWriteDialog(WriteConfirmation request)
    {
        Title = request.Title;
        // docs/redesign SPEC §3.9: a 520-wide panel on the editor surface. Still a modal window rather than an
        // in-window overlay — the owner stays disabled behind it, which is what the overlay was for.
        Width = 520;
        SizeToContent = SizeToContent.Height;
        CanResize = true;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Res("Bg.Editor");

        var dark = Application.Current?.ActualThemeVariant != Avalonia.Styling.ThemeVariant.Light;
        var hasEnv = Color.TryParse(request.Connection.EnvironmentColor ?? "", out var env);

        var layout = new StackPanel { Margin = new Thickness(24, 22, 24, 20), Spacing = 8 };

        // Where it lands: env dot + "Production · prod - main › pagila", in the light environment colour.
        var context = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
        context.Children.Add(new Avalonia.Controls.Shapes.Ellipse
        {
            Width = 8,
            Height = 8,
            VerticalAlignment = VerticalAlignment.Center,
            Fill = hasEnv ? new SolidColorBrush(env) : Res("Text.Muted"),
        });
        context.Children.Add(new TextBlock
        {
            Text = request.Context,
            FontSize = 13,
            Foreground = hasEnv ? new SolidColorBrush(Theming.EnvironmentPalette.Label(env, dark)) : Res("Text.Muted"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        layout.Children.Add(context);

        layout.Children.Add(new TextBlock
        {
            Text = request.Heading,
            FontSize = 18,
            FontWeight = FontWeight.SemiBold,
            Foreground = Res("Text.Primary"),
            TextWrapping = TextWrapping.Wrap,
        });
        layout.Children.Add(new TextBlock
        {
            Text = request.CommitNote is { } commit ? $"{request.Summary} {commit}" : request.Summary,
            Foreground = Res("Text.Muted"),
            TextWrapping = TextWrapping.Wrap,
        });
        // #112: how many rows each write touches, above the statement list and above the guard warning —
        // this is the line that actually stops a mistake, so nothing pushes it below the fold. Amber for
        // "every row" and for a count that could not be taken; plain for a number.
        foreach (var impact in request.Impacts)
            layout.Children.Add(new TextBlock
            {
                Text = impact.Text,
                FontSize = 14,
                FontWeight = FontWeight.SemiBold,
                Foreground = impact.IsAlarming ? Res("Warn.Amber") : Res("Text.Primary"),
                TextWrapping = TextWrapping.Wrap,
            });
        if (request.ImpactCaveat is { } caveat)
            layout.Children.Add(new TextBlock
            {
                Text = caveat,
                FontSize = 11,
                Foreground = Res("Text.Muted"),
                TextWrapping = TextWrapping.Wrap,
            });

        if (request.Warning is { } warning)
            layout.Children.Add(new TextBlock
            {
                Text = warning,
                Foreground = Res("Warn.Amber"),
                TextWrapping = TextWrapping.Wrap,
            });
        // Why a SELECT is being confirmed, when it is. Dimmed rather than amber: it is an explanation of
        // the prompt's own caution, not a second warning about the statements.
        if (request.GuardNote is { } note)
            layout.Children.Add(new TextBlock
            {
                Text = note,
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.7,
                FontSize = 12,
            });

        // The statement list is the only part that can grow: cap it so a migration-sized batch still leaves
        // the heading and the buttons on screen (SizeToContent.Height sizes the window to whatever it needs).
        // Set in a dark code well (SPEC §3.9).
        var statements = SqlStatementList.Build(request);
        statements.MaxHeight = 340;
        layout.Children.Add(new Border
        {
            Background = Res("Bg.Window"),
            BorderBrush = Res("Border"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 10),
            Margin = new Thickness(0, 6, 0, 0),
            Child = statements,
        });

        // Enter commits an ordinary save (the dialog is on the path to the button the user just clicked), but
        // NOT on a connection whose whole point is that writes must be deliberate — there, Enter cancels and
        // proceeding takes a click. Dismissing by the title bar returns default(bool) = cancel either way.
        var cancel = new Button
        {
            Content = "Cancel",
            IsCancel = true,
            IsDefault = request.IsGuarded,
            Background = Brushes.Transparent,
            BorderBrush = Res("Border.Control"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(14, 5),
        };
        cancel.Click += (_, _) => Close(false);
        var proceed = new Button
        {
            Content = request.ConfirmLabel,
            IsDefault = !request.IsGuarded,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(14, 5),
            FontWeight = FontWeight.SemiBold,
        };
        if (request.Action == WriteAction.SaveEdits && !request.IsGuarded)
        {
            // Reads as a continuation of the ✓ Save button that opened it (Controls/ResultEditToolbar).
            proceed.Background = Res("Ok.Green");
            proceed.Foreground = Res("Bg.Editor");
        }
        else
        {
            // A guarded connection: the proceed button is the dangerous one, and looks it.
            proceed.Background = Res("Button.Danger");
            proceed.Foreground = Brushes.White;
        }
        proceed.Click += (_, _) => Close(true);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 10, 0, 0),
        };
        buttons.Children.Add(cancel);
        buttons.Children.Add(proceed);
        layout.Children.Add(buttons);

        Content = layout;

        // Cancel holds focus on a guarded connection, so a stray Space cannot proceed either.
        if (request.IsGuarded) Opened += (_, _) => cancel.Focus();
    }
}
