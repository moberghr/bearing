using System;
using System.Collections.ObjectModel;
using System.Linq;
using Bearing.App.Connections;
using Bearing.App.Results;
using Bearing.App.Settings;
using Bearing.App.ViewModels;
using Bearing.Core.Data;
using Bearing.Core.Logging;
using Bearing.Core.Workspace;
using Bearing.Persistence;
using Bearing.Sessions;

namespace Bearing.App.Workspace;

/// <summary>
/// The shared aggregate every workspace concern coordinates through: the injected stores, the live
/// connection/schema services, the current project, a status sink, and connection resolution. It is the
/// single owner of state that would otherwise force the concern view-models to depend on each other —
/// the shell and every child VM (connections/scripts/workspace/execution) coordinate through it.
/// </summary>
public sealed class WorkspaceContext
{
    public WorkspaceContext(
        IProviderRegistry providers,
        IProjectStore projectStore,
        ISessionStore sessionStore,
        IQueryLog queryLog,
        IRecentProjects recentProjects,
        ISecretStore? secrets = null,
        IScriptStore? scriptStore = null,
        ICredentialPrompt? credentialPrompt = null,
        IEntraTokenProvider? entraTokens = null,
        SettingsService? settings = null,
        ISchemaBrowser? schema = null,
        IVerifiedLogins? verifiedLogins = null)
    {
        SettingsService = settings ?? SettingsService.InMemory();
        Providers = providers;
        ProjectStore = projectStore;
        SessionStore = sessionStore;
        QueryLog = queryLog;
        RecentProjects = recentProjects;
        Secrets = secrets;
        // Wrapped so that a file Bearing is in the middle of writing is never mistaken for one somebody else
        // changed (ScriptWriteTracker, ScriptFileSync).
        ScriptStore = ScriptWrites = new ScriptWriteTracker(scriptStore ?? new FileScriptStore());
        // Credential resolution reads the secret store lazily (via () => Secrets) so a late
        // AttachSecretStore still applies; prompted passwords / Entra tokens are cached in-memory here.
        // The registry says which engines take no password at all (DynamoDB), so a hand-edited password kind there
        // is never read from the store, prompted for or retried.
        // The record of saved passwords that have logged in on this machine: a refusal of one of those shows the
        // server's error instead of asking again (CredentialResolver.CanRefresh). Null where nothing supplies one
        // (tests, headless construction) — the resolver then verifies nothing, the behaviour before it existed.
        Credentials = new CredentialResolver(
            () => Secrets, credentialPrompt, entraTokens ?? new EntraTokenProvider(),
            takesPassword: info => ProviderFor(providers, info.ProviderId)?.SupportsPasswordCredentials ?? true,
            verified: verifiedLogins);
        var sessions = new ConnectionSessionManager(providers, () => Credentials, IdleTimeout(Settings));
        Sessions = sessions;
        // Injectable like every other dependency here (§2.4), rather than reached for: the schema tree's
        // reveal (#117) is otherwise only testable against a live server, since a real browser opens its own
        // connections. The app still passes nothing and gets the real one.
        Schema = schema ?? new SchemaBrowser(providers, () => Credentials);
        Transactions = new TabTransactions(Sessions, providers, QueryLog);
        Continuations = new ContinuationReleases(Sessions, () => TabsHoldingResults);
        // Handed the *saved* lookup, never EffectiveConnection — see CommitModes for why that distinction
        // is the whole correctness of the override.
        CommitModes = new CommitModes(FindConnection);

        // The idle sweep is the one service that caches a setting rather than reading it per use, so it
        // has to be told when the setting changes.
        SettingsService.Changed += s => sessions.IdleTimeout = IdleTimeout(s);
    }

    private static TimeSpan IdleTimeout(AppSettings s)
        => TimeSpan.FromMinutes(Math.Max(1, s.ConnectionIdleTimeoutMinutes));

    // ---- services -----------------------------------------------------------------------------
    public IProviderRegistry Providers { get; }
    public IProjectStore ProjectStore { get; }
    public ISessionStore SessionStore { get; }
    public IQueryLog QueryLog { get; }
    public IRecentProjects RecentProjects { get; }
    public ISecretStore? Secrets { get; set; }
    public IScriptStore ScriptStore { get; }

    /// <summary>The same store as <see cref="ScriptStore"/>, asked which files are being written right now.</summary>
    public ScriptWriteTracker ScriptWrites { get; }
    /// <summary>Resolves the secret each connection authenticates with (stored / prompt / Entra token) and
    /// caches prompted/token credentials in memory. Also used by the execution path's refresh-and-retry.</summary>
    public CredentialResolver Credentials { get; }

    public IConnectionSessionManager Sessions { get; }
    public ISchemaBrowser Schema { get; }

    /// <summary>Which tabs are holding a manual-commit transaction open (#131). Here rather than on the
    /// execution view-model because four other concerns have to ask: the tab strip's close, the connection
    /// toggle and database picker, the quit guard and the status chip.</summary>
    public TabTransactions Transactions { get; }

    /// <summary>Releases the server paging token of a result no tab holds any more. Here rather than on the
    /// execution view-model because the tab strip, the project removal, Back and quit all sweep it too.</summary>
    public ContinuationReleases Continuations { get; }

    /// <summary>Commit mode flipped for this session, per connection (#131). Read through
    /// <see cref="EffectiveConnection"/> rather than directly — the toolbar pill is the only thing that
    /// should be asking this.</summary>
    public CommitModes CommitModes { get; }

    /// <summary>Owns the live user preferences: edits, persistence, and the change broadcast. Defaults
    /// backed by nothing when none were supplied, so headless/test construction behaves like a fresh
    /// install.</summary>
    public SettingsService SettingsService { get; }

    /// <summary>The preferences in force right now. A property, not a snapshot — every read goes through
    /// the service, so a setting changed in the settings window takes effect at the next read with no
    /// subscription needed. Only cache this if you also subscribe to the service's Changed event.</summary>
    public AppSettings Settings => SettingsService.Current;

    /// <summary>Writes buffers to disk without an explicit Save. Lives here so the execution concern can
    /// signal a run (the <c>OnExecute</c> mode) without depending on the workspace view-model.</summary>
    public TabAutosave? Autosave { get; set; }

    /// <summary>Notices scripts changed on disk by something other than Bearing, and stands between every
    /// write and a file that changed under it. Null until the shell builds it (and in some tests).</summary>
    public ScriptFileSync? FileSync { get; set; }

    /// <summary>Commit any cell editor still open in a results grid (pane or inline zone), so a value being
    /// typed counts as a pending edit before anything reads the pending set (§9.15). Set by the window; null
    /// without one (tests).</summary>
    public Action? CommitOpenEdits { get; set; }

    // ---- shared state -------------------------------------------------------------------------
    /// <summary>The <b>active</b> project (manifest + directory), or null before one is loaded. Other
    /// projects opened this session stay alive alongside it — see <see cref="OpenProjects"/>.</summary>
    public Project? Project { get; set; }

    /// <summary>Connection new tabs fall back to when there is no active tab to inherit from.</summary>
    public Guid? DefaultConnectionId { get; set; }

    /// <summary>Whether the selected tab currently has a live session (not bound; drives status/logic).</summary>
    public bool IsConnected { get; set; }

    // ---- open projects ------------------------------------------------------------------------
    // Every project opened this session stays open. Switching is a view change: the outgoing project's
    // tabs are parked on its ProjectWorkspace and the incoming project's are unparked, so tab view-models
    // — and with them results, in-flight queries and pooled connections — are never rebuilt.
    private readonly Dictionary<string, ProjectWorkspace> _open = new(StringComparer.Ordinal);

    /// <summary>Every project opened this session, active one included.</summary>
    public IReadOnlyCollection<ProjectWorkspace> OpenProjects => _open.Values;

    /// <summary>The parked state for <paramref name="project"/>, created on first open. Re-opening a
    /// directory that is already registered keeps its tabs but adopts the freshly-loaded
    /// <see cref="Project"/> instance, so the registry and <see cref="Project"/> never disagree about
    /// which manifest is live.</summary>
    public ProjectWorkspace GetOrAdd(Project project)
    {
        var key = Key(project.Directory);
        if (_open.TryGetValue(key, out var existing))
        {
            if (!ReferenceEquals(existing.Project, project)) existing.Project = project;
            return existing;
        }
        var created = new ProjectWorkspace { Project = project };
        _open[key] = created;
        return created;
    }

    /// <summary>The already-open project rooted at <paramref name="directory"/>, or null.</summary>
    /// <summary>Per-project state for whatever is on screen (null when no project is open). Registers the
    /// project on first ask, the same as <see cref="GetOrAdd"/>.</summary>
    public ProjectWorkspace? CurrentWorkspace => Project is null ? null : GetOrAdd(Project);

    public ProjectWorkspace? Find(string directory)
        => _open.TryGetValue(Key(directory), out var w) ? w : null;

    /// <summary>The project a tab belongs to — the one whose scratch folder, scripts folder and session
    /// file own it, which is <b>not</b> necessarily the active project once the tab has been parked.</summary>
    public Project? ProjectOf(EditorTabViewModel tab)
        => tab.ProjectDirectory is { } dir ? Find(dir)?.Project : null;

    // Paths are the registry key, so they must be normalized the same way everywhere — a relative
    // directory handed to Find must land on the entry a full path created.
    private static string Key(string directory)
    {
        try { return Path.GetFullPath(directory); }
        catch { return directory; }   // malformed path: key it verbatim rather than throwing on lookup
    }

    /// <summary>
    /// Close a project for good — the one operation that is <em>not</em> a view change. Drops it from the
    /// registry and returns the tabs that were on it (visible or parked) so the caller can settle them; the
    /// registry entry goes first, so autosave sees the tabs leave <see cref="AllTabs"/> and stops watching
    /// them rather than writing into a folder that is being removed.
    /// </summary>
    /// <returns>The tabs the project owned; empty when no such project was open.</returns>
    public IReadOnlyList<EditorTabViewModel> Close(string directory)
    {
        if (!_open.Remove(Key(directory), out var workspace)) return Array.Empty<EditorTabViewModel>();

        var closed = workspace.ParkedTabs.ToList();
        workspace.ParkedTabs.Clear();
        if (ReferenceEquals(workspace.Project, Project))
        {
            closed.AddRange(Tabs);
            SelectedTab = null;
            Tabs.Clear();
            Project = null;
            DefaultConnectionId = null;
        }
        return closed;
    }

    /// <summary>Park the active project: stash its tabs and layout, then clear the visible tab list. The
    /// tab view-models stay alive on the <see cref="ProjectWorkspace"/> — nothing is disposed or cancelled.</summary>
    public void Park(bool sidePaneOpen, double sidePaneWidth, ResultsViewMode resultsViewMode)
    {
        if (Project is null) return;
        var workspace = GetOrAdd(Project);
        workspace.SelectedIndex = SelectedTab is { } sel ? Math.Max(0, Tabs.IndexOf(sel)) : 0;
        workspace.DefaultConnectionId = DefaultConnectionId;
        workspace.SidePaneOpen = sidePaneOpen;
        workspace.SidePaneWidth = sidePaneWidth;
        workspace.ResultsViewMode = resultsViewMode;
        workspace.ParkedTabs.Clear();
        workspace.ParkedTabs.AddRange(Tabs);
        SelectedTab = null;
        Tabs.Clear();
    }

    /// <summary>Unpark a project: put its tabs back on screen and re-select the one that was active. The
    /// inverse of <see cref="Park"/>; the caller has already parked whatever was showing.</summary>
    public void Restore(ProjectWorkspace workspace)
    {
        Project = workspace.Project;
        foreach (var tab in workspace.ParkedTabs) Tabs.Add(tab);
        workspace.ParkedTabs.Clear();
        SelectedTab = Tabs.Count == 0 ? null : Tabs[Math.Clamp(workspace.SelectedIndex, 0, Tabs.Count - 1)];
    }

    // ---- editor tabs (owned here so every concern shares one tab list / selection) --------------
    /// <summary>The <b>active project's</b> editor tabs. Bound (via the workspace VM) as the tab strip;
    /// mutated by tab lifecycle operations. Tabs belonging to other open projects are not in here — use
    /// <see cref="AllTabs"/> for anything that must see every live tab (autosave, quit guard, a run
    /// finishing on a tab the user has switched away from).</summary>
    public ObservableCollection<EditorTabViewModel> Tabs { get; } = new();

    /// <summary>Every live editor tab across every open project. Exact union: parked lists are empty for
    /// whichever project is active, so no tab appears twice.</summary>
    public IEnumerable<EditorTabViewModel> AllTabs
        => Tabs.Concat(_open.Values.SelectMany(w => w.ParkedTabs));

    // ---- tabs in transit ----------------------------------------------------------------------
    // Held strongly, and only until the mover says the move is over: ExternalScripts.MoveToProjectAsync ends the
    // transit on every path — adopted, dropped, or an exception — so no rule here depends on when a tab is collected.
    private readonly List<EditorTabViewModel> _inTransit = new();

    /// <summary>
    /// Tabs taken off a strip on their way to another project (<see cref="BeginTransit"/>) whose move has not ended
    /// yet (<see cref="EndTransit"/>). They are in no tab list for that moment — not <see cref="Tabs"/>, not any parked
    /// list — and are deliberately not in <see cref="AllTabs"/>: autosave and the quit guard have nothing to do for a
    /// tab in transit (it was flushed before it left, and a tab holding a transaction or pending edits is never
    /// moved). Only <see cref="Continuations"/> asks (<see cref="TabsHoldingResults"/>), because the tab still holds
    /// its results and may page them again.
    /// </summary>
    internal IReadOnlyList<EditorTabViewModel> InTransit => _inTransit;

    /// <summary>
    /// Every tab that can hold a result, which is what <see cref="Continuations"/> sweeps over: <see cref="AllTabs"/>
    /// (parked ones included — a project switch is not a discard) and the tabs <see cref="InTransit"/> to another
    /// project, which are in no list until adopted.
    /// </summary>
    internal IEnumerable<EditorTabViewModel> TabsHoldingResults => AllTabs.Concat(_inTransit);

    /// <summary>A tab has left its strip for another project (<c>WorkspaceViewModel.Detach</c>): count it as
    /// holding its results until <see cref="EndTransit"/>.</summary>
    internal void BeginTransit(EditorTabViewModel tab)
    {
        if (!_inTransit.Contains(tab)) _inTransit.Add(tab);
    }

    /// <summary>The move is over: the tab is on a strip again (<c>WorkspaceViewModel.Adopt</c>), or the mover dropped
    /// it. Returns whether it was still in transit — false once an adoption has ended it.</summary>
    internal bool EndTransit(EditorTabViewModel tab) => _inTransit.Remove(tab);

    private EditorTabViewModel? _selectedTab;

    /// <summary>The active editor tab. Setting it raises <see cref="SelectedTabChanged"/> so the workspace
    /// VM re-notifies its binding and the connections concern re-warms / re-derives its pickers.</summary>
    public EditorTabViewModel? SelectedTab
    {
        get => _selectedTab;
        set
        {
            if (ReferenceEquals(_selectedTab, value)) return;
            _selectedTab = value;
            SelectedTabChanged?.Invoke();
        }
    }

    /// <summary>Raised whenever <see cref="SelectedTab"/> changes (plain C# event; see plan decision 1).</summary>
    public event Action? SelectedTabChanged;

    // ---- status sink --------------------------------------------------------------------------
    /// <summary>Where <see cref="SetStatus"/> forwards — wired by the shell to its bound StatusText.</summary>
    public Action<string>? Status { get; set; }

    /// <summary>Post a status-bar message (used by every concern; single sink → one bound property).</summary>
    public void SetStatus(string text) => Status?.Invoke(text);

    // ---- connection resolution ----------------------------------------------------------------
    /// <summary>
    /// The saved connection with the given id, or null. Searches the active project first, then every
    /// other open project: a parked tab must still resolve its connection (for its header display, and
    /// for a query that is still running on it) while another project is on screen. Connection ids are
    /// Guids, so a cross-project hit is never an accident.
    /// </summary>
    public ConnectionInfo? FindConnection(Guid id)
    {
        if (Project?.Manifest.Connections.FirstOrDefault(c => c.Id == id) is { } active) return active;
        foreach (var workspace in _open.Values)
        {
            if (ReferenceEquals(workspace.Project, Project)) continue;
            if (workspace.Project.Manifest.Connections.FirstOrDefault(c => c.Id == id) is { } other) return other;
        }
        return null;
    }

    /// <summary>
    /// The connection a tab actually runs against: its saved connection with the tab's active database
    /// substituted in (the toolbar Database pill can target another DB on the same server) and this
    /// session's commit-mode override applied (#131). Keeps the connection <c>Id</c> so the password
    /// (secret keyed by Id) is reused on connect.
    /// <para>
    /// <b>The one place either substitution happens.</b> Everything downstream reads a plain
    /// <see cref="ConnectionInfo"/> and never learns that a tab can point somewhere else or that a mode can
    /// be flipped for the session — which is what keeps <see cref="CommitModes"/> from needing a call site
    /// in the execution path, the write refusal, the status tip or the guards.
    /// </para>
    /// </summary>
    public ConnectionInfo? EffectiveConnection(EditorTabViewModel tab)
    {
        if (tab.ConnectionId is not { } id || FindConnection(id) is not { } info) return null;
        if (tab.DatabaseName is { } db && !string.Equals(db, info.Database, StringComparison.Ordinal))
            info = info with { Database = db };
        // An engine that cannot hold a transaction open is never in manual-commit mode: not what a hand-edited
        // project.json says, and not a session override either (§1.10) — nothing would ever open the transaction
        // the mode promises.
        if (!SupportsManualCommit(info)) return info.ManualCommit ? info with { ManualCommit = false } : info;
        return CommitModes.IsManualCommit(info) == info.ManualCommit
            ? info
            : info with { ManualCommit = !info.ManualCommit };
    }

    /// <summary>
    /// Whether the engine <paramref name="info"/> connects to can hold a transaction open across statements
    /// (<see cref="IDbProvider.SupportsManualCommit"/>). A provider id the registry does not know answers
    /// true — the behaviour every connection had before the flag existed — rather than throwing on a path every
    /// tab read goes through.
    /// </summary>
    public bool SupportsManualCommit(ConnectionInfo info) => SupportsManualCommit(Providers, info);

    /// <inheritdoc cref="SupportsManualCommit(ConnectionInfo)"/>
    /// <remarks>The one copy of the rule, for a caller holding only the registry (<see cref="TabTransactions"/>).</remarks>
    public static bool SupportsManualCommit(IProviderRegistry providers, ConnectionInfo info)
        => ProviderFor(providers, info.ProviderId)?.SupportsManualCommit ?? true;

    /// <summary>
    /// The registered provider for <paramref name="providerId"/>, matched the way the registry matches it
    /// (case-insensitively), or null when none is — never a throw, because every caller is on a path a tab read
    /// goes through and answers an unknown engine with the behaviour from before the flag it asks about.
    /// </summary>
    public static IDbProvider? ProviderFor(IProviderRegistry providers, string? providerId)
        => providers.All.FirstOrDefault(p => string.Equals(p.Id, providerId, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The sentence saying that <paramref name="saved"/> asks for manual commit on an engine that cannot hold a
    /// transaction — the setting <see cref="EffectiveConnection"/> drops — or null when there is nothing to say.
    /// A hand-edited <c>project.json</c> is the only way there, and without this the mode would vanish silently.
    /// </summary>
    public string? IgnoredManualCommitNote(ConnectionInfo saved)
    {
        if (!saved.ManualCommit || SupportsManualCommit(saved)) return null;

        var engine = ProviderFor(Providers, saved.ProviderId)?.DisplayName ?? saved.ProviderId;

        return $"manual commit is set but {engine} can't hold a transaction; statements commit themselves";
    }
}
