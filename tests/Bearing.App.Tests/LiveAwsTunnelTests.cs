using System.Net.Sockets;
using Bearing.Core.Data;
using Bearing.Sessions;
using Xunit;

namespace Bearing.App.Tests;

/// <summary>
/// The AWS Session Manager tunnel against a real bastion, through the real <c>aws</c> CLI and plugin. There is
/// no container for this: it needs an AWS profile, a bastion and a target the bastion can reach, so every test
/// skips unless these are set — and a skip is not a pass (§4.2):
/// <list type="bullet">
/// <item><c>BEARING_TEST_AWS_TUNNEL_PROFILE</c> — the AWS CLI profile</item>
/// <item><c>BEARING_TEST_AWS_TUNNEL_REGION</c> — optional; blank = the profile's own</item>
/// <item><c>BEARING_TEST_AWS_TUNNEL_BASTION_NAME</c> — the bastion's <c>Name</c> tag</item>
/// <item><c>BEARING_TEST_AWS_TUNNEL_BASTION_ENV</c> — optional; its <c>Environment</c> tag</item>
/// <item><c>BEARING_TEST_AWS_TUNNEL_TARGET_HOST</c> / <c>_TARGET_PORT</c> — a server as the bastion sees it</item>
/// <item><c>BEARING_TEST_AWS_TUNNEL_TARGET_PROTOCOL</c> — optional; <c>tds</c> when the target is a SQL
/// Server, so "reaches the target" is proven by a reply (see the test)</item>
/// <item><c>BEARING_TEST_AWS_TUNNEL_TARGET_NAME</c> — optional; the <c>Name</c> tag of the EC2 instance the
/// target runs on, for the test that looks Host up as a tag (it skips without it)</item>
/// </list>
/// Each test opens and ends real sessions (four in all, two of them for a host that does not resolve; the
/// unknown-tag test starts none). The
/// profile's login must be valid. The tests never ask as the user, but they are ordinary automatic connects on
/// a fresh <see cref="AwsTunnels"/> with no cooldown stamp: with an expired SSO profile one would run
/// <c>aws sso login</c> and open the browser. A stored-key profile is never sent to a login.
/// </summary>
[Collection(ProcessTreeTests.Collection)]
public class LiveAwsTunnelTests
{
    private static string? Env(string name)
    {
        var value = Environment.GetEnvironmentVariable("BEARING_TEST_AWS_TUNNEL_" + name);
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static (ConnectionInfo Info, string Host, int Port) Target()
    {
        var profile = Env("PROFILE");
        var bastion = Env("BASTION_NAME");
        var host = Env("TARGET_HOST");
        var port = int.TryParse(Env("TARGET_PORT"), out var parsed) ? parsed : 0;
        Skip.If(profile is null || bastion is null || host is null || port is <= 0 or > 65535,
            "No AWS bastion to test against — set BEARING_TEST_AWS_TUNNEL_PROFILE, _BASTION_NAME, _TARGET_HOST and "
            + "_TARGET_PORT (and optionally _REGION, _BASTION_ENV).");
        var info = new ConnectionInfo
        {
            Id = Guid.NewGuid(),
            Name = "live",
            ProviderId = "sqlserver",
            Host = host!,
            Port = port,
            AwsTunnel = new AwsTunnel
            {
                Profile = profile!,
                Region = Env("REGION"),
                BastionName = bastion!,
                BastionEnvironment = Env("BASTION_ENV"),
            },
        };
        return (info, host!, port);
    }

    /// <summary>A TDS pre-login packet: header (type 0x12, end of message, 26 bytes) and two options —
    /// VERSION and ENCRYPTION (not supported) — which every SQL Server answers before any login.</summary>
    private static readonly byte[] TdsPreLogin =
    [
        0x12, 0x01, 0x00, 0x1A, 0x00, 0x00, 0x01, 0x00,
        0x00, 0x00, 0x0B, 0x00, 0x06, 0x01, 0x00, 0x11, 0x00, 0x01, 0xFF,
        0x0F, 0x00, 0x00, 0x00, 0x00, 0x00, 0x02,
    ];

    private static async Task<bool> AcceptsAsync(int port)
    {
        using var probe = new TcpClient();
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await probe.ConnectAsync("127.0.0.1", port, cts.Token);
            return true;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException)
        {
            return false;
        }
    }

    private static async Task UntilRefusedAsync(int port)
    {
        for (var i = 0; i < 50 && await AcceptsAsync(port); i++) await Task.Delay(100);
        Assert.False(await AcceptsAsync(port), $"127.0.0.1:{port} still accepts connections after the last lease was disposed");
    }

    /// <summary>Connect through the loopback port and say what that shows about the far end.</summary>
    private static async Task ReachesAsync(int local, string target, CancellationToken ct)
    {
        using var client = new TcpClient();
        await client.ConnectAsync("127.0.0.1", local, ct);
        if (string.Equals(Env("TARGET_PROTOCOL"), "tds", StringComparison.OrdinalIgnoreCase))
        {
            // Reaching the target, proven: a SQL Server answers a pre-login packet with a tabular
            // response (type 0x04). Only the server can have sent that.
            var stream = client.GetStream();
            await stream.WriteAsync(TdsPreLogin, ct);
            var reply = new byte[8];
            using var answer = CancellationTokenSource.CreateLinkedTokenSource(ct);
            answer.CancelAfter(TimeSpan.FromSeconds(15));
            await stream.ReadExactlyAsync(reply, answer.Token);
            Assert.Equal(0x04, reply[0]);
        }
        else
        {
            // Without a declared protocol nothing can be sent that every server answers, so this is
            // the weaker statement — the far end did not close the connection within 2 s. It does
            // NOT prove the target was reached: Session Manager accepts on the loopback port whatever
            // lies behind it, and what it does when the bastion cannot reach the target was not
            // measured. Set BEARING_TEST_AWS_TUNNEL_TARGET_PROTOCOL=tds for a SQL Server target.
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
            var closedByFarEnd = client.Client.Poll(0, SelectMode.SelectRead) && client.Available == 0;
            Assert.False(closedByFarEnd, $"the connection through the tunnel to {target} was closed by the far end");
        }
    }

    /// <summary>SC12: a session opens, a TCP connection through its loopback port reaches the target, a second
    /// lease shares the session, and the last dispose leaves nothing listening.</summary>
    [SkippableFact]
    public async Task A_session_opens_reaches_the_target_is_shared_and_is_gone_after_the_last_dispose()
    {
        var (info, host, port) = Target();
        var tunnels = new AwsTunnels();
        using var bound = new CancellationTokenSource(TimeSpan.FromMinutes(2));

        var first = await tunnels.OpenAsync(info, host, port, userAsked: false, bound.Token);
        var local = first.LocalPort;
        try
        {
            Assert.Equal(new TunnelEndpoint("127.0.0.1", local), first.Endpoint);
            Assert.True(first.IsAlive);

            await ReachesAsync(local, $"{host}:{port}", bound.Token);

            var second = await tunnels.OpenAsync(info, host, port, userAsked: false, bound.Token);
            Assert.Equal(local, second.LocalPort);
            Assert.Equal(1, tunnels.OpenSessionCount);

            await first.DisposeAsync();
            Assert.True(second.IsAlive);
            Assert.True(await AcceptsAsync(local), "the shared session ended while a lease was still held");

            await second.DisposeAsync();
        }
        finally
        {
            await first.DisposeAsync();
        }

        Assert.Equal(0, tunnels.OpenSessionCount);
        await UntilRefusedAsync(local);
    }

    /// <summary>D8 against the real plugin: a host the bastion cannot resolve prints the ready line and then
    /// ends. That is a failed start with its cause — not a tunnel handed to the driver — and the cause carries
    /// no session id.</summary>
    [SkippableFact]
    public async Task A_target_the_bastion_cannot_resolve_is_a_failed_start_that_says_why()
    {
        var (info, _, port) = Target();
        var tunnels = new AwsTunnels();
        using var bound = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        const string NoSuchHost = "bearing-no-such-host.invalid";

        var ex = await Assert.ThrowsAsync<ConnectionFailedException>(
            () => tunnels.OpenAsync(info with { Host = NoSuchHost }, NoSuchHost, port, userAsked: false, bound.Token));

        Assert.StartsWith("AWS Session Manager for 'live': The session did not start", ex.Message);
        Assert.Contains(NoSuchHost, ex.Message);
        Assert.DoesNotContain("SessionId", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, tunnels.OpenSessionCount);
    }

    /// <summary>Host as an EC2 Name tag against the real CLI: the lookup finds the one running instance carrying
    /// the tag and the session forwards to its private address. That the far end is the server is proven only
    /// with <c>_TARGET_PROTOCOL=tds</c> (see <see cref="ReachesAsync"/>).</summary>
    [SkippableFact]
    public async Task A_host_that_is_a_name_tag_is_looked_up_and_the_session_reaches_the_server()
    {
        var (info, _, port) = Target();
        var tag = Env("TARGET_NAME");
        Skip.If(tag is null, "No server Name tag to look up — set BEARING_TEST_AWS_TUNNEL_TARGET_NAME.");
        var byTag = info with { Host = tag!, AwsTunnel = info.AwsTunnel! with { HostIsNameTag = true } };
        var tunnels = new AwsTunnels();
        using var bound = new CancellationTokenSource(TimeSpan.FromMinutes(2));

        var handle = await tunnels.OpenAsync(byTag, tag!, port, userAsked: false, bound.Token);
        var local = handle.LocalPort;
        try
        {
            Assert.True(handle.IsAlive);
            await ReachesAsync(local, $"the instance tagged Name={tag}, port {port}", bound.Token);
        }
        finally
        {
            await handle.DisposeAsync();
        }

        Assert.Equal(0, tunnels.OpenSessionCount);
        await UntilRefusedAsync(local);
    }

    /// <summary>The real CLI's answer for a tag no running instance carries (exit 0, nothing printed) is "none":
    /// its own sentence, and no session is started.</summary>
    [SkippableFact]
    public async Task A_name_tag_no_running_instance_carries_fails_in_its_own_words_and_starts_no_session()
    {
        var (info, _, port) = Target();
        const string NoSuchTag = "bearing-no-such-instance";
        var byTag = info with { Host = NoSuchTag, AwsTunnel = info.AwsTunnel! with { HostIsNameTag = true } };
        var tunnels = new AwsTunnels();
        using var bound = new CancellationTokenSource(TimeSpan.FromMinutes(2));

        var ex = await Assert.ThrowsAsync<ConnectionFailedException>(
            () => tunnels.OpenAsync(byTag, NoSuchTag, port, userAsked: false, bound.Token));

        Assert.Equal(
            "AWS Session Manager for 'live': No running instance has the tag Name=bearing-no-such-instance. "
            + "Host is looked up as an EC2 Name tag for this connection.",
            ex.Message);
        Assert.Equal(0, tunnels.OpenSessionCount);
    }
}
