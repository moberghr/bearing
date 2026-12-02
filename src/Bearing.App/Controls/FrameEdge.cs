using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Bearing.App.Input;

namespace Bearing.App.Controls;

/// <summary>
/// The line topping the editor pane, in the active tab's environment colour, broken where that tab rests on it so
/// the tab opens into the pane (DECISIONS #12 / #13). Drawn, not laid out: moving the gap only repaints, so
/// following the strip's layout can never feed back into it.
/// </summary>
public sealed class FrameEdge : Control
{
    public static readonly StyledProperty<IBrush?> BrushProperty =
        AvaloniaProperty.Register<FrameEdge, IBrush?>(nameof(Brush));

    static FrameEdge() => AffectsRender<FrameEdge>(BrushProperty);

    private TabStrip? _strip;
    private Visual? _clip;

    /// <summary>The colour of the line. Transparent or null draws nothing.</summary>
    public IBrush? Brush
    {
        get => GetValue(BrushProperty);
        set => SetValue(BrushProperty, value);
    }

    /// <summary>The current gap, for tests: null while the line is unbroken.</summary>
    internal (double Start, double Width)? Gap { get; private set; }

    /// <summary>Follow <paramref name="strip"/>'s selected tab, clipped to <paramref name="clip"/> (its scroller).
    /// A <c>dormant</c> strip — the selection is in the other row — leaves the line whole.</summary>
    public void Track(TabStrip strip, Visual clip)
    {
        _strip = strip;
        _clip = clip;
        strip.LayoutUpdated += (_, _) => Recompute();
        strip.SelectionChanged += (_, _) => Recompute();
        LayoutUpdated += (_, _) => Recompute();
    }

    private void Recompute()
    {
        (double, double)? gap = null;
        if (_strip is { } strip && _clip is { } clip && !strip.Classes.Contains("dormant")
            && strip.SelectedIndex >= 0 && strip.ContainerFromIndex(strip.SelectedIndex) is { IsVisible: true } tab
            && tab.TranslatePoint(default, this) is { } at && clip.TranslatePoint(default, this) is { } clipAt)
        {
            gap = TabFrameGap.Compute(at.X, tab.Bounds.Width, at.Y + tab.Bounds.Height,
                clipAt.X, clipAt.X + clip.Bounds.Width);
        }
        if (gap == Gap) return;
        Gap = gap;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        if (Brush is not { } brush) return;
        var h = Bounds.Height;
        var w = Bounds.Width;
        if (Gap is not var (start, width))
        {
            context.FillRectangle(brush, new Rect(0, 0, w, h));
            return;
        }
        if (start > 0) context.FillRectangle(brush, new Rect(0, 0, start, h));
        var end = start + width;
        if (end < w) context.FillRectangle(brush, new Rect(end, 0, w - end, h));
    }
}
