using System;
using Bearing.Core.Data;
using Bearing.Data.DynamoDb;
using Bearing.Data.Postgres;
using Bearing.Data.Search;
using Bearing.Data.SqlServer;
using Npgsql;
using Xunit;

namespace Bearing.Data.Tests;

/// <summary>
/// Error classification, which is the providers' job now. This is where
/// <c>Bearing.App.Tests.ExecutionAuthFailureTests</c> moved to: it covered
/// <c>ExecutionViewModel.IsAuthFailure</c>, an App-layer static that read Postgres SQLSTATEs as strings and
/// so quietly mislabelled every other engine's codes — SQL Server has no SQLSTATEs at all. The cases it
/// asserted are all still asserted below, against <see cref="PostgresProvider"/>, plus the SQL Server side.
/// <para>
/// Pure: no server, no connection. Both providers classify from a code and a message, so all of it runs on a
/// box with neither engine installed.
/// </para>
/// <para>
/// The typed-exception-first ordering (a wrapper whose message says "Login failed" around a driver exception
/// that says otherwise) is pinned here with real <c>PostgresException</c>s. <c>SqlException</c> and
/// MySqlConnector 2.6's <c>MySqlException</c> have no public constructor: for those two engines the guard is <c>LoginClassificationLiveTests</c>, which wraps each real refusal the way the
/// connect recipe does and requires the same verdict.
/// </para>
/// </summary>
public class ProviderClassificationTests
{
    private static QueryError Error(string? sqlState, string message = "boom")
        => new(message, sqlState, null);

    // ---- PostgreSQL: the cases the old App-layer test covered, verdict for verdict ---------------

    [Theory]
    [InlineData("28P01", DbErrorKind.Authentication)]   // invalid_password
    // The rest of class 28 refuses whatever password is sent (pg_hba, a NOLOGIN role): never a prompt.
    [InlineData("28000", DbErrorKind.LoginBlocked)]     // invalid_authorization_specification
    [InlineData("28xyz", DbErrorKind.LoginBlocked)]     // any other 28-class
    [InlineData("42601", DbErrorKind.SyntaxOrShape)]    // syntax_error
    [InlineData("0A000", DbErrorKind.SyntaxOrShape)]    // feature_not_supported
    [InlineData("57014", DbErrorKind.Canceled)]         // query_canceled
    [InlineData("", DbErrorKind.Unknown)]
    [InlineData(null, DbErrorKind.Unknown)]
    public void Postgres_classifies_by_sqlstate(string? sqlState, DbErrorKind expected)
        => Assert.Equal(expected, new PostgresProvider().Classify(Error(sqlState)));

    [Fact]
    public void Postgres_finds_an_auth_failure_in_an_untyped_exception_chain()
    {
        // The connect path has an exception, not a QueryError, and Npgsql wraps socket / TLS / SASL
        // failures — so the message chain is scanned. This is the heuristic ExecutionViewModel used to
        // carry as LooksLikeAuthFailure; losing it would lose the "offer to re-enter the password" path.
        var provider = new PostgresProvider();
        var wrapped = new InvalidOperationException(
            "Could not connect to 'prod'", new Exception("28P01: password authentication failed for user \"app\""));

        Assert.Equal(DbErrorKind.Authentication, provider.ClassifyException(wrapped));
        Assert.Equal(DbErrorKind.Unknown, provider.ClassifyException(new Exception("connection refused")));
    }

    [Fact]
    public void Postgres_reads_an_untyped_28000_as_a_blocked_login_not_a_wrong_password()
    {
        var provider = new PostgresProvider();
        var blocked = new InvalidOperationException(
            "Could not connect to 'prod'", new Exception("28000: no pg_hba.conf entry for host \"10.0.0.5\""));

        Assert.Equal(DbErrorKind.LoginBlocked, provider.ClassifyException(blocked));
        // A message naming both reads as the fixable one: the wrong password is checked first.
        Assert.Equal(DbErrorKind.Authentication, provider.ClassifyException(
            new Exception("28P01: password authentication failed (after 28000)")));
    }

    [Theory]
    [InlineData("28000: Peer authentication failed for user \"app\"")]
    [InlineData("28000: Ident authentication failed for user \"app\"")]
    [InlineData("28000: role \"app\" is not permitted to log in")]
    public void Postgres_reads_an_untyped_28000_sentence_as_blocked_even_when_it_says_authentication_failed(string message)
    {
        // The connect recipe's wrapper quotes the server's sentence, and peer/ident refusals say "authentication
        // failed" too — no password changes them, so 28000 has to win over the generic phrase.
        var provider = new PostgresProvider();
        var wrapped = new Exception($"Could not connect to 'prod' (db:5432): {message}");

        Assert.Equal(DbErrorKind.LoginBlocked, provider.ClassifyException(wrapped));
        Assert.Equal(DbErrorKind.Authentication, provider.ClassifyException(
            new Exception("Could not connect to 'prod' (db:5432): 28P01: password authentication failed for user \"app\"")));
    }

    [Theory]
    [InlineData("LDAP authentication failed for user \"app\"")]
    [InlineData("PAM authentication failed for user \"app\"")]
    [InlineData("RADIUS authentication failed for user \"app\"")]
    [InlineData("BSD authentication failed for user \"app\"")]
    public void Postgres_reads_28000_from_a_password_method_as_a_wrong_password(string text)
    {
        // PostgreSQL reports only password/md5/scram failures as 28P01; LDAP, PAM, RADIUS and BSD refuse a wrong
        // password with 28000 — and a different password is what fixes them, so they must still ask.
        var provider = new PostgresProvider();
        var typed = new PostgresException(text, "FATAL", "FATAL", "28000");

        Assert.Equal(DbErrorKind.Authentication, provider.ClassifyException(typed));
        Assert.Equal(DbErrorKind.Authentication, provider.ClassifyException(
            new Exception($"Could not connect to 'prod' (db:5432): 28000: {text}", typed)));
        Assert.Equal(DbErrorKind.Authentication, provider.ClassifyException(
            new Exception($"Could not connect to 'prod' (db:5432): 28000: {text}")));
        Assert.Equal(DbErrorKind.Authentication, provider.Classify(Error("28000", text)));
    }

    [Theory]
    [InlineData("Peer authentication failed for user \"app\"")]
    [InlineData("GSSAPI authentication failed for user \"app\"")]
    [InlineData("certificate authentication failed for user \"app\"")]
    [InlineData("role \"app\" is not permitted to log in")]
    [InlineData("no pg_hba.conf entry for host \"10.0.0.5\", user \"app\", database \"sales\"")]
    public void Postgres_keeps_28000_from_a_method_no_password_changes_blocked(string text)
    {
        var provider = new PostgresProvider();

        Assert.Equal(DbErrorKind.LoginBlocked, provider.ClassifyException(new PostgresException(text, "FATAL", "FATAL", "28000")));
        Assert.Equal(DbErrorKind.LoginBlocked, provider.Classify(Error("28000", text)));
    }

    [Fact]
    public void Postgres_reads_the_typed_sqlstate_before_the_wrappers_words()
    {
        // The real bug class: ConnectionSessionManager quotes the server's sentence in its wrapper, so the outer
        // message can say one thing while the typed exception inside says another. The typed verdict wins.
        var provider = new PostgresProvider();
        var blocked = new PostgresException("role \"app\" is not permitted to log in", "FATAL", "FATAL", "28000");
        var wrongPassword = new PostgresException("password authentication failed for user \"app\"", "FATAL", "FATAL", "28P01");

        Assert.Equal(DbErrorKind.LoginBlocked, provider.ClassifyException(
            new Exception("Could not connect to 'prod' (db:5432): password authentication failed", blocked)));
        Assert.Equal(DbErrorKind.Authentication, provider.ClassifyException(
            new Exception("Could not connect to 'prod' (db:5432): 28000: no pg_hba.conf entry", wrongPassword)));
    }

    [Theory]
    [InlineData("No password has been provided but the backend requires one (in SASL/SCRAM-SHA-256)")]
    [InlineData("No password has been provided but the backend requires one (in MD5)")]
    public void Postgres_reads_npgsqls_client_side_no_password_refusal_as_authentication(string message)
    {
        // Npgsql refuses a passwordless login itself, before the server's 28P01, with no SQLSTATE to read —
        // the case a connection imported with nothing in the keychain meets first. Text measured on Npgsql
        // 10.0.3 (LoginClassificationLiveTests pins it against the real server).
        var provider = new PostgresProvider();

        Assert.Equal(DbErrorKind.Authentication, provider.ClassifyException(new Npgsql.NpgsqlException(message)));
        Assert.Equal(DbErrorKind.Authentication, provider.ClassifyException(
            new InvalidOperationException("Could not connect to 'prod'", new Npgsql.NpgsqlException(message))));
        // Only Npgsql's own refusal: the same words from anything else are not a reason to prompt.
        Assert.Equal(DbErrorKind.Unknown, provider.ClassifyException(new Exception(message)));
    }

    // ---- SQL Server: numbers, not SQLSTATEs ------------------------------------------------------

    [Theory]
    [InlineData("18456", DbErrorKind.Authentication)]   // login failed for user
    // A wrong domain (NTLM) password can come back as 18452 as well as 18456 (#198): it must still ask.
    [InlineData("18452", DbErrorKind.Authentication)]   // login from an untrusted domain
    // Refusals no password changes: never a prompt.
    [InlineData("4060", DbErrorKind.LoginBlocked)]      // cannot open the requested database
    [InlineData("18470", DbErrorKind.LoginBlocked)]     // login disabled
    [InlineData("18486", DbErrorKind.LoginBlocked)]     // locked out
    [InlineData("18487", DbErrorKind.LoginBlocked)]     // password expired
    [InlineData("18488", DbErrorKind.LoginBlocked)]     // password must be changed
    [InlineData("0", DbErrorKind.Canceled)]             // "Operation cancelled by user."
    [InlineData("102", DbErrorKind.SyntaxOrShape)]      // incorrect syntax near
    [InlineData("1033", DbErrorKind.SyntaxOrShape)]     // ORDER BY invalid in a subquery
    [InlineData("-2", DbErrorKind.Unknown)]             // timeout: a real failure, and nobody asked for it
    [InlineData("", DbErrorKind.Unknown)]
    [InlineData(null, DbErrorKind.Unknown)]
    public void SqlServer_classifies_by_error_number(string? number, DbErrorKind expected)
        => Assert.Equal(expected, new SqlServerProvider().Classify(Error(number)));

    // ---- MySQL / MariaDB: numbers, as the executor records them ---------------------------------

    [Theory]
    [InlineData("1045", DbErrorKind.Authentication)]   // access denied (using password)
    [InlineData("1698", DbErrorKind.Authentication)]   // socket-auth refusal; MariaDB may still take a password
    [InlineData("1820", DbErrorKind.LoginBlocked)]     // password must be reset first
    [InlineData("1862", DbErrorKind.LoginBlocked)]     // password expired
    [InlineData("1317", DbErrorKind.Canceled)]         // query execution was interrupted
    [InlineData("1064", DbErrorKind.SyntaxOrShape)]    // parse error
    // Access denied to a database, on a statement of a session that is already in (`use other_db`,
    // `create database x`): a privilege, not a credential. As Authentication the run re-prompted, evicted
    // the session and re-ran the whole batch, a write before the refused statement included.
    [InlineData("1044", DbErrorKind.Unknown)]
    public void MySql_classifies_a_statement_by_error_number(string number, DbErrorKind expected)
        => Assert.Equal(expected, new Bearing.Data.MySql.MySqlProvider().Classify(Error(number)));

    [Fact]
    public void MySql_reads_an_untyped_access_denied_by_whether_it_names_a_database()
    {
        var provider = new Bearing.Data.MySql.MySqlProvider();

        Assert.Equal(DbErrorKind.Authentication, provider.ClassifyException(new InvalidOperationException(
            "Could not connect", new Exception("Access denied for user 'app'@'10.0.0.5' (using password: YES)"))));
        Assert.Equal(DbErrorKind.LoginBlocked, provider.ClassifyException(new InvalidOperationException(
            "Could not connect", new Exception("Access denied for user 'app'@'%' to database 'sales'"))));
    }

    [Fact]
    public void SqlServer_does_not_read_a_postgres_sqlstate_as_anything()
    {
        // The point of moving this behind the provider: "28P01" is an authentication failure to Postgres and
        // simply not a number to SQL Server. The old shared static said Authentication for both.
        Assert.Equal(DbErrorKind.Unknown, new SqlServerProvider().Classify(Error("28P01")));
        Assert.Equal(DbErrorKind.Unknown, new SqlServerProvider().Classify(Error("57014")));
    }

    [Fact]
    public void SqlServer_finds_a_login_failure_in_an_untyped_exception_chain()
    {
        var provider = new SqlServerProvider();
        var wrapped = new InvalidOperationException(
            "Could not connect to 'sqlprod'", new Exception("Login failed for user 'app'."));

        Assert.Equal(DbErrorKind.Authentication, provider.ClassifyException(wrapped));
        Assert.Equal(DbErrorKind.Unknown, provider.ClassifyException(new Exception("network path not found")));
    }

    [Theory]
    [InlineData("Cannot open database \"sales\" requested by the login. The login failed.\nLogin failed for user 'app'.")]
    [InlineData("Login failed for user 'app'. Reason: The account is disabled.")]
    [InlineData("Login failed for user 'app'. Reason: The account is locked out.")]
    [InlineData("Login failed for user 'app'. Reason: The password of the account has expired.")]
    [InlineData("Login failed for user 'app'. Reason: The password of the account must be changed.")]
    public void SqlServer_reads_an_untyped_refusal_no_password_can_fix_as_blocked(string message)
    {
        // Every one of these also says "Login failed": the blocked sentence has to be matched first, or the
        // wrapper ConnectionSessionManager builds would read a missing database as a wrong password.
        var provider = new SqlServerProvider();
        var wrapped = new Exception($"Could not connect to 'sqlprod' (db:1433): {message}");

        Assert.Equal(DbErrorKind.LoginBlocked, provider.ClassifyException(wrapped));
    }

    [Fact]
    public void SqlServer_reads_an_untyped_untrusted_domain_refusal_as_a_password_problem()
    {
        // 18452's sentence: what a wrong NTLM domain password can produce (#198) — so it asks, like 18456.
        var provider = new SqlServerProvider();

        Assert.Equal(DbErrorKind.Authentication, provider.ClassifyException(new Exception(
            "Could not connect to 'sqlprod' (db:1433): Login failed. The login is from an untrusted domain and "
            + "cannot be used with Integrated authentication.")));
    }

    [Theory]
    [InlineData("Your password has expired. To log in you must change it using a client that supports expired passwords.")]
    [InlineData("You must reset your password using ALTER USER statement before executing this statement.")]
    public void MySql_reads_an_untyped_expired_password_as_blocked(string message)
    {
        var provider = new Bearing.Data.MySql.MySqlProvider();

        Assert.Equal(DbErrorKind.LoginBlocked,
            provider.ClassifyException(new Exception($"Could not connect to 'my' (db:3306): {message}")));
    }

    // ---- DynamoDB: AWS error codes and the SDK's own exceptions ----------------------------------
    //
    // The provider is registered in a later batch, so these call DynamoDbErrors — the one place the engine's
    // classification lives, which DynamoDbProvider.Classify / ClassifyException will delegate to. The
    // sentences and the SDK-exception matrix are in DynamoDbErrorTextTests.

    [Theory]
    [InlineData("BearingSignIn", DbErrorKind.Authentication)]          // the SDK could not sign us in
    [InlineData("ExpiredTokenException", DbErrorKind.Authentication)]  // DynamoDB refused the token it was given
    [InlineData("UnrecognizedClientException", DbErrorKind.Authentication)]
    [InlineData("BearingTimeout", DbErrorKind.Canceled)]               // our statement timeout
    [InlineData("BearingCanceled", DbErrorKind.Canceled)]
    // Good credentials, no permission: a privilege, not a credential — re-signing in changes nothing (the
    // MySQL 1044 reasoning).
    [InlineData("AccessDeniedException", DbErrorKind.Unknown)]
    [InlineData("ValidationException", DbErrorKind.Unknown)]
    [InlineData("28P01", DbErrorKind.Unknown)]                          // another engine's code is nothing here
    [InlineData("", DbErrorKind.Unknown)]
    [InlineData(null, DbErrorKind.Unknown)]
    public void DynamoDb_classifies_a_statement_by_error_code(string? code, DbErrorKind expected)
        => Assert.Equal(expected, DynamoDbErrors.ClassifyState(code));

    [Fact]
    public void DynamoDb_finds_a_sign_in_failure_in_an_untyped_exception_chain()
    {
        var wrapped = new InvalidOperationException(
            "Could not connect to 'prod'", new Amazon.Runtime.AmazonClientException("No valid SSO Token could be found."));

        Assert.Equal(DbErrorKind.Authentication, DynamoDbErrors.Classify(wrapped));
        Assert.Equal(DbErrorKind.Unknown, DynamoDbErrors.Classify(new Exception("connection refused")));
        Assert.Equal(DbErrorKind.Canceled, DynamoDbErrors.Classify(new OperationCanceledException()));
    }

    // ---- Elasticsearch and OpenSearch: the error type the server sent, or Bearing's own code ------
    //
    // Through the registered providers, which delegate to SearchErrors — the one place the two engines'
    // classification lives. The sentences and the envelope parsing are in SearchErrorsTests.

    public static TheoryData<string> SearchEngines => new() { SearchProvider.ElasticsearchId, SearchProvider.OpenSearchId };

    private static IDbProvider Search(string id) => new ProviderRegistry().Get(id);

    private static SearchEngine EngineOf(string id)
        => id == SearchProvider.OpenSearchId ? SearchEngine.OpenSearch : SearchEngine.Elasticsearch;

    [Theory]
    [InlineData("elasticsearch", "BearingSignIn", DbErrorKind.Authentication)]      // HTTP 401, as recorded
    [InlineData("opensearch", "BearingSignIn", DbErrorKind.Authentication)]
    [InlineData("elasticsearch", "BearingTimeout", DbErrorKind.Canceled)]           // our statement timeout
    [InlineData("opensearch", "BearingTimeout", DbErrorKind.Canceled)]
    [InlineData("elasticsearch", "BearingCanceled", DbErrorKind.Canceled)]
    [InlineData("opensearch", "BearingCanceled", DbErrorKind.Canceled)]
    [InlineData("elasticsearch", "parsing_exception", DbErrorKind.SyntaxOrShape)]   // Elasticsearch SQL / ES|QL parser
    [InlineData("elasticsearch", "verification_exception", DbErrorKind.SyntaxOrShape)]
    [InlineData("opensearch", "SyntaxCheckException", DbErrorKind.SyntaxOrShape)]   // the SQL / PPL plugin's parser
    [InlineData("opensearch", "SemanticCheckException", DbErrorKind.SyntaxOrShape)]
    // Good credentials, no permission: a privilege, not a credential — signing in again changes nothing.
    [InlineData("elasticsearch", "security_exception", DbErrorKind.Unknown)]
    [InlineData("opensearch", "security_exception", DbErrorKind.Unknown)]
    [InlineData("elasticsearch", "28P01", DbErrorKind.Unknown)]                     // another engine's code is nothing here
    [InlineData("opensearch", "1045", DbErrorKind.Unknown)]
    [InlineData("elasticsearch", "", DbErrorKind.Unknown)]
    [InlineData("opensearch", null, DbErrorKind.Unknown)]
    public void Search_engines_classify_a_statement_by_error_type(string id, string? code, DbErrorKind expected)
        => Assert.Equal(expected, Search(id).Classify(Error(code)));

    [Theory]
    [MemberData(nameof(SearchEngines))]
    public void Search_engines_read_a_401_as_authentication_and_a_403_as_a_privilege(string id)
    {
        var provider = Search(id);
        var forbidden = SearchErrors.ToQueryError(403, System.Text.Encoding.UTF8.GetBytes(
            """{"error":{"type":"security_exception","reason":"action [indices:data/read/search] is unauthorized"},"status":403}"""),
            "SQL", "SELECT 1");

        Assert.Equal(DbErrorKind.Authentication, provider.ClassifyException(
            new InvalidOperationException("Could not connect", new SearchSignInException(EngineOf(id), SearchAuthMethod.Basic, "app"))));
        Assert.Equal(DbErrorKind.Authentication, provider.Classify(
            SearchErrors.ToQueryError(new SearchSignInException(EngineOf(id), SearchAuthMethod.Basic, "app"), EngineOf(id), 0)));
        Assert.Equal(DbErrorKind.Unknown, provider.Classify(forbidden));
        Assert.Equal(DbErrorKind.Unknown, provider.ClassifyException(new SearchServerException(403, forbidden)));
    }

    [Theory]
    [MemberData(nameof(SearchEngines))]
    public void Search_engines_read_a_timeout_or_a_cancel_as_canceled(string id)
    {
        var provider = Search(id);
        var timedOut = SearchErrors.ToQueryError(new OperationCanceledException(), EngineOf(id), timeoutSeconds: 1, timedOut: true);
        var canceled = SearchErrors.ToQueryError(new OperationCanceledException(), EngineOf(id), timeoutSeconds: 1);

        Assert.Equal(DbErrorKind.Canceled, provider.Classify(timedOut));
        Assert.Equal(DbErrorKind.Canceled, provider.Classify(canceled));
        Assert.Equal(DbErrorKind.Canceled, provider.ClassifyException(new OperationCanceledException()));
        Assert.Equal(DbErrorKind.Canceled, provider.ClassifyException(new TaskCanceledException()));
        Assert.Equal(DbErrorKind.Unknown, provider.ClassifyException(new Exception("connection refused")));
    }

    [Theory]
    [MemberData(nameof(SearchEngines))]
    public void Search_engines_read_a_parse_error_as_the_statements_shape(string id)
    {
        var provider = Search(id);
        var parse = SearchErrors.ToQueryError(400, System.Text.Encoding.UTF8.GetBytes(
            """{"error":{"type":"parsing_exception","reason":"line 1:8: mismatched input 'FORM'"},"status":400}"""),
            "SQL", "SELECT FORM x");

        Assert.Equal(DbErrorKind.SyntaxOrShape, provider.Classify(parse));
    }

    // ---- Capability flag -------------------------------------------------------------------------

    [Fact]
    public void Only_sql_server_offers_integrated_authentication()
    {
        // The dialog asks the provider rather than hardcoding "postgres has no integrated auth".
        Assert.True(new SqlServerProvider().SupportsIntegratedAuth);
        Assert.False(new PostgresProvider().SupportsIntegratedAuth);
    }

    [Fact]
    public void Both_engines_can_authenticate_with_an_entra_token()
    {
        // Still a separate flag from the one above, and still not a formality: the two drivers want the
        // token in different places (Npgsql as the password, SqlClient on SqlConnection.AccessToken), so
        // "the engine's cloud supports Entra" and "this factory can honour the credential kind" are
        // different questions. The dropdown reads this one. What the flag being true actually buys on SQL
        // Server is asserted in SqlServerEntraTests.
        Assert.True(new PostgresProvider().SupportsEntraToken);
        Assert.True(new SqlServerProvider().SupportsEntraToken);
    }

    [Fact]
    public void The_relational_engines_answer_the_credential_and_transport_flags_alike()
    {
        // Explicit on every provider (§1.9a), so a new engine has to answer rather than inherit. The three
        // SQL engines take a password, hold transactions and honour a TLS mode, and none has an AWS profile.
        IDbProvider[] relational = [new PostgresProvider(), new SqlServerProvider(), new Bearing.Data.MySql.MySqlProvider()];

        foreach (var provider in relational)
        {
            Assert.True(provider.SupportsPasswordCredentials, provider.Id);
            Assert.False(provider.SupportsAwsProfile, provider.Id);
            Assert.True(provider.SupportsManualCommit, provider.Id);
            Assert.True(provider.SupportsTlsModes, provider.Id);
        }
    }
}
