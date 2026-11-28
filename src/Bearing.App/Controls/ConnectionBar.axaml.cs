using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Interactivity;
using Bearing.App.ViewModels;

namespace Bearing.App.Controls;

/// <summary>
/// The active tab's connection bar (docs/redesign SPEC §3.5): connection › database picker, the live run timer,
/// transaction controls and the commit-mode dropdown. The values were already per tab
/// (<see cref="EditorTabViewModel.ConnectionId"/> / <c>DatabaseName</c>); this bar is where that becomes
/// visible. Run is not here: it lives in the editor's action rail (#130, DECISIONS #8).
/// </summary>
public partial class ConnectionBar : UserControl
{
    private readonly MenuItem _manual;
    private readonly MenuItem _auto;

    public ConnectionBar()
    {
        InitializeComponent();

        // Radio items bound to the mode in force; choosing one goes through the same refusal the old pill had
        // (switching to auto is refused while a tab on this connection holds a transaction).
        _manual = ModeItem("Manual", manual: true);
        _auto = ModeItem("Auto", manual: false);
        CommitModeButton.Flyout = new MenuFlyout
        {
            Placement = PlacementMode.BottomEdgeAlignedRight,
            Items = { _manual, _auto },
        };

        DataContextChanged += (_, _) =>
        {
            _manual.DataContext = DataContext;
            _auto.DataContext = DataContext;
        };
    }

    private ShellViewModel? Vm => DataContext as ShellViewModel;

    private MenuItem ModeItem(string header, bool manual)
    {
        var item = new MenuItem { Header = header, ToggleType = MenuItemToggleType.Radio, GroupName = "commitMode" };
        item.Bind(MenuItem.IsCheckedProperty, new Binding("Execution.IsManualCommit")
        {
            Mode = BindingMode.OneWay,
            Converter = manual ? null : Avalonia.Data.Converters.BoolConverters.Not,
        });
        item.Click += (_, _) => Vm?.Execution.SetCommitMode(manual);
        return item;
    }

    private async void OnCommitClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm) await vm.Execution.CommitTransactionAsync();
    }

    private async void OnRollbackClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm) await vm.Execution.RollbackTransactionAsync();
    }

    /// <summary>
    /// The picker's flyout, built fresh on every open: connections (switching changes this tab only), this
    /// server's databases, then Connect / Disconnect. Built and shown here rather than bound — its contents
    /// depend on the tab and on a database list that arrives asynchronously, and a menu filled from
    /// <c>Opening</c> is the pattern §9.12 rules out.
    /// </summary>
    private void OnPickerClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        var conns = vm.Connections;
        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedLeft };

        menu.Items.Add(Heading("Connections"));
        var current = conns.SelectedTabConnection;
        if (conns.Connections.Count == 0) menu.Items.Add(Heading("No connections in this project"));
        foreach (var c in conns.Connections)
        {
            var captured = c;
            var item = new MenuItem
            {
                Header = c.Name,
                ToggleType = MenuItemToggleType.Radio,
                IsChecked = current?.Id == c.Id,
            };
            item.Click += (_, _) => conns.SelectedTabConnection = captured;
            menu.Items.Add(item);
        }

        if (current is not null)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(Heading("Databases"));
            if (conns.TabDatabases.Count == 0)
                menu.Items.Add(Heading("Connect to list this server's databases"));
            foreach (var db in conns.TabDatabases.ToList())
            {
                var captured = db;
                var item = new MenuItem
                {
                    Header = db,
                    ToggleType = MenuItemToggleType.Radio,
                    IsChecked = string.Equals(conns.SelectedTabDatabase, db, StringComparison.Ordinal),
                };
                item.Click += (_, _) => conns.SelectedTabDatabase = captured;
                menu.Items.Add(item);
            }

            menu.Items.Add(new Separator());
            // Same command and same words as the old power toggle: Connect / Cancel connecting / Disconnect.
            menu.Items.Add(new MenuItem { Header = conns.ToggleTip, Command = conns.ToggleConnectionCommand });
        }

        menu.ShowAt(ConnectionPicker);
    }

    private static MenuItem Heading(string text) => new() { Header = text, IsEnabled = false };
}
