namespace Bearing.App.Input;

/// <summary>
/// Where the editor pane's environment line breaks under the active tab, so the tab opens into the pane
/// (DECISIONS #13). Pure arithmetic over rectangles already in the line's own coordinates (§2.5).
/// </summary>
internal static class TabFrameGap
{
    /// <summary>How far the tab's bottom may sit from the line's top and still count as resting on it.
    /// Layout lands a hair off constantly; a tab in an upper wrapped row is a whole row away.</summary>
    private const double Touch = 1.5;

    /// <summary>
    /// The gap (start, width) along the line, or null for an unbroken line.
    /// </summary>
    /// <param name="tabLeft">The active tab's left edge.</param>
    /// <param name="tabWidth">Its width, side edges included.</param>
    /// <param name="tabBottom">Its bottom edge; the line's top is 0.</param>
    /// <param name="clipLeft">Left edge of what the strip shows (a scrolled tab is partly off it).</param>
    /// <param name="clipRight">Right edge of what the strip shows.</param>
    /// <param name="inset">The tab's side edge width, kept out of the gap so the edges run into the line (the 2px
    /// outline).</param>
    public static (double Start, double Width)? Compute(double tabLeft, double tabWidth, double tabBottom,
        double clipLeft, double clipRight, double inset = 2)
    {
        if (tabWidth <= 2 * inset || System.Math.Abs(tabBottom) > Touch) return null;
        var start = System.Math.Max(tabLeft + inset, clipLeft);
        var end = System.Math.Min(tabLeft + tabWidth - inset, clipRight);
        return end - start > 0 ? (start, end - start) : null;
    }
}
