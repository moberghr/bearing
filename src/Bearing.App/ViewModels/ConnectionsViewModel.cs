using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Bearing.App.Connections;
using Bearing.App.Services;
using Bearing.App.Workspace;
using Bearing.Core.Data;
using Bearing.Core.Schema;
using Bearing.Core.Workspace;
using Bearing.Data.Postgres;
using Bearing.Persistence.Import;
using Bearing.Sessions;

namespace Bearing.App.ViewModels;

/// <summary>
/// The connections concern: the project's named connections, the schema-browser tree, per-tab connection
/// and database selection, and the add/edit/delete/refresh/test/warm operations. Extracted from the shell
/// (docs/mvvm-refactor-plan.md phase 1); coordinates through <see cref="WorkspaceContext"/>, reading the
/// selected tab / tab list from it (moved into the context in phase 4). Subscribes to the context's
/// <see cref="WorkspaceContext.SelectedTabChanged"/> so its pickers re-derive on a tab switch. The shell
/// re-exposes this VM's surface as thin delegates so existing bindings and code-behind stay unchanged.
/// </summary>
public sealed partial class ConnectionsViewModel : ObservableObject
{
    private readonly WorkspaceContext _ctx;

    /// <summary>The engines this build ships. Exposed for the connection editor, which is provider-driven:
    /// its picker and every field it renders come from here (<c>IDbProvider.ConnectionFields</c>).</summary>
    public IProviderRegistry Providers => _ctx.Providers;

    /// <param name="dialogs">
    /// Only for the confirmations that guard an uncommitted transaction (#131) — Disconnect and Refresh
    /// metadata. Optional, and null is not a degraded mode for anything else here: with no dialog service
    /// those two proceed, which is what the interface says a windowless confirmation means.
    /// </param>
    public ConnectionsViewModel(WorkspaceContext ctx, IDialogService? dialogs = null)
    {
        _ctx = ctx;
        _dialogs = dialogs;
        _ctx.SelectedTabChanged += OnSelectedTabChanged;
        // Reflect the real session state: any connect (explicit, or lazily from a query / schema warm) or
        // teardown (disconnect, idle sweep, expiry) re-derives the indicators, so they can't drift out of
        // sync. Both events are wired because they answer different questions — see OnServerLinkChanged.
        _ctx.Sessions.LiveChanged += OnSessionLiveChanged;
        _ctx.Sessions.LinkChanged += OnServerLinkChanged;
        _ctx.Sessions.TunnelLost += key => Dispatcher.UIThread.Post(() => _ = OnTunnelLostAsync(key));
        // A mode override (the bar's dropdown, transaction.toggleMode) changes every tab on that connection.
        _ctx.CommitModes.Changed += RefreshTabCommitModes;

        // The tree's shape is a stored preference (#132), so it survives a restart and reaches the panel from
        // either end: this toggle, or the same setting in the settings window.
        _schemaTreeMode = _ctx.Settings.SchemaTreeMode;
        _ctx.SettingsService.Changed += settings => SchemaTreeMode = settings.SchemaTreeMode;

        // SSH accept-new: the first host key a tunnel sees is written into the connection, so the next one
        // that differs is refused. Posted — the connect that saw it runs off the UI thread and need not wait.
        _ctx.Credentials.Ssh.HostKeyPinned = (info, fingerprint) =>
        {
            Dispatcher.UIThread.Post(() => _ = PinHostKeyAsync(info, fingerprint), DispatcherPriority.Normal);
            return Task.CompletedTask;
        };
        // Every tunnel is held to the pin saved now, not the copy its caller holds (explorer nodes keep the
        // record they were built from). Called off the UI thread: ToArray copies without an enumerator, so a
        // save landing meanwhile can't throw here.
        // A password typed at the prompt is saved to the keychain once a connect with it worked (or isn't, and
        // that is said once) — reported here because the connect that learnt it runs off the UI thread.
        _ctx.Credentials.PasswordSaveNotice = (_, text) => Dispatcher.UIThread.Post(() => _ctx.SetStatus(text));
        _ctx.Credentials.Ssh.SavedTunnel = id => _ctx.Project?.Manifest.Connections.ToArray().FirstOrDefault(c => c.Id == id)?.SshTunnel;
    }

    /// <summary>
    /// Record a first-seen SSH host key on the saved connection — only while the saved record still has no pin
    /// and the same route the connect used, so an edit made meanwhile is never overwritten. Written on its own
    /// path, not as a dialog save: a pin is not the user editing the connection, so it must not clear the
    /// commit-mode override or roll back a transaction (§1.10).
    /// <para>
    /// A pin that could not be written is said in the status line — unpinned, the next connect after a restart
    /// is a first sight again, so accept-new would quietly have become accept-always. A key that differs from a
    /// pin saved meanwhile (two first connects racing) is a refusal after the fact: the connection is
    /// disconnected and reported.
    /// </para>
    /// </summary>
    internal async Task PinHostKeyAsync(ConnectionInfo used, string fingerprint)
    {
        var host = used.SshTunnel?.Host ?? "the SSH server";
        try
        {
            var project = _ctx.Project;
            var saved = project?.Manifest.Connections.FirstOrDefault(c => c.Id == used.Id);
            if (project is null || saved?.SshTunnel is not { } ssh)
            {
                // A Test on a connection not saved yet, or one deleted while it connected: nothing to pin onto.
                // Its first connect once saved pins the key.
                ReportUnpinned(host, used.Name, fingerprint, "the connection is not saved in the open project");
                return;
            }
            if (!SshTunnel.SameRoute(ssh, used.SshTunnel))
            {
                return;   // edited to another route meanwhile: its own first connect pins that one
            }
            if (!string.IsNullOrWhiteSpace(ssh.HostKeyFingerprint))
            {
                if (!string.Equals(ssh.HostKeyFingerprint.Trim(), fingerprint, StringComparison.Ordinal))
                {
                    await DropMismatchedKeyAsync(saved, ssh.HostKeyFingerprint.Trim(), fingerprint);
                }
                return;
            }

            var list = project.Manifest.Connections;
            var idx = list.FindIndex(c => c.Id == saved.Id);
            list[idx] = saved with { SshTunnel = ssh with { HostKeyFingerprint = fingerprint } };
            // Held in memory from here, so every tunnel this session is checked against it even if the save fails.
            RefreshConnections();
            try
            {
                await _ctx.ProjectStore.SaveAsync(project, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _ctx.SetStatus($"Pinned the SSH host key of {ssh.Host} for '{saved.Name}' ({fingerprint}) for this session only — "
                               + $"the project could not be saved: {SafeErrorText.Of(ex)}. After a restart the next connect "
                               + "will accept whatever key it meets.");
                return;
            }
            _ctx.SetStatus($"Trusted the SSH host key of {ssh.Host} for '{saved.Name}' ({fingerprint}). A different key will be refused.");
        }
        catch (Exception ex)
        {
            ReportUnpinned(host, used.Name, fingerprint, SafeErrorText.Of(ex));
        }
    }

    private void ReportUnpinned(string host, string name, string fingerprint, string why)
        => _ctx.SetStatus($"Could not pin the SSH host key of {host} for '{name}' ({fingerprint}): {why}. "
                          + "It is not trusted yet — the next connect will accept whatever key it meets.");

    /// <summary>A tunnel accepted <paramref name="seen"/> while another connect pinned <paramref name="pinned"/>:
    /// one of them is not the server. Disconnect everything on the connection (rolling back, as a forced
    /// teardown does) so nothing keeps reading through it, and say so.</summary>
    private async Task DropMismatchedKeyAsync(ConnectionInfo saved, string pinned, string seen)
    {
        await TransactionGuard.RollbackForConnectionAsync(_ctx.Transactions, saved.Id);
        await _ctx.Schema.InvalidateAsync(saved.Id);
        await _ctx.Sessions.EvictConnectionAsync(saved.Id);
        _ctx.SetStatus($"Disconnected '{saved.Name}': two connects to SSH server {saved.SshTunnel!.Host} met different host keys "
                       + $"(pinned {pinned}, also seen {seen}). Check the server before reconnecting.");
    }

    private readonly IDialogService? _dialogs;

    /// <summary>
    /// How a database arranges its children (#132) — flipped by the panel header's icon toggle, and mirrored
    /// from the stored setting so the settings window and the toggle cannot disagree.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SchemaTreeModeTip))]
    private SchemaTreeMode _schemaTreeMode;

    /// <summary>
    /// The header toggle's tooltip: the shape in force, and the one a click switches to. The control is a
    /// single icon, so this is the only place it can say which of the two modes it is currently showing —
    /// the glyph alone is a shape, not a label.
    /// </summary>
    public string SchemaTreeModeTip => SchemaTreeMode == SchemaTreeMode.Full
        ? "Tree shape: Full — schema first, then a group per kind inside it. Click for Simple."
        : "Tree shape: Simple — tables inline, with the rarer object kinds behind one bucket. Click for Full.";

    /// <summary>Flips the tree between its two shapes (§9.14). Two values, so the toggle is the whole
    /// control — there is no third state a cycle would have to reach.</summary>
    [RelayCommand]
    private void ToggleSchemaTreeMode()
        => SchemaTreeMode = SchemaTreeMode == SchemaTreeMode.Full ? SchemaTreeMode.Simple : SchemaTreeMode.Full;

    /// <summary>The View menu's two radio items: pick a shape outright (a toggle would flip the checked one).</summary>
    [RelayCommand]
    private void SetSchemaTreeMode(SchemaTreeMode mode) => SchemaTreeMode = mode;

    /// <summary>
    /// Whether the connection filter box is showing (docs/redesign SPEC §3.3: filter on demand). Closing it
    /// clears the filter — a filter you can no longer see must not keep hiding connections.
    /// </summary>
    [ObservableProperty] private bool _isConnectionFilterOpen;

    partial void OnIsConnectionFilterOpenChanged(bool value)
    {
        if (!value) ConnectionFilter = "";
    }

    partial void OnSchemaTreeModeChanged(SchemaTreeMode value)
    {
        // Write through only when this is news to the store: the setter also runs when the settings window
        // is the one that changed it, and writing back then would be a second identical save.
        if (_ctx.Settings.SchemaTreeMode != value)
            _ctx.SettingsService.Update(s => s with { SchemaTreeMode = value });

        // Re-arrange what is already on screen. Each node rebuilds from the snapshot and kinds it already
        // holds, so a change of shape costs no round trip (#132).
        foreach (var database in _nodes.Values
                     .SelectMany(server => server.Children)
                     .OfType<DatabaseNodeViewModel>())
            database.ApplyMode();
    }

    /// <summary>A session pool for one connection+database changed. The indicators no longer read pools
    /// (they read the server link — see <see cref="IsTabServerLinked"/>), so this is a cheap re-derive that
    /// exists for the ordering: a first connect raises LiveChanged and LinkChanged, and a lazy pool open on
    /// an already-linked server raises only this one, where nothing user-visible has moved. Fires possibly
    /// off-thread.</summary>
    private void OnSessionLiveChanged(SessionKey key)
        => Dispatcher.UIThread.Post(() => RefreshIndicators(key.ConnectionId));

    /// <summary>A connection gained or lost its server link — a first handshake, an explicit Disconnect, a
    /// connection edited/deleted, a credential expiring, a project close. This is the event the chain glyphs
    /// and the toolbar dot actually turn on, and it is why a query-driven connect lights the toolbar without
    /// the user touching the toggle, while an idle sweep no longer darkens it. Fires possibly off-thread.</summary>
    private void OnServerLinkChanged(Guid connectionId)
        => Dispatcher.UIThread.Post(() =>
        {
            RefreshIndicators(connectionId);
            OnServerLinked(connectionId);
        });

    /// <summary>The selected tab's server gained (or lost) its link: re-read the database list, which is only
    /// read from a linked server (<see cref="RefreshTabDatabasesAsync"/>) and so was left at the tab's own
    /// database until now. Here rather than on <c>LiveChanged</c>, which also fires for every further pool.</summary>
    internal void OnServerLinked(Guid connectionId)
    {
        if (Selected is { } tab && tab.ConnectionId == connectionId)
            CrashReporter.Observe(RefreshTabDatabasesAsync(tab), "connections.refresh-databases");
    }

    /// <summary>
    /// The tunnel under a pool ended — an SSH session (§1.12) or an AWS Session Manager session — and the pool
    /// was evicted. A transaction held on it went with the connection, so it is rolled back and reported like
    /// the other routes that retire a session (§1.10); the next query opens a fresh tunnel.
    /// </summary>
    internal async Task OnTunnelLostAsync(SessionKey key)
    {
        try
        {
            var saved = _ctx.Project?.Manifest.Connections.FirstOrDefault(c => c.Id == key.ConnectionId);
            var rolled = await _ctx.Transactions.RollbackWhereAsync(t => t.Key == key, CancellationToken.None);
            _ctx.SetStatus(TunnelLostText(saved, rolled));
        }
        catch
        {
            // §5.2: a report that fails must not take the app with it.
        }
    }

    /// <summary>
    /// The status sentence for a lost tunnel, worded by the tunnel the <b>saved</b> connection names: the event
    /// carries a session key, not a kind. An AWS Session Manager session "ended" — its idle timeout, the
    /// service or the network; nobody checked which, so none is named (§1.1) and the connection is not shown as
    /// failed. An SSH tunnel "dropped", as it always read. A connection that is no longer saved, or names no
    /// tunnel any more, gets neither word: which kind it was is not known here.
    /// </summary>
    /// <param name="saved">The connection as the open project holds it now, or null when it is gone.</param>
    /// <param name="rolled">How many uncommitted transactions held on the pool were rolled back.</param>
    internal static string TunnelLostText(ConnectionInfo? saved, int rolled)
    {
        var name = saved?.Name ?? "a connection";
        var lost = saved switch
        {
            { SshTunnel: not null } => $"The SSH tunnel for '{name}' dropped",
            { AwsTunnel: not null } => $"The AWS session for '{name}' ended",
            _ => $"The tunnel for '{name}' ended",
        };

        return rolled switch
        {
            0 => $"{lost} — the next query reconnects.",
            1 => $"{lost}; rolled back the uncommitted transaction held on it. The next query reconnects.",
            _ => $"{lost}; rolled back the {rolled} uncommitted transactions held on it. The next query reconnects.",
        };
    }

    /// <summary>Re-derive everything the given connection can affect. Only the connection is tested: every
    /// indicator is server-level now, and a tab pointed at another database of the same server is exactly a
    /// tab that must refresh with it.</summary>
    private void RefreshIndicators(Guid connectionId)
    {
        var tab = Selected;
        // Don't clobber an in-flight explicit connect's Connecting state with a spurious re-derive.
        if (tab?.ConnectionId == connectionId && State != ConnectionState.Connecting) SyncStateFromLink(tab);
        RefreshTabConnectionState(); // unconditional: SyncStateFromLink only fires it on a real change
        RefreshServerNodeState();
    }

    /// <summary>Push this tab's own server state onto every tab, so each tab header's beacon reports its own
    /// connection rather than the selected tab's. The selected tab shows Connecting while an explicit connect
    /// is in flight, so its beacon starts pulsing when the attempt starts rather than when it lands —
    /// matching the toolbar, which is showing Connecting at the same moment.</summary>
    private void RefreshTabConnectionState()
    {
        foreach (var t in Tabs) RefreshTabConnectionState(t);
    }

    private void RefreshTabConnectionState(EditorTabViewModel tab)
        => tab.ConnectionState = ReferenceEquals(tab, Selected) && State == ConnectionState.Connecting
            ? ConnectionState.Connecting
            : ServerState(tab.ConnectionId);

    /// <summary>Connected when linked, Failed when the latest attempt failed, otherwise Disconnected. The one
    /// derivation every indicator uses, so the tab, the bar's beacon and the tree row agree.</summary>
    private ConnectionState ServerState(Guid? connectionId)
        => connectionId is not { } id ? ConnectionState.Disconnected
            : _ctx.Sessions.IsLinked(id) ? ConnectionState.Connected
            : _ctx.Sessions.LastConnectFailed(id) ? ConnectionState.Failed
            : ConnectionState.Disconnected;

    /// <summary>Push "is this server linked" onto every schema-tree server row. Same question as the per-tab
    /// beacon now, and deliberately so — the node <i>is</i> the server, the databases are its children, and
    /// having the row and the tab beside it answer differently is what made the old model read as broken.
    /// Only ever Connected or Disconnected: Connecting belongs to an attempt, and an attempt belongs to a
    /// tab, not to a tree row.</summary>
    private void RefreshServerNodeState()
    {
        foreach (var node in _nodes.Values)
            node.ConnectionState = ServerState(node.Connection.Id);
    }

    /// <summary>True when this tab's <i>server</i> is linked — not when the pool for the database it happens
    /// to point at is warm. Postgres binds a pool to one database, so the old per-(connection, database)
    /// reading meant connecting on <c>app</c> and then picking <c>reporting</c> from the Database pill showed
    /// the tab as disconnected from a server it was demonstrably still authenticated to, while the schema
    /// tree's row for that same server stayed lit. The pool for the new database is opened lazily (or warmed
    /// by <see cref="SetTabDatabase"/>) and costs a handshake, but that is a latency detail, not a change in
    /// what the user is connected to.</summary>
    private bool IsTabServerLinked(EditorTabViewModel tab)
        => tab.ConnectionId is { } id && _ctx.Sessions.IsLinked(id);

    private EditorTabViewModel? Selected => _ctx.SelectedTab;
    private ObservableCollection<EditorTabViewModel> Tabs => _ctx.Tabs;

    /// <summary>The project's named connections (mirror of the manifest), shown in the side pane.</summary>
    public ObservableCollection<ConnectionInfo> Connections { get; } = new();

    /// <summary>True when the project has no connections at all — drives the panel's empty state (#72).
    /// Reads the project, not <see cref="ServerNodes"/>: filtering the tree down to nothing is a different
    /// situation from having nothing, and offering "import your connections" to someone who has ten and
    /// mistyped a filter would be nonsense.</summary>
    public bool IsEmpty => Connections.Count == 0;

    /// <summary>Root rows of the connections tree — folders (#80) and the server nodes filed at the root,
    /// <b>after</b> <see cref="ConnectionFilter"/>. What the tree binds to.</summary>
    public ObservableCollection<SchemaNodeViewModel> ServerNodes { get; } = new();

    /// <summary>
    /// The schema tree's selected row. Two-way bound, so a view-model can <em>set</em> it — which is what
    /// "go to table" and "go to definition" do (#117), the same way the scripts tree's selection is set by
    /// "Reveal in Scripts".
    /// </summary>
    [ObservableProperty] private SchemaNodeViewModel? _selectedSchemaNode;

    /// <summary>
    /// The schema snapshot for the selected tab, loading it if it has never been read (#117).
    /// <para>
    /// The fallback the "go to" commands need: an empty picker reads as "this database has no tables", which
    /// is never what a missing snapshot means. It only ever uses a session that is <b>already live</b> —
    /// offering to load a schema must not become a reason to connect (and possibly prompt for a credential)
    /// behind a keystroke the user thinks is a search box.
    /// </para>
    /// </summary>
    public async Task<ISchemaSnapshot?> EnsureSnapshotForSelectedTabAsync()
    {
        if (Selected is not { } tab || _ctx.EffectiveConnection(tab) is not { } info) return null;
        if (_ctx.Sessions.TryGetSnapshot(info.Id, info.Database) is { } cached) return cached;
        if (_ctx.Sessions.TryGet(SessionKey.For(info)) is not { } session) return null;

        try { return await _ctx.Sessions.EnsureSchemaAsync(session, CancellationToken.None); }
        catch (Exception) { return null; }   // the caller says so; a failed read is not an error to surface twice
    }

    /// <summary>
    /// Reveal a relation in the schema tree (#117): expand down to it and select it.
    /// <para>
    /// Awaited level by level, because schema nodes load their children on first expand — the databases of
    /// the server, then the relations of the database, then (for a column) the columns of the relation. So
    /// unlike the scripts tree's reveal this cannot be a pure walk; the matching at each level is
    /// <see cref="SchemaTreeReveal"/>'s and the descent is here.
    /// </para>
    /// <para>
    /// Returns what stopped it rather than a bool: "this connection is not in the tree", "that database has
    /// no such relation" and "it worked" are three different things to tell the user, and a bool would
    /// collapse them into the same unhelpful message (the same reasoning as
    /// <c>PgTestServer.RequireAsync</c>'s, §4.2).
    /// </para>
    /// </summary>
    public async Task<SchemaRevealResult> RevealRelationAsync(SchemaTreeReveal.Target target)
    {
        // The filter can be hiding the row we are about to select. Cleared first — a reveal the user asked
        // for should not fail because of a search they typed earlier.
        if (ConnectionFilter.Length > 0) ConnectionFilter = "";

        if (SchemaTreeReveal.ServerFor(ServerNodes, target.ConnectionId) is not { } server)
            return SchemaRevealResult.NoConnection;

        server.IsExpanded = true;
        await server.EnsureChildrenAsync();
        if (SchemaTreeReveal.DatabaseUnder(server, target.Database) is not { } database)
            return SchemaRevealResult.NoDatabase;

        database.IsExpanded = true;
        await database.EnsureChildrenAsync();

        // In full mode the relation is three levels down and the schema holding it is lazy, so the row does
        // not exist until the schema is opened (#132). Descended into only when the row is not already
        // there, which is the whole of simple mode — its relations are inline, and it builds a Schemas group
        // too, so descending unconditionally would open a folder nobody asked for and fill it with a second
        // set of nodes for relations already on screen. Opening every schema would be a build per schema, so
        // only the one the target names is opened — matched on name rather than title, for the reason
        // RelationUnder is (a label is not an identity).
        var relation = SchemaTreeReveal.RelationUnder(database, target.Schema, target.Name);
        if (relation is null)
        {
            foreach (var schema in SchemaTreeReveal.SchemaFoldersUnder(database))
            {
                if (!string.Equals(schema.Title, target.Schema, StringComparison.OrdinalIgnoreCase)) continue;
                schema.IsExpanded = true;
                await schema.EnsureChildrenAsync();
            }

            relation = SchemaTreeReveal.RelationUnder(database, target.Schema, target.Name);
        }

        if (relation is null) return SchemaRevealResult.NoRelation;

        if (target.Column is null)
        {
            SelectedSchemaNode = relation;
            return SchemaRevealResult.Revealed;
        }

        relation.IsExpanded = true;
        await relation.EnsureChildrenAsync();
        if (SchemaTreeReveal.ColumnUnder(relation, target.Column) is not { } column)
        {
            // The relation is the closest true answer, so it is selected rather than nothing: a column the
            // snapshot does not have is still a table worth landing on.
            SelectedSchemaNode = relation;
            return SchemaRevealResult.NoColumn;
        }

        SelectedSchemaNode = column;
        return SchemaRevealResult.Revealed;
    }

    /// <summary>Folder paths the user has collapsed, owned by the project's <see cref="ProjectWorkspace"/>
    /// so it survives a project switch the way the pane width does and rides to disk in session.json.
    /// Empty and inert when no project is open.</summary>
    private HashSet<string> CollapsedFolders
        => _ctx.CurrentWorkspace?.CollapsedConnectionFolders ?? NoProject;

    private static readonly HashSet<string> NoProject = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Every live server node by connection id, filtered or not. The tree's collection can only
    /// hold what is on screen, and a node dropped from it while the filter narrowed would come back as a
    /// fresh object once the filter cleared — collapsed, with its loaded databases thrown away. Typing in the
    /// filter box must not cost a catalog re-read.</summary>
    private readonly Dictionary<Guid, ServerNodeViewModel> _nodes = new();

    /// <summary>Narrows the panel to connections matching this text (name, host:port, database, user or
    /// environment — see <see cref="ConnectionSearch"/>). Side-pane only: the toolbar picker and the command
    /// palette still list every connection, because this is a filter on a view, not on the project.</summary>
    [ObservableProperty] private string _connectionFilter = "";

    partial void OnConnectionFilterChanged(string value) => RefreshConnections();

    /// <summary>Databases available on the selected tab's server (populates the Database pill).</summary>
    public ObservableCollection<string> TabDatabases { get; } = new();

    /// <summary>Environment hex of the selected tab's connection (null = untagged/none). Drives the accent.</summary>
    public string? ActiveConnectionColor => Selected?.ConnectionColor;

    // ---- connection status (the connection bar's beacon) ----------------------------------------

    /// <summary>Server-link state of the selected tab's connection. Drives the connection bar's beacon and the
    /// picker's tooltip and Connect/Disconnect item — on the Status.* palette, never the connection's
    /// environment hue (§9.3a).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusLabel))]
    [NotifyPropertyChangedFor(nameof(StatusTip))]
    [NotifyPropertyChangedFor(nameof(IsConnecting))]
    [NotifyPropertyChangedFor(nameof(IsDisconnected))]
    [NotifyPropertyChangedFor(nameof(ToggleTip))]
    private ConnectionState _state = ConnectionState.Disconnected;

    public string StatusLabel => State switch
    {
        ConnectionState.Connected => "Connected",
        ConnectionState.Connecting => "Connecting…",
        ConnectionState.Failed => "Connection failed",
        _ => "Disconnected",
    };

    /// <summary>
    /// The status group's tooltip: the state, plus the selected connection's safety settings when it has any
    /// (#99 / #105). Separate from <see cref="StatusLabel"/> on purpose — that one is the label beside the
    /// beacon, whose width is reserved for "Disconnected" so the toggle beside it does not shift, and a mark
    /// appended there would move the toolbar every time the selected connection changed.
    /// <para>
    /// Read-only is <b>not</b> put on the beacon: §9.3a gives the beacon connection <i>state</i>, carried in
    /// its silhouette, and read-only is not a state. A connection can be read-only and disconnected.
    /// </para>
    /// </summary>
    public string StatusTip
    {
        get
        {
            var info = _ctx.SelectedTab is { } tab ? _ctx.EffectiveConnection(tab) : null;
            if (info is null) return StatusLabel;

            var marks = new List<string>(4);
            if (SessionPolicy.IsReadOnly(info)) marks.Add("read-only");
            // A setting of the connection, like the two beside it — not "a transaction is open right now",
            // which the status chip says and which is a fact about this tab rather than this connection.
            if (CommitPolicy.IsManualCommit(info)) marks.Add("manual commit");
            // The saved record's setting, which EffectiveConnection drops on an engine that cannot hold a
            // transaction — said here once rather than dropped silently.
            else if (_ctx.FindConnection(info.Id) is { } saved && _ctx.IgnoredManualCommitNote(saved) is { } ignored)
                marks.Add(ignored);
            if (SessionPolicy.TimeoutSeconds(info) > SessionPolicy.NoTimeout)
                marks.Add($"statement timeout {SessionPolicy.TimeoutLabel(info)}");
            // Always, where the engine has one (#163): the zone is not a safety setting to flag when on, it is
            // what every timestamp expression computes in, and the mismatch it caused was invisible because
            // nothing ever named it.
            if (WorkspaceContext.ProviderFor(_ctx.Providers, info.ProviderId) is { SupportsSessionTimeZone: true })
                marks.Add($"time zone {SessionTimeZonePolicy.Describe(info)}");
            return marks.Count == 0 ? StatusLabel : $"{StatusLabel} · {string.Join(" · ", marks)}";
        }
    }

    // IsConnecting / IsDisconnected drive the two style classes on the status view and the toggle; the
    // beacon reads State itself. There is deliberately no "IsLinked" any more — it existed only to pick
    // between the linked and broken chain glyphs, and the power toggle that replaced them is one mark in
    // every state.
    public bool IsConnecting => State == ConnectionState.Connecting;
    public bool IsDisconnected => State is ConnectionState.Disconnected or ConnectionState.Failed;

    /// <summary>The connection bar picker's tooltip: state and safety settings (<see cref="StatusTip"/>), then
    /// what the control does.</summary>
    public string PickerTip => SelectedTabConnection is null
        ? "Choose a connection for this tab"
        : $"{StatusTip} · switch connection or database, disconnect";

    /// <summary>The picker's accessible name: "Connection: prod - main, database: pagila. Connected".</summary>
    public string PickerAccessibleName => SelectedTabConnection is { } c
        ? $"Connection: {c.Name}, database: {SelectedTabDatabase ?? c.Database}. {StatusLabel}"
        : "Connection: none";

    /// <summary>The status bar's environment name ("Production"), or null when the tab's connection is untagged
    /// (docs/redesign SPEC §3.8).</summary>
    public string? ActiveEnvironmentLabel => Selected?.EnvironmentLabel;

    /// <summary>
    /// The status bar's safety note for the selected tab's connection — derived from its settings, never from
    /// the environment's name: read-only refuses writes (§1.9), confirmation asks (§1.2). Null when neither is
    /// on. SPEC §3.8 shows "Writes ask before running" on production; this says the same wherever it is true.
    /// </summary>
    public string? SafetyNote => (Selected is { } tab ? _ctx.EffectiveConnection(tab) : null) switch
    {
        null => null,
        var info when SessionPolicy.IsReadOnly(info) => "Read-only · writes are refused",
        { RequireWriteConfirmation: true } => "Writes ask before running",
        _ => null,
    };

    /// <summary>The picker's and the status bar's strings derive from properties raised all over this class;
    /// raising them here keeps every one of those call sites unaware of either.</summary>
    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is nameof(StatusTip) or nameof(StatusLabel) or nameof(SelectedTabConnection) or nameof(SelectedTabDatabase))
        {
            base.OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(PickerTip)));
            base.OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(PickerAccessibleName)));
            base.OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(ActiveEnvironmentLabel)));
            base.OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(SafetyNote)));
        }
    }

    public string ToggleTip => State switch
    {
        ConnectionState.Connected => "Disconnect from server",
        ConnectionState.Connecting => "Cancel connecting",
        ConnectionState.Failed => "Reconnect",
        _ => "Connect to server",
    };

    /// <summary>Keep the context's (unbound, logic-facing) flag in lockstep with the observable state —
    /// one source of truth instead of the former ad-hoc <c>TryGet</c> assignments scattered per call site.</summary>
    partial void OnStateChanged(ConnectionState value)
    {
        _ctx.IsConnected = value == ConnectionState.Connected;
        RefreshTabConnectionState(); // Connecting/Cancel never touch the pool, so the glyphs need telling
        RefreshServerNodeState();
    }

    // Per-attempt cancellation + epoch: a cancelled or superseded connect must never flip to Connected.
    private CancellationTokenSource? _connectCts;
    private int _connectEpoch;

    /// <summary>Set <see cref="State"/> from whether the tab's <i>server</i> is linked right now (called on
    /// tab/connection/database changes, before a fresh connect flips it to Connecting).</summary>
    private void SyncStateFromLink(EditorTabViewModel? tab)
        => State = tab is null ? ConnectionState.Disconnected
            : IsTabServerLinked(tab) ? ConnectionState.Connected
            : ServerState(tab.ConnectionId);

    /// <summary>Toolbar chain toggle: Connect when disconnected, Cancel while connecting, Disconnect when
    /// connected. Connect reuses <see cref="ConnectAsync"/>; disconnect drops <i>every</i> database's session
    /// on this connection, not just the selected tab's — the button says "disconnect from server", and the
    /// schema tree's server row lights for any live session on the connection, so a one-database evict would
    /// leave it linked immediately after the user pressed Disconnect (#54).
    /// <c>AllowConcurrentExecutions</c> is required: the connect keeps this command's task in flight, and
    /// without it the button would disable itself mid-connect — the user could never click it to Cancel.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task ToggleConnectionAsync()
    {
        var tab = Selected;
        switch (State)
        {
            case ConnectionState.Disconnected:
            case ConnectionState.Failed:
                if (tab is not null) await ConnectAsync(tab, isExplicit: true);
                break;
            case ConnectionState.Connecting:
                _connectCts?.Cancel();
                State = ConnectionState.Disconnected;
                break;
            case ConnectionState.Connected:
                if (tab?.ConnectionId is { } id)
                {
                    var name = _ctx.FindConnection(id)?.Name;
                    // Ask before this one. A held transaction keeps a lease, so EvictConnectionAsync only
                    // *retires* the session — the transaction would survive Disconnect with nothing on
                    // screen still admitting it exists, and then die whenever the lease finally went (#131).
                    if (!await TransactionGuard.ConfirmForConnectionAsync(
                            _ctx.Transactions, _dialogs, id,
                            name is null ? "disconnect" : $"disconnect from {name}"))
                        return;
                    await _ctx.Sessions.EvictConnectionAsync(id);
                    State = ConnectionState.Disconnected;
                    _ctx.SetStatus(name is null ? "Disconnected." : $"Disconnected from {name}.");
                }
                else State = ConnectionState.Disconnected;
                break;
        }
    }

    /// <summary>Two-way binding target for the per-tab connection picker.</summary>
    public ConnectionInfo? SelectedTabConnection
    {
        get => Selected?.ConnectionId is { } id ? _ctx.FindConnection(id) : null;
        set { if (Selected is { } tab) SetTabConnection(tab, value?.Id); }
    }

    /// <summary>Two-way binding target for the Database pill. Falls back to the connection's own database
    /// so the pill shows the DB actually in use even when no explicit override has been chosen.</summary>
    public string? SelectedTabDatabase
    {
        get => Selected is { } tab ? _ctx.EffectiveConnection(tab)?.Database : null;
        set { if (Selected is { } tab && value is not null) SetTabDatabase(tab, value); }
    }

    /// <summary>Called by the shell when the selected tab changes: re-notify the derived pickers, refresh
    /// the connected flag + database list, and warm the connection.</summary>
    public void OnSelectedTabChanged()
    {
        OnPropertyChanged(nameof(SelectedTabConnection));
        OnPropertyChanged(nameof(ActiveConnectionColor));
        OnPropertyChanged(nameof(SelectedTabDatabase));
        // StatusTip is derived from the selected tab's connection, not from State alone (#99 / #105), so a
        // tab switch has to re-raise it or the tooltip describes the tab the user just left.
        OnPropertyChanged(nameof(StatusTip));
        var tab = Selected;
        // No eager connect on tab switch — just reflect whatever session already exists. Connecting is
        // driven by an explicit action (the Connect toggle, running a query, expanding the schema tree).
        SyncStateFromLink(tab);
        RefreshTabConnectionState(); // the "selected tab is connecting" arm above moved with the selection
        CrashReporter.Observe(RefreshTabDatabasesAsync(tab), "connections.refresh-databases");
    }

    /// <summary>
    /// Re-derive the connection list and the tree's server rows from the manifest.
    ///
    /// <para>Reconciling rather than rebuilding: a node whose connection still points at the same server
    /// (<see cref="SameNetwork"/>) is kept and re-labelled through <see cref="ServerNodeViewModel.Adopt"/>.
    /// Every edit used to clear <see cref="ServerNodes"/> wholesale, so renaming a connection — or saving the
    /// dialog with nothing changed — collapsed the whole tree and discarded the databases it had loaded. A
    /// changed server <i>is</i> a different node: its children describe a machine it no longer talks to.</para>
    /// </summary>
    public void RefreshConnections()
    {
        Connections.Clear();
        if (_ctx.Project is null) { _nodes.Clear(); ServerNodes.Clear(); OnPropertyChanged(nameof(IsEmpty)); return; }

        var manifest = _ctx.Project.Manifest.Connections;
        foreach (var gone in _nodes.Keys.Where(id => manifest.All(c => c.Id != id)).ToList())
            _nodes.Remove(gone);

        foreach (var c in manifest)
        {
            Connections.Add(c);
            if (_nodes.TryGetValue(c.Id, out var node) && SameNetwork(node.Connection, c)) node.Adopt(c);
            else _nodes[c.Id] = new ServerNodeViewModel(c, _ctx.Schema, () => SchemaTreeMode,
                keepsSavedPassword: _ctx.Credentials.KeepsSavedPassword);
        }

        var root = ConnectionTree.Build(
            manifest, _ctx.Project.Manifest.ConnectionFolders, ConnectionFilter?.Trim() ?? "");

        ServerNodes.Clear();
        foreach (var n in Materialize(root)) ServerNodes.Add(n);
        OnPropertyChanged(nameof(IsEmpty));
        RefreshServerNodeState(); // a freshly-built node starts Disconnected regardless of the real link
    }

    /// <summary>Turn a <see cref="ConnectionTree.Folder"/> spec into rows: fresh folder nodes (cheap, and
    /// their only state is expansion, which <see cref="CollapsedFolders"/> carries across the rebuild) and
    /// the <i>cached</i> server nodes, so re-filing or filtering never costs a connection its loaded
    /// databases.</summary>
    private List<SchemaNodeViewModel> Materialize(ConnectionTree.Folder folder)
    {
        var rows = new List<SchemaNodeViewModel>();
        foreach (var sub in folder.Folders)
        {
            var node = new ConnectionFolderNodeViewModel(sub.Path!, sub.Count, Materialize(sub))
            {
                IsExpanded = !CollapsedFolders.Contains(sub.Path!),
            };
            node.PropertyChanged += OnFolderNodePropertyChanged;
            rows.Add(node);
        }
        foreach (var c in folder.Connections)
            if (_nodes.TryGetValue(c.Id, out var node)) rows.Add(node);
        return rows;
    }

    /// <summary>Remember a folder the user collapsed (or re-opened) so the next rebuild — an edit, a filter
    /// keystroke — puts it back the way they left it.</summary>
    private void OnFolderNodePropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SchemaNodeViewModel.IsExpanded)) return;
        if (sender is not ConnectionFolderNodeViewModel folder) return;
        if (folder.IsExpanded) CollapsedFolders.Remove(folder.Path);
        else CollapsedFolders.Add(folder.Path);
    }

    /// <summary>Seed the collapsed set from a loaded session, before the first refresh. Paths are
    /// normalised on the way in: session.json is hand-editable, and a stray slash must not resurrect a
    /// folder the user had closed.</summary>
    public void RestoreCollapsedFolders(IEnumerable<string>? paths)
    {
        CollapsedFolders.Clear();
        foreach (var p in paths ?? Enumerable.Empty<string>())
            if (FolderPath.Normalize(p) is { } normalized) CollapsedFolders.Add(normalized);
    }

    public void ApplyConnectionDisplay(EditorTabViewModel tab)
    {
        var info = tab.ConnectionId is { } id ? _ctx.FindConnection(id) : null;
        // The tab beacon's tooltip. Marked here rather than in the header text, which is the script's name:
        // the tooltip is where a tab already says which connection it is on (§9.12).
        tab.ConnectionDisplay = info is null ? null
            : SessionPolicy.IsReadOnly(info) ? $"{info.Name} · read-only"
            : info.Name;
        tab.ConnectionColor = info?.EnvironmentColor;
        tab.ConnectionName = info?.Name;
        tab.ConnectionEnvironment = string.IsNullOrWhiteSpace(info?.Environment) ? null : info!.Environment!.Trim();
        tab.IsManualCommit = info is not null && _ctx.CommitModes.IsManualCommit(info);
        tab.IsConnectionReadOnly = info is not null && SessionPolicy.IsReadOnly(info);
        tab.DatabaseName ??= info?.Database; // default the active DB to the connection's own
        RefreshTabConnectionState(tab);
    }

    /// <summary>Re-read every tab's commit mode — overrides are per connection, so one change can move many.</summary>
    private void RefreshTabCommitModes()
    {
        foreach (var tab in Tabs)
            tab.IsManualCommit = tab.ConnectionId is { } id && _ctx.FindConnection(id) is { } info
                                 && _ctx.CommitModes.IsManualCommit(info);
    }

    public void SetTabConnection(EditorTabViewModel tab, Guid? id)
    {
        // Nothing to refuse when nothing would change — double-clicking the tree's server row for the
        // connection the tab is already on must not report a switch it was not making. SetTabDatabase draws
        // the same line for the same reason.
        if (tab.ConnectionId == id) return;
        // An open transaction lives on a connection out of *this* connection's pool, so re-pointing the tab
        // would orphan it (§9.4a, #131). Refused rather than resolved: there is no version of this that
        // keeps it, and silently rolling back on a picker click is not a thing a picker may do.
        if (TransactionGuard.ReasonToRefuse(_ctx.Transactions, tab, "switch connection") is { } blocked)
        {
            _ctx.SetStatus(blocked);
            OnPropertyChanged(nameof(SelectedTabConnection));   // snap the picker back to what is still true
            return;
        }
        tab.ConnectionId = id;
        tab.DatabaseName = null;            // reset to the new connection's default DB
        ApplyConnectionDisplay(tab);
        if (ReferenceEquals(tab, Selected))
        {
            OnPropertyChanged(nameof(SelectedTabConnection));
            OnPropertyChanged(nameof(ActiveConnectionColor));
            OnPropertyChanged(nameof(SelectedTabDatabase));
            OnPropertyChanged(nameof(StatusTip)); // the new connection's safety settings (#99 / #105)
            SyncStateFromLink(tab); // reflect the existing session; do not eagerly connect
            CrashReporter.Observe(RefreshTabDatabasesAsync(tab), "connections.refresh-databases");
        }
    }

    /// <summary>Point a tab at another database on its server. The old database's pool is left alone (§9.4);
    /// the new one's is opened in the background when the server is already linked — see
    /// <see cref="WarmDatabaseAsync"/> — so the tab is genuinely ready rather than merely claiming to be.</summary>
    public void SetTabDatabase(EditorTabViewModel tab, string database)
    {
        if (string.Equals(tab.DatabaseName, database, StringComparison.Ordinal)) return;
        // A pool is per (connection, database), so another database is another pool — and the transaction is
        // held on a connection out of this one (§9.4a, #131). Same refusal as switching connection.
        if (TransactionGuard.ReasonToRefuse(_ctx.Transactions, tab, "switch database") is { } blocked)
        {
            _ctx.SetStatus(blocked);
            OnPropertyChanged(nameof(SelectedTabDatabase));     // snap the picker back to what is still true
            return;
        }
        tab.DatabaseName = database;
        // No glyph refresh here: the chain is server-level now, and moving between databases of the same
        // server cannot change it. That is the whole behaviour change.
        if (ReferenceEquals(tab, Selected))
        {
            OnPropertyChanged(nameof(SelectedTabDatabase));
            SyncStateFromLink(tab);
        }
        CrashReporter.Observe(WarmDatabaseAsync(tab), "connections.warm-database");
    }

    /// <summary>Open the pool for a tab's newly-chosen database, but only when its server is already linked.
    ///
    /// <para>This is not the connect-on-tab-switch that was deliberately removed. The user has already opted
    /// into this server and we hold its credential in memory, so this never prompts and never reaches a server
    /// they didn't ask for — it is the same authenticated conversation, on a second database. What it buys is
    /// honesty: with the indicators reading the server link, the tab claims to be connected the moment the
    /// pill changes, and this makes that claim true instead of aspirational. A failure is left to the tab's
    /// first query to report properly; if it was also the connection's last pool, the manager drops the link
    /// and the chain breaks on its own.</para>
    ///
    /// <para>Superseded attempts are cancelled, so clicking through five databases in the pill opens the fifth
    /// rather than racing all five.</para></summary>
    private async Task WarmDatabaseAsync(EditorTabViewModel tab)
    {
        if (tab.ConnectionId is not { } id || !_ctx.Sessions.IsLinked(id)) return;
        if (_ctx.EffectiveConnection(tab) is not { } target) return;
        if (_ctx.Sessions.TryGet(SessionKey.For(target)) is not null) return; // already warm

        var cts = new CancellationTokenSource();
        var prior = Interlocked.Exchange(ref _warmCts, cts);
        prior?.Cancel();
        prior?.Dispose();
        try { await _ctx.Sessions.GetOrConnectAsync(target, cts.Token); }
        catch (OperationCanceledException) { /* superseded by a later switch */ }
        catch (ConnectionFailedException) { /* the tab's first query reports this properly */ }
    }

    private CancellationTokenSource? _warmCts;

    /// <summary>Load the server's database list into <see cref="TabDatabases"/> for the given tab. Awaited
    /// through <see cref="CrashReporter.Observe(Task, string)"/> at every call site (it is fire-and-forget,
    /// triggered by tab/connection changes), so a preamble fault is logged instead of escaping unobserved.
    /// The offline fallback below is deliberate and stays swallowed. An unlinked server is not asked: the list
    /// stays at the tab's own database until the user connects.</summary>
    private async Task RefreshTabDatabasesAsync(EditorTabViewModel? tab)
    {
        TabDatabases.Clear();
        if (tab?.ConnectionId is not { } id || _ctx.FindConnection(id) is not { } info)
        {
            OnPropertyChanged(nameof(SelectedTabDatabase));
            return;
        }
        var current = tab.DatabaseName ?? info.Database;
        // Show the tab's current DB immediately (never leave the pill empty while offline), and re-notify
        // so the ComboBox selects it now that the item exists.
        TabDatabases.Add(current);
        OnPropertyChanged(nameof(SelectedTabDatabase));
        // Only from a server the user already connected to. The read below opens a connection of its own, so
        // on an unlinked server it would resolve the credential — a password prompt for "Prompt each time" —
        // and reach a server nobody asked for, on every tab selection (restoring tabs at launch included).
        // OnServerLinked re-reads once the link is there.
        if (!_ctx.Sessions.IsLinked(id)) return;
        try
        {
            var dbs = await _ctx.Schema.GetDatabasesAsync(info, CancellationToken.None);
            // Still the selected tab *and* still on this server: a list that arrives after the tab was
            // re-pointed belongs to the connection it left.
            if (!ReferenceEquals(tab, Selected) || tab.ConnectionId != id)
            {
                return;
            }
            TabDatabases.Clear();
            foreach (var d in dbs) TabDatabases.Add(d);
            if (!TabDatabases.Contains(current)) TabDatabases.Insert(0, current); // keep the selection valid
            OnPropertyChanged(nameof(SelectedTabDatabase));
        }
        catch { /* offline — keep the single current-DB entry */ }
    }

    /// <summary>The stored SSH password / key passphrase for a connection's tunnel, for the dialog. Null without
    /// a tunnel, and for a connection whose SSH secret is memory-only (§1.12) — the keychain is not read for it at
    /// all, so it can't raise a keychain prompt for a secret that is never kept there.</summary>
    public Task<string?> GetSshSecretAsync(ConnectionInfo connection)
        => connection.SshTunnel is null || SshTunnels.KeepsSecretInMemoryOnly(connection)
            ? Task.FromResult<string?>(null)
            : GetConnectionPasswordAsync(SshSecretId.For(connection.Id));

    /// <summary>Fetch the stored password for the connection editor's edit mode (null if none).</summary>
    /// <remarks>A keyring that <i>errors</i> now raises rather than reporting "no password" (see
    /// <c>SecretToolSecretStore.GetPasswordAsync</c>). Here that must not stop the dialog from opening — the
    /// user can still edit the host or retype the password — so it opens with an empty password box and says
    /// why in the status bar. Silently showing an empty box is what this avoids: it looks like no password was
    /// ever stored, and saving over it would replace a good secret with nothing.</remarks>
    public async Task<string?> GetConnectionPasswordAsync(Guid id)
    {
        if (_ctx.Secrets is null) return null;
        try
        {
            return await _ctx.Secrets.GetPasswordAsync(id, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _ctx.SetStatus($"Could not read the stored password: {SafeErrorText.Of(ex)}");
            return null;
        }
    }

    /// <summary>Add or replace a connection in the manifest and its password in the secret store.</summary>
    /// <param name="sshSecret">The SSH password / key passphrase from the dialog: null leaves the stored one
    /// alone, empty deletes it.</param>
    /// <param name="forgetHostKey">Drop the saved SSH host key pin. Otherwise a pin on the saved record is kept
    /// when <paramref name="conn"/> brings none for the same server (<see cref="SshTunnelForm.WithSavedPin"/>).</param>
    public async Task AddOrUpdateConnectionAsync(
        ConnectionInfo conn, string? password, string? sshSecret = null, bool forgetHostKey = false)
    {
        if (_ctx.Project is null) return;
        var list = _ctx.Project.Manifest.Connections;
        var idx = list.FindIndex(c => c.Id == conn.Id);
        var networkChanged = true;
        var poolChanged = true;
        // Manual commit deliberately does not define a pool (it reaches no server), so turning it *off*
        // changes nothing about the session — and would have left the open transaction in place, still
        // taking this tab's statements, while the refusal that stops a typed COMMIT reaching it went away
        // with the setting. The transaction has to end with the mode (#131).
        var commitModeDropped = false;
        // A different server, account or way of logging in: whatever password was verified (proven to log in on
        // this machine) was proven against something else.
        var loginChanged = false;
        if (idx >= 0)
        {
            loginChanged = LoginChanged(list[idx], conn);
            conn = conn with { SshTunnel = SshTunnelForm.WithSavedPin(conn.SshTunnel, list[idx].SshTunnel, forgetHostKey) };
            networkChanged = !SameNetwork(list[idx], conn);
            poolChanged = !SamePool(list[idx], conn);
            // The mode in force, which may be a session override (#131) — not the one on disk. Unticking
            // the box while an override held it on still drops it, and that still has to end the
            // transaction.
            commitModeDropped = _ctx.CommitModes.IsManualCommit(list[idx]) && !CommitPolicy.IsManualCommit(conn);
            list[idx] = conn;
        }
        else list.Add(conn);

        // The dialog is the authoritative statement of what this connection is, so it wins over anything
        // the toolbar pill did earlier in the session. Without this, unticking the box would appear to do
        // nothing (#131).
        _ctx.CommitModes.Clear(conn.Id);

        // A password typed (or emptied) in the dialog has not logged in yet — it is stored without a test — so
        // the connection is no longer "a saved password that worked": its next refusal asks again rather than
        // showing the server's error with Re-enter password. Before the keychain write, so a write that fails
        // still leaves the record honest.
        if (password is not null || loginChanged) _ctx.Credentials.PasswordChanged(conn.Id);

        // Each secret on its own, and the project save after them whatever they did: a keychain that refuses or
        // fails the database password must not take the SSH secret typed beside it down too, nor the save.
        var refusedSecret = false;
        string? problem = null;
        async Task PutAsync(Guid secretId, string secret, string what)
        {
            try
            {
                await PutSecretAsync(secretId, secret);
            }
            // A store with nowhere safe to put it isn't a failure — it is asked for at connect time and kept in
            // memory. Said once the save is done.
            catch (SecretStorageRefusedException)
            {
                refusedSecret = true;
            }
            catch (Exception ex)
            {
                problem ??= $"Saved connection '{conn.Name}' but could not {what}: {SafeErrorText.Of(ex)}";
            }
        }

        var sshInMemoryOnly = conn.SshTunnel is not null && SshTunnels.KeepsSecretInMemoryOnly(conn);
        // In memory before any keychain write, so the SSH secret typed here serves this session whatever the
        // keychain does below.
        if (sshSecret is not null && !(sshInMemoryOnly && sshSecret.Length == 0))
        {
            _ctx.Credentials.Ssh.Remember(conn.Id, sshSecret);
        }
        if (password is not null)
        {
            await PutAsync(conn.Id, password, "store the password");
            // Again after the write: a connect that read the old password between the first call and the write
            // could otherwise land, match it and record the new, untested one as verified.
            _ctx.Credentials.PasswordChanged(conn.Id);
        }
        if (sshInMemoryOnly)
        {
            // Prompt each time: the SSH secret is not saved either (§1.12); one saved before the connection was
            // switched to Prompt is removed. A store that can't hold secrets has none to remove.
            await PutAsync(SshSecretId.For(conn.Id), "", "remove the saved SSH secret");
        }
        else if (sshSecret is not null)
        {
            await PutAsync(SshSecretId.For(conn.Id), sshSecret, "store the SSH secret");
        }
        try
        {
            await _ctx.ProjectStore.SaveAsync(_ctx.Project, CancellationToken.None);
        }
        catch (Exception ex)
        {
            problem = $"Saved connection '{conn.Name}' but the project could not be written: {SafeErrorText.Of(ex)}";
        }

        // Two questions, and they are not the same one. A changed *network target* means the cached schema
        // describes a different server, so drop that too — eviction alone deliberately keeps it, which is what
        // makes completion survive a mere disconnect. A changed *pool setting* (#99 / #105) reaches the server
        // in the startup packet and so is fixed for the life of the pool, but it says nothing about the
        // catalog: turning read-only on must rebuild the pool without discarding the schema the tree and
        // completion are using.
        if (networkChanged) _ctx.Sessions.InvalidateSchema(conn.Id);
        // A pool rebuild throws away the connection the transaction is held on, so it goes with it (#131).
        // Rolled back and reported rather than asked about: the user has just pressed Save on a dialog whose
        // whole subject is this connection, and a second prompt there reads as the app arguing back.
        if ((poolChanged || commitModeDropped)
            && await TransactionGuard.RollbackForConnectionAsync(_ctx.Transactions, conn.Id) is { } rolled)
            _ctx.SetStatus(rolled);
        if (poolChanged) await _ctx.Sessions.EvictConnectionAsync(conn.Id);
        _ctx.DefaultConnectionId ??= conn.Id;
        RefreshConnections();
        foreach (var t in Tabs) if (t.ConnectionId == conn.Id) ApplyConnectionDisplay(t);
        OnPropertyChanged(nameof(SelectedTabConnection));
        // Editing the selected tab's own connection changes what StatusTip reports (#99 / #105), and nothing
        // else re-raises it on this path.
        OnPropertyChanged(nameof(StatusTip));
        _ctx.SetStatus(problem
            ?? (refusedSecret
                ? $"Saved connection '{conn.Name}' — password not saved (no keyring); you'll be asked when connecting."
                : $"Saved connection '{conn.Name}'."));
    }

    /// <summary>Whether an edit changes what a saved password would be proven against: the engine, the server
    /// (host and port), the account, the credential kind — or anything else that decides which server is
    /// reached (<see cref="SameNetwork"/>: the SSH route, TLS, the options bag, the database). A rename, a colour
    /// or a timeout does not.</summary>
    internal static bool LoginChanged(ConnectionInfo before, ConnectionInfo after)
        => !SameNetwork(before, after)
           || !string.Equals(before.ProviderId, after.ProviderId, StringComparison.OrdinalIgnoreCase)
           || !string.Equals(before.Host, after.Host, StringComparison.OrdinalIgnoreCase)
           || before.Port != after.Port
           || !string.Equals(before.User, after.User, StringComparison.Ordinal)
           || before.CredentialKind != after.CredentialKind;

    /// <summary>Store a dialog-typed secret under <paramref name="secretId"/>; empty deletes it.</summary>
    private Task PutSecretAsync(Guid secretId, string secret)
    {
        if (_ctx.Secrets is null)
        {
            return Task.CompletedTask;
        }
        return secret.Length == 0
            ? _ctx.Secrets.DeleteAsync(secretId, CancellationToken.None)
            : _ctx.Secrets.SetPasswordAsync(secretId, secret, CancellationToken.None);
    }

    // ---- import (#72)----------------------------------------------------------------------------

    /// <summary>What an import did, for the status line and the summary dialog.</summary>
    /// <param name="Landed">Where each imported connection ended up: the id it carried in the source, and the
    /// id it has here. They differ for a match updated in place, which keeps its own id — and the id is the
    /// secret-store key, so a caller carrying passwords across needs both halves. Added and updated only; a
    /// skipped connection was left exactly as it was, secret included.</param>
    public sealed record ImportOutcome(
        int Added, int Updated, int Skipped, IReadOnlyList<ImportedConnection>? Landed = null)
    {
        public IReadOnlyList<ImportedConnection> Landed { get; init; } = Landed ?? [];

        /// <summary>The counts as a phrase — "2 added, 1 updated" — or empty when the import did nothing.
        /// No leading capital and no full stop, so a caller can build the sentence it needs; both the status
        /// line and the save message go through this, or the two would drift apart.</summary>
        public string Counts
        {
            get
            {
                var parts = new List<string>();
                if (Added > 0) parts.Add($"{Added} added");
                if (Updated > 0) parts.Add($"{Updated} updated");
                if (Skipped > 0) parts.Add($"{Skipped} already present");
                return string.Join(", ", parts);
            }
        }
    }

    /// <summary>One imported connection's two ids — see <see cref="ImportOutcome.Landed"/>.</summary>
    public sealed record ImportedConnection(Guid SourceId, Guid LocalId);

    /// <summary>
    /// Add imported connections to the project, declaring their folders alongside so the grouping arrives
    /// with them (#72 + #80).
    ///
    /// <para>Re-running an import is the normal case, not the exception — people import, notice a gap, and
    /// import again — so a connection is matched to one already here by <b>where it points</b>
    /// (host, port, database, user), never by name or by the source's own key.
    /// <paramref name="updateExisting"/> then decides between the two honest behaviours: refresh the match
    /// in place, keeping its id and therefore the password already saved against it, or leave it alone.
    /// It never blindly appends a second copy of a connection the user already has.</para>
    ///
    /// <para>Imported connections carry no password: nothing is written to the secret store here, and an
    /// updated match keeps whatever secret it already had.</para>
    /// </summary>
    public async Task<ImportOutcome> ImportConnectionsAsync(
        IReadOnlyList<ConnectionInfo> imported,
        IReadOnlyList<string>? folders = null,
        bool updateExisting = true)
    {
        if (_ctx.Project is null) return new ImportOutcome(0, 0, 0);
        var manifest = _ctx.Project.Manifest;
        var landed = new List<ImportedConnection>();

        foreach (var folder in folders ?? Array.Empty<string>())
        {
            if (FolderPath.Normalize(folder) is not { } path) continue;
            if (!manifest.ConnectionFolders.Any(f =>
                    string.Equals(FolderPath.Normalize(f), path, StringComparison.OrdinalIgnoreCase)))
                manifest.ConnectionFolders.Add(path);
        }

        int added = 0, updated = 0, skipped = 0;
        foreach (var incoming in imported)
        {
            var match = manifest.Connections.FindIndex(c => SameNetwork(c, incoming));
            if (match < 0)
            {
                manifest.Connections.Add(incoming with
                {
                    Name = UniqueName(incoming.Name, alwaysSuffix: false),
                    Folder = FolderPath.Normalize(incoming.Folder),
                });
                // The id travels with it, so here the two halves are the same — recorded anyway, because the
                // caller must not have to know which branch a given connection took.
                landed.Add(new ImportedConnection(incoming.Id, incoming.Id));
                added++;
                continue;
            }

            if (!updateExisting) { skipped++; continue; }

            // Keep the existing id — it is the secret-store key, so replacing it would strand a password
            // the user has already saved against this server.
            var existing = manifest.Connections[match];
            manifest.Connections[match] = incoming with
            {
                Id = existing.Id,
                CredentialKind = existing.CredentialKind,
                Folder = FolderPath.Normalize(incoming.Folder),
            };
            landed.Add(new ImportedConnection(incoming.Id, existing.Id));
            updated++;
        }

        await SaveProjectAsync(Describe(added, updated, skipped));
        RefreshConnections();
        _ctx.DefaultConnectionId ??= manifest.Connections.FirstOrDefault()?.Id;
        OnPropertyChanged(nameof(SelectedTabConnection));
        return new ImportOutcome(added, updated, skipped, landed);
    }

    /// <summary>
    /// Carry the saved passwords for a just-imported set of connections out of another profile's credential
    /// store into this one (approved 2026-09-12 — see <c>InstalledProfileImport</c> for what the isolation
    /// was buying and what copying costs). Returns the sentence to append to the import's status line, or
    /// null when there is nothing to say.
    /// </summary>
    public async Task<string?> CarryPasswordsAsync(
        string profile, IReadOnlyList<ImportedConnection> landed, CancellationToken ct = default)
    {
        if (_ctx.Secrets is not { } target || _ctx.Project is null || landed.Count == 0) return null;

        // Only a StoredPassword connection ever reads the secret store (CredentialResolver). Writing one for
        // a Prompt or Entra connection would put a real password in the keychain that nothing would ever
        // read — and report it as copied, while the user kept being asked. The *local* kind decides, because
        // that is the record that will be resolved: an update deliberately keeps the kind already here.
        var carried = landed
            .Select(c => (c, local: _ctx.Project.Manifest.Connections.FirstOrDefault(x => x.Id == c.LocalId)))
            .Where(p => p.local is not null && CredentialKindOptions.KeepsAStoredPassword(p.local.CredentialKind))
            .Select(p => (p.c.SourceId, p.c.LocalId))
            .ToList();

        // A copied password has not logged in here: an id updated in place may have been verified with the
        // password it held before, so the record no longer describes what the keychain holds.
        foreach (var (_, localId) in carried) _ctx.Credentials.PasswordChanged(localId);
        var carry = await InstalledProfileImport.CopyPasswordsAsync(carried, target, profile, ct: ct);

        // Each clause is a different fact and they can all be true at once: some copied, some wrote over a
        // password only this profile had, some had nothing to copy, and some failed. Silence about any of
        // them is what turns "it prompted me anyway" into a mystery.
        var parts = new List<string>();
        if (carry.Copied > 0) parts.Add($"{carry.Copied} saved password(s) copied across");
        if (carry.Replaced > 0) parts.Add($"{carry.Replaced} replaced one saved here");
        if (carry.WithoutPassword > 0) parts.Add($"{carry.WithoutPassword} had none saved");
        if (carry.Failed > 0) parts.Add($"{carry.Failed} could not be copied: {carry.Refused}");
        else if (carry.Refused is { } why) parts.Add($"none could be copied: {why}");
        return parts.Count == 0 ? null : string.Join("; ", parts) + ".";
    }

    private static string Describe(int added, int updated, int skipped)
    {
        var counts = new ImportOutcome(added, updated, skipped).Counts;
        return counts.Length == 0 ? "Nothing to import." : $"Imported connections: {counts}.";
    }

    // ---- connection management (#56) -------------------------------------------------------------

    /// <summary>Rename a connection in place. Nothing about the server moves, so
    /// <see cref="SameNetwork"/> holds and the node, its expansion, its loaded databases and its live pool
    /// all survive — which is what makes an inline rename feel like editing a label rather than a setting.
    /// A blank or unchanged name is a no-op.</summary>
    public async Task RenameConnectionAsync(Guid id, string newName)
    {
        if (_ctx.Project is null) return;
        var trimmed = (newName ?? "").Trim();
        if (trimmed.Length == 0) return;

        var list = _ctx.Project.Manifest.Connections;
        var idx = list.FindIndex(c => c.Id == id);
        if (idx < 0 || string.Equals(list[idx].Name, trimmed, StringComparison.Ordinal)) return;

        list[idx] = list[idx] with { Name = trimmed };
        await SaveProjectAsync($"Renamed connection to '{trimmed}'.");
        RefreshConnections();
        foreach (var t in Tabs) if (t.ConnectionId == id) ApplyConnectionDisplay(t);
        OnPropertyChanged(nameof(SelectedTabConnection));
    }

    /// <summary>
    /// Duplicate a connection: same settings, same folder, a fresh id, and a name that says it is a copy.
    ///
    /// <para><b>The stored password is copied too.</b> Both entries belong to the same user in the same OS
    /// keychain and the user asked for a working duplicate — a copy that cannot connect until you retype the
    /// credential is half a feature. This does not weaken §1.1: the secret is read from and written back to
    /// the keychain and never touches disk, a clipboard or a log. When there is no keychain to read from
    /// (<c>NoSecretStore</c>) the copy simply arrives without one, and prompts at connect time like its
    /// source does.</para>
    /// </summary>
    public async Task DuplicateConnectionAsync(Guid id)
    {
        if (_ctx.Project is null) return;
        if (_ctx.Project.Manifest.Connections.FirstOrDefault(c => c.Id == id) is not { } source) return;

        var copy = source with { Id = Guid.NewGuid(), Name = UniqueName(source.Name) };
        var password = await GetConnectionPasswordAsync(id);
        var sshSecret = await GetSshSecretAsync(source);
        await AddOrUpdateConnectionAsync(copy, password, sshSecret);
    }

    /// <summary>Clipboard text for the given connections, or null when none of them exist. Passwords and
    /// ids are excluded by the format itself — see <see cref="ConnectionClipboard"/>.</summary>
    public string? CopyToClipboardText(params Guid[] ids)
    {
        if (_ctx.Project is null) return null;
        var picked = _ctx.Project.Manifest.Connections.Where(c => ids.Contains(c.Id)).ToList();
        return picked.Count == 0 ? null : ConnectionClipboard.Write(picked);
    }

    // ---- export / move to project ------------------------------------------------------------------

    /// <summary>What one export covers — a connection, a folder's subtree, or (neither) every connection —
    /// or null when no project is open. See <see cref="ConnectionExportFile.Select"/>.</summary>
    public ConnectionExportFile.Selection? ExportSelection(string? folder = null, Guid? connectionId = null)
        => _ctx.Project is { } project ? ConnectionExportFile.Select(project.Manifest, folder, connectionId) : null;

    /// <summary>Write an export file and say so. A write that fails is reported, never thrown (§5.2). The
    /// file holds no password, SSH secret, id or exposure — the format cannot express one.</summary>
    public async Task<bool> ExportConnectionsAsync(string path, ConnectionExportFile.Selection selection)
    {
        if (selection.Connections.Count == 0)
        {
            _ctx.SetStatus("Nothing to export — there are no connections there.");
            return false;
        }
        try
        {
            await System.IO.File.WriteAllTextAsync(path, ConnectionExportFile.Write(selection, DateTimeOffset.Now));
        }
        catch (Exception ex)
        {
            _ctx.SetStatus($"Could not write {System.IO.Path.GetFileName(path)}: {SafeErrorText.Of(ex)}");
            return false;
        }
        var count = selection.Connections.Count == 1
            ? $"'{selection.Connections[0].Name}'"
            : $"{selection.Connections.Count} connections";
        _ctx.SetStatus($"Exported {count} to {System.IO.Path.GetFileName(path)} — without passwords.");
        return true;
    }

    /// <summary>Move a connection into another project on this machine, secrets and all — see
    /// <see cref="ConnectionProjectMove"/> for what is kept, what is rolled back and why.</summary>
    public async Task<bool> MoveConnectionToProjectAsync(Guid id, string projectDirectory)
    {
        var outcome = await new ConnectionProjectMove(_ctx).MoveAsync(id, projectDirectory);
        if (outcome.Moved)
        {
            foreach (var tab in outcome.DetachedTabs) ApplyConnectionDisplay(tab);
            RefreshConnections();
            OnPropertyChanged(nameof(SelectedTabConnection));
            OnPropertyChanged(nameof(StatusTip));
        }
        _ctx.SetStatus(outcome.Status);
        return outcome.Moved;
    }

    /// <summary>
    /// Add every connection in a clipboard payload, each with a fresh id, a name that does not collide with
    /// one already in the project, and no password. Returns how many landed; zero means the clipboard did
    /// not hold one of our payloads, and the caller should say nothing rather than report a failed paste.
    /// </summary>
    /// <param name="intoFolder">Files the pasted connections here, overriding whatever folder they carry —
    /// pasting onto a folder row means "into this one".</param>
    public async Task<int> PasteFromClipboardTextAsync(string? text, string? intoFolder = null, bool overrideFolder = false)
    {
        if (_ctx.Project is null) return 0;
        if (!ConnectionClipboard.TryRead(text, out var pasted)) return 0;

        foreach (var c in pasted)
        {
            var placed = c with
            {
                Name = UniqueName(c.Name, alwaysSuffix: false),
                Folder = overrideFolder ? FolderPath.Normalize(intoFolder) : c.Folder,
            };
            // Through the normal add path so the manifest write, the folder inference and the tree rebuild
            // are the same ones every other route uses. Null password: the payload never carried one.
            await AddOrUpdateConnectionAsync(placed, password: null);
        }

        _ctx.SetStatus(pasted.Count == 1
            ? $"Pasted connection '{_ctx.Project.Manifest.Connections[^1].Name}' — set its password to connect."
            : $"Pasted {pasted.Count} connections — set their passwords to connect.");
        return pasted.Count;
    }

    /// <summary>
    /// A name no existing connection already uses. A duplicate always gets a suffix (two rows reading
    /// <c>prod</c> would be worse than useless); a paste keeps its name when nothing clashes, because
    /// pasting into a project that has never seen it should not rename it.
    /// </summary>
    private string UniqueName(string baseName, bool alwaysSuffix = true)
        => ConnectionNames.Unique(
            _ctx.Project?.Manifest.Connections.Select(c => c.Name) ?? [], baseName, alwaysSuffix);

    // ---- folders (#80) -------------------------------------------------------------------------
    //
    // Membership lives on ConnectionInfo.Folder; ProjectManifest.ConnectionFolders is the declared set, and
    // exists so an empty folder survives a save. Every operation here keeps the two consistent and then
    // persists — a folder the user can see but that vanishes on restart is worse than no folders.

    // The two live marks a drag leaves on the tree: which row is in flight, and which folder it would land
    // in. Held here rather than in the control so both survive the tree being rebuilt mid-drag, and so the
    // "only one at a time" invariant is enforced in one place.
    private ConnectionFolderNodeViewModel? _dropFolder;
    private SchemaNodeViewModel? _draggingNode;

    /// <summary>Highlight the folder a drop would land in (null clears it).</summary>
    public void MarkDropTarget(ConnectionFolderNodeViewModel? folder)
    {
        if (ReferenceEquals(_dropFolder, folder)) return;
        if (_dropFolder is not null) _dropFolder.IsDropTarget = false;
        _dropFolder = folder;
        if (folder is not null) folder.IsDropTarget = true;
    }

    public void ClearDropTarget() => MarkDropTarget(null);

    /// <summary>Dim the row currently being dragged (null clears it).</summary>
    public void MarkDragging(SchemaNodeViewModel? node)
    {
        if (ReferenceEquals(_draggingNode, node)) return;
        if (_draggingNode is not null) _draggingNode.IsDragging = false;
        _draggingNode = node;
        if (node is not null) node.IsDragging = true;
    }

    /// <summary>Create a folder, optionally nested under <paramref name="parentPath"/>. A duplicate name is
    /// a no-op rather than an error: the folder the user asked for exists either way.</summary>
    public async Task CreateFolderAsync(string name, string? parentPath = null)
    {
        if (_ctx.Project is null) return;
        var safe = FolderPath.SanitizeSegment(name);
        if (safe.Length == 0) return;
        if (FolderPath.Combine(parentPath, safe) is not { } path) return;

        var declared = _ctx.Project.Manifest.ConnectionFolders;
        if (!declared.Any(f => string.Equals(FolderPath.Normalize(f), path, StringComparison.OrdinalIgnoreCase)))
            declared.Add(path);

        await SaveProjectAsync($"Created folder '{safe}'.");
        RefreshConnections();
    }

    /// <summary>Rename a folder in place, carrying its whole subtree with it — every descendant folder and
    /// every connection filed under it is re-rooted (<see cref="FolderPath.Rebase"/>). Renaming the row
    /// without moving what is under it would silently orphan the lot.</summary>
    public async Task RenameFolderAsync(string path, string newName)
    {
        if (_ctx.Project is null) return;
        var safe = FolderPath.SanitizeSegment(newName);
        if (safe.Length == 0) return;
        var from = FolderPath.Normalize(path);
        if (from is null) return;
        var to = FolderPath.Combine(FolderPath.Parent(from), safe);
        if (to is null || string.Equals(from, to, StringComparison.Ordinal)) return;

        Rebase(from, to);
        MoveCollapsedMarkers(from, to);
        await SaveProjectAsync($"Renamed folder to '{safe}'.");
        RefreshConnections();
    }

    /// <summary>Move a folder (with its subtree) under another, or to the root when
    /// <paramref name="newParent"/> is null. Refuses to move a folder into itself or one of its own
    /// descendants, which would detach the subtree from the tree entirely.</summary>
    public async Task MoveFolderAsync(string path, string? newParent)
    {
        if (_ctx.Project is null) return;
        var from = FolderPath.Normalize(path);
        if (from is null) return;
        if (FolderPath.IsWithin(newParent, from)) return;   // into itself or a descendant

        var to = FolderPath.Combine(newParent, FolderPath.Name(from)!);
        if (to is null || string.Equals(from, to, StringComparison.OrdinalIgnoreCase)) return;

        Rebase(from, to);
        MoveCollapsedMarkers(from, to);
        await SaveProjectAsync($"Moved folder '{FolderPath.Name(from)}'.");
        RefreshConnections();
    }

    /// <summary>
    /// Delete a folder. Its contents move up to the folder's own parent — <b>connections are never
    /// deleted</b>. Removing a container must not remove what was in it: the destructive action here is
    /// Delete on a connection, and it has its own confirmation.
    /// </summary>
    public async Task DeleteFolderAsync(string path)
    {
        if (_ctx.Project is null) return;
        var from = FolderPath.Normalize(path);
        if (from is null) return;

        Rebase(from, FolderPath.Parent(from), dropSelf: true);
        CollapsedFolders.RemoveWhere(p => FolderPath.IsWithin(p, from));
        await SaveProjectAsync($"Deleted folder '{FolderPath.Name(from)}'.");
        RefreshConnections();
    }

    /// <summary>File a connection into a folder, or to the root when <paramref name="folderPath"/> is null.
    /// Cosmetic by design: <see cref="SameNetwork"/> ignores the folder, so a move keeps the node, its
    /// expansion and its loaded databases, and never touches the live session.</summary>
    public async Task MoveConnectionToFolderAsync(Guid id, string? folderPath)
    {
        if (_ctx.Project is null) return;
        var list = _ctx.Project.Manifest.Connections;
        var idx = list.FindIndex(c => c.Id == id);
        if (idx < 0) return;

        var target = FolderPath.Normalize(folderPath);
        if (string.Equals(FolderPath.Normalize(list[idx].Folder), target, StringComparison.OrdinalIgnoreCase))
            return;

        var moved = list[idx] = list[idx] with { Folder = target };
        await SaveProjectAsync(target is null
            ? $"Moved '{moved.Name}' out of its folder."
            : $"Moved '{moved.Name}' to {target}.");
        RefreshConnections();
    }

    /// <summary>Re-root every declared folder and every connection under <paramref name="from"/>.
    /// <paramref name="dropSelf"/> deletes the folder itself while keeping its contents, which is what
    /// makes <see cref="DeleteFolderAsync"/> non-destructive.</summary>
    private void Rebase(string from, string? to, bool dropSelf = false)
    {
        if (_ctx.Project is null) return;
        var manifest = _ctx.Project.Manifest;

        var declared = manifest.ConnectionFolders;
        var rebased = declared
            .Select(f => FolderPath.Normalize(f))
            .Where(f => f is not null)
            .Select(f => dropSelf && string.Equals(f, from, StringComparison.OrdinalIgnoreCase)
                ? null
                : FolderPath.Rebase(f, from, to))
            .Where(f => f is not null)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        declared.Clear();
        declared.AddRange(rebased!);

        for (var i = 0; i < manifest.Connections.Count; i++)
        {
            var c = manifest.Connections[i];
            if (!FolderPath.IsWithin(c.Folder, from)) continue;
            manifest.Connections[i] = c with { Folder = FolderPath.Rebase(c.Folder, from, to) };
        }
    }

    private void MoveCollapsedMarkers(string from, string? to)
    {
        var moved = CollapsedFolders.Where(p => FolderPath.IsWithin(p, from)).ToList();
        foreach (var p in moved)
        {
            CollapsedFolders.Remove(p);
            if (FolderPath.Rebase(p, from, to) is { } rebased) CollapsedFolders.Add(rebased);
        }
    }

    /// <summary>Persist the manifest and report. Store failures are surfaced, never thrown: a folder move
    /// that couldn't be written must say so rather than look like it worked (§5.2).</summary>
    private async Task SaveProjectAsync(string okStatus)
    {
        if (_ctx.Project is null) return;
        try
        {
            await _ctx.ProjectStore.SaveAsync(_ctx.Project, CancellationToken.None);
            _ctx.SetStatus(okStatus);
        }
        catch (Exception ex)
        {
            _ctx.SetStatus($"Could not save the project: {SafeErrorText.Of(ex)}");
        }
    }

    public async Task DeleteConnectionAsync(Guid id)
    {
        if (_ctx.Project is null) return;
        var removed = _ctx.Project.Manifest.Connections.FirstOrDefault(c => c.Id == id);
        _ctx.Project.Manifest.Connections.RemoveAll(c => c.Id == id);

        // The record of a verified login goes with the connection (ids are never reused, but nothing should
        // outlive what it describes).
        _ctx.Credentials.PasswordChanged(id);
        try
        {
            if (_ctx.Secrets is not null) await _ctx.Secrets.DeleteAsync(id, CancellationToken.None);
            if (removed?.SshTunnel is not null)
            {
                await _ctx.Credentials.Ssh.ForgetAsync(id);
            }
            await _ctx.ProjectStore.SaveAsync(_ctx.Project, CancellationToken.None);
        }
        catch (Exception ex) { _ctx.SetStatus($"Deleted connection but store failed: {ex.Message}"); }

        _ctx.Sessions.InvalidateSchema(id);   // the connection is gone; don't keep its catalog around
        // Deleting the connection subsumes the question, so this rolls back rather than asking — but it
        // still says so, because uncommitted work being discarded is never a detail (#131).
        await TransactionGuard.RollbackForConnectionAsync(_ctx.Transactions, id);
        await _ctx.Sessions.EvictConnectionAsync(id);   // every database on it, not just one
        foreach (var t in Tabs) if (t.ConnectionId == id) { t.ConnectionId = null; ApplyConnectionDisplay(t); }
        if (_ctx.DefaultConnectionId == id) _ctx.DefaultConnectionId = null;
        RefreshConnections();
        OnPropertyChanged(nameof(SelectedTabConnection));
        _ctx.SetStatus(removed is null ? "Connection deleted." : $"Deleted connection '{removed.Name}'.");
    }

    /// <summary>
    /// Refresh all cached metadata for a connection: drop the schema-browser's per-database readers,
    /// evict the live session so completion + editability reload its snapshot, reload the tree node,
    /// and re-warm the selected tab if it targets this connection.
    /// </summary>
    public async Task RefreshServerMetadataAsync(Guid connectionId)
    {
        // This evicts every pool on the server, which takes the transaction's connection with it. Asked
        // rather than assumed: re-reading a catalog is a convenience, and it is not worth someone's
        // uncommitted work without them saying so (#131).
        if (!await TransactionGuard.ConfirmForConnectionAsync(
                _ctx.Transactions, _dialogs, connectionId, "refresh this server's metadata"))
            return;
        await _ctx.Schema.InvalidateAsync(connectionId);
        _ctx.Sessions.InvalidateSchema(connectionId);   // this command's entire point is to re-read the catalog
        await _ctx.Sessions.EvictConnectionAsync(connectionId);   // every database's pool re-reads on next use

        if (_nodes.TryGetValue(connectionId, out var node)) await node.RefreshAsync();

        if (Selected?.ConnectionId == connectionId) CrashReporter.Observe(ConnectAsync(Selected, isExplicit: false), "connections.warm");
        _ctx.SetStatus("Schema metadata refreshed.");
    }

    /// <summary>
    /// Re-enter password… on a server row: the one way to replace a saved password that has logged in here
    /// before, since a refusal of one no longer asks (<see cref="ConnectionFailedException.VerifiedRefusal"/>).
    /// <para>
    /// Every pool on the server goes first — a live session would be served without resolving anything, and the
    /// question would then wait for whatever connects next, which may be background work that must never ask.
    /// That takes an open transaction with it, so it is asked about first, as a metadata refresh does (#131).
    /// Then the resolver starts the re-entry (<see cref="CredentialResolver.BeginReentry"/>: the record forgotten,
    /// the next resolve asks with <see cref="PasswordReentryText.ReenterReason"/>) and a <b>user-initiated</b>
    /// connect runs at once, which is what asks. <see cref="CredentialResolver.EndReentry"/> takes back a refresh
    /// that connect never consumed. The answer is saved to the keychain only once it has logged in
    /// (<see cref="CredentialResolver.SaveIfWorkedAsync"/>), which records it as verified again.
    /// </para>
    /// </summary>
    public async Task ReenterPasswordAsync(Guid connectionId)
    {
        if (_ctx.FindConnection(connectionId) is not { } info || !_ctx.Credentials.KeepsSavedPassword(info)) return;

        int? reentry = null;
        var connected = false;
        try
        {
            if (!await TransactionGuard.ConfirmForConnectionAsync(
                    _ctx.Transactions, _dialogs, connectionId, "re-enter this connection's password"))
                return;

            await _ctx.Sessions.EvictConnectionAsync(connectionId);
            reentry = _ctx.Credentials.BeginReentry(connectionId, PasswordReentryText.ReenterReason);
            await _ctx.Sessions.ConnectForUserAsync(info, CancellationToken.None);
            connected = true;
            _ctx.SetStatus($"Connected to '{info.Name}'.");
        }
        catch (ConnectionFailedException ex) when (ex.Declined)
        {
            _ctx.SetStatus("Password not changed.");
        }
        catch (ConnectionFailedException ex)
        {
            _ctx.SetStatus(ex.Message);
        }
        catch (Exception ex)
        {
            // Called from a menu click (async void): nothing here may escape to the dispatcher — the transaction
            // guard's rollback and the evict included.
            _ctx.SetStatus($"Could not re-enter the password for '{info.Name}': {SafeErrorText.Of(ex)}");
        }
        finally
        {
            if (reentry is { } generation) _ctx.Credentials.EndReentry(connectionId, generation);
            RefreshIndicators(connectionId);
        }

        // The row may still hold the refusal it showed; a collapsed one just forgets its children. On its own:
        // a tree that fails to re-read must not turn a password that was just saved into "could not re-enter".
        if (connected && _nodes.TryGetValue(connectionId, out var node))
        {
            try { await node.RefreshAsync(); }
            catch (Exception ex) { _ctx.SetStatus($"Connected to '{info.Name}', but its tree could not be re-read: {SafeErrorText.Of(ex)}"); }
        }
    }

    /// <summary>
    /// Whether two records describe the same server reached the same way. Gates both keeping a tree node and
    /// keeping a live session on save — so the transport's mode belongs in it: a connection whose encryption
    /// was raised is not still reachable "the same way", and leaving its pool alone would keep the old socket
    /// while the UI reported the new setting (#23).
    /// </summary>
    /// <remarks>
    /// Deliberately <b>not</b> widened with the safety settings (#99 / #105), which also force a pool rebuild:
    /// this predicate has three other jobs — keeping a tree node and its expansion, keeping the cached schema,
    /// and matching an incoming import to an existing connection — and none of them is about the pool. Folding
    /// the pool question in here made changing a statement timeout collapse the schema tree, throw away the
    /// completion snapshot, and re-import as a duplicate. See <see cref="SamePool"/>.
    /// </remarks>
    internal static bool SameNetwork(ConnectionInfo a, ConnectionInfo b)
        => a.ProviderId == b.ProviderId && a.Host == b.Host && a.Port == b.Port
           && a.Database == b.Database && a.User == b.User
           // Who logs in, like User: switching to the az account is a different role, so a different tree.
           && a.UserFromEntraLogin == b.UserFromEntraLogin
           && TlsPolicy.Resolve(a) == TlsPolicy.Resolve(b)
           // Another SSH route is another way to the server; pinning its host key is not.
           && SshTunnel.SameRoute(a.SshTunnel, b.SshTunnel)
           // Likewise another AWS profile, region or bastion (trimmed, a blank optional value equal to none).
           && AwsTunnel.SameRoute(a.AwsTunnel, b.AwsTunnel)
           // Which service is reached, like Host, for the options the engine says carry it
           // (ProviderTraits.NetworkOptions — DynamoDB's endpoint, which replaces the region's). Without it an
           // endpoint-only edit kept the old endpoint's schema and its live pool, so Load more / Fetch all went on
           // reading the old service. SamePool inherits it from here.
           && ProviderTraits.For(a).NetworkOptions.All(key =>
               string.Equals(OptionOf(a, key), OptionOf(b, key), StringComparison.Ordinal));

    /// <summary>One options-bag value as a factory reads it (trimmed; blank = none), for <see cref="SameNetwork"/>
    /// and <see cref="SameSignIn"/>.</summary>
    private static string? OptionOf(ConnectionInfo info, string key)
        => info.Options.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value.Trim()
            : null;

    /// <summary>
    /// Whether a live pool built from <paramref name="a"/> can go on serving <paramref name="b"/>.
    /// <para>
    /// Everything <see cref="SameNetwork"/> covers, plus the settings that reach the server in the startup
    /// packet and so are fixed when the pool is built (#99 / #105). This is what decides whether saving evicts:
    /// <c>SameConnection</c> only rebuilds on the next full connect, while <c>TryGet</c> — which Fetch all
    /// rows, Count total, grid paging and FK navigation all reach through a lease — compares nothing at all.
    /// Without it: run a query on production, add a 30 s timeout, save, then Fetch all rows on the result
    /// already on screen, and it runs unbounded off the old pool while the status bar reports the limit.
    /// </para>
    /// </summary>
    private static bool SamePool(ConnectionInfo a, ConnectionInfo b)
        => SameNetwork(a, b)
           && SessionPolicy.IsReadOnly(a) == SessionPolicy.IsReadOnly(b)
           && SessionPolicy.TimeoutSeconds(a) == SessionPolicy.TimeoutSeconds(b)
           // Also fixed at startup (#163): without it, changing the zone and paging the result on screen would
           // keep computing in the old one off the old pool.
           && SessionTimeZonePolicy.ZoneFor(a) == SessionTimeZonePolicy.ZoneFor(b)
           && SameSignIn(a, b);

    /// <summary>
    /// For an engine whose sign-in the options bag decides (<see cref="ProviderTraits.PoolOptions"/>: the
    /// search engines' Authentication and AWS region), the same credential kind and the same values for those
    /// options — fixed when the pool's factory is built, so Load more and Fetch all, which lease the live pool,
    /// would otherwise go on signing in the old way after Save. True for every engine that declares none, whose
    /// <see cref="SamePool"/> is what it was.
    /// </summary>
    private static bool SameSignIn(ConnectionInfo a, ConnectionInfo b)
    {
        var options = ProviderTraits.For(a).PoolOptions;

        return options.Count == 0
               || (a.CredentialKind == b.CredentialKind
                   && options.All(key => string.Equals(OptionOf(a, key), OptionOf(b, key), StringComparison.Ordinal)));
    }

    /// <summary>Build a throwaway connection and test it (for the dialog's Test button); nothing is persisted.
    /// For an Entra connection the token is minted through the resolver (ignoring the box); prompt / stored
    /// connections test with the value typed into the dialog.</summary>
    public async Task<bool> TestConnectionAsync(ConnectionInfo info, string? password, CancellationToken ct, string? sshSecret = null)
    {
        var secret = password;
        if (info.CredentialKind == CredentialKind.EntraToken)
        {
            var credential = await _ctx.Credentials.ResolveAsync(info, forceRefresh: true, ct);
            secret = credential.Secret;
            info = credential.ApplyTo(info);   // the az-resolved user, when the connection asks for one
        }

        return await _ctx.Sessions.TestAsync(info, secret, sshSecret, ct);
    }

    /// <summary>First-run convenience: seed a demo connection if the project has none, and target it.</summary>
    public async Task SeedDemoConnectionAsync(string host, int port, string database, string user, string password)
    {
        if (_ctx.Project is null || _ctx.Project.Manifest.Connections.Count > 0) return;
        var conn = new ConnectionInfo
        {
            Id = Guid.NewGuid(),
            Name = $"{database} (local)",
            // The constant, not the string: the demo seed is Postgres because pagila is, and an id typed
            // out by hand is an id that can drift from the provider that has to resolve it. There is
            // deliberately no SQL Server equivalent of this seed.
            ProviderId = PostgresProvider.ProviderId,
            Host = host,
            Port = port,
            Database = database,
            User = user,
            Environment = "local",
            EnvironmentColor = "#7AA89F",
        };
        await AddOrUpdateConnectionAsync(conn, password);
        _ctx.DefaultConnectionId = conn.Id;
        foreach (var t in Tabs) if (t.ConnectionId is null) SetTabConnection(t, conn.Id);
        _ctx.SetStatus($"Added demo connection '{conn.Name}'. Press F5 to run.");
    }

    /// <summary>
    /// Add the demo connection and make it the default (#64).
    /// <para>
    /// Through the ordinary add path with <c>password: null</c>, which skips the secret store entirely — so
    /// no keychain call is made for a session that has no secret to keep (§1.1). The manifest write it does
    /// perform lands in the demo's own temp project, never the user's.
    /// </para>
    /// </summary>
    public async Task AddDemoConnectionAsync()
    {
        if (_ctx.Project is null || _ctx.Project.Manifest.Connections.Count > 0) return;

        await AddOrUpdateConnectionAsync(Bearing.Demo.DemoMode.Connection, password: null);
        _ctx.DefaultConnectionId = Bearing.Demo.DemoMode.ConnectionId;
        foreach (var tab in Tabs)
            if (tab.ConnectionId is null) SetTabConnection(tab, Bearing.Demo.DemoMode.ConnectionId);
    }


    /// <summary>Establish the connection on an explicit trigger — the toolbar chain toggle
    /// (<paramref name="isExplicit"/> = true) or a metadata refresh (<paramref name="isExplicit"/> = false).
    /// There is no longer any connect-on-tab-switch; a query connects lazily through the execution path,
    /// and the <see cref="OnSessionLiveChanged"/> handler keeps the indicator in sync for those. Drives
    /// <see cref="State"/>: Connecting while the attempt runs, then Connected on success (+ schema warm +
    /// status) or Disconnected on failure. Also warms completion metadata. The attempt is cancellable and
    /// epoch-guarded, so a cancelled or superseded attempt is ignored and can never flip the dot to
    /// Connected. Only an explicit connect reports a failure status. Awaited through
    /// <see cref="CrashReporter.Observe(Task, string)"/> at its call sites (fire-and-forget), so a preamble
    /// fault is logged instead of escaping unobserved.</summary>
    private async Task ConnectAsync(EditorTabViewModel? tab, bool isExplicit)
    {
        if (tab is null) return;
        var info = _ctx.EffectiveConnection(tab);
        if (info is null) { SyncStateFromLink(tab); return; }

        var cts = new CancellationTokenSource();
        var prior = Interlocked.Exchange(ref _connectCts, cts);
        prior?.Cancel();
        prior?.Dispose();
        var epoch = ++_connectEpoch;
        State = ConnectionState.Connecting;

        try
        {
            // The Connect button may ask for a refused password and retry once (AuthRetry); a warm-up never
            // does — background work must not raise a prompt on a failure.
            var session = isExplicit
                ? await _ctx.Sessions.ConnectForUserAsync(info, cts.Token)
                : await _ctx.Sessions.GetOrConnectAsync(info, cts.Token);
            if (cts.IsCancellationRequested)
            {
                // Cancelled during the open, but the attempt still produced a live session (cancel raced
                // the connect completing) — tear down the one this attempt opened, so "Cancel" leaves nothing
                // pooled from it while any other database already connected on this server stays up.
                await _ctx.Sessions.EvictAsync(SessionKey.For(info));
                return;
            }
            if (!IsCurrentAttempt(epoch, tab)) return; // superseded by a newer attempt which now owns state
            State = ConnectionState.Connected;
            var snapshot = await _ctx.Sessions.EnsureSchemaAsync(session, cts.Token);
            if (cts.IsCancellationRequested || !IsCurrentAttempt(epoch, tab)) return;
            _ctx.SetStatus(snapshot is null
                ? $"Connected to {info.Name}."
                : $"Connected to {info.Name} · {snapshot.Tables.Count} tables.");
        }
        catch (OperationCanceledException) { /* cancelled — the cancel path already set Disconnected */ }
        catch (ConnectionFailedException failure)
        {
            // A cancelled attempt surfaces here too (the session manager wraps the cancellation), so bail
            // on cancellation to leave the deliberate Disconnected state and avoid a spurious failure status.
            if (cts.IsCancellationRequested || !IsCurrentAttempt(epoch, tab)) return;
            SyncStateFromLink(tab);   // Failed — or Disconnected when the prompt was dismissed
            RefreshTabConnectionState();
            // Two refused logins whose status must say more than "could not connect", because nothing asked for a
            // password: a saved password that has worked here (the server's sentence and the way to replace it —
            // read from the exception's type, never its words), and a refusal no password can fix (LoginBlocked:
            // the server's sentence is the only thing that says what to do).
            if (isExplicit)
                _ctx.SetStatus(PasswordReentryText.IsVerifiedRefusal(failure)
                    ? PasswordReentryText.Append(failure.Message, verifiedRefusal: true)
                    : IsLoginBlocked(info, failure)
                        ? failure.Message
                        : $"Could not connect to {info.Name}.");
        }
        catch
        {
            // Unexpected preamble fault: fail closed to Disconnected, never disrupt the UI.
            if (!cts.IsCancellationRequested && IsCurrentAttempt(epoch, tab)) State = ConnectionState.Disconnected;
        }
    }

    /// <summary>Whether the engine reads <paramref name="failure"/> as a refusal no password can fix. An engine
    /// this build doesn't have, or a classifier that throws, is "no" — the plain status is shown.</summary>
    private bool IsLoginBlocked(ConnectionInfo info, Exception failure)
    {
        try
        {
            return WorkspaceContext.ProviderFor(_ctx.Providers, info.ProviderId)?.ClassifyException(failure)
                   == DbErrorKind.LoginBlocked;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>A connect attempt's result may be applied only while it is still the latest attempt and the
    /// tab it targeted is still selected — otherwise a stale attempt could clobber a newer state.</summary>
    private bool IsCurrentAttempt(int epoch, EditorTabViewModel tab)
        => epoch == _connectEpoch && ReferenceEquals(Selected, tab);
}
