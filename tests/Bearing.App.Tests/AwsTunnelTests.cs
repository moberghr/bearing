using Bearing.Core.Data;
using Bearing.Core.Workspace;
using Bearing.Data;
using Bearing.Sessions;
using Xunit;

namespace Bearing.App.Tests;

/// <summary>
/// <see cref="AwsTunnels"/> on a hand-rolled <see cref="FakeAwsCli"/>: which CLI calls a connect makes and in
/// what order, how sessions are shared and ended, when a login runs and when it must not, and what each
/// failure says. Nothing here starts a process — the real CLI is <c>AwsCliTests</c>' business.
/// </summary>
public class AwsTunnelTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 20, 9, 0, 0, TimeSpan.Zero);

    private static readonly AwsTunnel Tunnel = new()
    {
        Profile = "prod",
        Region = "eu-west-1",
        BastionName = "db-bastion",
        BastionEnvironment = "prod",
    };

    private static ConnectionInfo Conn(Guid? id = null, AwsTunnel? tunnel = null, string name = "orders") => new()
    {
        Id = id ?? Guid.NewGuid(),
        Name = name,
        ProviderId = "postgres",
        Host = "db.internal",
        Port = 5432,
        Database = "app",
        User = "svc",
        AwsTunnel = tunnel ?? Tunnel,
    };

    private static Task<AwsTunnelHandle> Open(AwsTunnels tunnels, ConnectionInfo info, bool userAsked = false,
        int port = 5432, bool ownSession = false, CancellationToken ct = default)
        => tunnels.OpenAsync(info, "db.internal", port, userAsked, ct, ownSession);

    // ---- the happy path, and what is asked of the CLI ------------------------------------------------

    [Fact]
    public async Task A_connect_looks_the_bastion_up_starts_one_session_and_hands_back_its_loopback_port()
    {
        var cli = new FakeAwsCli();
        var tunnels = new AwsTunnels(cli, freePort: () => 40001);

        await using var handle = await Open(tunnels, Conn());

        Assert.Equal(["lookup", "session i-0aaa db.internal:5432 -> 40001"], cli.Calls);
        Assert.Equal(new TunnelEndpoint("127.0.0.1", 40001), handle.Endpoint);
        Assert.True(handle.IsAlive);
        Assert.False(handle.LossIsFailure);
        Assert.Equal(Tunnel, cli.SeenTunnels[0]);
    }

    [Fact]
    public async Task The_cli_is_given_the_tunnel_trimmed_with_blank_optional_values_left_out()
    {
        var cli = new FakeAwsCli();
        var tunnels = new AwsTunnels(cli);
        var typed = new AwsTunnel { Profile = " prod ", Region = "  ", BastionName = " db-bastion ", BastionEnvironment = "" };

        await using var handle = await Open(tunnels, Conn(tunnel: typed));

        Assert.Equal(2, cli.SeenTunnels.Count);   // the lookup and the session start
        Assert.All(cli.SeenTunnels, seen =>
            Assert.Equal(new AwsTunnel { Profile = "prod", BastionName = "db-bastion" }, seen));
    }

    // ---- sharing -----------------------------------------------------------------------------------

    [Fact]
    public async Task Every_lease_of_one_connection_and_target_shares_one_session_and_the_last_one_ends_it()
    {
        var cli = new FakeAwsCli();
        var tunnels = new AwsTunnels(cli);
        var info = Conn();

        // Two pools (one per database) and the schema reader: the database is not part of the target.
        var first = await Open(tunnels, info with { Database = "app" });
        var second = await Open(tunnels, info with { Database = "reporting" });
        var reader = await Open(tunnels, info);

        Assert.Single(cli.Sessions);
        Assert.Equal(1, cli.Count("lookup"));
        Assert.Equal(first.LocalPort, second.LocalPort);
        Assert.Equal(first.LocalPort, reader.LocalPort);
        Assert.Equal(1, tunnels.OpenSessionCount);

        await first.DisposeAsync();
        await reader.DisposeAsync();
        Assert.False(cli.Sessions[0].Disposed);
        Assert.True(second.IsAlive);

        await second.DisposeAsync();
        Assert.True(cli.Sessions[0].Disposed);
        Assert.Equal(0, tunnels.OpenSessionCount);

        // An ended session is never reused.
        await using var again = await Open(tunnels, info);
        Assert.Equal(2, cli.Sessions.Count);
    }

    [Fact]
    public async Task Another_connection_route_or_target_gets_a_session_of_its_own()
    {
        var cli = new FakeAwsCli();
        var tunnels = new AwsTunnels(cli);
        var info = Conn();

        await using var a = await Open(tunnels, info);
        await using var otherPort = await Open(tunnels, info, port: 5433);
        await using var otherConnection = await Open(tunnels, Conn());
        await using var otherRoute = await Open(tunnels, info with { AwsTunnel = Tunnel with { BastionName = "other" } });

        Assert.Equal(4, cli.Sessions.Count);
        Assert.Equal(4, tunnels.OpenSessionCount);
        // The instance id is cached per route for the process: one lookup for "db-bastion", one for "other".
        Assert.Equal(2, cli.Count("lookup"));
    }

    [Fact]
    public async Task First_opens_for_one_key_queue_so_one_lookup_and_one_session_serve_them_all()
    {
        var cli = new FakeAwsCli { StartGate = new TaskCompletionSource() };
        var tunnels = new AwsTunnels(cli);
        var info = Conn();

        var first = Open(tunnels, info);
        var second = Open(tunnels, info);
        await cli.WaitForAsync("session");
        Assert.False(first.IsCompleted);
        Assert.False(second.IsCompleted);

        cli.StartGate.SetResult();
        await using var a = await first;
        await using var b = await second;

        Assert.Single(cli.Sessions);
        Assert.Equal(1, cli.Count("lookup"));
        Assert.Equal(a.LocalPort, b.LocalPort);
    }

    [Fact]
    public async Task Disposing_the_last_lease_ends_the_session_before_the_call_returns()
    {
        var cli = new FakeAwsCli();
        var tunnels = new AwsTunnels(cli);
        var handle = await Open(tunnels, Conn());

        // Not awaited: quit disposes without waiting, and the tree must already be gone.
        var pending = handle.DisposeAsync();

        Assert.True(cli.Sessions[0].Disposed);
        Assert.True(pending.IsCompleted);
        await handle.DisposeAsync();   // a second dispose does nothing
        Assert.Equal(1, cli.Sessions[0].DisposeCalls);
    }

    [Fact]
    public async Task The_dialogs_test_never_shares_a_session_in_either_direction()
    {
        var cli = new FakeAwsCli();
        var tunnels = new AwsTunnels(cli);
        var info = Conn();
        await using var pool = await Open(tunnels, info);

        var test = await Open(tunnels, info, userAsked: true, ownSession: true);
        Assert.Equal(2, cli.Sessions.Count);
        Assert.NotSame(cli.Sessions[0], cli.Sessions[1]);
        Assert.Equal(1, tunnels.OpenSessionCount);

        // A connect arriving while the test's session is up does not ride it either.
        await using var other = await Open(tunnels, info);
        Assert.Equal(2, cli.Sessions.Count);

        await test.DisposeAsync();
        Assert.True(cli.Sessions[1].Disposed);
        Assert.False(cli.Sessions[0].Disposed);
        Assert.True(pool.IsAlive);
    }

    // ---- a session that ends on its own -------------------------------------------------------------

    [Fact]
    public async Task A_session_that_ends_by_itself_tells_every_lease_once_and_is_never_handed_out_again()
    {
        var cli = new FakeAwsCli();
        var tunnels = new AwsTunnels(cli);
        var info = Conn();
        var a = await Open(tunnels, info);
        var b = await Open(tunnels, info);
        var told = new List<string>();
        a.WhenLost(() => told.Add("a"));
        b.WhenLost(() => told.Add("b"));

        cli.Sessions[0].ExitByItself();

        Assert.Equal(["a", "b"], told.Order());
        Assert.False(a.IsAlive);
        Assert.False(b.IsAlive);
        Assert.Equal(0, tunnels.OpenSessionCount);
        // Told straight away when asked after the fact.
        a.WhenLost(() => told.Add("late"));
        Assert.Contains("late", told);

        await using var fresh = await Open(tunnels, info);
        Assert.Equal(2, cli.Sessions.Count);
        Assert.True(fresh.IsAlive);

        await a.DisposeAsync();
        await b.DisposeAsync();
        Assert.Equal(3, told.Count);   // disposing a lost lease tells nobody again
        Assert.False(cli.Sessions[1].Disposed);
    }

    [Fact]
    public async Task Ending_a_session_ourselves_is_not_a_loss()
    {
        var cli = new FakeAwsCli();
        var tunnels = new AwsTunnels(cli);
        var handle = await Open(tunnels, Conn());
        var told = 0;
        handle.WhenLost(() => told++);

        await handle.DisposeAsync();   // kills the tree, which completes the session's Exited

        Assert.True(cli.Sessions[0].Disposed);
        Assert.Equal(0, told);
        Assert.False(handle.IsAlive);
    }

    // ---- a failed first attempt ---------------------------------------------------------------------

    [Fact]
    public async Task A_failed_start_with_a_working_identity_is_retried_once_with_a_fresh_lookup()
    {
        var cli = new FakeAwsCli();
        cli.Starts.Enqueue(new AwsCliProblem(AwsCliProblemKind.Other, "port already in use"));
        var notices = new List<string>();
        var tunnels = new AwsTunnels(cli) { Notice = notices.Add };

        await using var handle = await Open(tunnels, Conn());

        Assert.Equal(["lookup", "session", "identity", "lookup", "session"], cli.Steps);
        Assert.True(handle.IsAlive);
        Assert.True(cli.Sessions[0].Disposed);    // the failed one is not left running
        Assert.False(cli.Sessions[1].Disposed);
        Assert.Empty(notices);          // identity was fine: nobody is told to sign in
        Assert.Equal(0, cli.Count("login"));
    }

    [Fact]
    public async Task A_second_failure_is_reported_as_it_is_with_the_scrubbed_cause_and_nothing_more_is_tried()
    {
        var cli = new FakeAwsCli();
        cli.Starts.Enqueue(new AwsCliProblem(AwsCliProblemKind.Other, "first"));
        cli.Starts.Enqueue(new AwsCliProblem(AwsCliProblemKind.Other, "lookup db.internal on 10.0.0.2:53: no such host"));
        var tunnels = new AwsTunnels(cli);

        var ex = await Assert.ThrowsAsync<ConnectionFailedException>(() => Open(tunnels, Conn()));

        Assert.Equal(
            "AWS Session Manager for 'orders': The session did not start: lookup db.internal on 10.0.0.2:53: no such host",
            ex.Message);
        Assert.Equal(["lookup", "session", "identity", "lookup", "session"], cli.Steps);
        Assert.All(cli.Sessions, s => Assert.True(s.Disposed));
        Assert.Equal(0, tunnels.OpenSessionCount);
        Assert.False(ex.Declined);
    }

    [Fact]
    public async Task A_failed_start_forgets_the_cached_bastion_so_the_next_connect_looks_it_up_again()
    {
        var cli = new FakeAwsCli();
        var tunnels = new AwsTunnels(cli);
        var info = Conn();
        await (await Open(tunnels, info)).DisposeAsync();
        Assert.Equal(1, cli.Count("lookup"));

        // The cached instance was replaced: the start fails, the retry finds the new one.
        cli.Starts.Enqueue(new AwsCliProblem(AwsCliProblemKind.Other, "i-0aaa is not connected."));
        cli.Lookups.Enqueue(new BastionLookup.Found("i-0bbb"));
        await using var handle = await Open(tunnels, info);

        Assert.Equal(["lookup", "session", "session", "identity", "lookup", "session"], cli.Steps);
        Assert.EndsWith("session i-0bbb db.internal:5432 -> " + handle.LocalPort, cli.Calls[^1]);
    }

    [Theory]
    [InlineData("TimedOut", null, "The session did not come up within 30 s.")]
    [InlineData("Other", null, "The session did not start.")]
    [InlineData("Other", "boom", "The session did not start: boom")]
    public async Task A_session_that_fails_twice_says_how(string kind, string? detail, string sentence)
    {
        var problem = new AwsCliProblem(Enum.Parse<AwsCliProblemKind>(kind), detail);
        var cli = new FakeAwsCli();
        cli.Starts.Enqueue(problem);
        cli.Starts.Enqueue(problem);
        var tunnels = new AwsTunnels(cli);

        var ex = await Assert.ThrowsAsync<ConnectionFailedException>(() => Open(tunnels, Conn()));

        Assert.Equal("AWS Session Manager for 'orders': " + sentence, ex.Message);
    }

    [Fact]
    public async Task A_lookup_that_fails_twice_is_its_own_sentence_and_not_the_no_instance_one()
    {
        var cli = new FakeAwsCli();
        cli.Lookups.Enqueue(new BastionLookup.Failed(new AwsCliProblem(AwsCliProblemKind.Other, "UnauthorizedOperation")));
        cli.Lookups.Enqueue(new BastionLookup.Failed(new AwsCliProblem(AwsCliProblemKind.Other, "UnauthorizedOperation")));
        var tunnels = new AwsTunnels(cli);

        var ex = await Assert.ThrowsAsync<ConnectionFailedException>(() => Open(tunnels, Conn()));

        Assert.Equal("AWS Session Manager for 'orders': The bastion lookup failed: UnauthorizedOperation", ex.Message);
        Assert.Equal(["lookup", "identity", "lookup"], cli.Steps);
        Assert.Empty(cli.Sessions);
    }

    // ---- failures another try cannot change: no identity check, no login, no stamp -----------------------

    [Theory]
    [InlineData("prod", "No running instance has the tags Name=db-bastion and Environment=prod.")]
    [InlineData(null, "No running instance has the tag Name=db-bastion.")]
    public async Task No_matching_instance_names_the_tag_values_and_starts_nothing(string? environment, string sentence)
    {
        var cli = new FakeAwsCli();
        cli.Lookups.Enqueue(new BastionLookup.NoneMatched());
        var cooldown = new FakeAwsLoginCooldown();
        var tunnels = new AwsTunnels(cli) { Cooldown = cooldown };

        var ex = await Assert.ThrowsAsync<ConnectionFailedException>(
            () => Open(tunnels, Conn(tunnel: Tunnel with { BastionEnvironment = environment })));

        Assert.Equal("AWS Session Manager for 'orders': " + sentence, ex.Message);
        Assert.Equal(["lookup"], cli.Steps);
        Assert.Empty(cooldown.Stamps);
    }

    public static TheoryData<string, string> SettledProblems => new()
    {
        { "CliNotFound", "The AWS CLI (the aws command) was not found or could not be started. Bearing needs AWS CLI v2." },
        { "PluginNotFound", "The Session Manager plugin for the AWS CLI is not installed." },
        { "ProfileNotFound", "There is no AWS profile named 'prod'." },
        { "RegionMissing", "Profile 'prod' has no region. Set Region on the connection's Tunnel tab." },
    };

    [Theory]
    [MemberData(nameof(SettledProblems))]
    public async Task A_settled_problem_at_the_lookup_is_its_own_sentence_with_no_retry_and_no_login(
        string kind, string sentence)
    {
        var cli = new FakeAwsCli();
        // The detail is CLI text: these sentences are built from the settings alone and must not carry it.
        cli.Lookups.Enqueue(new BastionLookup.Failed(
            new AwsCliProblem(Enum.Parse<AwsCliProblemKind>(kind), "CLI-TEXT-MUST-NOT-SHOW")));
        var cooldown = new FakeAwsLoginCooldown();
        var notices = new List<string>();
        var tunnels = new AwsTunnels(cli) { Cooldown = cooldown, Notice = notices.Add };

        var ex = await Assert.ThrowsAsync<ConnectionFailedException>(() => Open(tunnels, Conn()));

        Assert.Equal("AWS Session Manager for 'orders': " + sentence, ex.Message);
        Assert.Equal(["lookup"], cli.Steps);
        Assert.Empty(cooldown.Stamps);
        Assert.Empty(notices);
    }

    [Theory]
    [MemberData(nameof(SettledProblems))]
    public async Task A_settled_problem_at_the_session_start_is_the_same_sentence(string kind, string sentence)
    {
        var cli = new FakeAwsCli();
        cli.Starts.Enqueue(new AwsCliProblem(Enum.Parse<AwsCliProblemKind>(kind)));
        var tunnels = new AwsTunnels(cli);

        var ex = await Assert.ThrowsAsync<ConnectionFailedException>(() => Open(tunnels, Conn()));

        Assert.Equal("AWS Session Manager for 'orders': " + sentence, ex.Message);
        Assert.Equal(["lookup", "session"], cli.Steps);
    }

    /// <summary>No network is not an expired login: an identity check that got no answer — or could not be
    /// run — must not open the browser, show the notice or start a cooldown, whatever kind of profile it is.</summary>
    [Theory]
    [InlineData("TimedOut", "The identity check did not answer within 30 s.")]
    [InlineData("CliNotFound", "The AWS CLI (the aws command) was not found or could not be started. Bearing needs AWS CLI v2.")]
    [InlineData("ProfileNotFound", "There is no AWS profile named 'prod'.")]
    [InlineData("RegionMissing", "Profile 'prod' has no region. Set Region on the connection's Tunnel tab.")]
    public async Task An_identity_check_that_gave_no_answer_is_not_a_refused_identity(string kind, string sentence)
    {
        var cli = new FakeAwsCli { IdentityProblem = new AwsCliProblem(Enum.Parse<AwsCliProblemKind>(kind)) };
        cli.Starts.Enqueue(new AwsCliProblem(AwsCliProblemKind.Other, "could not reach the endpoint"));
        var cooldown = new FakeAwsLoginCooldown();
        var notices = new List<string>();
        var tunnels = new AwsTunnels(cli) { Cooldown = cooldown, Notice = notices.Add };

        var ex = await Assert.ThrowsAsync<ConnectionFailedException>(() => Open(tunnels, Conn(), userAsked: true));

        Assert.Equal("AWS Session Manager for 'orders': " + sentence, ex.Message);
        Assert.Equal(["lookup", "session", "identity"], cli.Steps);
        Assert.Empty(notices);
        Assert.Empty(cooldown.Calls);
    }

    // ---- login: SSO profiles only, one at a time, and the cooldown ---------------------------------------

    /// <summary>A CLI whose first start fails and whose identity is refused until a login has succeeded.</summary>
    private static FakeAwsCli Expired(bool loginWorks = true)
    {
        var cli = new FakeAwsCli { LoginWorks = loginWorks };
        cli.Starts.Enqueue(new AwsCliProblem(AwsCliProblemKind.Other, "ExpiredTokenException SECRET-CLI-TEXT"));
        cli.IdentityRefusedUntilLogin = true;
        return cli;
    }

    [Fact]
    public async Task A_refused_identity_on_an_sso_profile_gets_one_notice_one_login_and_one_retry()
    {
        var cli = Expired();
        var cooldown = new FakeAwsLoginCooldown();
        var notices = new List<string>();
        var tunnels = new AwsTunnels(cli) { Cooldown = cooldown, Notice = notices.Add };

        await using var handle = await Open(tunnels, Conn());

        Assert.Equal(["lookup", "session", "identity", "sso?", "login", "lookup", "session"], cli.Steps);
        Assert.Equal(["AWS login needed for profile 'prod' — continue in the browser tab that just opened."], notices);
        Assert.True(handle.IsAlive);
        Assert.Empty(cooldown.Stamps);
    }

    [Fact]
    public async Task A_profile_with_no_sso_settings_is_never_sent_to_a_login()
    {
        var cli = Expired();
        cli.HasSso = false;
        var cooldown = new FakeAwsLoginCooldown();
        var notices = new List<string>();
        var tunnels = new AwsTunnels(cli) { Cooldown = cooldown, Notice = notices.Add };

        // Not even when the user asked: there is nothing a browser sign-in could renew.
        var ex = await Assert.ThrowsAsync<ConnectionFailedException>(() => Open(tunnels, Conn(), userAsked: true));

        Assert.Equal(
            "AWS Session Manager for 'orders': AWS refused the credentials of profile 'prod'. It has no SSO settings, "
            + "so Bearing cannot renew it by signing in.",
            ex.Message);
        Assert.Equal(["lookup", "session", "identity", "sso?"], cli.Steps);
        Assert.Empty(notices);
        Assert.Empty(cooldown.Stamps);
        Assert.Empty(cooldown.Calls);
    }

    [Fact]
    public async Task Two_connects_that_both_need_a_login_run_one()
    {
        var cli = Expired();
        // The second connect's first start fails too; both retries then find the queue empty (= ready).
        cli.Starts.Enqueue(new AwsCliProblem(AwsCliProblemKind.Other, "expired"));
        cli.LoginGate = new TaskCompletionSource();
        var notices = new List<string>();
        var tunnels = new AwsTunnels(cli) { Notice = notices.Add };

        var first = Open(tunnels, Conn());
        await cli.WaitForAsync("login");
        // Its identity is refused too (no login has finished), so it queues behind the one that is running.
        var second = Open(tunnels, Conn());
        await cli.WaitForAsync("sso?", count: 2);
        await Task.Delay(50);
        Assert.False(first.IsCompleted);
        Assert.False(second.IsCompleted);
        Assert.Equal(1, cli.Count("login"));

        cli.LoginGate.SetResult();
        await using var a = await first;
        await using var b = await second;

        Assert.Equal(1, cli.Count("login"));
        Assert.Single(notices);
    }

    [Fact]
    public async Task A_failed_login_stamps_the_profile_and_says_which_command_signs_in()
    {
        var cli = Expired(loginWorks: false);
        var cooldown = new FakeAwsLoginCooldown();
        var tunnels = new AwsTunnels(cli, () => T0) { Cooldown = cooldown };

        var ex = await Assert.ThrowsAsync<ConnectionFailedException>(() => Open(tunnels, Conn()));

        Assert.Equal(
            "AWS Session Manager for 'orders': The AWS login for profile 'prod' did not complete. To sign in, run: "
            + "aws sso login --profile prod",
            ex.Message);
        Assert.Equal(new Dictionary<string, DateTimeOffset> { ["prod"] = T0 }, cooldown.Stamps);
        Assert.Equal(["lookup", "session", "identity", "sso?", "login"], cli.Steps);   // no retry after a failed login
    }

    [Fact]
    public async Task Inside_the_cooldown_an_automatic_connect_runs_no_login_and_a_connect_the_user_asked_for_does()
    {
        var now = T0;
        var cli = Expired();
        var cooldown = new FakeAwsLoginCooldown();
        cooldown.Stamps["prod"] = T0;
        var notices = new List<string>();
        var tunnels = new AwsTunnels(cli, () => now) { Cooldown = cooldown, Notice = notices.Add };

        now = T0.AddMinutes(2).AddSeconds(30);
        var ex = await Assert.ThrowsAsync<ConnectionFailedException>(() => Open(tunnels, Conn()));

        Assert.Equal(
            "AWS Session Manager for 'orders': AWS login needed for profile 'prod'. An automatic login failed a moment "
            + "ago, so Bearing will not open the browser again for about 3 minutes. To sign in now, run: "
            + "aws sso login --profile prod",
            ex.Message);
        Assert.Equal(0, cli.Count("login"));
        Assert.Empty(notices);
        Assert.Equal(T0, cooldown.Stamps["prod"]);   // an automatic connect inside the cooldown does not extend it

        // The user asked (Test, Connect): the browser may open, and a success clears the stamp.
        cli.Starts.Enqueue(new AwsCliProblem(AwsCliProblemKind.Other, "expired"));
        await using var handle = await Open(tunnels, Conn(), userAsked: true);

        Assert.Equal(1, cli.Count("login"));
        Assert.Single(notices);
        Assert.Empty(cooldown.Stamps);
    }

    [Theory]
    [InlineData(5 * 60, true)]       // exactly five minutes old: over
    [InlineData(5 * 60 - 1, false)]  // one second short
    [InlineData(-1, true)]           // a stamp in the future is expired, never a cooldown that outlasts its time
    [InlineData(-3600, true)]
    public async Task A_stamp_counts_for_five_minutes_and_one_in_the_future_does_not_count(int ageSeconds, bool loginRuns)
    {
        var cli = Expired();
        var cooldown = new FakeAwsLoginCooldown();
        cooldown.Stamps["prod"] = T0;
        var tunnels = new AwsTunnels(cli, () => T0.AddSeconds(ageSeconds)) { Cooldown = cooldown };

        if (loginRuns)
        {
            await using var handle = await Open(tunnels, Conn());
            Assert.Equal(1, cli.Count("login"));
        }
        else
        {
            await Assert.ThrowsAsync<ConnectionFailedException>(() => Open(tunnels, Conn()));
            Assert.Equal(0, cli.Count("login"));
        }
    }

    [Fact]
    public async Task The_cooldown_is_per_profile_and_is_kept_in_memory_when_no_store_is_set()
    {
        var cli = Expired(loginWorks: false);
        var tunnels = new AwsTunnels(cli, () => T0);
        await Assert.ThrowsAsync<ConnectionFailedException>(() => Open(tunnels, Conn()));
        Assert.Equal(1, cli.Count("login"));

        // The same profile again: no second login.
        cli.Starts.Enqueue(new AwsCliProblem(AwsCliProblemKind.Other, "expired"));
        var again = await Assert.ThrowsAsync<ConnectionFailedException>(() => Open(tunnels, Conn()));
        Assert.Contains("will not open the browser again", again.Message);
        Assert.Equal(1, cli.Count("login"));

        // Another profile is not held back by it.
        cli.Starts.Enqueue(new AwsCliProblem(AwsCliProblemKind.Other, "expired"));
        await Assert.ThrowsAsync<ConnectionFailedException>(
            () => Open(tunnels, Conn(tunnel: Tunnel with { Profile = "staging" })));
        Assert.Equal(2, cli.Count("login"));
    }

    [Fact]
    public async Task Cancelling_a_connect_during_the_login_stops_it_and_stamps_nothing()
    {
        var cli = Expired();
        cli.LoginGate = new TaskCompletionSource();
        var cooldown = new FakeAwsLoginCooldown();
        var tunnels = new AwsTunnels(cli) { Cooldown = cooldown };
        using var cts = new CancellationTokenSource();

        var connect = Open(tunnels, Conn(), ct: cts.Token);
        await cli.WaitForAsync("login");
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connect);
        Assert.Empty(cooldown.Stamps);
        Assert.Empty(cooldown.Calls);
        Assert.All(cli.Sessions, s => Assert.True(s.Disposed));
    }

    [Fact]
    public async Task Cancelling_while_the_session_is_coming_up_ends_it()
    {
        var cli = new FakeAwsCli { StartGate = new TaskCompletionSource() };
        var tunnels = new AwsTunnels(cli);
        using var cts = new CancellationTokenSource();

        var connect = Open(tunnels, Conn(), ct: cts.Token);
        await cli.WaitForAsync("session");
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connect);
        Assert.True(cli.Sessions[0].Disposed);
        Assert.Equal(0, tunnels.OpenSessionCount);
    }

    /// <summary>Sign-in sentences are built from the profile name alone (§1.9c): whatever the CLI said about
    /// the identity or the failed start has no way into them.</summary>
    [Theory]
    [InlineData(true, false)]   // SSO profile, login fails
    [InlineData(false, true)]   // stored-key profile
    public async Task A_sign_in_sentence_carries_no_cli_text(bool hasSso, bool loginWorks)
    {
        var cli = Expired(loginWorks);
        cli.HasSso = hasSso;
        cli.IdentityDetail = "AKIAIOSFODNN7EXAMPLE SECRET-CLI-TEXT";
        var tunnels = new AwsTunnels(cli);

        var ex = await Assert.ThrowsAsync<ConnectionFailedException>(() => Open(tunnels, Conn()));

        Assert.DoesNotContain("SECRET-CLI-TEXT", ex.Message);
        Assert.DoesNotContain("AKIA", ex.Message);
        Assert.DoesNotContain("ExpiredToken", ex.Message);
        Assert.Contains("profile 'prod'", ex.Message);
    }

    [Fact]
    public async Task The_login_output_goes_only_to_the_sink_a_host_set_for_it()
    {
        var cli = Expired();
        cli.LoginLines = ["Attempting to automatically open the SSO authorization page", "https://device.sso.example/ ABCD-EFGH"];
        var notices = new List<string>();
        var output = new List<string>();
        var tunnels = new AwsTunnels(cli) { Notice = notices.Add, LoginOutput = output.Add };

        await (await Open(tunnels, Conn())).DisposeAsync();

        Assert.Equal(cli.LoginLines, output);
        Assert.Single(notices);
        Assert.DoesNotContain(notices, n => n.Contains("device.sso"));

        // The app sets no sink for the lines: they go nowhere.
        var app = Expired();
        app.LoginLines = cli.LoginLines;
        var appNotices = new List<string>();
        await (await Open(new AwsTunnels(app) { Notice = appNotices.Add }, Conn())).DisposeAsync();
        Assert.Single(appNotices);
    }

    // ---- the connect recipe ------------------------------------------------------------------------

    private static CredentialResolver Resolver(FakeAwsCli cli)
        => new(() => null, null, new ThrowingEntraTokens(), cli);

    [Fact]
    public async Task The_recipe_routes_an_aws_tunnel_to_the_forward_target_and_refuses_what_it_cannot_route()
    {
        var cli = new FakeAwsCli();
        var providers = new ProviderRegistry();
        var info = Conn() with { ProviderId = "sqlserver", Host = " sql01 ", Port = 0 };

        await using var tunnel = await ConnectionFactoryBuilder.RouteAsync(Resolver(cli), providers.Get("sqlserver"), info, default);

        // Port 0 is the engine's declared default; the host is trimmed.
        Assert.StartsWith("session i-0aaa sql01:1433 -> ", cli.Calls[^1]);
        Assert.IsType<AwsTunnelHandle>(tunnel);

        var named = await Assert.ThrowsAsync<ConnectionFailedException>(() => ConnectionFactoryBuilder.RouteAsync(
            Resolver(cli), providers.Get("sqlserver"), info with { Host = @"sql01\SALES" }, default));
        Assert.Contains("can't be reached through an AWS Session Manager tunnel", named.Message);

        var nobody = await Assert.ThrowsAsync<ConnectionFailedException>(
            () => ConnectionFactoryBuilder.RouteAsync(null, providers.Get("sqlserver"), info, default));
        Assert.Equal("'orders' needs an AWS Session Manager tunnel, and nothing here can open one.", nobody.Message);
    }

    [Fact]
    public async Task A_connection_naming_both_tunnels_is_refused_and_neither_is_opened()
    {
        var cli = new FakeAwsCli();
        var info = Conn() with { SshTunnel = new SshTunnel { Host = "bastion", User = "u" } };

        var ex = await Assert.ThrowsAsync<ConnectionFailedException>(() => ConnectionFactoryBuilder.RouteAsync(
            Resolver(cli), new ProviderRegistry().Get("postgres"), info, default));

        Assert.Equal(
            "'orders' names both an SSH tunnel and an AWS Session Manager tunnel. Remove one of them from the connection.",
            ex.Message);
        Assert.Empty(cli.Calls);
    }

    [Fact]
    public async Task An_engine_that_cannot_be_tunnelled_refuses_an_aws_tunnel_in_its_own_words()
    {
        var cli = new FakeAwsCli();
        var info = Conn() with { ProviderId = "dynamodb", Host = "eu-west-1", Port = 0 };

        var ex = await Assert.ThrowsAsync<ConnectionFailedException>(() => ConnectionFactoryBuilder.RouteAsync(
            Resolver(cli), new ProviderRegistry().Get("dynamodb"), info, default));

        Assert.Contains("'orders' names an AWS Session Manager tunnel, which Amazon DynamoDB connections can't use", ex.Message);
        Assert.Empty(cli.Calls);
    }
    // ---- a Host that is an EC2 Name tag: looked up at every session start ---------------------------------

    private static readonly AwsTunnel ByTag = Tunnel with { HostIsNameTag = true };

    private static ConnectionInfo TagConn(Guid? id = null) => Conn(id, ByTag) with { Host = "db-server" };

    private static Task<AwsTunnelHandle> OpenByTag(AwsTunnels tunnels, ConnectionInfo info, bool userAsked = false,
        bool ownSession = false)
        => tunnels.OpenAsync(info, "db-server", 5432, userAsked, default, ownSession);

    [Fact]
    public async Task A_host_that_is_a_name_tag_is_looked_up_and_the_session_forwards_to_the_instances_private_address()
    {
        var cli = new FakeAwsCli();
        var tunnels = new AwsTunnels(cli, freePort: () => 40001);

        await using var handle = await OpenByTag(tunnels, TagConn());

        Assert.Equal(["lookup", "server db-server", "session i-0aaa 10.0.0.5:5432 -> 40001"], cli.Calls);
        Assert.Equal(new TunnelEndpoint("127.0.0.1", 40001), handle.Endpoint);
        // The server lookup runs under the tunnel's own profile and region, like the other two calls.
        Assert.All(cli.SeenTunnels, seen => Assert.Equal(ByTag, seen));
    }

    [Fact]
    public async Task Without_the_lookup_host_is_used_as_written_and_no_server_is_asked_for()
    {
        var cli = new FakeAwsCli();
        var tunnels = new AwsTunnels(cli, freePort: () => 40001);

        await using var handle = await tunnels.OpenAsync(Conn() with { Host = "db-server" }, "db-server", 5432, false, default);

        Assert.Equal(["lookup", "session i-0aaa db-server:5432 -> 40001"], cli.Calls);
    }

    [Fact]
    public async Task Leases_of_one_session_share_one_lookup_and_a_new_session_looks_the_server_up_again()
    {
        var cli = new FakeAwsCli();
        cli.Servers.Enqueue(new ServerLookup.Found("10.0.0.5"));
        // The instance was replaced between the two sessions.
        cli.Servers.Enqueue(new ServerLookup.Found("10.0.0.9"));
        var tunnels = new AwsTunnels(cli, freePort: () => 40001);
        var info = TagConn();

        var first = await OpenByTag(tunnels, info with { Database = "app" });
        var second = await OpenByTag(tunnels, info with { Database = "reporting" });
        var reader = await OpenByTag(tunnels, info);
        Assert.Single(cli.Sessions);
        Assert.Equal(1, cli.Count("server"));

        await first.DisposeAsync();
        await second.DisposeAsync();
        await reader.DisposeAsync();
        await using var again = await OpenByTag(tunnels, info);

        // The bastion's id is cached for the process; the server's address never is.
        Assert.Equal(1, cli.Count("lookup"));
        Assert.Equal(2, cli.Count("server"));
        Assert.Equal("session i-0aaa 10.0.0.9:5432 -> 40001", cli.Calls[^1]);
    }

    /// <summary>The first attempt found an address and its session did not start; by the retry the instance
    /// had been replaced. The retry asks again and forwards to what it is told now — never to what the first
    /// attempt found.</summary>
    [Fact]
    public async Task The_retry_after_a_failed_session_start_looks_the_server_up_again_and_uses_the_new_address()
    {
        var cli = new FakeAwsCli();
        cli.Servers.Enqueue(new ServerLookup.Found("10.0.0.5"));
        cli.Servers.Enqueue(new ServerLookup.Found("10.0.0.9"));
        cli.Starts.Enqueue(new AwsCliProblem(AwsCliProblemKind.Other, "could not reach the target"));
        var tunnels = new AwsTunnels(cli, freePort: () => 40001);

        await using var handle = await OpenByTag(tunnels, TagConn());

        Assert.Equal(["lookup", "server", "session", "identity", "lookup", "server", "session"], cli.Steps);
        Assert.Equal("session i-0aaa 10.0.0.5:5432 -> 40001", cli.Calls[2]);
        Assert.Equal("session i-0aaa 10.0.0.9:5432 -> 40001", cli.Calls[^1]);
    }

    [Fact]
    public async Task The_same_host_text_read_as_a_tag_and_read_as_a_host_never_share_a_session()
    {
        var cli = new FakeAwsCli();
        var tunnels = new AwsTunnels(cli);
        var id = Guid.NewGuid();

        await using var byTag = await OpenByTag(tunnels, TagConn(id));
        await using var literal = await tunnels.OpenAsync(Conn(id) with { Host = "db-server" }, "db-server", 5432, false, default);

        Assert.Equal(2, cli.Sessions.Count);
        Assert.Equal(1, cli.Count("server"));
    }

    [Fact]
    public async Task The_dialogs_test_looks_the_server_up_for_its_own_session()
    {
        var cli = new FakeAwsCli();
        var tunnels = new AwsTunnels(cli, freePort: () => 40001);

        await using var handle = await OpenByTag(tunnels, TagConn(), userAsked: true, ownSession: true);

        Assert.Equal(["lookup", "server db-server", "session i-0aaa 10.0.0.5:5432 -> 40001"], cli.Calls);
        Assert.Equal(0, tunnels.OpenSessionCount);
    }

    public static TheoryData<string, string> ServerAnswers => new()
    {
        { "none", "No running instance has the tag Name=db-server. Host is looked up as an EC2 Name tag for this connection." },
        {
            "several",
            "3 running instances have the tag Name=db-server, and Bearing does not pick one. Use a Name tag only one "
            + "running instance has, or turn the lookup off and give the server's address."
        },
        { "no address", "The running instance with the tag Name=db-server has no private IPv4 address." },
    };

    /// <summary>The lookup answered, so nothing is wrong with the login: no identity check, no browser, no
    /// cooldown — and no session, least of all one to an instance picked from several.</summary>
    [Theory]
    [MemberData(nameof(ServerAnswers))]
    public async Task A_server_lookup_that_answers_without_one_address_is_its_own_sentence_and_starts_nothing(
        string answer, string sentence)
    {
        var cli = new FakeAwsCli();
        cli.Servers.Enqueue(answer switch
        {
            "none" => new ServerLookup.NoneMatched(),
            "several" => new ServerLookup.SeveralMatched(3),
            _ => new ServerLookup.NoAddress(),
        });
        var cooldown = new FakeAwsLoginCooldown();
        var notices = new List<string>();
        var tunnels = new AwsTunnels(cli) { Cooldown = cooldown, Notice = notices.Add };

        var ex = await Assert.ThrowsAsync<ConnectionFailedException>(() => OpenByTag(tunnels, TagConn(), userAsked: true));

        Assert.Equal("AWS Session Manager for 'orders': " + sentence, ex.Message);
        Assert.Equal(["lookup", "server"], cli.Steps);
        Assert.Empty(cli.Sessions);
        Assert.Empty(notices);
        Assert.Empty(cooldown.Calls);
        Assert.Equal(0, tunnels.OpenSessionCount);
    }

    [Fact]
    public async Task A_server_lookup_whose_call_fails_on_an_sso_profile_gets_one_login_and_a_retry_that_looks_up_again()
    {
        var cli = new FakeAwsCli { IdentityRefusedUntilLogin = true };
        cli.Servers.Enqueue(new ServerLookup.Failed(new AwsCliProblem(AwsCliProblemKind.Other, "ExpiredTokenException SECRET-CLI-TEXT")));
        var cooldown = new FakeAwsLoginCooldown();
        var notices = new List<string>();
        var tunnels = new AwsTunnels(cli, freePort: () => 40001) { Cooldown = cooldown, Notice = notices.Add };

        await using var handle = await OpenByTag(tunnels, TagConn());

        Assert.Equal(["lookup", "server", "identity", "sso?", "login", "lookup", "server", "session"], cli.Steps);
        Assert.Equal("session i-0aaa 10.0.0.5:5432 -> 40001", cli.Calls[^1]);
        Assert.Single(notices);
        Assert.Empty(cooldown.Stamps);
    }

    [Fact]
    public async Task A_server_lookup_whose_call_fails_on_a_stored_key_profile_is_never_sent_to_a_login()
    {
        var cli = new FakeAwsCli { IdentityRefusedUntilLogin = true, HasSso = false };
        cli.Servers.Enqueue(new ServerLookup.Failed(new AwsCliProblem(AwsCliProblemKind.Other, "ExpiredTokenException SECRET-CLI-TEXT")));
        var cooldown = new FakeAwsLoginCooldown();
        var tunnels = new AwsTunnels(cli) { Cooldown = cooldown };

        var ex = await Assert.ThrowsAsync<ConnectionFailedException>(() => OpenByTag(tunnels, TagConn(), userAsked: true));

        Assert.Equal(
            "AWS Session Manager for 'orders': AWS refused the credentials of profile 'prod'. It has no SSO settings, "
            + "so Bearing cannot renew it by signing in.",
            ex.Message);
        Assert.Equal(["lookup", "server", "identity", "sso?"], cli.Steps);
        Assert.Empty(cooldown.Calls);
    }

    /// <summary>The identity is fine, so the call is tried once more — with a fresh lookup — and what the second
    /// failure says is shown: a timeout in its own words, anything else with the scrubbed cause.</summary>
    [Theory]
    [InlineData("TimedOut", null, "The server lookup did not answer within 30 s.")]
    [InlineData("Other", "UnauthorizedOperation: not authorized to perform ec2:DescribeInstances", "The server lookup failed: UnauthorizedOperation: not authorized to perform ec2:DescribeInstances")]
    [InlineData("Other", null, "The server lookup failed.")]
    public async Task A_server_lookup_that_keeps_failing_with_a_good_identity_says_what_failed(
        string kind, string? detail, string sentence)
    {
        var cli = new FakeAwsCli();
        var problem = new AwsCliProblem(Enum.Parse<AwsCliProblemKind>(kind), detail);
        cli.Servers.Enqueue(new ServerLookup.Failed(problem));
        cli.Servers.Enqueue(new ServerLookup.Failed(problem));
        var cooldown = new FakeAwsLoginCooldown();
        var tunnels = new AwsTunnels(cli) { Cooldown = cooldown };

        var ex = await Assert.ThrowsAsync<ConnectionFailedException>(() => OpenByTag(tunnels, TagConn()));

        Assert.Equal("AWS Session Manager for 'orders': " + sentence, ex.Message);
        Assert.Equal(["lookup", "server", "identity", "lookup", "server"], cli.Steps);
        Assert.Empty(cli.Sessions);
        Assert.Empty(cooldown.Calls);
    }

    // ---- the recipe: what a Name tag in Host cannot be ----------------------------------------------------

    [Fact]
    public async Task The_recipe_hands_the_trimmed_host_to_the_lookup_as_the_tag()
    {
        var cli = new FakeAwsCli();
        var info = TagConn() with { ProviderId = "sqlserver", Host = " db-server ", Port = 0 };

        await using var tunnel = await ConnectionFactoryBuilder.RouteAsync(
            Resolver(cli), new ProviderRegistry().Get("sqlserver"), info, default);

        Assert.NotNull(tunnel);
        Assert.Equal(["lookup", "server", "session"], cli.Steps);
        Assert.Equal("server db-server", cli.Calls[1]);
        // Port 0 is the engine's declared default, as for a Host used as written.
        Assert.Contains(" 10.0.0.5:1433 -> ", cli.Calls[^1]);
    }

    public static TheoryData<string, string, string> UnusableNameTags => new()
    {
        {
            "elasticsearch", "db-server",
            "'orders' looks its Host up as an EC2 Name tag, which Elasticsearch connections can't use through a tunnel: "
            + "they need the server's own host name for the certificate and the request. Turn the lookup off and give the host."
        },
        {
            "opensearch", "db-server",
            "'orders' looks its Host up as an EC2 Name tag, which OpenSearch connections can't use through a tunnel: "
            + "they need the server's own host name for the certificate and the request. Turn the lookup off and give the host."
        },
        { "postgres", "   ", "'orders' looks its Host up as an EC2 Name tag, and Host is blank." },
        {
            "postgres", "db-a,db-b",
            "'orders' looks its Host up as an EC2 Name tag, and a Name tag holding a comma can't be looked up."
        },
    };

    [Theory]
    [MemberData(nameof(UnusableNameTags))]
    public async Task A_name_tag_that_cannot_be_looked_up_is_refused_before_any_aws_call(
        string providerId, string host, string sentence)
    {
        var cli = new FakeAwsCli();
        var info = TagConn() with { ProviderId = providerId, Host = host };

        var ex = await Assert.ThrowsAsync<ConnectionFailedException>(() => ConnectionFactoryBuilder.RouteAsync(
            Resolver(cli), new ProviderRegistry().Get(providerId), info, default));

        Assert.Equal(sentence, ex.Message);
        Assert.Empty(cli.Calls);
    }

    /// <summary>The rule has one copy and two readers. Every flaw it can name must be a shown problem in the
    /// dialog and a refusal at connect — a flaw added later with no sample here fails this test first.</summary>
    [Fact]
    public async Task Every_flaw_the_name_tag_rule_can_name_is_a_problem_in_the_dialog_and_a_refusal_at_connect()
    {
        var samples = new Dictionary<AwsTunnels.NameTagFlaw, string>
        {
            [AwsTunnels.NameTagFlaw.Blank] = "  ",
            [AwsTunnels.NameTagFlaw.Comma] = "db-a,db-b",
        };

        foreach (var flaw in Enum.GetValues<AwsTunnels.NameTagFlaw>())
        {
            Assert.True(samples.TryGetValue(flaw, out var host), $"No sample Host for {flaw}.");
            Assert.Equal(flaw, AwsTunnels.FlawInNameTag(host));

            Assert.NotNull(Bearing.App.Connections.AwsTunnelForm.Problem(ByTag, host));

            var cli = new FakeAwsCli();
            await Assert.ThrowsAsync<ConnectionFailedException>(() => ConnectionFactoryBuilder.RouteAsync(
                Resolver(cli), new ProviderRegistry().Get("postgres"), TagConn() with { Host = host! }, default));
            Assert.Empty(cli.Calls);
        }

        // And what the rule passes, both readers pass.
        Assert.Null(AwsTunnels.FlawInNameTag("db-server"));
        Assert.Null(Bearing.App.Connections.AwsTunnelForm.Problem(ByTag, "db-server"));
    }

    /// <summary>Only the engines whose tunnel factory keeps the real host answer the flag; with the lookup off
    /// they are routed as before.</summary>
    [Fact]
    public async Task Only_an_engine_that_uses_the_host_name_through_a_tunnel_refuses_the_lookup()
    {
        var providers = new ProviderRegistry();
        Assert.False(providers.Get("postgres").TunnelUsesHostName);
        Assert.False(providers.Get("sqlserver").TunnelUsesHostName);
        Assert.False(providers.Get("mysql").TunnelUsesHostName);
        Assert.True(providers.Get("elasticsearch").TunnelUsesHostName);
        Assert.True(providers.Get("opensearch").TunnelUsesHostName);

        var cli = new FakeAwsCli();
        var literal = Conn() with { ProviderId = "elasticsearch", Host = "search.internal", Port = 9200 };
        await using var tunnel = await ConnectionFactoryBuilder.RouteAsync(
            Resolver(cli), providers.Get("elasticsearch"), literal, default);

        Assert.Equal(["lookup", "session"], cli.Steps);
    }

    /// <summary>A backslash in Host names a SQL Server instance only when Host is a host: as a tag it is a
    /// character of the tag, and what the lookup makes of it is the lookup's answer.</summary>
    [Fact]
    public async Task A_backslash_in_a_name_tag_is_not_refused_as_a_named_instance()
    {
        var cli = new FakeAwsCli();
        var providers = new ProviderRegistry();
        var info = TagConn() with { ProviderId = "sqlserver", Host = @"db\server", Port = 1433 };

        await using var tunnel = await ConnectionFactoryBuilder.RouteAsync(Resolver(cli), providers.Get("sqlserver"), info, default);
        var refused = await Assert.ThrowsAsync<ConnectionFailedException>(() => ConnectionFactoryBuilder.RouteAsync(
            Resolver(cli), providers.Get("sqlserver"), info with { AwsTunnel = Tunnel }, default));

        Assert.Equal(@"server db\server", cli.Calls[1]);
        Assert.Contains("names a SQL Server instance", refused.Message);
    }
}

/// <summary>The five CLI calls and the session start, scripted. Every call is recorded in order; results come
/// from the queues, and an empty queue answers "it worked".</summary>
internal sealed class FakeAwsCli : IAwsCli
{
    private readonly object _gate = new();
    private readonly List<string> _calls = [];
    private bool _loggedIn;

    public Queue<BastionLookup> Lookups { get; } = new();
    /// <summary>What each server lookup answers; an empty queue answers one instance at 10.0.0.5.</summary>
    public Queue<ServerLookup> Servers { get; } = new();
    /// <summary>What each session start answers: null = ready.</summary>
    public Queue<AwsCliProblem?> Starts { get; } = new();
    public List<FakeAwsSession> Sessions { get; } = [];
    public List<AwsTunnel> SeenTunnels { get; } = [];
    public bool HasSso { get; set; } = true;
    public bool LoginWorks { get; set; } = true;
    public bool IdentityRefusedUntilLogin { get; set; }
    /// <summary>When set, what every identity check answers — a timeout, a missing CLI — instead of a refusal.</summary>
    public AwsCliProblem? IdentityProblem { get; set; }
    public string? IdentityDetail { get; set; }
    public IReadOnlyList<string> LoginLines { get; set; } = [];
    /// <summary>When set, a login waits for it — to hold one open while a second connect arrives.</summary>
    public TaskCompletionSource? LoginGate { get; set; }
    /// <summary>When set, a session is not ready until it completes.</summary>
    public TaskCompletionSource? StartGate { get; set; }

    public IReadOnlyList<string> Calls { get { lock (_gate) return [.. _calls]; } }
    /// <summary>The calls by their first word: "lookup", "server", "session", "identity", "sso?", "login".</summary>
    public IReadOnlyList<string> Steps => [.. Calls.Select(c => c.Split(' ')[0])];
    public int Count(string step) => Steps.Count(s => s == step);

    public async Task WaitForAsync(string step, int count = 1)
    {
        for (var i = 0; i < 500 && Count(step) < count; i++) await Task.Delay(10);
        Assert.True(Count(step) >= count, $"'{step}' was not called {count} time(s): {string.Join(", ", Calls)}");
    }

    private void Record(string call, AwsTunnel? tunnel = null)
    {
        lock (_gate)
        {
            _calls.Add(call);
            if (tunnel is not null) SeenTunnels.Add(tunnel);
        }
    }

    public Task<BastionLookup> FindBastionAsync(AwsTunnel tunnel, CancellationToken ct)
    {
        Record("lookup", tunnel);
        lock (_gate)
            return Task.FromResult(Lookups.Count > 0 ? Lookups.Dequeue() : new BastionLookup.Found("i-0aaa"));
    }

    public Task<ServerLookup> FindServerAsync(AwsTunnel tunnel, string nameTag, CancellationToken ct)
    {
        Record("server " + nameTag, tunnel);
        lock (_gate)
            return Task.FromResult(Servers.Count > 0 ? Servers.Dequeue() : new ServerLookup.Found("10.0.0.5"));
    }

    public Task<AwsCliProblem?> CheckIdentityAsync(AwsTunnel tunnel, CancellationToken ct)
    {
        Record("identity", tunnel);
        if (IdentityProblem is { } problem) return Task.FromResult<AwsCliProblem?>(problem);
        lock (_gate)
            return Task.FromResult(IdentityRefusedUntilLogin && !_loggedIn
                ? new AwsCliProblem(AwsCliProblemKind.Other, IdentityDetail ?? "ExpiredToken")
                : null);
    }

    public Task<bool> HasSsoSettingsAsync(string profile, CancellationToken ct)
    {
        Record("sso? " + profile);
        return Task.FromResult(HasSso);
    }

    public async Task<bool> SsoLoginAsync(string profile, Action<string>? line, CancellationToken ct)
    {
        Record("login " + profile);
        if (LoginGate is { } gate) await gate.Task.WaitAsync(ct);
        foreach (var text in LoginLines) line?.Invoke(text);
        lock (_gate) _loggedIn = LoginWorks;
        return LoginWorks;
    }

    public IAwsSession StartSession(AwsTunnel tunnel, string instanceId, string host, int port, int localPort)
    {
        AwsCliProblem? answer;
        FakeAwsSession session;
        lock (_gate)
        {
            answer = Starts.Count > 0 ? Starts.Dequeue() : null;
            session = new FakeAwsSession(answer, StartGate);
            Sessions.Add(session);
        }
        Record($"session {instanceId} {host}:{port} -> {localPort}", tunnel);
        return session;
    }
}

/// <summary>A session process that never was one: ready (or not) as scripted, ends when told to — by itself
/// (<see cref="ExitByItself"/>) or by a dispose, which like the real one completes <see cref="Exited"/>.</summary>
internal sealed class FakeAwsSession : IAwsSession
{
    private readonly TaskCompletionSource _exited = new();
    private int _disposeCalls;

    public FakeAwsSession(AwsCliProblem? answer, TaskCompletionSource? gate)
        => Started = gate is null ? Task.FromResult(answer) : AfterAsync(gate.Task, answer);

    private static async Task<AwsCliProblem?> AfterAsync(Task gate, AwsCliProblem? answer)
    {
        await gate;
        return answer;
    }

    public Task<AwsCliProblem?> Started { get; }
    public Task Exited => _exited.Task;
    public bool Disposed => Volatile.Read(ref _disposeCalls) > 0;
    /// <summary>How many times the tree was actually killed — the real one is idempotent, so more than one
    /// call from the owner is allowed, but a second <i>lease</i> dispose must not reach here.</summary>
    public int DisposeCalls => Volatile.Read(ref _disposeCalls);

    public void ExitByItself() => _exited.TrySetResult();

    public void Dispose()
    {
        Interlocked.Increment(ref _disposeCalls);
        _exited.TrySetResult();
    }
}

/// <summary>The cooldown store, in memory, recording every write.</summary>
internal sealed class FakeAwsLoginCooldown : IAwsLoginCooldown
{
    public Dictionary<string, DateTimeOffset> Stamps { get; } = new(StringComparer.Ordinal);
    public List<string> Calls { get; } = [];

    public DateTimeOffset? FailedAt(string profile) => Stamps.TryGetValue(profile, out var at) ? at : null;

    public void MarkFailed(string profile, DateTimeOffset at)
    {
        Calls.Add("mark " + profile);
        Stamps[profile] = at;
    }

    public void Clear(string profile)
    {
        Calls.Add("clear " + profile);
        Stamps.Remove(profile);
    }
}
