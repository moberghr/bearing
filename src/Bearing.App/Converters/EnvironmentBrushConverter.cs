using System;
using System.Globalization;
using Avalonia;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;
using Bearing.App.Theming;

namespace Bearing.App.Converters;

/// <summary>
/// A connection's environment hex → one of the redesign's derived brushes (<see cref="EnvironmentPalette"/>).
/// <c>ConverterParameter</c> picks which:
/// <list type="bullet">
/// <item><c>surface</c> / <c>tabsurface</c> / <c>row</c>: a tint to lay over a surface (18% / 18% / 22%);
/// <c>activesurface</c>: the active tab's fill, a vertical fade from <see cref="EnvironmentPalette.FadeTop"/> down to
/// the colour itself.</item>
/// <item><c>onfill</c> / <c>label</c>: text colours (the active tab's title and glyphs, the status bar's label).
/// No colour → <see cref="BindingOperations.DoNothing"/> for <c>label</c>, so the text keeps its style.</item>
/// <item><c>dot</c>: the colour itself. No colour → DoNothing.</item>
/// <item><c>frame</c>: the colour itself, for the editor pane's top line.</item>
/// </list>
/// <para>
/// A tab is a tab whether or not its connection is tagged (owner, 2026-11-27, option B): with no colour,
/// <c>tabsurface</c> washes in the theme's <c>Text.Muted</c> (a grey wash as visible as a coloured one), and
/// <c>activesurface</c>, <c>onfill</c> and <c>frame</c> use <c>Env.Neutral</c>, a mid-grey — the same wash, fill,
/// title and line, in grey. The other kinds stay empty when untagged.
/// </para>
/// Reads the theme when it converts: a Light/Dark toggle recolours on the next re-evaluation, not instantly.
/// </summary>
public sealed class EnvironmentBrushConverter : IValueConverter
{
    public static readonly EnvironmentBrushConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var kind = parameter as string;
        var isTint = kind is "surface" or "tabsurface" or "activesurface" or "row" or "frame";
        if (value is not string hex || string.IsNullOrWhiteSpace(hex) || !Color.TryParse(hex, out var env))
        {
            var neutral = kind switch
            {
                "tabsurface" => TokenColor("Text.Muted"),
                "activesurface" or "onfill" or "frame" => TokenColor("Env.Neutral"),
                _ => null,
            };
            if (neutral is not { } grey) return isTint ? Brushes.Transparent : BindingOperations.DoNothing;
            env = grey;
        }

        if (kind == "activesurface")
            return new ImmutableLinearGradientBrush(
                [new ImmutableGradientStop(0, EnvironmentPalette.FadeTop(env)), new ImmutableGradientStop(1, env)],
                startPoint: new RelativePoint(0.5, 0, RelativeUnit.Relative),
                endPoint: new RelativePoint(0.5, 1, RelativeUnit.Relative));

        var app = Application.Current;
        var dark = app?.ActualThemeVariant != ThemeVariant.Light;
        Color color = kind switch
        {
            "surface" => EnvironmentPalette.Tint(env, EnvironmentPalette.SurfaceTint),
            "tabsurface" => EnvironmentPalette.Tint(env, EnvironmentPalette.InactiveTabTint),
            "row" => EnvironmentPalette.Tint(env, EnvironmentPalette.RowTint),
            "frame" => env,
            "onfill" => EnvironmentPalette.OnFill(env),
            "label" => EnvironmentPalette.Label(env, dark),
            _ => env,
        };
        return new ImmutableSolidColorBrush(color);
    }

    /// <summary>A token's current colour (the brushes are recoloured in place on a theme switch).</summary>
    private static Color? TokenColor(string key)
        => Application.Current?.TryGetResource(key, null, out var r) == true && r is ISolidColorBrush b ? b.Color : null;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
