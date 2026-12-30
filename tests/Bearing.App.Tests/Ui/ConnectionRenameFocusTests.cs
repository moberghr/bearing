using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Bearing.App.Controls;
using Bearing.App.ViewModels;
using Bearing.Demo;
using Xunit;

namespace Bearing.App.Tests.Ui;

/// <summary>
/// Renaming a connection or a connection folder from the tree's context menu (#210). The box was shown but never
/// given the keyboard, so focus stayed on the tree row: typing and Ctrl+A went to the tree's type-ahead search,
/// which highlights matching rows, instead of to the name. And while a search was active, the tree's tunnel
/// handler took Backspace and Escape before a focused box could see them.
/// <para>
/// Asserts focus, selection, the box's text and the rows' <c>IsMatch</c>. A headless key press carries no
/// OS-generated text input, so what Ctrl+A did on a real Windows tree is not modelled here; with the box focused
/// it no longer matters.
/// </para>
/// </summary>
[Collection(UiTestCollection.Name)]
public class ConnectionRenameFocusTests
{
    private readonly UiTestSession _ui;

    public ConnectionRenameFocusTests(UiTestSession ui) => _ui = ui;

    [Fact]
    public Task Rename_connection_puts_the_caret_in_the_box_with_the_name_selected() => _ui.Run(async () =>
    {
        using var shell = await DemoShellAsync(nameof(Rename_connection_puts_the_caret_in_the_box_with_the_name_selected));
        var sidebar = Sidebar(shell);
        var server = shell.Vm.Connections.ServerNodes.OfType<ServerNodeViewModel>().First();

        FocusRow(shell, sidebar, server);   // where focus goes back to when the context menu closes
        Click(sidebar, "Rename", server);
        shell.Pump();

        var box = RenameBox(sidebar, server);
        Assert.True(box.IsFocused, "the rename box was shown but never given the keyboard");
        AssertWholeNameSelected(box, server.Title);

        shell.Window.KeyPress(Key.A, RawInputModifiers.Control, PhysicalKey.A, null);
        shell.Window.KeyRelease(Key.A, RawInputModifiers.Control, PhysicalKey.A, null);
        shell.Pump();

        AssertWholeNameSelected(box, server.Title);
        Assert.DoesNotContain(Rows(shell), n => n.IsMatch);

        shell.Window.KeyTextInput("x");
        shell.Pump();

        Assert.Equal("x", server.RenameDraft);
        Assert.DoesNotContain(Rows(shell), n => n.IsMatch);
    });

    [Fact]
    public Task Rename_folder_puts_the_caret_in_the_box_with_the_name_selected() => _ui.Run(async () =>
    {
        using var shell = await DemoShellAsync(nameof(Rename_folder_puts_the_caret_in_the_box_with_the_name_selected));
        await shell.Vm.Connections.CreateFolderAsync("Staging", null);
        shell.Pump();
        var sidebar = Sidebar(shell);
        var folder = shell.Vm.Connections.ServerNodes.OfType<ConnectionFolderNodeViewModel>().Single();

        FocusRow(shell, sidebar, folder);
        Click(sidebar, "Rename", folder);
        shell.Pump();

        var box = RenameBox(sidebar, folder);
        Assert.True(box.IsFocused, "the folder's rename box was shown but never given the keyboard");
        AssertWholeNameSelected(box, folder.Title);
    });

    /// <summary>With a type-ahead search active, the tree's tunnel handler ran before the box and took
    /// Backspace (shortening the search, not the name) and Escape (clearing the search, so the rename stayed
    /// open).</summary>
    [Fact]
    public Task An_active_tree_search_leaves_the_rename_box_its_keys() => _ui.Run(async () =>
    {
        using var shell = await DemoShellAsync(nameof(An_active_tree_search_leaves_the_rename_box_its_keys));
        var sidebar = Sidebar(shell);
        var server = shell.Vm.Connections.ServerNodes.OfType<ServerNodeViewModel>().First();

        FocusRow(shell, sidebar, server);
        shell.Window.KeyTextInput(server.Title[..1]);
        shell.Pump();
        Assert.True(server.IsMatch, "precondition: the type-ahead search did not run");

        Click(sidebar, "Rename", server);
        shell.Pump();
        var box = RenameBox(sidebar, server);
        Assert.True(box.IsFocused);
        box.SelectionStart = box.SelectionEnd = box.Text!.Length;   // caret at the end, nothing selected

        shell.Window.KeyPress(Key.Back, RawInputModifiers.None, PhysicalKey.Backspace, null);
        shell.Window.KeyRelease(Key.Back, RawInputModifiers.None, PhysicalKey.Backspace, null);
        shell.Pump();

        Assert.Equal(server.Title[..^1], server.RenameDraft);
        Assert.True(server.IsMatch, "Backspace in the rename box went to the tree search");

        shell.Window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        shell.Window.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        shell.Pump();

        Assert.False(server.IsRenaming, "Escape in the rename box went to the tree search instead of cancelling");
    });

    // ---- helpers ----------------------------------------------------------------------------------

    private static async Task<ShellHarness> DemoShellAsync(string name)
    {
        var shell = await ShellHarness.ShowAsync(name, new DemoProvider());
        await shell.Vm.StartDemoAsync(shell.ProjectDirectory, DemoMode.WelcomeScript);
        shell.Pump();
        return shell;
    }

    private static SidebarView Sidebar(ShellHarness shell)
        => shell.Window.GetVisualDescendants().OfType<SidebarView>().Single();

    private static TreeView SchemaTree(SidebarView sidebar)
        => sidebar.GetVisualDescendants().OfType<TreeView>().Single(t => t.Name == "SchemaTree");

    private static void FocusRow(ShellHarness shell, SidebarView sidebar, SchemaNodeViewModel node)
    {
        var tree = SchemaTree(sidebar);
        tree.SelectedItem = node;
        shell.Pump();
        var row = tree.GetVisualDescendants().OfType<TreeViewItem>().Single(i => ReferenceEquals(i.DataContext, node));
        row.Focus();
        shell.Pump();
        Assert.True(row.IsFocused, "precondition: the tree row did not take focus");
    }

    /// <summary>Invoked the way a click does: the context menu's item, with the row's node as its DataContext.
    /// Menu items are not in the visual tree until the menu opens, so they are reached through the menus.</summary>
    private static void Click(SidebarView sidebar, string header, SchemaNodeViewModel node)
    {
        var item = sidebar.GetVisualDescendants()
            .OfType<Control>()
            .Where(c => c.ContextMenu is not null && ReferenceEquals(c.DataContext, node))
            .SelectMany(c => c.ContextMenu!.Items.OfType<MenuItem>())
            .First(m => m.Header as string == header && m.IsVisible);
        item.DataContext = node;
        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
    }

    private static TextBox RenameBox(SidebarView sidebar, SchemaNodeViewModel node)
    {
        var box = SchemaTree(sidebar).GetVisualDescendants().OfType<TextBox>()
            .Single(b => ReferenceEquals(b.DataContext, node));
        Assert.True(box.IsVisible, "the rename box is not shown");
        return box;
    }

    private static void AssertWholeNameSelected(TextBox box, string name)
    {
        Assert.Equal(name, box.Text);
        Assert.Equal(0, System.Math.Min(box.SelectionStart, box.SelectionEnd));
        Assert.Equal(name.Length, System.Math.Max(box.SelectionStart, box.SelectionEnd));
    }

    private static System.Collections.Generic.IReadOnlyList<SchemaNodeViewModel> Rows(ShellHarness shell)
        => SchemaTreeSearch.Flatten(shell.Vm.Connections.ServerNodes).ToList();
}
