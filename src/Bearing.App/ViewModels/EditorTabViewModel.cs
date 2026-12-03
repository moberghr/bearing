using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Bearing.App.ViewModels;

/// <summary>
/// One editor tab: its own buffer, backing script (or scratch), caret, chosen connection, and last
/// result. Each tab runs against its own <see cref="ConnectionId"/>; the shell resolves that to a
/// live session at execution time.
/// </summary>
public sealed partial class EditorTabViewModel : ObservableObject, IResultFrames
{
    public EditorTabViewModel(string displayName, string text = "", string? scriptPath = null, bool isScratch = false)
    {
        _displayName = displayName;
        _text = text;
        _savedText = text;   // opened/created content is the clean baseline
        _scriptPath = scriptPath;
        _isScratch = isScratch;
        UpdateHeader();
    }

    /// <summary>
    /// Directory of the project this tab belongs to. Switching projects parks tabs rather than closing them,
    /// so "the active project" is not the right answer for a tab's scratch folder, session entry or
    /// connection lookup — this is. Changes only when the user moves the tab to another project
    /// (<c>ExternalScripts.MoveToProjectAsync</c>). Null only for a tab created before a project was loaded.
    /// Not bound; nothing displays it.
    /// </summary>
    public string? ProjectDirectory { get; set; }

    /// <summary>The content last persisted to disk (for a script) — the baseline for dirty detection.</summary>
    private string _savedText;

    [ObservableProperty] private string _text = "";
    [ObservableProperty] private int _caretOffset;

    /// <summary>
    /// Transient font zoom for this tab, in points over the configured base size (Settings ▸ Editor ▸
    /// font size) — Ctrl+= / Ctrl+- move it, Ctrl+0 clears it. Deliberately not in <c>session.json</c>:
    /// reopening a tab, or opening a new one, starts from the base size again.
    /// </summary>
    [ObservableProperty] private int _fontZoomSteps;

    /// <summary>
    /// The last value typed for each <c>:name</c> script variable run from this tab, so a re-run offers
    /// the same values again. Session-only, like <see cref="FontZoomSteps"/>: values are often ids from
    /// production data, and nothing asked for them to be written to disk. Names compare
    /// case-insensitively, as <c>SqlVariables</c> does.
    /// </summary>
    public Dictionary<string, string> VariableValues { get; } = new(StringComparer.OrdinalIgnoreCase);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDirty))]
    [NotifyPropertyChangedFor(nameof(HeaderTooltip))]
    private string? _scriptPath;   // absolute path; null until a scratch tab's file is created

    /// <summary>True when the buffer differs from the last-saved content (drives the modified marker).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDirty))]
    [NotifyPropertyChangedFor(nameof(HasUnsavedWork))]
    private bool _isModified;

    /// <summary>Modified indicator applies to named scripts; scratch is autosaved, so it never shows one.</summary>
    public bool IsDirty => !IsScratch && IsModified;

    partial void OnTextChanged(string value)
    {
        IsModified = value != _savedText;
        OnPropertyChanged(nameof(HasUnsavedWork)); // scratch's answer depends on the text itself, not IsModified
    }

    /// <summary>Record <paramref name="savedText"/> as the clean baseline (on open/save) and recompute dirty state.</summary>
    public void MarkSaved(string savedText)
    {
        _savedText = savedText;
        IsModified = Text != _savedText;
    }

    /// <summary>What the file held when this tab last read or wrote it. A disk that no longer says this was
    /// changed by someone else (<c>ScriptFileSync</c>).</summary>
    public string SavedText => _savedText;

    /// <summary>
    /// The file changed on disk while this tab held edits of its own, and nobody has chosen which copy wins.
    /// Nothing writes the file while this is set — not autosave, not the shutdown flush — and Save asks
    /// first. Cleared by reloading from disk or by choosing to overwrite.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HeaderTooltip))]
    private bool _hasDiskConflict;
    /// <summary>Result sets currently displayed — one per statement in a multi-statement run.
    /// Each holds its own mutable row buffer so paging can append without a rebuild. FK navigation
    /// swaps this for the referenced result (previous frame stashed on <see cref="_resultHistory"/>).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LastResult))]
    private IReadOnlyList<ResultSetViewModel> _results = Array.Empty<ResultSetViewModel>();

    /// <summary>Convenience: the first result set (or null), for single-statement callers.</summary>
    public ResultSetViewModel? LastResult => Results.Count > 0 ? Results[0] : null;

    /// <summary>Frames displayed before the current one — grows on FK navigation, shrinks on Back.</summary>
    private readonly ResultHistory _resultHistory = new();

    /// <summary>True when FK navigation has stacked earlier results that Back can return to.</summary>
    public bool CanGoBack => _resultHistory.CanGoBack;

    /// <summary>Show the results of a fresh run — clears any FK-navigation history.</summary>
    public void SetFreshResults(IReadOnlyList<ResultSetViewModel> results)
    {
        _resultHistory.Clear();
        Results = results;
        OnPropertyChanged(nameof(CanGoBack));
    }

    /// <summary>Bumped each time a run (not FK navigation, Back or ⤢) sets the tab's results — so whoever
    /// started a run can tell afterwards whether <i>it</i> produced results, rather than guessing from
    /// whether <see cref="Results"/> changed.</summary>
    public int RunResultsStamp { get; private set; }

    /// <summary>The results the latest run set (see <see cref="RunResultsStamp"/>); empty before any run.</summary>
    public IReadOnlyList<ResultSetViewModel> RunResults { get; private set; } = Array.Empty<ResultSetViewModel>();

    /// <summary>A run's results: <see cref="SetFreshResults"/>, and stamped as the run's own.</summary>
    public void SetRunResults(IReadOnlyList<ResultSetViewModel> results)
    {
        ReplacedByRun = [.. _resultHistory.Frames, Results];
        RunResults = results;
        RunResultsStamp++;
        SetFreshResults(results);
    }

    /// <summary>
    /// More of the same run's results: a streamed batch publishes its sets as they begin, the first through
    /// <see cref="SetRunResults"/> and every later one here. It is still one run, so the Back stack,
    /// <see cref="ReplacedByRun"/> and <see cref="RunResultsStamp"/> are left as the first call set them.
    /// </summary>
    public void ExtendRunResults(IReadOnlyList<ResultSetViewModel> results)
    {
        RunResults = results;
        Results = results;
        ResultsStreamed?.Invoke();
    }

    /// <summary>A streamed batch's first sets: <see cref="SetRunResults"/>, announced like
    /// <see cref="ExtendRunResults"/> so the pane draws them now rather than when the run ends.</summary>
    public void BeginStreamedRunResults(IReadOnlyList<ResultSetViewModel> results)
    {
        SetRunResults(results);
        ResultsStreamed?.Invoke();
    }

    /// <summary>
    /// Raised when a run in progress publishes results — a streamed batch, as each set begins (§5.8). Every other
    /// run sets its results once and the pane is redrawn when it ends; this is the one case that has something to
    /// show before then.
    /// </summary>
    public event Action? ResultsStreamed;

    /// <summary>Every frame the pane held when the latest run's results replaced them — its Back stack, oldest
    /// first, then the frame shown — so edits made in any of them while the run was in flight can be kept.</summary>
    public IReadOnlyList<IReadOnlyList<ResultSetViewModel>> ReplacedByRun { get; private set; } = [];

    /// <summary><see cref="ReplacedByRun"/>, handed over once and forgotten — the dropped frames aren't kept
    /// alive past the run that needed them.</summary>
    internal IReadOnlyList<IReadOnlyList<ResultSetViewModel>> TakeReplacedByRun()
    {
        var frames = ReplacedByRun;
        ReplacedByRun = [];
        return frames;
    }

    /// <summary>Stash the current results and display the FK-navigated ones on top.</summary>
    public void PushResults(IReadOnlyList<ResultSetViewModel> results)
    {
        _resultHistory.Push(Results);
        Results = results;
        OnPropertyChanged(nameof(CanGoBack));
    }

    /// <summary>Discard the current (navigated) results and restore the previous frame.</summary>
    public void GoBack()
    {
        if (_resultHistory.Pop() is not { } previous)
        {
            return;
        }
        Results = previous;
        OnPropertyChanged(nameof(CanGoBack));
    }

    /// <summary>The placement toggle from a zone (spec §9): the pane takes over that zone's context — its
    /// sets, their pending edits, and its Back stack. False (nothing changes) while the tab runs.</summary>
    public bool ShowZoneInPane(InlineResultZone zone)
    {
        if (IsRunning)
        {
            return false;
        }
        _resultHistory.Clear();
        foreach (var frame in zone.StashedFrames)
        {
            _resultHistory.Push(frame);
        }
        Results = zone.Sets;
        OnPropertyChanged(nameof(CanGoBack));
        return true;
    }

    // The pane's results context (§4): the tab's own Results and Back stack.
    IReadOnlyList<ResultSetViewModel> IResultFrames.Current => Results;
    void IResultFrames.Push(IReadOnlyList<ResultSetViewModel> results) => PushResults(results);

    /// <summary>Every set the pane holds, its Back stack included.</summary>
    public IEnumerable<ResultSetViewModel> AllSets => System.Linq.Enumerable.Concat(_resultHistory.Sets, Results);

    /// <summary>The sets on the pane's Back stack.</summary>
    public IEnumerable<ResultSetViewModel> StashedSets => _resultHistory.Sets;

    /// <summary>
    /// Every set this tab still holds anywhere: the pane and its Back stack, every inline zone and its Back stack,
    /// and the frames a run replaced until <see cref="TakeReplacedByRun"/> has taken them (frames with edits made
    /// during the run are pushed back from there). One set is often held in several of these at once, so a set
    /// has left the tab only when it is in none — the answer <c>ContinuationReleases</c> asks for.
    /// </summary>
    public IEnumerable<ResultSetViewModel> HeldSets
        => AllSets
            .Concat(_inlineZones.SelectMany(z => z.AllSets))
            .Concat(ReplacedByRun.SelectMany(frame => frame));

    /// <summary>Unsaved grid edits anywhere on this tab — the pane's frames and every inline zone's.</summary>
    public int PendingEditCount
        => PendingEdits.Count(System.Linq.Enumerable.Concat(AllSets,
            System.Linq.Enumerable.SelectMany(_inlineZones, z => z.AllSets)));

    /// <summary>Swap the current result frame (e.g. after a save/discard refresh) without touching history.</summary>
    public void ReplaceResults(IReadOnlyList<ResultSetViewModel> results) => Results = results;

    // ---- inline results ---------------------------------------------------------------------------
    private readonly List<InlineResultZone> _inlineZones = new();

    /// <summary>Results shown inline in the editor, under their statements, ordered by offset. Per tab, kept
    /// across tab switches, never persisted.</summary>
    public IReadOnlyList<InlineResultZone> InlineZones => _inlineZones;

    /// <summary>Raised whenever <see cref="InlineZones"/> gains or loses a zone (not when offsets move).</summary>
    public event Action? InlineZonesChanged;

    /// <summary>
    /// Show a run's inline results. Run All replaces every zone in the tab; a Run replaces only the zones that
    /// hang inside the text it ran, so results under other statements stay.
    /// </summary>
    public void ApplyInlineRun(Results.RunScope scope, IReadOnlyList<InlineResultZone> zones)
    {
        var replaced = _inlineZones.Where(z => scope.Replaces(z.Offset)).ToList();
        _inlineZones.RemoveAll(replaced.Contains);
        _inlineZones.AddRange(zones);
        _inlineZones.Sort((a, b) => a.Offset.CompareTo(b.Offset));
        InlineZonesChanged?.Invoke();
        RetireAll(replaced);
    }

    /// <summary>Drop the inline zones — the buffer was replaced by different text (another script opened into
    /// this tab, or a reload from disk), so the old results no longer sit under anything they describe. A zone
    /// holding unsaved grid edits is kept, marked <see cref="InlineResultZone.StatementRemoved"/> and clamped to
    /// the new text: dropping it would lose the edits without asking (spec §7).</summary>
    public void ClearInlineZones()
    {
        if (_inlineZones.Count == 0)
        {
            return;
        }
        var dropped = _inlineZones.Where(z => z.PendingCount == 0).ToList();
        _inlineZones.RemoveAll(dropped.Contains);
        foreach (var kept in _inlineZones)
        {
            kept.StatementRemoved = true;
            kept.Offset = Math.Clamp(kept.Offset, 0, Text.Length);
            kept.NotifyChanged();
        }
        InlineZonesChanged?.Invoke();
        RetireAll(dropped);
    }

    /// <summary>Remove one inline zone (its ✕, or the text it hung under was deleted). False when it was
    /// already gone.</summary>
    public bool RemoveInlineZone(Guid id)
    {
        var removed = _inlineZones.Where(z => z.Id == id).ToList();
        if (removed.Count == 0)
        {
            return false;
        }
        _inlineZones.RemoveAll(removed.Contains);
        InlineZonesChanged?.Invoke();
        RetireAll(removed);
        return true;
    }

    private static void RetireAll(IEnumerable<InlineResultZone> zones)
    {
        foreach (var zone in zones)
        {
            zone.Retire();
        }
    }

    // ---- execution state (per-tab) --------------------------------------------------------------
    // Each tab owns its own busy flag + cancellation source, so tabs run concurrently: every execute
    // opens its own pooled connection (NpgsqlDataSource is a thread-safe pool), and Run/Esc on the
    // focused tab never touch another tab's in-flight query. At most one operation runs per tab.
    private CancellationTokenSource? _runCts;

    /// <summary>Wall-clock of the current (or most recent) run, so the status bar can tick a live timer
    /// while the query is in flight. Started in <see cref="BeginRun"/>, stopped in <see cref="EndRun"/>.</summary>
    private readonly Stopwatch _runClock = new();

    /// <summary>Elapsed time of the current run (or the final duration once stopped) — drives the live
    /// status-bar execution timer for the selected tab.</summary>
    public TimeSpan RunElapsed => _runClock.Elapsed;

    /// <summary>True while this tab has a query / page / count / save in flight. Drives the tab-header
    /// running indicator and (for the selected tab) the Run/Cancel button and Esc.</summary>
    [ObservableProperty] private bool _isRunning;

    /// <summary>
    /// Whether this tab is pinned. A pinned tab sits in its own row above the strip and keeps a fixed
    /// position there, so the churn of scratch buffers below never moves the scripts you keep coming back
    /// to (#67) — and it cannot drift off the right edge as new tabs open.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PinTooltip))]
    private bool _isPinned;

    /// <summary>Hover text for the tab's pin toggle. Carries the gesture, because the toggle exists to make
    /// a feature discoverable that was previously only reachable by right-click, Alt+P or the palette.</summary>
    public string PinTooltip => IsPinned ? "Unpin tab (Alt+P)" : "Pin tab (Alt+P)";

    /// <summary>
    /// True while this tab is being dragged to a new position in the strip. The header dims, so the tab that
    /// is moving is distinguishable from the one under the insertion caret — the tab itself stays where it
    /// was until the pointer is released (nothing reorders mid-drag), and without the dim there is nothing to
    /// say which of the two the drag is carrying.
    /// </summary>
    [ObservableProperty] private bool _isDragging;

    /// <summary>Begin a run: publish the busy flag and a fresh cancellation source, returning its token.
    /// The caller has already ensured this tab isn't already running (one operation per tab).</summary>
    /// <param name="kind">What the run does — whether Back must wait for it.</param>
    internal CancellationToken BeginRun(RunKind kind = RunKind.Query)
    {
        _runCts = new CancellationTokenSource();
        _runClock.Restart();
        RunKind = kind;
        IsRunning = true;
        return _runCts.Token;
    }

    /// <summary>
    /// Why <paramref name="action"/> (Back, a zone's ✕) must wait now, or null when it needn't. An FK lookup in
    /// flight will push a frame when it lands — popping or dropping the frame it lands on would lose it (A→B,
    /// follow a key from B, Back: B gone, C on A). A save writes the frame's edits — going back or closing would
    /// offer to discard, and revert, what is being written. A run that gave up unsaved edits: popping their frame
    /// would lose them for good if the run then failed. Any other query run, Load more, Fetch all, a count or
    /// EXPLAIN replace or change sets in place: nothing waits for them.
    /// </summary>
    /// <param name="action">What would wait, for the sentence ("going back", "closing these results").</param>
    public string? BusyReason(string action) => (IsRunning ? RunKind : RunKind.Query) switch
    {
        RunKind.FkLookup => $"Wait for the foreign-key lookup to finish before {action}.",
        RunKind.Save => $"Wait for the save to finish before {action}.",
        // Not gated on IsRunning: the flag is set at the question, a moment before the run begins, and its
        // whole lifetime is RunAsync's try/finally.
        _ when RunGaveUpEdits => $"Wait for the run to finish before {action}.",
        _ => null,
    };

    /// <summary>The run in flight gave up unsaved edits (Discard and run): Back and ✕ wait for it, so a run
    /// that fails or is cancelled still has those edits to leave in place. Set and cleared by the one place that
    /// asks (<see cref="Editing.InlineResultsCoordinator.RunAsync"/>).</summary>
    public bool RunGaveUpEdits { get; set; }

    /// <summary>What the run in flight (or the last one) does.</summary>
    public RunKind RunKind { get; private set; }

    /// <summary>End the current run: dispose the cancellation source and lower the busy flag.</summary>
    internal void EndRun()
    {
        _runClock.Stop();
        _runCts?.Dispose();
        _runCts = null;
        RunKind = RunKind.Query;
        IsRunning = false;
    }

    /// <summary>Cancel this tab's in-flight run, if any (Esc / the Run button as Cancel on the focused tab).</summary>
    public void CancelRun()
    {
        try { _runCts?.Cancel(); }
        catch (ObjectDisposedException) { /* completed between the null-check and Cancel */ }
    }

    [ObservableProperty] private string _header = "";

    /// <summary>
    /// Placeholder label for a tab with no file yet ("Scratch N", or a user rename). Ignored once the tab
    /// is backed by a file — from then on the file's name <i>is</i> the header (see <see cref="UpdateHeader"/>).
    /// </summary>
    [ObservableProperty] private string _displayName;

    /// <summary>
    /// True when <see cref="DisplayName"/> came from the user renaming the tab rather than the generated
    /// "Scratch N" placeholder. Autosave reads it to name the file after the label when it finally creates
    /// one, so a name the user typed on an empty scratch tab isn't thrown away by a generated filename.
    /// </summary>
    public bool IsUserNamed { get; set; }

    /// <summary>True while the tab header is an editable box rather than a label (#39). Renaming happens in
    /// place; the modal prompt it replaced was a whole window for a one-word edit already on screen.</summary>
    [ObservableProperty] private bool _isRenaming;

    /// <summary>The name being typed into the header. Seeded by <see cref="BeginRename"/>.</summary>
    [ObservableProperty] private string _renameDraft = "";

    /// <summary>
    /// Start editing the header in place, seeded with what the tab is called now: its file name without the
    /// <c>.sql</c>, or the placeholder label while it has no file. Committing a scratch tab's new name is
    /// still a promotion — see <see cref="WorkspaceViewModel.RenameTabAsync"/>.
    /// </summary>
    public void BeginRename()
    {
        RenameDraft = ScriptPath is { } path ? Path.GetFileNameWithoutExtension(path) : DisplayName;
        IsRenaming = true;
    }

    /// <summary>The connection this tab executes against; null means "no connection chosen".</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasConnectionProblem))]
    private Guid? _connectionId;

    /// <summary>Active database on the connection's server (may differ from the connection's default DB —
    /// the toolbar Database pill switches it). Null falls back to the connection's default.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConnectionDetail))]
    private string? _databaseName;

    /// <summary>Denormalized connection name for tab-header display (set when the connection is assigned).</summary>
    [ObservableProperty] private string? _connectionDisplay;

    /// <summary>Denormalized environment badge color for the header; null = neutral.</summary>
    [ObservableProperty] private string? _connectionColor;

    /// <summary>Denormalized connection name, without the read-only mark <see cref="ConnectionDisplay"/>
    /// carries — the tab's tooltip card lays name and environment out itself (docs/redesign SPEC §3.4).</summary>
    [ObservableProperty] private string? _connectionName;

    /// <summary>Denormalized environment label ("production"); null = untagged.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EnvironmentLabel))]
    private string? _connectionEnvironment;

    /// <summary>Whether this tab's connection is in manual commit right now, session override included
    /// (<c>CommitModes</c>). Per connection, not per tab (docs/redesign/DECISIONS.md #2): every tab on one
    /// connection shows the same value. Kept in sync by <c>ConnectionsViewModel</c>.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConnectionDetail))]
    private bool _isManualCommit;

    /// <summary>Denormalized: the connection refuses writes (§1.9). The tooltip card says so.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConnectionDetail))]
    private bool _isConnectionReadOnly;

    /// <summary>The environment as the tooltip card shows it: "production" → "Production". Null when untagged.</summary>
    public string? EnvironmentLabel => ConnectionEnvironment is { Length: > 0 } env
        ? char.ToUpper(env[0], System.Globalization.CultureInfo.CurrentCulture) + env[1..]
        : null;

    /// <summary>The tooltip card's third line: database · commit mode (· read-only). Null with no connection.</summary>
    public string? ConnectionDetail => ConnectionId is null
        ? null
        : string.Join(" · ", new[]
          {
              DatabaseName,
              IsManualCommit ? "manual commit" : "auto-commit",
              IsConnectionReadOnly ? "read-only" : null,
          }.Where(p => !string.IsNullOrEmpty(p)));

    /// <summary>This tab's <i>server</i> state right now — drives the header's beacon. Denormalized like
    /// <see cref="ConnectionDisplay"/> because the tab strip shows every tab's own state, not only the
    /// selected one's: a background tab on another server has to read as disconnected while the selected one
    /// is live. Deliberately not per-database — two tabs on one server showing opposite marks because one of
    /// them had picked a different database from the pill is the contradiction this stopped encoding. A full
    /// tri-state rather than a bool because the beacon draws three silhouettes, so the selected tab can show
    /// the connecting pulse instead of pretending to be connected. Kept in sync by
    /// <c>ConnectionsViewModel.RefreshTabConnectionState</c>.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasConnectionProblem))]
    private Bearing.App.Connections.ConnectionState _connectionState;

    /// <summary>
    /// Whether the tab shows its status icon (docs/redesign SPEC §3.4): only when something is wrong — the
    /// latest connect to its server failed, or its tunnel dropped
    /// (<see cref="Bearing.App.Connections.ConnectionState.Failed"/>). A connection nobody has opened yet is not
    /// a problem and shows nothing.
    /// </summary>
    public bool HasConnectionProblem
        => ConnectionId is not null && ConnectionState == Bearing.App.Connections.ConnectionState.Failed;

    /// <summary>
    /// True while this is a scratch buffer — an unnamed tab, whose file (once autosave creates one) lives
    /// in the project's scratch folder. Set by the workspace, not derived from <see cref="ScriptPath"/>:
    /// scratch tabs are file-backed now, so "has no path" no longer identifies them. Naming a scratch tab
    /// moves its file out of the scratch folder and clears this.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDirty))]
    [NotifyPropertyChangedFor(nameof(HasUnsavedWork))]
    private bool _isScratch;

    /// <summary>
    /// True when closing this tab would lose work, and therefore must prompt. A file-backed script with
    /// unsaved edits qualifies; a scratch tab does not once autosave has put its text on disk — the file
    /// stays in the scratch folder after the tab closes. Scratch text that hasn't reached a file yet
    /// (autosave debounce still pending, or the write failed) is the one case left to protect.
    /// </summary>
    public bool HasUnsavedWork => IsScratch ? ScriptPath is null && Text.Trim().Length > 0 : IsDirty;

    partial void OnScriptPathChanged(string? value) { UpdateHeader(); OnPropertyChanged(nameof(HasUnsavedWork)); }
    partial void OnDisplayNameChanged(string value) => UpdateHeader();

    /// <summary>
    /// The tab is named after its file, scratch included: the label and the file name used to be unrelated
    /// (the tab said "Scratch 3" while the file was <c>2026-08-13-02.sql</c>, with nothing on screen
    /// connecting them). <see cref="DisplayName"/> is only the placeholder until the file exists.
    /// </summary>
    private void UpdateHeader()
        => Header = ScriptPath is null ? DisplayName : Path.GetFileName(ScriptPath);

    /// <summary>
    /// Hover text for the tab title: which file on disk this tab actually is. A scratch tab's
    /// <see cref="Header"/> deliberately hides its filename, so this is the only place the link is visible
    /// (and the only way to tell two same-named scripts in different folders apart).
    /// <para>
    /// Project-relative when the file sits under the tab's own project — the absolute path is mostly
    /// <c>~/…/project/scripts/</c> noise — and absolute otherwise. Not recomputed on
    /// <see cref="ProjectDirectory"/>, which is fixed for the tab's life.
    /// </para>
    /// </summary>
    public string HeaderTooltip
        => ScriptPath is not { } path ? "Not saved to a file yet"
            : HasDiskConflict ? DisplayPath(ProjectDirectory, path) + " — changed on disk; not saved until you choose"
            : DisplayPath(ProjectDirectory, path);

    /// <summary>Pure — path shown in <see cref="HeaderTooltip"/>. A file outside the project keeps its
    /// absolute path: <c>GetRelativePath</c> would answer with a <c>../..</c> walk, which reads worse.</summary>
    private static string DisplayPath(string? projectDirectory, string scriptPath)
    {
        if (string.IsNullOrEmpty(projectDirectory)) return scriptPath;
        var relative = Path.GetRelativePath(projectDirectory, scriptPath);
        return relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative)
            ? scriptPath
            : relative;
    }
}

/// <summary>What a tab's run does, as far as Back is concerned (see <see cref="EditorTabViewModel.BusyReason"/>).</summary>
public enum RunKind
{
    /// <summary>A query run, Load more, Fetch all, a count, EXPLAIN — Back works during it.</summary>
    Query,

    /// <summary>An FK lookup, which pushes a frame when it lands — Back waits.</summary>
    FkLookup,

    /// <summary>A save of grid edits — Back waits (it would offer to discard what is being written).</summary>
    Save,
}
