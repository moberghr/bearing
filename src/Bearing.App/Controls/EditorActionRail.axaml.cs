using System;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Bearing.App.Input;
using Bearing.App.ViewModels;

namespace Bearing.App.Controls;

/// <summary>
/// The editor's action rail (#130): Run (Stop while running), Explain (right-click: Explain and analyse) and
/// Format, down the left of the editor. Each click invokes the registered command, resolved through
/// <see cref="Commands"/>; tooltips carry the live keymap's gesture, resolved through <see cref="Gestures"/>.
/// The window hands both in, as it does for the connection bar.
/// </summary>
public partial class EditorActionRail : UserControl
{
    private string _runTip = "Run statement";

    /// <summary>Resolves a command id to the registered command. Set by the window.</summary>
    public Func<string, KeyCommand?>? Commands { get; set; }

    /// <summary>Resolves a command id to its display gesture ("Ctrl+Enter"), or null when unbound.</summary>
    public Func<string, string?>? Gestures { get; set; }

    public EditorActionRail()
    {
        InitializeComponent();
        // Run's tip depends on whether a statement is in flight, which changes under the pointer; read it when
        // the tip is about to show rather than keeping a binding in step with two sources.
        RailRunButton.PointerEntered += (_, _) =>
            ToolTip.SetTip(RailRunButton, Vm?.Execution.IsBusy == true ? "Stop (Esc)" : _runTip);
    }

    private ShellViewModel? Vm => DataContext as ShellViewModel;

    /// <summary>Re-read the shortcut text from the keymap. The window calls this wherever it re-syncs its menus.</summary>
    public void SyncGestures()
    {
        _runTip = Tip("Run statement", CommandIds.Run) + " — right-click to run all";
        ToolTip.SetTip(RailRunButton, _runTip);
        ToolTip.SetTip(RailExplainButton,
            Tip("Explain plan", CommandIds.QueryExplain) + " — right-click to explain and analyse");
        ToolTip.SetTip(RailFormatButton, Tip("Format SQL", CommandIds.EditorFormat));
    }

    private string Tip(string what, string commandId)
        => Gestures?.Invoke(commandId) is { Length: > 0 } gesture ? $"{what} ({gesture})" : what;

    private void Invoke(string commandId)
    {
        if (Commands?.Invoke(commandId) is { } command && command.CanRun()) command.Invoke();
    }

    private void OnRunClick(object? sender, RoutedEventArgs e)
    {
        if (Vm?.Execution.IsBusy == true) { Vm.Execution.CancelExecution(); return; }
        Invoke(CommandIds.Run);
    }

    private void OnRunAllClick(object? sender, RoutedEventArgs e) => Invoke(CommandIds.QueryRunAll);

    private void OnExplainClick(object? sender, RoutedEventArgs e) => Invoke(CommandIds.QueryExplain);

    private void OnExplainAnalyzeClick(object? sender, RoutedEventArgs e) => Invoke(CommandIds.QueryExplainAnalyze);

    private void OnFormatClick(object? sender, RoutedEventArgs e) => Invoke(CommandIds.EditorFormat);
}
