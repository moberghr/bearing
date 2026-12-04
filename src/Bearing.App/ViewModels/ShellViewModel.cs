using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Bearing.App.Connections;
using Bearing.App.Formatting;
using Bearing.App.Results;
using Bearing.App.Services;
using Bearing.App.Workspace;
using Bearing.Core.Data;
using Bearing.Core.Logging;
using Bearing.Core.Schema;
using Bearing.Core.Workspace;
using Bearing.Results;
using Bearing.Sessions;
using Bearing.Sql;

using Bearing.Persistence.Import;

namespace Bearing.App.ViewModels;

/// <summary>
/// Shell view-model: owns the open projects, their named connections, editor tabs, and query
/// execution + logging. Each tab targets its own connection; a <see cref="ConnectionSessionManager"/>
/// resolves that to a live, reusable session on first Run. Every project opened stays open —
/// switching saves sessions to disk and swaps which project's tabs are on screen, keeping the others'
/// tabs, results and pooled connections alive (see <see cref="OpenProjectAsync"/>).
/// </summary>
public sealed partial class ShellViewModel : ObservableObject
{
    // The shared workspace aggregate: services, current project, status sink, connection resolution.
    // The former per-concern fields are thin accessors into it, so every call site keeps working while
    // the context owns the state.
    private readonly WorkspaceContext _ctx;

    /// <summary>The connections concern (tree, pills, dialogs), exposed as <see cref="Connections"/>.</summary>
    private readonly ConnectionsViewModel _connections;

    /// <summary>The scripts concern (tree + folder/file CRUD), exposed as <see cref="Scripts"/>.</summary>
    private readonly ScriptsViewModel _scripts;

    /// <summary>The workspace concern (editor tabs + lifecycle + tab-bridging), exposed as <see cref="Workspace"/>.</summary>
    private readonly WorkspaceViewModel _workspace;

    /// <summary>The execution concern (run/page/count/FK-nav/inline-edit), exposed as <see cref="Execution"/>.</summary>
    private readonly ExecutionViewModel _execution;

    /// <summary>Scripts opened from outside a project (<c>bearing file.sql</c>), and copying or moving them.</summary>
    private readonly ExternalScripts _externalScripts;

    /// <summary>The dialog surface, kept because the history export has to ask two questions (#113).</summary>
    private readonly IDialogService? _dialogs;

    /// <summary>The dialogs this shell asks through (a fake in tests) — for window-side prompts that must reach
    /// the same service.</summary>
    public IDialogService? Dialogs => _dialogs;

    /// <summary>Browse Azure's source in the connection editor, or null where it must not run (demo mode, tests):
    /// it calls the user's real az.</summary>
    public IAzureCatalog? AzureCatalog { get; }

    private IProviderRegistry _providers => _ctx.Providers;
    private IProjectStore _projectStore => _ctx.ProjectStore;
    private ISessionStore _sessionStore => _ctx.SessionStore;
    private IQueryLog _queryLog => _ctx.QueryLog;
    private IRecentProjects _recentProjects => _ctx.RecentProjects;
    private IConnectionSessionManager _sessions => _ctx.Sessions;
    private ISchemaBrowser _schemaBrowser => _ctx.Schema;
    private ISecretStore? _secretStore { get => _ctx.Secrets; set => _ctx.Secrets = value; }
    private Project? _project { get => _ctx.Project; set => _ctx.Project = value; }

    public ShellViewModel(
        IProviderRegistry providers,
        IProjectStore projectStore,
        ISessionStore sessionStore,
        IQueryLog queryLog,
        IRecentProjects recentProjects,
        ISecretStore? secretStore = null,
        IDialogService? dialogs = null,
        ICredentialPrompt? credentialPrompt = null,
        IEntraTokenProvider? entraTokens = null,
        Settings.SettingsService? settings = null,
        IAzureCatalog? azureCatalog = null,
        IVerifiedLogins? verifiedLogins = null)
    {
        _ctx = new WorkspaceContext(providers, projectStore, sessionStore, queryLog, recentProjects, secretStore,
            credentialPrompt: credentialPrompt, entraTokens: entraTokens, settings: settings,
            verifiedLogins: verifiedLogins);
        _dialogs = dialogs;
        AzureCatalog = azureCatalog;
        _ctx.Status = text => StatusText = text;
        EditorFontSize = _ctx.Settings.EditorFontSize;
        InspectorFontSize = _ctx.Settings.InspectorFontSize;
        IsMenuVisible = _ctx.Settings.ShowMenuBar;
        _ctx.SettingsService.Changed += s =>
        {
            EditorFontSize = s.EditorFontSize;
            InspectorFontSize = s.InspectorFontSize;
            // Pinning shows the bar at once; unpinning takes it away again rather than leaving it stranded
            // on screen with nothing left that would hide it.
            OnPropertyChanged(nameof(IsMenuPinned));
            OnPropertyChanged(nameof(IsMenuTransient));
            IsMenuVisible = s.ShowMenuBar;
        };
        _connections = new ConnectionsViewModel(_ctx, dialogs);
        _scripts = new ScriptsViewModel(_ctx, UpdateTitle);
        // The workspace owns the tabs and coordinates with the scripts concern (refresh tree / rename file)
        // and the connections concern (connection-display); it holds both directly (they're already built
        // and don't reference it back).
        _workspace = new WorkspaceViewModel(_ctx, _scripts, _connections, dialogs);
        _execution = new ExecutionViewModel(_ctx, dialogs);
        _externalScripts = new ExternalScripts(_ctx, _workspace, _scripts, _connections, OpenProjectAsync);
        _ctx.FileSync = new ScriptFileSync(_ctx, dialogs);
        _ctx.FileSync.Reloaded += tab => ScriptReloaded?.Invoke(tab);
        History = new HistoryPanelViewModel(SearchHistoryAsync, ColorForConnection, _queryLog.SetStarredAsync,
            () => _connections.Connections.Select(c => new HistoryConnection(c.Name, c.Id)).ToList());
        Activity = new ActivityPanelViewModel(_ctx, dialogs);
        // Refresh from the log's own "the row is in" signal rather than from the execution path: Append
        // hands the entry to a background writer and returns, so reloading when a run finishes would race
        // the insert and usually miss the very row it refreshed for (#78). Posted because the writer raises
        // this on its own thread and Regroup mutates a bound ObservableCollection.
        _queryLog.Appended += _ => Dispatcher.UIThread.Post(RefreshHistoryIfShowing);
    }

    // ---- Child view-models (the shell composes them; XAML/code-behind bind Vm.<child>.X) -------
    public ConnectionsViewModel Connections => _connections;
    public ScriptsViewModel Scripts => _scripts;
    public WorkspaceViewModel Workspace => _workspace;
    public ExecutionViewModel Execution => _execution;

    /// <summary>The shared aggregate the child view-models coordinate through. Exposed for the window's own
    /// guards — the quit path has to ask about open transactions (#131) and has no other route to them.</summary>
    internal Workspace.WorkspaceContext Context => _ctx;

    /// <summary>Owns the live preferences; the settings window writes through it and the shell mirrors
    /// the bits the XAML binds to (see <see cref="EditorFontSize"/>).</summary>
    public Settings.SettingsService SettingsService => _ctx.SettingsService;

    /// <summary>Editor point size, mirrored from settings so the editor can bind it and re-size live.</summary>
    [ObservableProperty] private double _editorFontSize = 14;

    /// <summary>Cell inspector point size, mirrored from settings the same way.</summary>
    [ObservableProperty] private double _inspectorFontSize = 13;

    [ObservableProperty] private string _statusText = "Not connected.";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CurrentProjectName))]   // the sidebar's project picker shows it
    private string _title = "Bearing";

    [ObservableProperty] private bool _sidePaneOpen = true;
    [ObservableProperty] private double _sidePaneWidth = 262;

    /// <summary>How a run's result sets are laid out in the dock (stacked vs tabbed). Persisted.</summary>
    [ObservableProperty] private Bearing.Core.Workspace.ResultsViewMode _resultsViewMode = Bearing.Core.Workspace.ResultsViewMode.Stacked;

    /// <summary>Which side panel the 262px column shows (driven by the left rail). The connection tree
    /// serves as both the Connections and Schema view, so it maps to <see cref="SidePanel.Schema"/>.</summary>
    [ObservableProperty] private SidePanel _activePanel = SidePanel.Schema;

    /// <summary>The inline history panel (day-grouped, filterable) shown when ActivePanel = History.</summary>
    /// <summary>
    /// Whether this build is running under a profile of its own rather than as the installed app — which is
    /// what makes the "copy the installed app's connections" item worth offering, and what keeps it out of a
    /// real installation.
    /// </summary>
    public bool IsSeparateProfile => InstalledProfileImport.IsSeparateProfile;

    public HistoryPanelViewModel History { get; }

    /// <summary>The server activity panel (#101). Polls only while it is the panel on screen — see
    /// <see cref="SyncPanelActivity"/>.</summary>
    public ActivityPanelViewModel Activity { get; }

    /// <summary>
    /// The update strip, or null when this build has no updater wired (tests, headless construction). Set by
    /// the composition root once the window exists, because applying an update means closing that window.
    /// </summary>
    [ObservableProperty] private UpdateViewModel? _updates;

    /// <summary>Whether the menu bar is on screen — pinned, or revealed by an Alt tap (design §).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMenuTransient))]
    private bool _isMenuVisible;

    /// <summary>Whether the menu bar is pinned open (Settings ▸ General). Kept separate from
    /// <see cref="IsMenuVisible"/>, which only says whether it is on screen: every auto-hide path asks this
    /// first, or using the menu would make it vanish.</summary>
    public bool IsMenuPinned => _ctx.Settings.ShowMenuBar;

    /// <summary>
    /// The menu bar is showing as a transient Alt reveal. That state <em>is</em> modal-ish — it owns Escape
    /// and suppresses global keys until it's dismissed. A pinned bar must do neither: it's furniture, and it
    /// would otherwise swallow every shortcut in the app for the whole session.
    /// </summary>
    public bool IsMenuTransient => IsMenuVisible && !IsMenuPinned;

    /// <summary>Show a side panel: switch to it <em>and</em> reveal the pane. Both halves are explicit on
    /// purpose. Revealing used to be a side effect of <see cref="OnActivePanelChanged"/>, but
    /// <c>[ObservableProperty]</c>'s setter short-circuits on an unchanged value — so "Show Scripts" while the
    /// pane was collapsed and Scripts was already active never ran the handler and did nothing at all.</summary>
    public void ShowPanel(SidePanel panel)
    {
        ActivePanel = panel;
        SidePaneOpen = true;
    }

    /// <summary>Activate a side panel, or toggle the pane shut when its tile is re-clicked while open.
    /// Deliberately different from <see cref="ShowPanel"/>: collapsing on re-activation is right for a rail
    /// tile and wrong for a command called "Show …".</summary>
    public void ActivateOrTogglePanel(SidePanel panel)
    {
        if (ActivePanel == panel && SidePaneOpen) { SidePaneOpen = false; return; }
        ShowPanel(panel);
    }

    partial void OnActivePanelChanged(SidePanel value)
    {
        SyncPanelActivity();
        // Reveal is *not* done here — see ShowPanel. This handler only reacts to the panel actually changing.
        RefreshHistoryIfShowing();
    }

    partial void OnSidePaneOpenChanged(bool value)
    {
        SyncPanelActivity();
        RefreshHistoryIfShowing();
    }

    /// <summary>
    /// Start the activity panel polling when it is on screen and stop it when it is not (#101) — the only
    /// thing in the app that queries a server on a timer, so it must not run for a panel nobody is looking at.
    /// <para>
    /// Hung off <b>both</b> change handlers for the same reason <see cref="RefreshHistoryIfShowing"/> is:
    /// <c>[ObservableProperty]</c>'s setter short-circuits on an unchanged value, so collapsing the pane from
    /// the Activity tile and re-opening it never changes <see cref="ActivePanel"/> and would otherwise leave
    /// the panel visible and stopped.
    /// </para>
    /// </summary>
    private void SyncPanelActivity()
        => Activity.SetPolling(ActivePanel == SidePanel.Activity && SidePaneOpen);

    /// <summary>
    /// Reload the history panel when it is the one on screen. Hung off every route that can put it there —
    /// the panel changing, the pane opening, and a query landing in the log — rather than off the panel
    /// change alone.
    /// <para>
    /// The panel change alone was not enough: <c>[ObservableProperty]</c>'s setter short-circuits on an
    /// unchanged value, so collapsing the pane from the History tile and re-opening it set <c>ActivePanel</c>
    /// to the value it already had, the handler never ran, and the pane revealed stale history — the same
    /// short-circuit <see cref="ShowPanel"/> exists to document.
    /// </para>
    /// </summary>
    private void RefreshHistoryIfShowing()
    {
        if (ActivePanel != SidePanel.History || !SidePaneOpen) return;

        // One reload in flight, newest wins. Running a 200-statement script fires this 200 times, and
        // unordered concurrent FTS searches can settle the panel on an older answer than one already
        // applied — as well as rebuilding the tree 200 times for one run.
        var superseded = _historyReload;
        _historyReload = new CancellationTokenSource();
        superseded?.Cancel();
        superseded?.Dispose();
        _ = History.ReloadAsync(_historyReload.Token);
    }

    private CancellationTokenSource? _historyReload;

    /// <summary>Environment color of a connection by display name (for the history dot); null if unknown.</summary>
    private string? ColorForConnection(string name)
        => _connections.Connections.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.Ordinal))?.EnvironmentColor;

    /// <summary>Search the query log (feeds the History panel VM); stays on the shell — it only touches the log.</summary>
    public Task<IReadOnlyList<QueryLogEntry>> SearchHistoryAsync(HistorySearch search, CancellationToken ct)
        => _queryLog.SearchAsync(
            new QueryLogQuery
            {
                Text = search.Text,
                StarredOnly = search.StarredOnly,
                ConnectionName = search.Connection?.Name,
                ConnectionId = search.Connection?.Id,
            },
            ct);

    /// <summary>
    /// Export the query history as an audit report (#113) — <i>what ran against which connection, when</i>.
    /// <para>
    /// Two questions, in this order: what to cover, then where to put it. The date range is pushed down to
    /// the store (it is the one filter SQL can apply without dropping rows it cannot classify) and everything
    /// else is applied by <see cref="QueryLogReport"/>, which also writes the notes that keep the file honest
    /// about the period, the single user, and the redaction setting (§1.3).
    /// </para>
    /// </summary>
    public async Task ExportHistoryAsync()
    {
        if (_dialogs is not { } dialogs) return;

        var connections = _connections.Connections.ToList();
        var names = connections.Select(c => c.Name).Distinct(StringComparer.Ordinal)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        var environments = connections
            .Select(c => c.Environment)
            .Where(e => !string.IsNullOrWhiteSpace(e))
            .Select(e => e!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(e => e, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (await dialogs.ShowAuditExportAsync(names, environments) is not { } request) return;

        // Everything that can fail is inside the try — the store read included. A locked or corrupt log
        // used to throw out of here, through the sidebar's async-void click handler, into the unhandled-
        // exception path: a crash report for what §5.2 says must reach the status bar.
        try
        {
            // Unbounded on purpose: an audit report covers its period, however many rows that is. The
            // history panel's 200-row ceiling is a screenful, which is a different question.
            var entries = await _queryLog.SearchAsync(
                new QueryLogQuery { From = request.Filter.From, To = request.Filter.To, Limit = null },
                CancellationToken.None);

            var report = QueryLogReport.Build(
                entries, request.Filter, connections, _ctx.Settings.QueryLogRedactLiterals);

            if (await dialogs.PickExportFileAsync(
                    QueryLogReport.SuggestedName(DateTime.Now, request.Format), request.Format) is not { } path)
                return;

            StatusText = $"Exporting {report.Table.Rows.Count:N0} executions…";
            // Off the dispatcher, like the result export: a long history is seconds of pure formatting.
            var written = await Task.Run(() => ResultExport.WriteReport(
                path, report.Table, request.Format, "Audit report", report.Notes));

            // Names every file, because a CSV's notes are a sibling file the user would otherwise not know
            // to hand over with it.
            var files = string.Join(" + ", written.Select(Path.GetFileName));
            StatusText = report.Table.Rows.Count == 0
                // An empty period is itself an answer to an audit question, so it is reported as a written
                // file rather than as a failure.
                ? $"Exported an empty report — nothing ran in that period ({files})."
                : $"Exported {report.Table.Rows.Count:N0} executions to {files}.";
        }
        catch (Exception ex)
        {
            StatusText = $"Export failed: {ex.Message}";
        }
    }

    // Internal helpers used by the project/session partials; the real work lives in the child VMs.
    private void RefreshConnections() => _connections.RefreshConnections();
    private void RefreshScripts() => _scripts.RefreshScripts();
    private void ApplyConnectionDisplay(EditorTabViewModel tab) => _connections.ApplyConnectionDisplay(tab);

    public ObservableCollection<RecentProjectItem> RecentProjects { get; } = new();

    public string? ProjectDirectory => _project?.Directory;
    public string? ScriptsDirectory => _project?.ScriptsDirectory;
    public string? CurrentProjectName => _project?.Manifest.Name;

    /// <summary>Attach the secret store chosen at startup, and optionally the means to ask again later.</summary>
    /// <param name="reprobe">Re-runs the platform probe. Supplied by the composition root (§2.4) rather than
    /// reached for, so tests can drive the upgrade without a real keychain.</param>
    public void AttachSecretStore(ISecretStore secretStore, Func<CancellationToken, Task<ISecretStore>>? reprobe = null)
    {
        _secretStore = secretStore;
        _reprobeSecretStore = reprobe;
    }

    private Func<CancellationToken, Task<ISecretStore>>? _reprobeSecretStore;

    /// <summary>
    /// Ask again whether this machine has a usable keychain, and adopt it if so. The startup probe happens
    /// once, very early — if the keyring wasn't serving yet at that moment (a launch soon after login, a
    /// keyring daemon still settling), the app used to spend the entire session insisting there was none,
    /// refusing to save passwords, with no way to re-check short of a restart.
    /// <para>
    /// <b>Upgrades only.</b> A session already on a keychain never re-probes: a transient failure must not
    /// demote a working store and start refusing passwords mid-session (§1.1). So this is also a cheap no-op
    /// in the normal case, which is what makes it safe to call from the UI path.
    /// </para>
    /// </summary>
    /// <returns>True when the posture improved, so the caller can tell the user something changed.</returns>
    public async Task<bool> RefreshSecretStorageAsync(CancellationToken ct = default)
    {
        if (_reprobeSecretStore is null || _secretStore?.IsSecure == true) return false;

        ISecretStore candidate;
        try { candidate = await _reprobeSecretStore(ct).ConfigureAwait(true); }
        catch { return false; }   // best-effort, like every other probe on this path

        if (!candidate.IsSecure)
        {
            // Still nowhere to store a password — but the *reason* may have moved on since startup (a keyring
            // that wasn't serving then may report a dismissed unlock prompt now), and the reason is what the
            // dialog shows the user. Take the fresher one; it isn't an adoption, both stores keep nothing.
            if (candidate.UnavailableReason != _secretStore?.UnavailableReason)
            {
                _secretStore = candidate;
                OnPropertyChanged(nameof(SecretStorage));
            }
            return false;
        }

        _secretStore = candidate;
        OnPropertyChanged(nameof(SecretStorageSecure));
        OnPropertyChanged(nameof(SecretStorage));
        StatusText = SecretPosture();
        return true;
    }

    /// <summary>
    /// Bring a tab back on screen — the click target of a completion toast. A tab whose project isn't the
    /// active one is parked, so the project has to be switched to first; that is shell business (it moves
    /// the whole workspace), which is why this lives here rather than in the code-behind (§2.2).
    /// </summary>
    public async Task RevealTabAsync(EditorTabViewModel tab)
    {
        if (tab.ProjectDirectory is { } dir &&
            !string.Equals(dir, _project?.Directory, StringComparison.Ordinal))
            await OpenProjectAsync(dir);

        // Only select a tab that actually made it onto the strip: the switch may have failed, or the tab
        // may have been closed between the toast being posted and the user clicking it.
        if (_workspace.Tabs.Contains(tab)) _workspace.SelectedTab = tab;
    }

    /// <summary>
    /// Show the Scripts panel with <paramref name="absolutePath"/> selected and its folders expanded — the
    /// tab context menu's "Reveal in Scripts", and the answer to "which file is this tab?" now that a tab is
    /// named after its file. Coordination only (a panel plus the scripts concern), which is why it sits here
    /// rather than in the code-behind (§2.2); the tree walk itself is pure (<see cref="ScriptTreeReveal"/>).
    /// </summary>
    /// <returns>False when the file isn't in this project's scripts folder — reported, not silent.</returns>
    public bool RevealScript(string absolutePath)
    {
        ShowPanel(SidePanel.Scripts);
        if (_scripts.Reveal(absolutePath)) return true;
        StatusText = $"{Path.GetFileName(absolutePath)} isn't in this project's scripts folder.";
        return false;
    }

    /// <summary>True when secrets go to a real OS keychain; false when none could be reached, in which case
    /// nothing is stored at all.</summary>
    public bool SecretStorageSecure => _secretStore?.IsSecure == true;

    /// <summary>What the connection editor needs to know about where a password would end up: whether the
    /// store is a real keychain, whether it will accept a password at all, and — when it won't — why.</summary>
    public SecretStoragePosture SecretStorage => new(
        Secure: _secretStore?.IsSecure == true,
        CanStore: _secretStore?.CanStore == true,
        Reason: _secretStore?.UnavailableReason);

    /// <summary>Release the server paging tokens of results no tab holds any more — for a view that has just
    /// dropped some (Back), so the logic stays in <see cref="ContinuationReleases"/> rather than in the view.</summary>
    public void ReleaseUnheldContinuations() => _ctx.Continuations.Sweep();

    /// <summary>Dispose all live connections (query sessions + schema-browser pools); safe to call fire-and-forget from the close path.</summary>
    public async ValueTask DisposeSessionsAsync()
    {
        _ctx.FileSync?.Dispose();   // the window is going: nothing left to reload into or ask about
        // Close the server cursors results still hold: started first, because a close needs its session live, and
        // not waited for. Disposing every engine's sessions, tunnels and the schema browser below is the cleanup
        // quit must do, and it starts in this same call; a close still in flight is cut off by it and its cursor
        // expires on the server. Best-effort, so nothing it throws may stand in front of the disposal.
        try
        {
            _ctx.Continuations.StartReleasingAll();
        }
        catch (Exception)
        {
            // Nothing to report to and nothing to retry at quit: the cursors expire on the server.
        }
        await _sessions.DisposeAsync();
        await _schemaBrowser.DisposeAsync();
    }
}
