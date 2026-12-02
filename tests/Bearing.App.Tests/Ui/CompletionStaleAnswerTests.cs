using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using AvaloniaEdit;
using Bearing.App.Completion;
using Bearing.Core.Completion;
using Bearing.Core.Schema;
using Bearing.Sql;
using Xunit;

namespace Bearing.App.Tests.Ui;

/// <summary>
/// A completion answer describes the buffer it was asked about, and the parse behind it runs on a thread of its
/// own while the editor stays live. Typing or deleting in that gap leaves the answer's replacement span
/// pointing at text that has moved: shown anyway, the popup's Enter or Tab replaces the wrong characters.
/// <para>
/// The engine here is a hand-held fake so the gap is exact rather than raced: the request is out, the buffer
/// changes, <i>then</i> the answer lands. Everything else is the real editor in the real shell (§4.5).
/// </para>
/// </summary>
[Collection(UiTestCollection.Name)]
public class CompletionStaleAnswerTests
{
    private readonly UiTestSession _ui;

    public CompletionStaleAnswerTests(UiTestSession ui) => _ui = ui;

    /// <summary>The control: with nothing changed in between, the same answer does open the popup — so the
    /// two tests below are not passing because this arrangement can never show one.</summary>
    [Fact]
    public Task An_answer_for_the_buffer_as_it_still_is_opens_the_popup() => _ui.Run(async () =>
    {
        using var shell = await ShellHarness.ShowAsync(nameof(An_answer_for_the_buffer_as_it_still_is_opens_the_popup));
        var (editor, engine, controller) = Arrange(shell, "select * from document where 1 = 1", "select * from document".Length);

        controller.TriggerExplicit();
        engine.Answer(Table("document", start: 14, length: 8));
        shell.Pump();

        Assert.True(controller.IsOpen);
        Assert.Equal("select * from document where 1 = 1", editor.Text);
    });

    /// <summary>Backspacing while the parse is out. The answer still spans the eight characters of
    /// <c>document</c>; four of them are gone, so the span now reaches into <c> whe</c>.</summary>
    [Fact]
    public Task An_answer_that_arrives_after_deleting_is_not_shown() => _ui.Run(async () =>
    {
        using var shell = await ShellHarness.ShowAsync(nameof(An_answer_that_arrives_after_deleting_is_not_shown));
        var (editor, engine, controller) = Arrange(shell, "select * from document where 1 = 1", "select * from document".Length);

        controller.TriggerExplicit();
        editor.Document.Remove("select * from docu".Length, 4);   // four backspaces, before the answer is back
        Assert.Equal("select * from docu where 1 = 1", editor.Text);
        engine.Answer(Table("document", start: 14, length: 8));
        shell.Pump();
        var shown = controller.IsOpen;

        Enter(shell);

        // What Enter did is the damage, so it is asserted first: the words after the caret are still there.
        // (Not the space before them — a plain Enter breaks the line and the editor drops it.)
        Assert.EndsWith("where 1 = 1", editor.Text);
        Assert.StartsWith("select * from docu", editor.Text);
        Assert.False(shown, "an answer for text that has since changed opened the popup");
    });

    /// <summary>Typing on while the parse is out. The answer replaces the two characters that were there
    /// when it was asked; three more have been typed after them.</summary>
    [Fact]
    public Task An_answer_that_arrives_after_typing_on_is_not_shown() => _ui.Run(async () =>
    {
        using var shell = await ShellHarness.ShowAsync(nameof(An_answer_that_arrives_after_typing_on_is_not_shown));
        var (editor, engine, controller) = Arrange(shell, "se", 2);

        controller.TriggerExplicit();
        editor.Document.Insert(2, "lec");   // typed on, before the answer is back
        Assert.Equal(5, editor.CaretOffset);
        engine.Answer(new CompletionResult(
            new[] { new Suggestion { DisplayText = "SELECT", ReplacementText = "SELECT", Kind = SuggestionKind.Keyword } },
            ReplacementStart: 0, ReplacementLength: 2));
        shell.Pump();
        var shown = controller.IsOpen;

        Enter(shell);

        Assert.StartsWith("selec", editor.Text);   // not "SELECT lec": the typed letters kept their order
        Assert.False(shown, "an answer for text that has since changed opened the popup");
    });

    // ---- Harness ---------------------------------------------------------------------------------

    /// <summary>The shell's own editor, focused and holding <paramref name="text"/>, with a controller on it
    /// whose engine answers when the test says. Nothing here types, so the window's own controller (which
    /// listens for typed text) stays out of it.</summary>
    private static (TextEditor Editor, HeldEngine Engine, CompletionController Controller) Arrange(
        ShellHarness shell, string text, int caret)
    {
        var editor = shell.Window.GetVisualDescendants().OfType<TextEditor>().First(e => e.Name == "Editor");
        editor.TextArea.Focus();
        shell.Pump();
        Assert.True(editor.TextArea.IsFocused, "the editor never took focus");
        editor.Text = text;
        editor.CaretOffset = caret;
        shell.Pump();

        var engine = new HeldEngine();
        var controller = new CompletionController(editor, engine, () => null, () => PostgresDialect.Instance);
        return (editor, engine, controller);
    }

    private static void Enter(ShellHarness shell)
    {
        shell.Window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        shell.Window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        shell.Pump();
    }

    private static CompletionResult Table(string name, int start, int length) => new(
        new[] { new Suggestion { DisplayText = name, ReplacementText = name, Kind = SuggestionKind.Table } },
        start, length);

    /// <summary>An engine whose answer is held until <see cref="Answer"/> — the parse thread, made exact.</summary>
    private sealed class HeldEngine : ICompletionEngine
    {
        private TaskCompletionSource<CompletionResult>? _pending;

        public CompletionResult Complete(string sql, int caretOffset, ISchemaSnapshot schema)
            => throw new NotSupportedException("the controller awaits");

        public Task<CompletionResult> CompleteAsync(string sql, int caretOffset, ISchemaSnapshot schema)
        {
            _pending = new TaskCompletionSource<CompletionResult>();
            return _pending.Task;
        }

        public void Answer(CompletionResult result)
            => (_pending ?? throw new InvalidOperationException("nothing was asked")).SetResult(result);
    }
}
