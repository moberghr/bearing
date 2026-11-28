using Avalonia.Media;

namespace Bearing.App.Theming;

/// <summary>
/// Every colour the redesign derives from a connection's environment colour (docs/redesign/SPEC.md §4), in one
/// place so a user-chosen colour gets exactly what the presets get. Pure: the converter
/// (<see cref="Converters.EnvironmentBrushConverter"/>) supplies the theme's grey and whether the theme is dark.
/// <para>
/// The environment colour owns <b>surfaces</b> (tints, and the active tab filled solid), two lines (the active tab's
/// outline and the editor pane's top edge) and one piece of text: the status bar's environment label. The active
/// tab's title is black or white, whichever reads on the fill (<see cref="OnFill"/>). Connection <i>state</i> never
/// takes the colour — that is the beacon's (§9.3a).
/// </para>
/// </summary>
public static class EnvironmentPalette
{
    /// <summary>An inactive tab's fill: 18% — a wash, so the solid active tab still stands out (DECISIONS #13; 12% read
    /// too muted, owner 2026-11-27).</summary>
    public const double InactiveTabTint = 0.18;

    /// <summary>The active tab's fill fades from this far toward white at its top to the colour itself at its foot,
    /// where it meets the editor pane's line (a flat fill read as blocky, owner 2026-11-27).</summary>
    public const double ActiveFadeLift = 0.22;

    /// <summary>Top of the active tab's fade.</summary>
    public static Color FadeTop(Color environment) => Lerp(environment, Colors.White, ActiveFadeLift);

    /// <summary>The editor action rail: 18% (spec said 6%; owner found it invisible, 2026-11-25).</summary>
    public const double SurfaceTint = 0.18;

    /// <summary>A connection's row in the sidebar: 22% (spec said 8%).</summary>
    public const double RowTint = 0.22;

    /// <summary>Status-bar environment label: 45% of the way to white.</summary>
    public const double LabelLift = 0.45;

    /// <summary>The colour at <paramref name="opacity"/>, for laying over a surface.</summary>
    public static Color Tint(Color environment, double opacity)
        => Color.FromArgb(Channel(opacity * 255), environment.R, environment.G, environment.B);

    /// <summary>Text drawn on the active tab, filled solid in the colour: the tab ink below.</summary>
    public static readonly Color DarkInk = Color.FromRgb(0x11, 0x15, 0x1A);

    /// <summary>Text on a solid fill of <paramref name="environment"/>: white or <see cref="DarkInk"/>, whichever
    /// has the higher WCAG contrast. Theme-independent — the fill is the same in both.</summary>
    public static Color OnFill(Color environment)
    {
        var fill = Luminance(environment);
        var onWhite = 1.05 / (fill + 0.05);
        var onInk = (fill + 0.05) / (Luminance(DarkInk) + 0.05);
        return onWhite >= onInk ? Colors.White : DarkInk;
    }

    /// <summary>WCAG relative luminance.</summary>
    private static double Luminance(Color c)
    {
        static double Lin(byte v)
        {
            var s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : System.Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Lin(c.R) + 0.7152 * Lin(c.G) + 0.0722 * Lin(c.B);
    }

    /// <summary>The status bar's environment label ("Production").</summary>
    public static Color Label(Color environment, bool darkTheme = true)
        => Lerp(environment, darkTheme ? Colors.White : Colors.Black, LabelLift);

    /// <summary>Channel-wise linear interpolation, opaque result.</summary>
    public static Color Lerp(Color from, Color to, double t)
        => Color.FromRgb(
            Channel(from.R + (to.R - from.R) * t),
            Channel(from.G + (to.G - from.G) * t),
            Channel(from.B + (to.B - from.B) * t));

    private static byte Channel(double v) => (byte)System.Math.Clamp(System.Math.Round(v, System.MidpointRounding.AwayFromZero), 0, 255);
}
