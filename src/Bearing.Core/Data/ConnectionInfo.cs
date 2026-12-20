namespace Bearing.Core.Data;

/// <summary>
/// Non-secret connection settings, as persisted in a project file. The password is NEVER here —
/// it is fetched from <c>ISecretStore</c> keyed by <see cref="Id"/>.
/// </summary>
public sealed record ConnectionInfo
{
    /// <summary>Stable identity; also the secret-store lookup key. Travels with the project.</summary>
    public required Guid Id { get; init; }

    public required string Name { get; init; }

    /// <summary>Provider id, e.g. "postgres".</summary>
    public required string ProviderId { get; init; }

    public string Host { get; init; } = "localhost";
    public int Port { get; init; } = 5432;
    public string Database { get; init; } = "";
    public string User { get; init; } = "";

    /// <summary>How the secret (password / token) is obtained at connect time. Default
    /// <see cref="CredentialKind.StoredPassword"/> — a missing value in an older project file
    /// deserializes to the classic stored-password behaviour.</summary>
    public CredentialKind CredentialKind { get; init; } = CredentialKind.StoredPassword;

    /// <summary>
    /// With <see cref="CredentialKind.EntraToken"/>: log in as whoever <c>az</c> is signed in as, asked at
    /// connect time, rather than as <see cref="User"/>. <see cref="User"/> is saved empty while this is set,
    /// so a project shared by a team connects as each member — the token is theirs already, and the role
    /// name has to match it.
    /// <para>
    /// Ignored for every other credential kind, and on an engine whose Entra login takes its identity from
    /// the token alone (SQL Server — see <c>ProviderTraits.EntraTakesUser</c>).
    /// </para>
    /// </summary>
    public bool UserFromEntraLogin { get; init; }

    /// <summary>
    /// Where this connection is filed in the connections panel: a "/"-separated folder path
    /// ("Aur/Production"), or null for the panel's root. Purely organisational — it never reaches a
    /// connection string, and it is deliberately orthogonal to <see cref="Environment"/>: a folder is where
    /// you filed it, an environment is how dangerous it is.
    /// </summary>
    public string? Folder { get; init; }

    /// <summary>Free-form environment label (e.g. "local", "staging", "production"); null = untagged.</summary>
    public string? Environment { get; init; }

    /// <summary>Hex color for the environment badge (e.g. "#E53935"); null = neutral.</summary>
    public string? EnvironmentColor { get; init; }

    /// <summary>
    /// When true, running a statement that writes data (INSERT/UPDATE/DELETE/MERGE) or alters schema
    /// (DROP/TRUNCATE/ALTER) against this connection asks for confirmation first. Auto-enabled for the
    /// "production" preset; a guard against fat-fingering a destructive query at prod.
    /// </summary>
    public bool RequireWriteConfirmation { get; init; }

    /// <summary>
    /// When true, writes on this connection are refused rather than confirmed (#99). Auto-enabled for the
    /// "production" preset. Where <see cref="RequireWriteConfirmation"/> asks, this refuses.
    /// <para>
    /// <b>Who refuses depends on the engine</b> — <see cref="IDbProvider.EnforcesReadOnlyOnServer"/>. On
    /// Postgres the sessions start with <c>default_transaction_read_only=on</c>, so the <b>server</b> refuses
    /// and catches what a lexer cannot: a function that writes, dynamic SQL in a <c>DO</c> block,
    /// <c>COPY … TO</c>. SQL Server has no session read-only to ask for, so there the refusal is Bearing's
    /// alone and a write hidden from the lexer still reaches the server. The dialog's note says which, and
    /// must keep saying it.</para>
    /// <para>
    /// <b>Not a privilege boundary.</b> <c>default_transaction_read_only</c> is a <c>USERSET</c> GUC, so a
    /// user who types <c>SET default_transaction_read_only = off</c> or <c>BEGIN READ WRITE</c> turns it off.
    /// It stops mistakes, which is what it is for; a boundary a user cannot lift is a role without write
    /// privileges, and that is the server admin's to grant. Describe it as the former and never the latter —
    /// the same line <see cref="TlsPolicy"/> draws between encrypting and verifying.
    /// </para>
    /// </summary>
    public bool ReadOnly { get; init; }

    /// <summary>
    /// Seconds Postgres will let one statement run on this connection before cancelling it, or
    /// <see cref="SessionPolicy.NoTimeout"/> (the default) for no limit (#105).
    /// <para>
    /// Not the same control as the driver's <c>CommandTimeout</c>, which 0.5.3 (#93) set to 0: that one
    /// stopped Bearing <i>waiting</i>, and a query it gave up on kept running on the server. This one stops
    /// the server <i>running</i>, so it protects the server rather than the user's patience. Applied through
    /// the startup packet, not a <c>SET</c> — see <see cref="SessionPolicy.StartupOptions"/> for why that
    /// distinction is load-bearing with a connection pool.
    /// </para>
    /// </summary>
    public int StatementTimeoutSeconds { get; init; } = SessionPolicy.NoTimeout;

    /// <summary>
    /// The zone this connection's sessions compute in (#163): null or <see cref="SessionTimeZonePolicy.Local"/>
    /// for this machine's, <see cref="SessionTimeZonePolicy.Server"/> for the server's own, or a zone id.
    /// <para>
    /// <b>Null means this machine's zone</b>, which is what pgJDBC sends and so what DBeaver shows. That
    /// changed existing connections on upgrade, deliberately: a session left on the server's default (UTC on
    /// RDS) made <c>timestamptz::timestamp</c> and friends disagree with every other client pointed at the
    /// same database. A legacy <c>Timezone</c> entry in <see cref="Options"/> still wins while this is null —
    /// see <see cref="SessionTimeZonePolicy.Setting"/>.
    /// </para>
    /// <para>
    /// Rides the startup packet on Postgres, so it holds on every pooled socket (§1.9's reason). SQL Server
    /// has no session zone to set — <c>SYSDATETIMEOFFSET()</c> is the server OS's — so there it is inert and
    /// the dialog does not offer it (<see cref="IDbProvider.SupportsSessionTimeZone"/>).
    /// </para>
    /// </summary>
    public string? SessionTimeZone { get; init; }

    /// <summary>
    /// When true, a write on this connection opens a transaction that stays open until the user commits or
    /// rolls it back, rather than committing itself (#131). A read on its own still auto-commits: it is the
    /// first <i>write</i> that opens one, because a transaction left open by nothing but browsing is the
    /// commonest way to end up holding locks on a production server.
    /// <para>
    /// <b>Client-side, and unlike the other two safety settings it reaches no server.</b>
    /// <see cref="ReadOnly"/> and <see cref="StatementTimeoutSeconds"/> ride the startup packet and are
    /// things the server is asked to enforce (§1.9); this one is a connection Bearing holds open and a
    /// <c>COMMIT</c> it declines to send. So it is not part of what defines a pool — see
    /// <c>SamePool</c> — and toggling it never rebuilds one.
    /// </para>
    /// <para>
    /// <b>It does not relax the write guard.</b> A connection with both this and
    /// <see cref="RequireWriteConfirmation"/> confirms the write <i>and</i> holds it; §1.2 is not narrowed
    /// because a write became undoable. On a connection that is also <see cref="ReadOnly"/> nothing ever
    /// opens, because nothing ever writes.
    /// </para>
    /// </summary>
    public bool ManualCommit { get; init; }

    /// <summary>
    /// What a host outside Bearing may do with this connection — default <see cref="ExternalAccess.None"/>,
    /// so nothing is exposed until someone says so. <see cref="ExternalAccessPolicy"/> is what the setting
    /// <i>means</i>; this is only where the answer is written down.
    /// <para>
    /// A typed field rather than an <see cref="Options"/> entry, for <see cref="Tls"/>'s reason: it decides
    /// who may reach the server, and a bag that travels in a shared <c>project.json</c> is the wrong place
    /// for a security setting — the same rule that stops a stray <c>Password</c> key outranking the secret
    /// store.
    /// </para>
    /// <para>
    /// <b>It does travel in the project file, and that is the right scope.</b> "This connection may be
    /// queried by tooling" is a fact about the connection, and a team that shares a project shares its
    /// connections' settings already. It deliberately does <b>not</b> travel across the clipboard — see
    /// <c>ConnectionClipboard</c>, where the asymmetry is set out: every other setting there preserves a
    /// restriction when carried, and this one would carry a permission onto a machine whose owner never
    /// granted it.
    /// </para>
    /// </summary>
    public ExternalAccess ExternalAccess { get; init; } = ExternalAccess.None;

    /// <summary>
    /// What this connection demands of the transport (#23). Default <see cref="TlsMode.Prefer"/> — the
    /// driver's own default, so a missing value in an older project file keeps the behaviour it already had.
    /// <para>
    /// A field rather than an <see cref="Options"/> entry because it is a security setting, and a bag that
    /// travels in a shared project.json is the wrong place for one: see <see cref="TlsPolicy.Resolve"/> for
    /// the precedence that keeps older projects working without leaving two sources of truth.
    /// </para>
    /// </summary>
    public TlsMode Tls { get; init; } = TlsPolicy.Default;

    /// <summary>
    /// When true (the default), a statement that would read a whole table — one the engine cannot narrow by
    /// key — asks for confirmation before it runs, because on a metered engine that read is the cost.
    /// <para>
    /// <b>Client-side, like <see cref="ManualCommit"/>:</b> it is a question Bearing asks and an answer it
    /// waits for, never something sent to a server, so it is not part of what defines a pool — see
    /// <c>SamePool</c> / <c>SameConnection</c> — and toggling it never rebuilds one. A typed field rather than
    /// an <see cref="Options"/> entry because it is a safety setting (the <see cref="Tls"/> /
    /// <see cref="ExternalAccess"/> rule), and a missing value in an older project file keeps the safe
    /// default.
    /// </para>
    /// <para>
    /// Inert on an engine that never asks the scan question (<c>ISqlDialect.ScanTargets</c> returns null) —
    /// every engine today but DynamoDB.
    /// </para>
    /// </summary>
    public bool ConfirmFullScans { get; init; } = true;

    /// <summary>
    /// Connect through an SSH server, or null (the default) to connect directly. <see cref="Host"/> and
    /// <see cref="Port"/> are then the database server as the SSH server sees it — often <c>localhost</c>.
    /// Part of what defines a pool (<c>SameConnection</c>) and a network target (<c>SameNetwork</c>), except
    /// for the pinned host key — see <see cref="SshTunnel.SameRoute"/>.
    /// </summary>
    public SshTunnel? SshTunnel { get; init; }

    /// <summary>
    /// Connect through an AWS bastion with Session Manager, or null (the default) for none.
    /// <see cref="Host"/> and <see cref="Port"/> are then the database server as the bastion sees it. Part of
    /// what defines a pool (<c>SameConnection</c>) and a network target (<c>SameNetwork</c>) — see
    /// <see cref="AwsTunnel.SameRoute"/>. Never set together with <see cref="SshTunnel"/>: a connection naming
    /// both is refused at connect, not routed through one of them.
    /// </summary>
    public AwsTunnel? AwsTunnel { get; init; }

    /// <summary>Provider-specific extra options (e.g. search_path). <c>sslmode</c> used to live here and is
    /// still read from here for older projects — see <see cref="Tls"/>.</summary>
    public IReadOnlyDictionary<string, string> Options { get; init; }
        = new Dictionary<string, string>();
}

/// <summary>Describes one field in a provider's connection dialog (drives the UI generically).</summary>
/// <param name="Choices">
/// The values a <see cref="ConnectionFieldKind.Choice"/> field offers, in display order; null or empty for
/// every other kind — and for a Choice field with nothing to offer, which the dialog then renders as a text
/// box rather than as an empty dropdown.
/// <para>
/// Added last and optional so every existing positional <c>new ConnectionField(…)</c> still compiles: this
/// record is constructed by each provider, and a required parameter in the middle would be a breaking change
/// to a <c>Core</c> contract for the sake of a field kind nothing declared at the time.
/// </para>
/// <para>
/// <b>Elasticsearch's <c>Authentication</c> ("User and password" / "API key") is the one shipped Choice
/// field.</b> The earlier engines' would-be dropdowns became typed fields — <c>sslmode</c> and SQL Server's
/// <c>Encrypt</c>/<c>TrustServerCertificate</c> are all <see cref="ConnectionInfo.Tls"/> now (#23). The list
/// exists because the kind already existed and rendered as a text box, which is a worse answer than either a
/// dropdown or no kind at all: a Choice field whose candidates the dialog could not show let the user type
/// a value the provider never offered.
/// </para>
/// </param>
/// <param name="Suggestions">
/// Values a <see cref="ConnectionFieldKind.Text"/> field offers while still taking any other typed value — an
/// editable dropdown, not a <see cref="ConnectionFieldKind.Choice"/>. A function rather than a list because a
/// source may be the user's own files (DynamoDB's AWS profiles), read when the editor is shown rather than when
/// the provider is built. It must not throw: a source with nothing to offer returns an empty list, and the
/// editor then shows a plain text box. Null for every field that suggests nothing.
/// </param>
/// <param name="Hint">One line of guidance shown directly under the field, or null.</param>
public sealed record ConnectionField(
    string Key,
    string Label,
    ConnectionFieldKind Kind,
    bool Required,
    string? Default = null,
    IReadOnlyList<string>? Choices = null,
    Func<IReadOnlyList<ConnectionSuggestion>>? Suggestions = null,
    string? Hint = null);

/// <summary>One value a field suggests (<see cref="ConnectionField.Suggestions"/>).</summary>
/// <param name="Value">What the box takes and the connection saves.</param>
/// <param name="Description">Shown beside the value in the list, never saved — a region's name beside its
/// code.</param>
/// <param name="Fills">Values this one supplies for other fields, by field key — an AWS profile's region for
/// the Region field. The editor writes one only into an empty field, or into one still holding what an earlier
/// suggestion wrote there; never over a value the user typed.</param>
public sealed record ConnectionSuggestion(
    string Value,
    string? Description = null,
    IReadOnlyDictionary<string, string>? Fills = null);

public enum ConnectionFieldKind
{
    Text,
    Number,
    Password,
    Boolean,

    /// <summary>One of a fixed set of values — see <see cref="ConnectionField.Choices"/>, which supplies
    /// them. Without candidates the dialog falls back to a text box, so a provider adding this kind must
    /// add the list with it.</summary>
    Choice,
}
