using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Path = Avalonia.Controls.Shapes.Path;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Media;
using Bearing.App.ViewModels;
using static Bearing.App.Controls.Tokens;

namespace Bearing.App.Controls;

/// <summary>
/// The project picker at the top of the sidebar (docs/redesign SPEC §3.3 — the spec calls it the workspace):
/// folder glyph, the open project's name, a chevron. One control for what used to be the toolbar's project
/// combo <i>and</i> its ⋯ actions button: the flyout lists the recent projects, then Rename / Open / New /
/// Remove.
/// <para>
/// The actions are the window's (they need its dialogs), handed in as callbacks. The flyout is built on every
/// click — the recent list and the current project both change — and shown with <c>ShowAt</c> rather than
/// filled from <c>Opening</c> (§9.12).
/// </para>
/// </summary>
public sealed class ProjectPicker : Button
{
    protected override Type StyleKeyOverride => typeof(Button);

    public Action<RecentProjectItem>? SwitchTo { get; set; }
    public Action? Rename { get; set; }
    public Action? OpenProject { get; set; }
    public Action? NewProject { get; set; }
    public Action? Remove { get; set; }

    public ProjectPicker()
    {
        Name = "ProjectPicker";
        HorizontalAlignment = HorizontalAlignment.Stretch;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Center;
        Height = 30;
        Padding = new Thickness(10, 0);
        CornerRadius = new CornerRadius(8);
        BorderThickness = new Thickness(1);
        Background = Res("Bg.Editor");
        BorderBrush = Res("Border.Control");
        Foreground = Res("Text.Primary");
        Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand);

        var folder = new Path
        {
            Data = Application.Current?.FindResource("Icon.Folder") as Geometry,
            Stroke = Res("Warn.Amber"),
            StrokeThickness = 1.6,
            StrokeJoin = PenLineJoin.Round,
            Stretch = Stretch.Uniform,
            Width = 14,
            Height = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        };
        var name = new TextBlock
        {
            FontSize = 14,
            FontWeight = FontWeight.Medium,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        name.Bind(TextBlock.TextProperty, new Binding(nameof(ShellViewModel.CurrentProjectName)) { TargetNullValue = "No project" });
        var chevron = new Path
        {
            Data = Geometry.Parse("M1,1 L5,5 L9,1"),
            Stroke = Res("Text.Dim"),
            StrokeThickness = 1.4,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        Grid.SetColumn(name, 1);
        Grid.SetColumn(chevron, 2);
        row.Children.Add(folder);
        row.Children.Add(name);
        row.Children.Add(chevron);
        Content = row;

        this.Bind(ToolTip.TipProperty, new Binding(nameof(ShellViewModel.CurrentProjectName))
        {
            StringFormat = "Project: {0} · switch project or edit projects",
            TargetNullValue = "Open or create a project",
        });
        this.Bind(Avalonia.Automation.AutomationProperties.NameProperty, new Binding(nameof(ShellViewModel.CurrentProjectName))
        {
            StringFormat = "Project: {0}",
            TargetNullValue = "Project: none",
        });

        Click += (_, _) => ShowMenu();
    }

    private void ShowMenu()
    {
        if (DataContext is not ShellViewModel vm) return;
        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
        foreach (var p in vm.RecentProjects.ToList())
        {
            var captured = p;
            var item = new MenuItem
            {
                Header = p.Name,
                ToggleType = MenuItemToggleType.Radio,
                IsChecked = p.Directory == vm.ProjectDirectory,
            };
            ToolTip.SetTip(item, p.Directory);
            item.Click += (_, _) => { if (captured.Directory != vm.ProjectDirectory) SwitchTo?.Invoke(captured); };
            menu.Items.Add(item);
        }
        if (menu.Items.Count > 0) menu.Items.Add(new Separator());
        menu.Items.Add(Action("Rename project…", Rename, enabled: vm.ProjectDirectory is not null));
        menu.Items.Add(Action("Open project…", OpenProject));
        menu.Items.Add(Action("New project…", NewProject));
        menu.Items.Add(new Separator());
        menu.Items.Add(Action("Remove project…", Remove, enabled: vm.ProjectDirectory is not null));
        menu.ShowAt(this);
    }

    private static MenuItem Action(string header, Action? run, bool enabled = true)
    {
        var item = new MenuItem { Header = header, IsEnabled = enabled && run is not null };
        item.Click += (_, _) => run?.Invoke();
        return item;
    }
}
