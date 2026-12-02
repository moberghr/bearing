using System;
using System.Threading;
using System.Threading.Tasks;
using Bearing.Core.Data;
using Bearing.Data.MySql;
using Bearing.Data.Postgres;
using Bearing.Data.SqlServer;
using Bearing.Testing;
using Xunit;

namespace Bearing.Data.Tests;

/// <summary>
/// What each engine's real server and driver say when a login has <b>no</b> password, and when it has the
/// wrong one — and that the provider reads both as <see cref="DbErrorKind.Authentication"/>. That verdict is the
/// whole trigger for asking the user for a password (Sessions' AuthRetry); an engine that reads either case
/// as Unknown never asks, and a connection imported with nothing in the keychain just fails.
/// <para>
/// Live on purpose (§4.7): the no-password case was assumed to arrive as the server's 28P01 on PostgreSQL and
/// does not — Npgsql refuses it client-side with no SQLSTATE. Only the real driver shows that.
/// </para>
/// <para>
/// Not covered: SQL Server's domain-account (NTLM) login. The test container is outside any domain, and that
/// kind never sends a passwordless attempt anyway — the resolver asks at once (SqlServerDomainLoginTests).
/// </para>
/// </summary>
public class LoginClassificationLiveTests
{
    public static TheoryData<MySqlEngine> Engines => new() { MySqlEngine.MariaDb, MySqlEngine.MySql };

    private static readonly ProviderRegistry Registry = new();

    /// <summary>The verdict for a login with <paramref name="password"/>, or null when it was accepted.
    /// <para>
    /// Every verdict is also asserted on the failure as the connect recipe hands it on — wrapped in an exception
    /// whose message quotes the driver's sentence (ConnectionSessionManager's <c>Could not connect to …</c>).
    /// That wrapper is what AuthRetry and the query run classify, and a message scan that decided on it before
    /// reaching the typed driver exception inside read every SQL Server refusal as a wrong password ("Login
    /// failed" is in all of them). The two must agree.
    /// </para></summary>
    private static async Task<DbErrorKind?> VerdictAsync(ConnectionInfo info, string? password)
    {
        var provider = Registry.Get(info.ProviderId);
        await using var factory = provider.CreateConnectionFactory(info, password);
        try
        {
            return await factory.TestConnectionAsync(CancellationToken.None) ? null : DbErrorKind.Unknown;
        }
        catch (Exception ex)
        {
            var verdict = provider.ClassifyException(ex);
            var wrapped = new Exception($"Could not connect to 'x' ({info.Host}): {SafeErrorText.Of(ex)}", ex);
            Assert.Equal(verdict, provider.ClassifyException(wrapped));
            return verdict;
        }
    }

    /// <summary>One administrative statement as the test server's own superuser, through the provider's executor.
    /// Throws with the server's text when it fails, so a fixture that did not take never passes as a verdict.</summary>
    private static async Task AdminAsync(ConnectionInfo info, string password, string sql)
    {
        var provider = Registry.Get(info.ProviderId);
        await using var factory = provider.CreateConnectionFactory(info, password);
        var results = await provider.CreateQueryExecutor(factory).ExecuteAsync(sql, new QueryOptions(), CancellationToken.None);
        foreach (var r in results)
            if (r.Error is { } e) throw new InvalidOperationException($"{sql}: {e.Message}");
    }

    /// <summary>A name no other run is using — the objects below are server-wide (roles, logins, users).</summary>
    private static string Unique(string prefix) => $"{prefix}_{Guid.NewGuid():N}"[..(prefix.Length + 13)];

    // ---- PostgreSQL ------------------------------------------------------------------------------

    [SkippableTheory]
    [InlineData(null)]
    [InlineData("")]
    public async Task Postgres_reads_a_login_with_no_password_as_authentication(string? password)
    {
        await PgTestServer.RequireAsync();

        Assert.Equal(DbErrorKind.Authentication, await VerdictAsync(PgTestServer.Info(), password));
    }

    [SkippableFact]
    public async Task Postgres_reads_a_wrong_password_as_authentication_and_accepts_the_right_one()
    {
        await PgTestServer.RequireAsync();

        Assert.Equal(DbErrorKind.Authentication, await VerdictAsync(PgTestServer.Info(), "not-the-password"));
        Assert.Null(await VerdictAsync(PgTestServer.Info(), PgTestServer.Password));
    }

    /// <summary>A role that may not log in is refused with 28000 *after* its right password was accepted:
    /// asking for the password again could never help, so it must not read as Authentication.</summary>
    [SkippableFact]
    public async Task Postgres_reads_a_role_that_may_not_log_in_as_a_blocked_login()
    {
        // A cluster-wide role is DDL: only on a server build/test-db.sh stamped as Bearing's own.
        await using (var probe = Registry.Get(PgTestServer.Info().ProviderId)
                         .CreateConnectionFactory(PgTestServer.Info(), PgTestServer.Password))
            await PgTestServer.RequireWritableAsync(probe);
        var admin = PgTestServer.Info();
        var role = Unique("bearing_nologin");
        const string password = "Right-Password-1";
        await AdminAsync(admin, PgTestServer.Password, $"create role {role} nologin password '{password}'");
        try
        {
            Assert.Equal(DbErrorKind.LoginBlocked, await VerdictAsync(admin with { User = role }, password));
        }
        finally
        {
            await AdminAsync(admin, PgTestServer.Password, $"drop role if exists {role}");
        }
    }

    // ---- SQL Server ------------------------------------------------------------------------------

    [SkippableTheory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-the-password")]
    public async Task SqlServer_reads_a_login_with_no_or_the_wrong_password_as_authentication(string? password)
    {
        await MsSqlTestServer.RequireAsync();

        Assert.Equal(DbErrorKind.Authentication, await VerdictAsync(MsSqlTestServer.Info(), password));
    }

    [SkippableFact]
    public async Task SqlServer_accepts_the_right_password()
    {
        await MsSqlTestServer.RequireAsync();

        Assert.Null(await VerdictAsync(MsSqlTestServer.Info(), MsSqlTestServer.Password));
    }

    /// <summary>The right login naming a database that isn't there: SQL Server sends 4060 (with an 18456
    /// beside it). The login was fine — no password opens a missing database.</summary>
    [SkippableFact]
    public async Task SqlServer_reads_a_missing_database_as_a_blocked_login()
    {
        await MsSqlTestServer.RequireAsync();

        var missing = MsSqlTestServer.Info() with { Database = Unique("bearing_missing") };
        Assert.Equal(DbErrorKind.LoginBlocked, await VerdictAsync(missing, MsSqlTestServer.Password));
    }

    /// <summary>A disabled login is refused with 18470 even with its right password.</summary>
    [SkippableFact]
    public async Task SqlServer_reads_a_disabled_login_as_a_blocked_login()
    {
        // Creates a server-wide login. MsSqlTestServer has no stamp gate like PgTestServer's; its default
        // endpoint is the throwaway container build/test-db-mssql.sh starts, and the login is dropped in finally.
        await MsSqlTestServer.RequireAsync();
        var admin = MsSqlTestServer.Info();
        var login = Unique("bearing_disabled");
        const string password = "Right-Password-1!";
        await AdminAsync(admin, MsSqlTestServer.Password,
            $"create login [{login}] with password = '{password}', check_policy = off");
        try
        {
            await AdminAsync(admin, MsSqlTestServer.Password, $"alter login [{login}] disable");
            Assert.Equal(DbErrorKind.LoginBlocked,
                await VerdictAsync(admin with { User = login, Database = "master" }, password));
        }
        finally
        {
            await AdminAsync(admin, MsSqlTestServer.Password, $"drop login [{login}]");
        }
    }

    // ---- MySQL and MariaDB -----------------------------------------------------------------------

    [SkippableTheory]
    [MemberData(nameof(Engines))]
    public async Task MySql_reads_a_login_with_no_password_as_authentication(MySqlEngine engine)
    {
        await MySqlTestServer.RequireAsync(engine);

        Assert.Equal(DbErrorKind.Authentication, await VerdictAsync(MySqlTestServer.Info(engine), null));
        Assert.Equal(DbErrorKind.Authentication, await VerdictAsync(MySqlTestServer.Info(engine), ""));
    }

    [SkippableTheory]
    [MemberData(nameof(Engines))]
    public async Task MySql_reads_a_wrong_password_as_authentication_and_accepts_the_right_one(MySqlEngine engine)
    {
        await MySqlTestServer.RequireAsync(engine);

        Assert.Equal(DbErrorKind.Authentication, await VerdictAsync(MySqlTestServer.Info(engine), "not-the-password"));
        Assert.Null(await VerdictAsync(MySqlTestServer.Info(engine), MySqlTestServer.Password));
    }

    /// <summary>An account with the right password and no privilege on the database it names: 1044 on the
    /// connect path, on both engines. The password was accepted; a prompt would collect it again.</summary>
    [SkippableTheory]
    [MemberData(nameof(Engines))]
    public async Task MySql_reads_a_database_the_account_cannot_use_as_a_blocked_login(MySqlEngine engine)
    {
        // Creates a server-wide user. MySqlTestServer has no stamp gate like PgTestServer's; its default
        // endpoints are the throwaway containers build/test-db-mysql.sh starts, and the user is dropped in finally.
        await MySqlTestServer.RequireAsync(engine);
        var admin = MySqlTestServer.Info(engine);
        var user = Unique("bearing_nopriv");
        const string password = "Right-Password-1";
        await AdminAsync(admin, MySqlTestServer.Password, $"create user '{user}'@'%' identified by '{password}'");
        try
        {
            Assert.Equal(DbErrorKind.LoginBlocked, await VerdictAsync(admin with { User = user }, password));
        }
        finally
        {
            await AdminAsync(admin, MySqlTestServer.Password, $"drop user if exists '{user}'@'%'");
        }
    }
}
