using Bearing.Core.Data;
using Microsoft.Data.SqlClient;

namespace Bearing.Data.SqlServer;

/// <summary>The Microsoft SQL Server engine provider: connections, metadata, execution, error
/// classification, and which credential kinds this engine can authenticate with. The SQL text belongs to
/// <c>Bearing.Sql</c>'s <c>SqlServerDialect</c>, which shares this provider's <see cref="Id"/> so the App
/// layer can pair the two.</summary>
public sealed class SqlServerProvider : IDbProvider
{
    public const string ProviderId = "sqlserver";

    public string Id => ProviderId;
    public string DisplayName => "Microsoft SQL Server";

    /// <summary>
    /// The dialog's fields. <c>Encrypt</c> and <c>TrustServerCertificate</c> are here rather than assumed:
    /// SqlClient 4.0+ defaults <c>Encrypt=true</c>, which fails against a dev server holding a self-signed
    /// certificate, and the fix must be the user's explicit choice — silently disabling encryption or
    /// trusting any certificate on their behalf is exactly what §1.4 forbids. Their defaults here restate
    /// the driver's own, so leaving them alone changes nothing.
    /// </summary>
    public IReadOnlyList<ConnectionField> ConnectionFields { get; } = new[]
    {
        new ConnectionField("Host", "Host", ConnectionFieldKind.Text, Required: true, Default: "localhost"),
        new ConnectionField("Port", "Port", ConnectionFieldKind.Number, Required: true, Default: "1433"),
        new ConnectionField("Database", "Database", ConnectionFieldKind.Text, Required: true),
        new ConnectionField("User", "User", ConnectionFieldKind.Text, Required: true),
        new ConnectionField("Password", "Password", ConnectionFieldKind.Password, Required: false),
    };

    /// <summary>True: Windows / integrated authentication is what most SQL Server installations are set up
    /// for, and SqlClient supports it directly (<see cref="CredentialKind.Integrated"/> →
    /// <c>Integrated Security=true</c>, no secret resolved and no prompt).</summary>
    /// <summary>
    /// False, and not an oversight. SQL Server has no session-level "refuse writes" to ask for:
    /// <c>ApplicationIntent=ReadOnly</c> chooses a readable secondary rather than refusing anything, and a
    /// read-only <em>database</em> or a role without write privileges is the server admin's arrangement, not
    /// a connection setting. So on this engine a read-only connection is refused by Bearing before the batch
    /// runs, and the dialog says exactly that instead of claiming the server arranged it.
    /// </summary>
    public bool EnforcesReadOnlyOnServer => false;

    /// <inheritdoc />
    /// <remarks>SQL Server has no session zone; see the interface.</remarks>
    public bool SupportsSessionTimeZone => false;

    public bool SupportsIntegratedAuth => true;

    /// <summary>True. SqlClient accepts an access token only via <c>SqlConnection.AccessToken</c>, never as
    /// a password keyword — so unlike Postgres this needed a path of its own, and
    /// <see cref="SqlServerConnectionFactory.CreateConnection"/> is it: the token is held apart from the
    /// connection string and attached to every connection the factory opens (§1.1). The audience is Azure
    /// SQL's, which the App layer supplies (<c>ProviderTraits.SqlServer.EntraResource</c>) — a token minted
    /// for Azure Database for PostgreSQL is refused by Azure SQL and vice versa.</summary>
    public bool SupportsEntraToken => true;

    /// <inheritdoc />
    public bool SupportsPasswordCredentials => true;

    /// <inheritdoc />
    public bool SupportsAwsProfile => false;

    /// <summary>True: <see cref="SqlServerConnectionFactory"/> answers the login over NTLM with the account
    /// typed as <c>DOMAIN\user</c> (<see cref="NtlmSspiContextProvider"/>).</summary>
    public bool SupportsDomainPassword => true;

    /// <inheritdoc />
    public bool SupportsManualCommit => true;

    /// <inheritdoc />
    public bool SupportsTlsModes => true;

    public DbErrorKind Classify(QueryError error)
        => int.TryParse(error.SqlState, out var number) ? FromNumber(number) : DbErrorKind.Unknown;

    public DbErrorKind ClassifyException(Exception exception)
    {
        // The typed number first, anywhere in the chain. The connect recipe wraps a refused login in a
        // ConnectionFailedException whose message quotes the server's sentence — and every SQL Server login
        // refusal says "Login failed" ("…requested by the login. The login failed." for 4060), so a message
        // scan on the outer exception would read a missing database or a disabled login as a wrong password
        // before the SqlException inside it was ever looked at.
        for (Exception? e = exception; e is not null; e = e.InnerException)
        {
            if (e is SqlException sql)
            {
                var kind = FromNumber(sql.Number);
                if (kind != DbErrorKind.Unknown) return kind;
            }
        }

        for (Exception? e = exception; e is not null; e = e.InnerException)
        {
            // A connect-time failure doesn't always arrive typed: SqlClient wraps some transport and
            // negotiation failures, and a pooled open can surface them through an AggregateException. The
            // message chain is scanned for the login-failure number and text as well, for the same reason
            // the Postgres provider scans for 28P01 — without it the "offer to re-enter the password" path
            // is lost on exactly the failures that need it. The sentences of the refusals no password can fix
            // are matched first, because each of them also says "Login failed".
            var m = e.Message;
            if (LoginBlockedText.Any(t => m.Contains(t, StringComparison.OrdinalIgnoreCase)))
                return DbErrorKind.LoginBlocked;
            if (m.Contains("18456", StringComparison.Ordinal)
                || m.Contains("Login failed", StringComparison.OrdinalIgnoreCase))
                return DbErrorKind.Authentication;
        }
        return DbErrorKind.Unknown;
    }

    /// <summary>The stable parts of SQL Server's own sentences for the <see cref="DbErrorKind.LoginBlocked"/>
    /// numbers (4060, 18470, 18486, 18487, 18488), for a chain that carries only the text. 18452 is not here: it
    /// is <see cref="DbErrorKind.Authentication"/> (see <see cref="FromNumber"/>).</summary>
    private static readonly string[] LoginBlockedText =
    [
        "Cannot open database",                  // 4060
        "account is disabled",                   // 18470
        "account is locked out",                 // 18486
        "password of the account has expired",   // 18487
        "password of the account must be changed", // 18488
    ];

    /// <summary>
    /// SQL Server error numbers on the neutral scale. Numbers, not SQLSTATEs: SQL Server has none of its
    /// own, so <see cref="QueryError.SqlState"/> carries the number as text (see
    /// <c>SqlServerQueryExecutor.ErrorFrom</c>).
    /// </summary>
    private static DbErrorKind FromNumber(int number) => number switch
    {
        // "Operation cancelled by user." — how SqlClient reports a command it cancelled on our behalf,
        // which is what Run/Esc does. Mapped so a cancel is not toasted as a query failure, the same job
        // Postgres' 57014 does. The trade-off, stated: 0 is also the number a few client-side faults carry,
        // so one of those would read as a cancel. A timeout (-2) is *not* included — it is a real failure
        // and the user did not ask for it.
        0 => DbErrorKind.Canceled,

        // We weren't let in, and a different password may fix it: 18456, login failed — the one number
        // SQL Server gives a wrong password (and a missing login, which it deliberately does not tell apart).
        // 18452, "login from an untrusted domain", is here too: a domain account's NTLM handshake completes on
        // the client whatever the password, and the server refuses a wrong one with 18456 *or* 18452 (#198,
        // SqlServerConnectionFactory). Read as LoginBlocked, a mistyped domain password would never be asked
        // for again.
        18456 or 18452 => DbErrorKind.Authentication,

        // We weren't let in, and no password will change that: 4060 cannot open the requested database
        // (reported alongside a login failure, but the login itself was fine), 18470 the login is disabled, 18486 locked out, 18487 password
        // expired and 18488 must be changed — the last two need a password *change* on the server, which a
        // connect cannot make. Asking for the password here collects a correct one and is refused again.
        4060 or 18470 or 18486 or 18487 or 18488 => DbErrorKind.LoginBlocked,

        // The statement's shape was rejected. 102/105/156 are the parse errors; 1033, 8155 and 8156 are
        // what a perfectly good statement fails with once it sits inside the count wrapper (ORDER BY in a
        // derived table, an unnamed column, a duplicated column name). The executor swallows a narrower
        // set of these to hide a total — see SqlServerQueryExecutor.IsUncountableShape — but for reporting,
        // "the shape was wrong" is what all of them mean.
        102 or 105 or 156 or 1033 or 8155 or 8156 => DbErrorKind.SyntaxOrShape,

        _ => DbErrorKind.Unknown,
    };

    /// <summary>
    /// Not yet. SQL Server exposes the same facts (<c>sys.dm_exec_sessions</c> joined to
    /// <c>sys.dm_exec_requests</c>, and <c>KILL</c> for terminate — it has no cancel-without-kill), so this
    /// is unimplemented rather than inapplicable. False until the read exists and has been checked against a
    /// real server, because the alternative is a panel stating there are no sessions on a server nobody
    /// asked about.
    /// </summary>
    public bool SupportsServerActivity => false;

    /// <summary>
    /// Never consulted while <see cref="SupportsServerActivity"/> is false — the panel asks the flag first.
    /// It exists because the interface requires it, and it refuses rather than answers: a null object that
    /// returned an empty list would be the claim the flag exists to avoid making.
    /// </summary>
    public IServerActivity CreateServerActivity(IDbConnectionFactory factory) => UnsupportedServerActivity.Instance;

    public IDbConnectionFactory CreateConnectionFactory(ConnectionInfo info, string? password)
        => new SqlServerConnectionFactory(info, password);

    public IMetadataReader CreateMetadataReader(IDbConnectionFactory factory)
        => new SqlServerMetadataReader((SqlServerConnectionFactory)factory);

    public IQueryExecutor CreateQueryExecutor(IDbConnectionFactory factory)
        => new SqlServerQueryExecutor((SqlServerConnectionFactory)factory);

    public ITransactionScope CreateTransactionScope(IDbConnectionFactory factory)
        => new SqlServerTransactionScope((SqlServerConnectionFactory)factory);
}
