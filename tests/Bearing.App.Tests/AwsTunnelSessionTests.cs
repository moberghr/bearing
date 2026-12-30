using Bearing.Core.Data;
using Bearing.Sessions;
using Xunit;

namespace Bearing.App.Tests;

/// <summary>
/// An AWS Session Manager tunnel under the session manager and the schema browser: the pool is built on the
/// session's loopback port, pools and the reader share one session, a different route is a different pool, and
/// a session that ends on its own evicts its pool <b>without</b> marking the connection failed — unlike a
/// dropped SSH tunnel. All on <see cref="FakeAwsCli"/>; no process is started.
/// </summary>
public class AwsTunnelSessionTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 20, 9, 0, 0, TimeSpan.Zero);

    private static readonly AwsTunnel Tunnel = new()
    {
        Profile = "prod",
        Region = "eu-west-1",
        BastionName = "db-bastion",
        BastionEnvironment = "prod",
    };

    private static ConnectionInfo Conn(Guid? id = null, AwsTunnel? tunnel = null) => new()
    {
        Id = id ?? Guid.NewGuid(),
        Name = "orders",
        ProviderId = "postgres",
        Host = "db.internal",
        Port = 5432,
        Database = "app",
        User = "svc",
        AwsTunnel = tunnel ?? Tunnel,
    };

    private static CredentialResolver Resolver(FakeAwsCli cli, Func<DateTimeOffset>? now = null)
        => new(() => null, null, new ThrowingEntraTokens(), cli, now);

    private static int LocalPortOf(string sessionCall) => int.Parse(sessionCall[(sessionCall.LastIndexOf(' ') + 1)..]);

    private static async Task UntilAsync(Func<bool> condition, string what)
    {
        for (var i = 0; i < 500 && !condition(); i++) await Task.Delay(10);
        Assert.True(condition(), what);
    }

    [Fact]
    public async Task The_pool_dials_the_sessions_loopback_port_and_everything_else_keeps_the_real_host()
    {
        var cli = new FakeAwsCli();
        var provider = new FakeProvider();
        var resolver = Resolver(cli);
        await using var mgr = new ConnectionSessionManager(provider, () => resolver, runSweepTimer: false);
        var info = Conn();

        var session = await mgr.GetOrConnectAsync(info, CancellationToken.None);

        Assert.Equal("127.0.0.1", provider.LastInfo!.Host);
        Assert.Equal(LocalPortOf(cli.Calls[^1]), provider.LastInfo.Port);
        Assert.Equal("db.internal", session.Info.Host);
        Assert.Equal(5432, session.Info.Port);
        Assert.True(mgr.IsLinked(info.Id));
        Assert.StartsWith("session i-0aaa db.internal:5432 -> ", cli.Calls[^1]);
    }

    [Fact]
    public async Task Two_pools_and_the_schema_reader_share_one_session_and_the_last_to_go_ends_it()
    {
        var cli = new FakeAwsCli();
        var provider = new FakeProvider();
        var resolver = Resolver(cli);
        var mgr = new ConnectionSessionManager(provider, () => resolver, runSweepTimer: false);
        var browser = new SchemaBrowser(provider, () => resolver);
        var info = Conn();

        await mgr.GetOrConnectAsync(info with { Database = "app" }, CancellationToken.None);
        await mgr.GetOrConnectAsync(info with { Database = "reporting" }, CancellationToken.None);
        await browser.GetObjectsAsync(info, "app", CancellationToken.None);

        Assert.Single(cli.Sessions);
        Assert.Equal(1, cli.Count("session"));
        Assert.Equal(1, resolver.Aws.OpenSessionCount);

        await mgr.DisposeAsync();
        Assert.False(cli.Sessions[0].Disposed);   // the reader still leases it

        await browser.DisposeAsync();
        Assert.True(cli.Sessions[0].Disposed);
        Assert.Equal(0, resolver.Aws.OpenSessionCount);
    }

    /// <summary>D7: the service ends an idle session by design. The pool goes, the connection reads
    /// Disconnected — not Failed — and the next query opens a new session.</summary>
    [Fact]
    public async Task A_session_that_ends_on_its_own_evicts_the_pool_and_is_not_a_failed_connection()
    {
        var cli = new FakeAwsCli();
        var provider = new FakeProvider();
        var resolver = Resolver(cli);
        await using var mgr = new ConnectionSessionManager(provider, () => resolver, runSweepTimer: false);
        var info = Conn();
        var key = SessionKey.For(info);
        var lost = new List<SessionKey>();
        mgr.TunnelLost += k => { lock (lost) lost.Add(k); };
        var session = await mgr.GetOrConnectAsync(info, CancellationToken.None);
        Assert.False(session.TunnelLost);

        cli.Sessions[0].ExitByItself();

        Assert.True(session.TunnelLost);
        await UntilAsync(() => { lock (lost) return lost.Count == 1; }, "TunnelLost was not raised");
        Assert.Equal(key, lost[0]);
        Assert.Null(mgr.TryGet(key));
        Assert.False(mgr.IsLinked(info.Id));
        Assert.False(mgr.LastConnectFailed(info.Id));

        var next = await mgr.GetOrConnectAsync(info, CancellationToken.None);
        Assert.NotSame(session, next);
        Assert.Equal(2, cli.Sessions.Count);
        Assert.False(mgr.LastConnectFailed(info.Id));
    }

    /// <summary>The schema browser's half of D7: a reader built on a session that has ended is dropped, and the
    /// next tree read opens a new session instead of failing until the connection is refreshed.</summary>
    [Fact]
    public async Task A_schema_reader_on_a_session_that_ended_is_replaced_by_the_next_read()
    {
        var cli = new FakeAwsCli();
        var provider = new FakeProvider();
        var resolver = Resolver(cli);
        await using var browser = new SchemaBrowser(provider, () => resolver);
        var info = Conn();
        await browser.GetObjectsAsync(info, "app", CancellationToken.None);
        Assert.Single(cli.Sessions);
        Assert.Equal(1, provider.FactoriesCreated);

        cli.Sessions[0].ExitByItself();
        Assert.Equal(0, resolver.Aws.OpenSessionCount);

        await browser.GetObjectsAsync(info, "app", CancellationToken.None);

        Assert.Equal(2, cli.Sessions.Count);
        Assert.Equal(2, provider.FactoriesCreated);   // a new reader, not the one whose port leads nowhere
        Assert.Equal(1, resolver.Aws.OpenSessionCount);
        Assert.False(cli.Sessions[1].Disposed);
    }

    /// <summary>The SSH handle's own answer, pinned without a bastion: a dropped SSH session is a failure, so a
    /// pool built on one marks its connection failed when the tunnel goes (§9.4). Nothing connects here — the
    /// client and the forward are only constructed.</summary>
    [Fact]
    public void An_ssh_tunnel_says_its_loss_is_a_failure()
    {
        using var client = new Renci.SshNet.SshClient("127.0.0.1", 22, "nobody", "unused");
        using var forward = new Renci.SshNet.ForwardedPortLocal("127.0.0.1", "db.internal", 5432);
        var ssh = new SshTunnelHandle(new SharedSshClient(client, "SHA256:unused"), forward);
        var info = Conn();
        var provider = new FakeProvider();
        var factory = provider.CreateConnectionFactory(info, null);
        var session = new ConnectionSession(info, factory, provider.CreateQueryExecutor(factory),
            provider.CreateMetadataReader(factory), provider.CreateServerActivity(factory))
        {
            Tunnel = ssh,
        };

        Assert.True(ssh.LossIsFailure);
        Assert.True(session.TunnelLossIsFailure);
    }

    /// <summary>The other half of the rule: a lost tunnel whose handle does not say otherwise is a failure, as
    /// it was before AWS tunnels existed — the SSH answer, and the answer for a session with no handle.</summary>
    [Fact]
    public async Task A_lost_tunnel_that_does_not_say_otherwise_still_marks_the_connection_failed()
    {
        var provider = new FakeProvider();
        await using var mgr = new ConnectionSessionManager(provider, () => null, runSweepTimer: false);
        var info = Conn() with { AwsTunnel = null };
        var key = SessionKey.For(info);
        var session = await mgr.GetOrConnectAsync(info, CancellationToken.None);

        await mgr.EvictLostTunnelAsync(key, session);

        Assert.Null(mgr.TryGet(key));
        Assert.True(mgr.LastConnectFailed(info.Id));
    }

    [Theory]
    [InlineData(null, true)]     // no handle: today's answer
    [InlineData(true, true)]     // SSH
    [InlineData(false, false)]   // AWS Session Manager
    public void Whether_a_lost_tunnel_is_a_failure_is_the_handles_answer(bool? handleSays, bool expected)
    {
        var info = Conn();
        var provider = new FakeProvider();
        var factory = provider.CreateConnectionFactory(info, null);
        var session = new ConnectionSession(info, factory, provider.CreateQueryExecutor(factory),
            provider.CreateMetadataReader(factory), provider.CreateServerActivity(factory))
        {
            Tunnel = handleSays is { } says ? new StubTunnel(says) : null,
        };

        Assert.Equal(expected, session.TunnelLossIsFailure);
    }

    public static TheoryData<string, AwsTunnel?> OtherRoutes => new()
    {
        { "profile", Tunnel with { Profile = "staging" } },
        { "region", Tunnel with { Region = "eu-central-1" } },
        { "no region", Tunnel with { Region = null } },
        { "bastion name", Tunnel with { BastionName = "other-bastion" } },
        { "environment", Tunnel with { BastionEnvironment = "staging" } },
        { "no environment", Tunnel with { BastionEnvironment = null } },
        { "host looked up as a name tag", Tunnel with { HostIsNameTag = true } },
        { "no tunnel at all", null },
    };

    [Theory]
    [MemberData(nameof(OtherRoutes))]
    public async Task Any_other_aws_route_is_another_pool(string what, AwsTunnel? changed)
    {
        var cli = new FakeAwsCli();
        var provider = new FakeProvider();
        var resolver = Resolver(cli);
        await using var mgr = new ConnectionSessionManager(provider, () => resolver, runSweepTimer: false);
        var info = Conn();
        var first = await mgr.GetOrConnectAsync(info, CancellationToken.None);

        var second = await mgr.GetOrConnectAsync(info with { AwsTunnel = changed }, CancellationToken.None);

        Assert.True(!ReferenceEquals(first, second), $"a different {what} reused the pool");
        Assert.Equal(2, provider.FactoriesCreated);
    }

    [Fact]
    public async Task The_same_route_typed_with_spaces_or_a_blank_optional_value_is_the_same_pool()
    {
        var cli = new FakeAwsCli();
        var provider = new FakeProvider();
        var resolver = Resolver(cli);
        await using var mgr = new ConnectionSessionManager(provider, () => resolver, runSweepTimer: false);
        var info = Conn(tunnel: new AwsTunnel { Profile = "prod", BastionName = "db-bastion" });
        var first = await mgr.GetOrConnectAsync(info, CancellationToken.None);

        var same = info with
        {
            AwsTunnel = new AwsTunnel { Profile = " prod ", Region = " ", BastionName = "db-bastion ", BastionEnvironment = "" },
        };
        var second = await mgr.GetOrConnectAsync(same, CancellationToken.None);

        Assert.Same(first, second);
        Assert.Single(cli.Sessions);
    }

    /// <summary>M4: Connect / Reconnect is the user asking, so the browser may open inside the cooldown; a query
    /// run or a warm-up is not.</summary>
    [Fact]
    public async Task An_explicit_connect_may_log_in_inside_the_cooldown_and_an_automatic_one_may_not()
    {
        var cli = new FakeAwsCli { IdentityRefusedUntilLogin = true };
        cli.Starts.Enqueue(new AwsCliProblem(AwsCliProblemKind.Other, "expired"));
        var cooldown = new FakeAwsLoginCooldown();
        cooldown.Stamps["prod"] = T0.AddMinutes(-1);
        var provider = new FakeProvider();
        var resolver = Resolver(cli, () => T0);
        resolver.Aws.Cooldown = cooldown;
        await using var mgr = new ConnectionSessionManager(provider, () => resolver, runSweepTimer: false);
        var info = Conn();

        var ex = await Assert.ThrowsAsync<ConnectionFailedException>(
            () => mgr.GetOrConnectAsync(info, CancellationToken.None));
        Assert.Contains("will not open the browser again", ex.Message);
        Assert.Equal(0, cli.Count("login"));
        Assert.Equal(0, provider.FactoriesCreated);

        cli.Starts.Enqueue(new AwsCliProblem(AwsCliProblemKind.Other, "expired"));
        var session = await mgr.ConnectForUserAsync(info, CancellationToken.None);

        Assert.Equal(1, cli.Count("login"));
        Assert.NotNull(session);
        Assert.Empty(cooldown.Stamps);
    }

    [Fact]
    public async Task The_dialogs_test_is_the_user_asking_runs_on_a_session_of_its_own_and_ends_it()
    {
        var cli = new FakeAwsCli { IdentityRefusedUntilLogin = true };
        var cooldown = new FakeAwsLoginCooldown();
        cooldown.Stamps["prod"] = T0.AddMinutes(-1);
        var provider = new FakeProvider();
        var resolver = Resolver(cli, () => T0);
        resolver.Aws.Cooldown = cooldown;
        await using var mgr = new ConnectionSessionManager(provider, () => resolver, runSweepTimer: false);
        var info = Conn();

        // Inside the cooldown, with an expired login: Test still signs in.
        cli.Starts.Enqueue(new AwsCliProblem(AwsCliProblemKind.Other, "expired"));
        Assert.True(await mgr.TestAsync(info, password: null, sshSecret: null, CancellationToken.None));
        Assert.Equal(1, cli.Count("login"));
        Assert.All(cli.Sessions, s => Assert.True(s.Disposed));
        Assert.Equal(0, resolver.Aws.OpenSessionCount);

        // A saved connection with a live pool: Test does not ride the pool's session, and leaves it alone.
        await mgr.GetOrConnectAsync(info, CancellationToken.None);
        var pools = cli.Sessions[^1];
        Assert.True(await mgr.TestAsync(info, password: null, sshSecret: null, CancellationToken.None));
        Assert.NotSame(pools, cli.Sessions[^1]);
        Assert.True(cli.Sessions[^1].Disposed);
        Assert.False(pools.Disposed);
    }

    /// <summary>D8, at this level: a session that did not start never reaches the provider — no factory is
    /// built on a port nothing listens on — and the failure says why.</summary>
    [Fact]
    public async Task A_session_that_did_not_start_never_reaches_the_provider_and_the_connection_reads_failed()
    {
        var cli = new FakeAwsCli();
        cli.Starts.Enqueue(new AwsCliProblem(AwsCliProblemKind.Other, "lookup db.internal on 10.0.0.2:53: no such host"));
        cli.Starts.Enqueue(new AwsCliProblem(AwsCliProblemKind.Other, "lookup db.internal on 10.0.0.2:53: no such host"));
        var provider = new FakeProvider();
        var resolver = Resolver(cli);
        await using var mgr = new ConnectionSessionManager(provider, () => resolver, runSweepTimer: false);
        var info = Conn();

        var ex = await Assert.ThrowsAsync<ConnectionFailedException>(
            () => mgr.GetOrConnectAsync(info, CancellationToken.None));

        Assert.Equal(
            "AWS Session Manager for 'orders': The session did not start: lookup db.internal on 10.0.0.2:53: no such host",
            ex.Message);
        Assert.Equal(0, provider.FactoriesCreated);
        Assert.True(mgr.LastConnectFailed(info.Id));   // a connect that failed is a failure; a session that ended later is not
    }

    [Fact]
    public async Task A_pool_whose_login_then_fails_ends_the_session_it_was_given()
    {
        var cli = new FakeAwsCli();
        var provider = new FakeProvider { TestResult = false };
        var resolver = Resolver(cli);
        await using var mgr = new ConnectionSessionManager(provider, () => resolver, runSweepTimer: false);

        await Assert.ThrowsAsync<ConnectionFailedException>(() => mgr.GetOrConnectAsync(Conn(), CancellationToken.None));

        Assert.Single(cli.Sessions);
        Assert.True(cli.Sessions[0].Disposed);
        Assert.Equal(0, resolver.Aws.OpenSessionCount);
    }

    private sealed class StubTunnel(bool lossIsFailure) : ITunnelHandle
    {
        public TunnelEndpoint Endpoint => new("127.0.0.1", 1);
        public bool IsAlive => true;
        public bool LossIsFailure => lossIsFailure;
        public void WhenLost(Action onLost) { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
