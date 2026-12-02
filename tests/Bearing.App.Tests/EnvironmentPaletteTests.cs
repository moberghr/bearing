using System;
using Avalonia.Media;
using Bearing.App.Theming;
using Xunit;

namespace Bearing.App.Tests;

/// <summary>docs/redesign/SPEC.md §3.4 / §4. The spec's table was drawn with prod red #E5534B; the app keeps its
/// own preset (#E5484D, docs/redesign/DECISIONS.md #7), so the table is checked against the spec's input.</summary>
public class EnvironmentPaletteTests
{

    // The active tab is filled solid; its title takes whichever of white and the dark ink reads better.
    [Theory]
    [InlineData("#E5484D", false)]   // production red: mid-luminance, ink edges out white
    [InlineData("#D29922", false)]   // staging amber
    [InlineData("#3FB950", false)]   // local green
    [InlineData("#4C8DFF", false)]
    [InlineData("#1F3A93", true)]    // deep navy
    [InlineData("#6E2A8C", true)]    // deep purple
    public void Title_on_a_solid_fill_takes_the_higher_contrast(string environment, bool white)
        => Assert.Equal(white ? Colors.White : EnvironmentPalette.DarkInk, EnvironmentPalette.OnFill(Color.Parse(environment)));

    [Theory]
    [InlineData("#E5534B", "#E8A39D")]
    [InlineData("#3FB950", "#8FD19A")]
    public void Status_label_is_close_to_the_spec_value(string environment, string expected)
        => AssertNear(Color.Parse(expected), EnvironmentPalette.Label(Color.Parse(environment)), 10);

    [Fact]
    public void Tints_keep_the_hue_and_set_the_alpha()
    {
        var red = Color.Parse("#E5484D");
        Assert.Equal(Color.FromArgb(46, 0xE5, 0x48, 0x4D), EnvironmentPalette.Tint(red, EnvironmentPalette.SurfaceTint));
        Assert.Equal(Color.FromArgb(56, 0xE5, 0x48, 0x4D), EnvironmentPalette.Tint(red, EnvironmentPalette.RowTint));
    }

    [Fact]
    public void Light_theme_darkens_instead_of_brightening()
    {
        var c = Color.Parse("#7AA89F");
        Assert.True(Luma(EnvironmentPalette.Label(c, darkTheme: true)) > Luma(c));
        Assert.True(Luma(EnvironmentPalette.Label(c, darkTheme: false)) < Luma(c));
    }

    private static double Luma(Color c) => 0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B;

    private static void AssertNear(Color expected, Color actual, int tolerance)
        => Assert.True(
            Math.Abs(expected.R - actual.R) <= tolerance
            && Math.Abs(expected.G - actual.G) <= tolerance
            && Math.Abs(expected.B - actual.B) <= tolerance,
            $"expected ≈{expected} (±{tolerance}), got {actual}");
}
