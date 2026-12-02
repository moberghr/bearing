using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Bearing.Core.Workspace;
using static Bearing.App.Controls.Tokens;
using Path = Avalonia.Controls.Shapes.Path;

namespace Bearing.App.Controls;

/// <summary>
/// The small, stateless visual atoms the results dock is assembled from — a cell's value text, badges,
/// borderless buttons, the drawn glyph affordances, the read-only lock chip, the back bar and the dock
/// header's Stacked/Tabbed toggle (design RESULTS_GRID). Each returns a fresh control and holds no state, so
/// the composition code in <see cref="ResultView"/> is left with layout decisions only.
/// <para>
/// Every icon here is a vector <see cref="Path"/> rather than a font glyph: symbol glyphs (▸ ▾ ↗ ⤢ 🔒)
/// render clipped in the app font.
/// </para>
/// </summary>
public static class ResultChrome
{
    /// <summary>
    /// Content height a result's meta row always reserves, whether or not the commit group is showing.
    /// <para>
    /// The group (● N pending · Discard · Save) appears on the first pending edit and is a pixel taller than
    /// the row's other buttons, so revealing it grew the meta row and re-measured the grid beneath it —
    /// moving the row the user had just edited (#60). Reserving the taller state costs the clean row one
    /// pixel and costs the dirty row nothing, which is the right way round.
    /// </para>
    /// <para>
    /// A measured number, not a guess: 22 is the commit group's own height at the button metrics in
    /// <see cref="ResultEditToolbar"/>. <c>Ui.ResultGridScrollTests</c> asserts the grid does not change
    /// height across the first edit, so if those metrics move this fails rather than drifts.
    /// </para>
    /// </summary>
    public const double MetaRowContentHeight = 22;

    // Filled collapse triangles. Right = collapsed, down = expanded.
    private const string ChevronRightData = "M0,0 L5,4 L0,8 Z";
    private const string ChevronDownData = "M0,0 L8,0 L4,5 Z";

    /// <summary>The collapse triangle's geometry for a given fold state (re-assigned as it toggles).</summary>
    public static Geometry ChevronGeometry(bool collapsed)
        => Geometry.Parse(collapsed ? ChevronRightData : ChevronDownData);

    /// <summary>A collapse chevron plus its padded hit target. The caller wires the click (it owns the
    /// fold state) and re-points <c>Glyph.Data</c> at <see cref="ChevronGeometry"/> when it flips.</summary>
    public static (Border Hit, Path Glyph) Chevron(bool collapsed, bool visible)
    {
        var glyph = new Path
        {
            Fill = Res("Text.Faint"),
            Data = ChevronGeometry(collapsed),
            Stretch = Stretch.None,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var hit = new Border
        {
            Child = glyph,
            Background = Brushes.Transparent,
            Width = 16,
            Height = 16,
            Margin = new Thickness(0, 0, 4, 0),
            VerticalAlignment = VerticalAlignment.Center,
            IsVisible = visible,
            Cursor = visible ? new Cursor(StandardCursorType.Hand) : Cursor.Default,
        };
        return (hit, glyph);
    }

    /// <summary>A 9px/700 tinted chip appended after a column name (grey PK/FK, mint jsonb) or used
    /// as the inspector's type badge.</summary>
    public static Control Badge(string text, string colorKey)
        => new Border
        {
            Background = Tint(colorKey, 0x33),
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(4, 0),
            Margin = new Thickness(5, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = text,
                FontSize = Metric("Font.Caption"),
                FontWeight = FontWeight.Bold,
                Foreground = Res(colorKey),
            },
        };

    /// <summary>A borderless, dim, hand-cursor button for subtle inline actions. Each space-separated
    /// token (icon glyph, word) is its own vertically-centered TextBlock so a tall icon glyph doesn't
    /// enlarge the label's line-box and knock the words out of alignment with icon-less buttons.</summary>
    public static Button SubtleButton(string content, string tip)
    {
        var tokens = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        foreach (var t in content.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            tokens.Children.Add(new TextBlock { Text = t, FontSize = Metric("Font.Body"), VerticalAlignment = VerticalAlignment.Center });

        var b = new Button
        {
            Content = tokens,
            FontSize = Metric("Font.Body"),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(6, 2),
            Foreground = Res("Text.Dim"),
            Cursor = new Cursor(StandardCursorType.Hand),
            VerticalAlignment = VerticalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        ToolTip.SetTip(b, tip);
        return b;
    }

    /// <summary>
    /// A line icon from <c>Themes/Icons.axaml</c> at <paramref name="size"/>px, stroked in its button's
    /// Foreground (so hover recolors it like the button's text). Drawn rather than typed: a symbol glyph comes
    /// from whichever fallback font has it, and ⤓ ⌕ ✕ rendered clipped (#106). Kept on its 24×24 authoring
    /// grid like <see cref="LineIcon"/>, so icons drawn aligned stay aligned.
    /// </summary>
    public static Control Icon(string key, double size = 13)
    {
        var path = new Path
        {
            Data = Application.Current?.FindResource(key) as Geometry,
            StrokeThickness = 2,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
        };
        path.Bind(Avalonia.Controls.Shapes.Shape.StrokeProperty, new Binding(nameof(Button.Foreground))
        {
            RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor) { AncestorType = typeof(Button) },
        });
        return new Viewbox
        {
            Width = size,
            Height = size,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new Panel { Width = 24, Height = 24, Children = { path } },
        };
    }

    /// <summary><see cref="SubtleButton"/> with a drawn icon before its label.</summary>
    public static Button SubtleIconButton(string iconKey, string label, string tip)
        => WithLeadingIcon(SubtleButton(label, tip), Icon(iconKey));

    /// <summary><see cref="SubtleButton"/> led by <see cref="DownArrowIcon"/> — "all" and "Export".</summary>
    public static Button SubtleDownArrowButton(string label, string tip)
        => WithLeadingIcon(SubtleButton(label, tip), DownArrowIcon());

    private static Button WithLeadingIcon(Button b, Control icon)
    {
        if (b.Content is StackPanel tokens) tokens.Children.Insert(0, icon);
        return b;
    }

    /// <summary>
    /// <c>Icon.DownArrow</c> drawn 1:1 on its own 9×12 grid, stroked in its button's Foreground. Not through
    /// <see cref="Icon"/>: that one assumes the 24×24 grid, and scaling a 9-wide arrow into a square box is how
    /// the previous arrow ended up off-centre with its left edge clipped.
    /// </summary>
    public static Control DownArrowIcon()
    {
        var path = new Path
        {
            Data = Application.Current?.FindResource("Icon.DownArrow") as Geometry,
            StrokeThickness = 1.3,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
        };
        path.Bind(Avalonia.Controls.Shapes.Shape.StrokeProperty, new Binding(nameof(Button.Foreground))
        {
            RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor) { AncestorType = typeof(Button) },
        });
        return new Panel { Width = 9, Height = 12, VerticalAlignment = VerticalAlignment.Center, Children = { path } };
    }

    /// <summary>A borderless text/glyph button used for inspector controls (copy, close, toggles) and the
    /// stats bar's Clear.</summary>
    public static Button IconTextButton(string content, string tip, double? fontSize = null)
    {
        var b = new Button
        {
            Content = content,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(6, 2),
            Foreground = Res("Text.Dim"),
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        if (fontSize is { } size) b.FontSize = size;
        ToolTip.SetTip(b, tip);
        return b;
    }

    /// <summary>
    /// A button whose icon is <i>drawn</i> rather than typed. Symbol glyphs (⧉, ✕) are not in every UI font,
    /// and a fallback face renders them at the wrong advance width — clipped, or as tofu. A stroked path
    /// always looks the same. Same transparent chrome as <see cref="IconTextButton"/>.
    /// </summary>
    public static Button GlyphIconButton(string data, string tip, double size = 13)
    {
        var b = new Button
        {
            Content = new Path
            {
                Data = Geometry.Parse(data),
                Stroke = Res("Text.Dim"),
                StrokeThickness = 1.2,
                StrokeLineCap = PenLineCap.Round,
                Stretch = Stretch.Uniform,
                Width = size,
                Height = size,
            },
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(7, 4),
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        ToolTip.SetTip(b, tip);
        return b;
    }

    /// <summary>
    /// The text inside a value cell, in the one place that decides how a value looks: dimmed italic for a
    /// NULL, code colour for a number, primary text otherwise, with the grid's text inset and ellipsis
    /// trimming.
    /// <para>
    /// Shared rather than per-cell-kind because it drifted the moment it was not: the foreign-key cell built
    /// its own TextBlock and set neither <c>Foreground</c> nor <c>FontStyle</c>, so a NULL FK rendered as
    /// bright upright text — the one column where "(null)" looked like a real value (#61) — and a live FK
    /// value inherited the theme's plain white instead of <c>Text.Primary</c>. A third cell kind now cannot
    /// drift the same way.
    /// </para>
    /// </summary>
    /// <param name="numeric">Numbers get <c>Text.Code</c>. Foreign keys pass false even though they are
    /// usually integers: they are identifiers, and the grid already sets them apart with the FK badge and the
    /// jump glyph.</param>
    /// <param name="invalid">
    /// A pending edit that will reach the server as raw text and be rejected there
    /// (<c>ResultEditModel.WillReachServerAsText</c>). Drawn amber, the colour this grid already uses for
    /// "true but not what you think" — the <c>no tz</c> badge's.
    /// <para>
    /// It earns a state of its own because digit grouping removed the accidental one such a cell had: in a
    /// column drawing <c>1,234</c> for 1234, a typed-back <c>1,234</c> is refused by the parser and looks
    /// exactly like a value that was not. Amber is the only thing separating them, and it covers the cases
    /// that never had a signal either (a word typed into an integer column).
    /// </para>
    /// </param>
    /// <param name="expression">
    /// The SQL a pending edit in this cell stands for (#149), or null for an ordinary value. Drawn in the
    /// function colour rather than amber: amber means "this will be refused", and an expression is the
    /// opposite claim. The text on screen is the expression itself, so the cell already says what will run —
    /// the tooltip says that it will run rather than be stored.
    /// </param>
    public static TextBlock ValueText(
        string text, bool isNull, bool numeric, bool invalid = false, string? expression = null)
    {
        var block = new TextBlock
        {
            Text = text,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(ResultGridChrome.CellTextMargin, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = isNull ? NullBrush
                : expression is not null ? Res("Syntax.Func")
                : invalid ? Res("Warn.Amber")
                : numeric ? Res("Text.Code") : Res("Text.Primary"),
            FontStyle = isNull || expression is not null ? FontStyle.Italic : FontStyle.Normal,
        };
        if (expression is not null)
            ToolTip.SetTip(block, $"Evaluated by the server on save: {expression}");
        return block;
    }

    /// <summary>A small drawn "⤢" inspect icon that opens the cell inspector.</summary>
    public static Control InspectAffordance()
        => GlyphButton("M1,6 V1 H6 M1,1 L6,6 M13,8 V13 H8 M13,13 L8,8", Res("Syntax.Table"),
            width: 18, height: 16, margin: new Thickness(2, 0, 2, 0), tip: "Inspect value");

    /// <summary>A drawn "↗" jump icon that navigates to a foreign key's referenced row.</summary>
    public static Control JumpAffordance()
        => GlyphButton("M1,9 L9,1 M4,1 L9,1 L9,6", LinkBrush,
            width: 16, height: 16, margin: new Thickness(2, 0, 4, 0), tip: "Open referenced row");

    /// <summary>A bool cell's indicator, drawn rather than a Fluent <c>CheckBox</c>: at 14px it sits inside
    /// the 26px row instead of forcing it to Fluent's 32px minimum. Checked fills with the accent and a white
    /// tick, unchecked is an empty outline, NULL an outline with a dim dash — the CheckBox's own three states.
    /// <para>
    /// Its bounds are exactly the visible box, which is what the click-to-toggle gesture hit-tests against
    /// (<c>GridSelectionController.TryToggleBoolAtPointer</c>) — a Fluent CheckBox reserved room for a label
    /// this never has, so a click beside or above the box counted as a click on it.
    /// </para></summary>
    public static Control BoolIndicator(bool? value)
    {
        var box = new Border
        {
            Width = BoolBoxSize,
            Height = BoolBoxSize,
            CornerRadius = new CornerRadius(3),
            BorderThickness = new Thickness(1),
            BorderBrush = value == true ? AccentFill : Res("Border.Control"),
            Background = value == true ? AccentFill : Brushes.Transparent,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (value == false) return box;   // an empty outline; nothing to draw inside
        box.Child = new Path
        {
            // A tick on the accent fill, or the indeterminate dash a NULL shows.
            Data = Geometry.Parse(value == true ? "M0,3 L2.8,5.8 L7.6,0.6" : "M0,0 L6,0"),
            Stroke = value == true ? Brushes.White : Res("Text.Faint"),
            StrokeThickness = 1.6,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
            Stretch = Stretch.None,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        return box;
    }

    /// <summary>Side of the bool indicator's box. Kept under the grid's 26px row floor on purpose.</summary>
    private const double BoolBoxSize = 14;

    /// <summary>The checked fill: the platform accent, which is what the Fluent CheckBox this replaced was
    /// filling with. Deliberately not a Bearing token — the desktop's accent (GNOME's blue, a Windows user
    /// accent) is what the indicator looked like before it was drawn by hand, and hardcoding one blue would
    /// freeze whichever machine it was sampled on. Falls back to the palette's azure if the theme exposes no
    /// platform accent, so a missing key can't render an invisible box.</summary>
    private static IBrush AccentFill
        => Application.Current?.FindResource("SystemAccentColor") is Color accent
            ? new SolidColorBrush(accent)
            : Res("Syntax.Func");

    /// <summary>A stroked vector glyph wrapped in a transparent Border so the whole box is the hit target.</summary>
    private static Border GlyphButton(string data, IBrush stroke, double width, double height, Thickness margin, string tip)
    {
        var glyph = new Path
        {
            Data = Geometry.Parse(data),
            Stroke = stroke,
            StrokeThickness = 1.3,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
            Stretch = Stretch.None,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var box = new Border
        {
            Child = glyph,
            Background = Brushes.Transparent,
            Width = width,
            Height = height,
            Margin = margin,
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        ToolTip.SetTip(box, tip);
        return box;
    }

    /// <summary>
    /// The body of a result that has no grid — a statement message or an error. One line of text, so it takes
    /// the data font size rather than inheriting the frame's, and it is inset to the same left edge as a
    /// grid's first column so a run of mixed results lines up.
    /// <para>
    /// <see cref="SelectableTextBlock"/>, not <see cref="TextBlock"/>: a failed statement's message is the one
    /// thing on this pane people most want out of the app — into a search, a ticket, a colleague's chat — and
    /// a plain TextBlock silently refuses to be selected. A grid result has Ctrl+C over its cells; this had
    /// nothing, so the text had to be retyped from the screen.
    /// </para>
    /// </summary>
    public static Control ResultText(string text, IBrush foreground, bool wrap = false)
        => new SelectableTextBlock
        {
            Text = text,
            Foreground = foreground,
            FontSize = ResultGridChrome.CellFontSize,
            Margin = new Thickness(ResultGridChrome.HeaderPadding + 2, 8),
            TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
        };

    /// <summary>An amber padlock chip for a locked (read-only) result; the reason lives in the tooltip
    /// (design RESULTS_GRID §8).</summary>
    public static Control LockChip(string reason)
    {
        var padlock = new Path
        {
            Data = Geometry.Parse("M2,5 h7 v6 h-7 z M3.5,5 v-1.5 a2,2 0 0 1 4,0 v1.5"),
            Stroke = Res("Accent.Brand"),
            StrokeThickness = 1.2,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
            Stretch = Stretch.None,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var chip = new Border
        {
            Background = Tint("Accent.Brand", 0x1E),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 3),
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = new Cursor(StandardCursorType.Help),
            Child = padlock,
        };
        ToolTip.SetTip(chip, $"Read-only — {reason}");
        return chip;
    }

    /// <summary>A slim "‹ Back" bar that returns to the pre-navigation result (foreign-key history).</summary>
    public static Control BackBar(Action onBack)
    {
        var arrow = new Path
        {
            Data = Geometry.Parse("M5,1 L1,5 L5,9 M1,5 L10,5"),
            Stroke = LinkBrush,
            StrokeThickness = 1.4,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
            Stretch = Stretch.None,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var inner = new StackPanel { Orientation = Orientation.Horizontal };
        inner.Children.Add(arrow);
        inner.Children.Add(new TextBlock { Text = "Back", Foreground = LinkBrush, Margin = new Thickness(5, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });

        var back = new Button
        {
            Content = inner,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(6, 2),
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        back.Click += (_, _) => onBack();

        return new Border
        {
            Background = Res("Bg.Window"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            BorderBrush = SeparatorBrush,
            Padding = new Thickness(6, 2),
            Child = back,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
    }

    /// <summary>The inline-results glyph: text lines with a small table between them.</summary>
    public const string InlineGlyph = "M1,1.5 H12 M2,4 H11 V8.5 H2 Z M1,11 H12";

    /// <summary>The results-pane glyph: a window with its lower part filled — results below, not inline.</summary>
    public const string PaneGlyph = "M1,1 H11 V11 H1 Z M1,7 H11";

    /// <summary>The back arrow on an inline zone's header (FK navigation).</summary>
    public const string BackGlyph = "M5,2 L1,6 L5,10 M1,6 L11,6";

    /// <summary>
    /// The right-hand actions of an inline zone's one header bar (spec §5): Back (while FK navigation has a
    /// frame to return to), the Stacked/Tabbed toggle (only when there are several sets to arrange), the
    /// placement toggle back to the pane, and ✕. Null callbacks leave their button off.
    /// </summary>
    public static StackPanel ZoneActions(
        Action? onBack, ResultsViewMode? viewMode, Action<ResultsViewMode> onPick,
        Action? onShowInPane, Action? onClose)
    {
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0),
        };
        if (onBack is not null)
        {
            var back = GlyphIconButton(BackGlyph, "Back (foreign-key navigation)", size: 12);
            back.Click += (_, _) => onBack();
            actions.Children.Add(back);
        }
        if (viewMode is { } mode)
        {
            actions.Children.Add(LayoutDropdown(mode, onPick, onShowInline: null));
        }
        if (onShowInPane is not null)
        {
            var pane = GlyphIconButton(PaneGlyph, "Show results in the pane instead of inline", size: 12);
            pane.Click += (_, _) => onShowInPane();
            actions.Children.Add(pane);
        }
        if (onClose is not null)
        {
            var close = GlyphIconButton("M1.5,1.5 L11.5,11.5 M11.5,1.5 L1.5,11.5", "Close these results", size: 11);
            close.Click += (_, _) => onClose();
            actions.Children.Add(close);
        }
        return actions;
    }

    /// <summary>An inline zone's own top bar, used when the zone has something to say above its sets — a
    /// batch caption, a "statement removed" notice, or several sets to arrange — with the actions at the right.</summary>
    public static Control ZoneHeader(string? text, bool warn, Control actions)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var label = new TextBlock
        {
            Text = text ?? "",
            FontSize = Metric("Font.Body"),
            Foreground = warn ? Res("Warn.Amber") : Res("Text.Dim"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        Grid.SetColumn(label, 0);
        Grid.SetColumn(actions, 1);
        grid.Children.Add(label);
        grid.Children.Add(actions);
        return new Border
        {
            Background = Res("Bg.Window"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            BorderBrush = SeparatorBrush,
            Padding = new Thickness(10, 3),
            Child = grid,
        };
    }

    /// <summary>
    /// The pane's actions (docs/redesign SPEC §3.7): the Layout dropdown and ✕, with a 10px gap. They end the
    /// result's own meta row when there is one result — one toolbar row, not a RESULTS header above it — and a
    /// slim <see cref="DockHeaderRow"/> when several sets share the pane.
    /// </summary>
    /// <param name="onClose">Collapses the results pane. Null leaves the ✕ off entirely — a close button on a
    /// dock nothing can close is a dead control, and <see cref="ResultView"/> is used bare in tests.</param>
    /// <param name="closeTip">The ✕'s tooltip, naming the gesture that does the same thing (live keymap).</param>
    /// <param name="onShowInline">Switches to inline results; offered as the dropdown's third choice. Null
    /// leaves it out.</param>
    public static StackPanel DockActions(
        ResultsViewMode active, Action<ResultsViewMode> onPick,
        Action? onClose = null, string closeTip = "Close results", Action? onShowInline = null)
    {
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0),
        };
        actions.Children.Add(LayoutDropdown(active, onPick, onShowInline));
        if (onClose is not null)
        {
            var close = GlyphIconButton("M1.5,1.5 L11.5,11.5 M11.5,1.5 L1.5,11.5", closeTip, size: 11);
            close.Padding = new Thickness(4, 4);
            close.Click += (_, _) => onClose();
            actions.Children.Add(close);
        }
        return actions;
    }

    /// <summary>The pane's header when several result sets share it: their count, then <see cref="DockActions"/>.
    /// Same surface as a meta row, so the two read as one toolbar family.</summary>
    public static Control DockHeaderRow(string text, Control actions)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), MinHeight = MetaRowContentHeight };
        var label = new TextBlock
        {
            Text = text,
            FontSize = Metric("Font.Body"),
            Foreground = Res("Text.Dim"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(actions, 1);
        grid.Children.Add(label);
        grid.Children.Add(actions);
        return new Border
        {
            Background = Res("Bg.Chrome"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            BorderBrush = SeparatorBrush,
            Padding = new Thickness(10, 5),
            Child = grid,
        };
    }

    // Drawn layout glyphs (12×12): three bars; a page with a tab; the inline glyph above.
    private const string StackedGlyph = "M1,2.5 H11 M1,6 H11 M1,9.5 H11";
    private const string TabbedGlyph = "M1,3.5 H11 V11 H1 Z M1,3.5 V1 H5.5 V3.5";

    /// <summary>
    /// The Layout dropdown (SPEC §3.7): the current layout's glyph and name, a chevron, and a menu of Stacked /
    /// Tabbed (/ Inline). Replaces the segmented Stacked/Tabbed control. <paramref name="onPick"/> fires only for
    /// a mode other than <paramref name="active"/>.
    /// </summary>
    public static Button LayoutDropdown(ResultsViewMode active, Action<ResultsViewMode> onPick, Action? onShowInline)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        content.Children.Add(Glyph(active == ResultsViewMode.Tabbed ? TabbedGlyph : StackedGlyph));
        content.Children.Add(new TextBlock
        {
            Text = active == ResultsViewMode.Tabbed ? "Tabbed" : "Stacked",
            FontSize = Metric("Font.Small"),
            Foreground = Res("Text.Code"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        content.Children.Add(new Path
        {
            Data = Geometry.Parse("M1,1 L4,4 L7,1"),
            Stroke = Res("Text.Dim"),
            StrokeThickness = 1.3,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
            VerticalAlignment = VerticalAlignment.Center,
        });

        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight };
        menu.Items.Add(LayoutItem("Stacked", StackedGlyph, active == ResultsViewMode.Stacked,
            () => { if (active != ResultsViewMode.Stacked) onPick(ResultsViewMode.Stacked); }));
        menu.Items.Add(LayoutItem("Tabbed", TabbedGlyph, active == ResultsViewMode.Tabbed,
            () => { if (active != ResultsViewMode.Tabbed) onPick(ResultsViewMode.Tabbed); }));
        if (onShowInline is not null)
            menu.Items.Add(LayoutItem("Inline", InlineGlyph, isChecked: false, onShowInline));

        var button = new Button
        {
            Content = content,
            Height = 24,
            Padding = new Thickness(8, 0),
            Background = Brushes.Transparent,
            BorderBrush = Res("Border.Control"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            VerticalAlignment = VerticalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Cursor = new Cursor(StandardCursorType.Hand),
            Flyout = menu,
        };
        ToolTip.SetTip(button, onShowInline is null ? "Results layout: Stacked or Tabbed" : "Results layout: Stacked, Tabbed or Inline");
        Avalonia.Automation.AutomationProperties.SetName(button, $"Results layout: {(active == ResultsViewMode.Tabbed ? "Tabbed" : "Stacked")}");
        return button;
    }

    private static MenuItem LayoutItem(string header, string glyph, bool isChecked, Action pick)
    {
        var item = new MenuItem
        {
            Header = header,
            Icon = Glyph(glyph),
            ToggleType = MenuItemToggleType.Radio,
            GroupName = "resultsLayout",
            IsChecked = isChecked,
        };
        item.Click += (_, _) => pick();
        return item;
    }

    private static Path Glyph(string data) => new()
    {
        Data = Geometry.Parse(data),
        Stroke = Res("Text.Dim"),
        StrokeThickness = 1.2,
        StrokeLineCap = PenLineCap.Round,
        StrokeJoin = PenLineJoin.Round,
        Width = 12,
        Height = 12,
        VerticalAlignment = VerticalAlignment.Center,
    };
}
