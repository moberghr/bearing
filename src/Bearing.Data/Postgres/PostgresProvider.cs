using Bearing.Core.Data;
using Npgsql;

namespace Bearing.Data.Postgres;

/// <summary>The PostgreSQL engine provider, and the registry's first entry — the engine every existing
/// project file names. No longer the only one: <c>SqlServerProvider</c> is the second.</summary>
public sealed class PostgresProvider : IDbProvider
{
    public const string ProviderId = "postgres";

    public string Id => ProviderId;
    public string DisplayName => "PostgreSQL";

    public IReadOnlyList<ConnectionField> ConnectionFields { get; } = new[]
    {
        new ConnectionField("Host", "Host", ConnectionFieldKind.Text, Required: true, Default: "localhost"),
        new ConnectionField("Port", "Port", ConnectionFieldKind.Number, Required: true, Default: "5432"),
        new ConnectionField("Database", "Database", ConnectionFieldKind.Text, Required: true),
        new ConnectionField("User", "User", ConnectionFieldKind.Text, Required: true),
        new ConnectionField("Password", "Password", ConnectionFieldKind.Password, Required: false),
        // No sslmode field: transport security is ConnectionInfo.Tls now (#23), and a generic bag-backed
        // control for it would be a control that does nothing — Build reserves the key.
    };

    /// <summary>No integrated auth: Npgsql authenticates with a password (or a token used as one), and
    /// SSPI/GSS single sign-on is not a path this app offers. The dialog therefore never shows it here.</summary>
    /// <summary>True: the sessions carry <c>default_transaction_read_only=on</c> in their startup packet,
    /// so the server is the one that refuses (#99).</summary>
    public bool EnforcesReadOnlyOnServer => true;

    /// <inheritdoc />
    public bool SupportsSessionTimeZone => true;

    public bool SupportsIntegratedAuth => false;

    /// <summary>True: Npgsql takes the Entra access token as the password, which is exactly how Azure
    /// Database for PostgreSQL expects it. This is the path EntraTokenProvider was built for.</summary>
    public bool SupportsEntraToken => true;

    /// <inheritdoc />
    public bool SupportsPasswordCredentials => true;

    /// <inheritdoc />
    public bool SupportsAwsProfile => false;

    /// <inheritdoc />
    public bool SupportsManualCommit => true;

    /// <inheritdoc />
    public bool SupportsTlsModes => true;

    public DbErrorKind Classify(QueryError error) => Refine(FromSqlState(error.SqlState), error.Message);

    public DbErrorKind ClassifyException(Exception exception)
    {
        // The typed SQLSTATE first, anywhere in the chain. The connect recipe wraps a refused login in a
        // ConnectionFailedException whose message quotes the server's sentence, so a message scan on the
        // outer exception would run before the PostgresException inside it is ever read — and "Peer
        // authentication failed" (28000, refused whatever password is sent) would read as a wrong password.
        for (Exception? e = exception; e is not null; e = e.InnerException)
        {
            if (e is PostgresException pg)
            {
                var kind = Refine(FromSqlState(pg.SqlState), pg.MessageText);
                if (kind != DbErrorKind.Unknown) return kind;
            }
        }

        for (Exception? e = exception; e is not null; e = e.InnerException)
        {
            // A connect-time failure doesn't always arrive typed — Npgsql wraps socket, TLS and SASL
            // failures, and a pooled open can surface them through an AggregateException — so the message
            // chain is scanned for the authentication SQLSTATEs and text as well. This is the heuristic the
            // App layer carried before classification became the provider's job; it is kept because
            // dropping it would lose the "offer to re-enter the password" path on exactly those failures.
            // A connect with no password to a server that wants one never reaches the server's 28P01: Npgsql
            // refuses it on the client with a plain NpgsqlException — no SQLSTATE and no subtype, so the message
            // is all there is. Measured on Npgsql 10.0.3 against PostgreSQL with SCRAM-SHA-256: "No password has
            // been provided but the backend requires one (in SASL/SCRAM-SHA-256)"; the parenthesis names the
            // method, so only the stable prefix is matched. It is the commonest refused login of all — a
            // connection imported on a new machine with nothing in the keychain — and without this it read as
            // Unknown and the "ask for the password" retry never ran (pinned by LoginClassificationLiveTests).
            if (e is NpgsqlException and not PostgresException
                && e.Message.StartsWith("No password has been provided", StringComparison.Ordinal))
                return DbErrorKind.Authentication;

            // The wrong password first: 28P01 or "password authentication failed" is one a different password
            // can fix. Then 28000 (pg_hba refused the host, a NOLOGIN role, peer/ident/GSS refused the OS user):
            // that refuses whatever password is sent, so it wins over the generic "authentication failed" that
            // its own sentence ("Peer authentication failed …") also contains.
            var m = e.Message;
            if (m.Contains("28P01", StringComparison.OrdinalIgnoreCase)
                || m.Contains("password authentication failed", StringComparison.OrdinalIgnoreCase)
                || NamesAPasswordMethod(m))
                return DbErrorKind.Authentication;
            if (m.Contains("28000", StringComparison.OrdinalIgnoreCase))
                return DbErrorKind.LoginBlocked;
            if (m.Contains("authentication failed", StringComparison.OrdinalIgnoreCase))
                return DbErrorKind.Authentication;
        }
        return DbErrorKind.Unknown;
    }

    /// <summary>
    /// 28000 is not one refusal. PostgreSQL reports only the password, md5 and scram methods' failures as 28P01;
    /// a wrong password under LDAP, PAM, RADIUS or BSD auth arrives as 28000 too ("LDAP authentication failed
    /// for user …"), and a different password is exactly what fixes it. Those stay
    /// <see cref="DbErrorKind.Authentication"/>; peer, ident, GSSAPI, SSPI, cert, a pg_hba rule and a role that
    /// may not log in stay <see cref="DbErrorKind.LoginBlocked"/>. Read from the server's sentence because the
    /// SQLSTATE is the same — so a server whose <c>lc_messages</c> is not English reads as LoginBlocked, and the
    /// user re-enters the password from the connection's menu instead of being asked.
    /// </summary>
    private static DbErrorKind Refine(DbErrorKind kind, string? text)
        => kind == DbErrorKind.LoginBlocked && text is not null && NamesAPasswordMethod(text)
            ? DbErrorKind.Authentication
            : kind;

    private static readonly string[] PasswordMethods = ["LDAP", "PAM", "RADIUS", "BSD"];

    private static bool NamesAPasswordMethod(string text)
        => PasswordMethods.Any(method =>
            text.Contains($"{method} authentication failed", StringComparison.OrdinalIgnoreCase));

    /// <summary>The SQLSTATE rules the App layer used to apply by hand, unchanged in meaning.</summary>
    private static DbErrorKind FromSqlState(string? sqlState) => sqlState switch
    {
        null => DbErrorKind.Unknown,
        PostgresErrorCodes.QueryCanceled => DbErrorKind.Canceled,
        // A multi-statement batch or a non-SELECT dies on syntax_error when wrapped in a count; a
        // data-modifying CTE, which must stay top-level, on feature_not_supported.
        PostgresErrorCodes.SyntaxError or PostgresErrorCodes.FeatureNotSupported => DbErrorKind.SyntaxOrShape,
        // Class 28 (invalid authorization specification): only 28P01, invalid_password, is something a
        // different password can fix. The rest of the class — 28000 for a pg_hba rule that refuses the host
        // or a role that may not log in — refuses whatever password is sent, so it must never prompt.
        PostgresErrorCodes.InvalidPassword => DbErrorKind.Authentication,
        _ when sqlState.StartsWith("28", StringComparison.Ordinal) => DbErrorKind.LoginBlocked,
        _ => DbErrorKind.Unknown,
    };

    public IDbConnectionFactory CreateConnectionFactory(ConnectionInfo info, string? password)
        => new NpgsqlConnectionFactory(info, password);

    public IMetadataReader CreateMetadataReader(IDbConnectionFactory factory)
        => new PostgresMetadataReader((NpgsqlConnectionFactory)factory);

    public IQueryExecutor CreateQueryExecutor(IDbConnectionFactory factory)
        => new PostgresQueryExecutor((NpgsqlConnectionFactory)factory);

    public ITransactionScope CreateTransactionScope(IDbConnectionFactory factory)
        => new PostgresTransactionScope((NpgsqlConnectionFactory)factory);

    public bool SupportsServerActivity => true;

    public IServerActivity CreateServerActivity(IDbConnectionFactory factory)
        => new PostgresServerActivity((NpgsqlConnectionFactory)factory);
}
