using Bearing.App.Input;
using Xunit;

namespace Bearing.App.Tests;

/// <summary>Where the editor pane's line opens under the active tab (DECISIONS #13).</summary>
public class TabFrameGapTests
{
    [Fact]
    public void A_tab_resting_on_the_line_opens_it_inside_its_outline()
        => Assert.Equal((102.0, 116.0), TabFrameGap.Compute(100, 120, 0, 0, 800));

    [Fact]
    public void A_tab_a_row_above_the_line_leaves_it_whole()
        => Assert.Null(TabFrameGap.Compute(100, 120, -30, 0, 800));

    [Fact]
    public void A_tab_scrolled_part_way_off_opens_only_the_part_on_screen()
        => Assert.Equal((0.0, 78.0), TabFrameGap.Compute(-40, 120, 0, 0, 800));

    [Fact]
    public void A_tab_scrolled_entirely_off_leaves_the_line_whole()
        => Assert.Null(TabFrameGap.Compute(900, 120, 0, 0, 800));

    [Fact]
    public void Sub_pixel_layout_still_counts_as_resting()
        => Assert.NotNull(TabFrameGap.Compute(100, 120, 0.7, 0, 800));
}
