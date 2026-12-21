using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Bearing.App.Demo;
using Bearing.App.ViewModels;
using Bearing.App.Workspace;
using Bearing.Core.Data;
using Bearing.Core.Workspace;
using Bearing.Persistence;
using Bearing.Sessions;
using Xunit;

namespace Bearing.App.Tests;

/// <summary>
/// The app's side of an AWS Session Manager tunnel, outside the dialog: what the status line says when the
/// session under a pool ends, that another profile, region or bastion is another way to the server
/// (<c>SameNetwork</c>), and that a demo session keeps its failed-login stamps in its own directory.
/// <para>
/// Nothing here opens a session: opening, sharing, the retry and the login are <c>Bearing.Sessions</c>' and are
/// tested there (<c>AwsTunnelTests</c>, <c>AwsTunnelSessionTests</c>). No test in this file connects.
/// </para>
/// </summary>
public class AwsTunnelAppTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bearing-awstunnel-app", Guid.NewGuid().ToString("N"));

    public void Dispose() { try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { } }

    private static readonly AwsTunnel Bastion = new()
    {
        Profile = "work",
        Region = "eu-west-1",
        BastionName = "db-bastion",
        BastionEnvironment = "prod",
    };

    private static ConnectionInfo Conn(string name = "prod") => new()
    {
        Id = Guid.NewGuid(),
        Name = name,
        ProviderId = "postgres",
        Host = "db.internal",
        Port = 5432,
        Database = "app",
        User = "karlo",
    };

    private static ConnectionInfo OverAws(string name = "prod") => Conn(name) with { AwsTunnel = Bastion };

    private static ConnectionInfo OverSsh(string name = "prod")
        => Conn(name) with { SshTunnel = new SshTunnel { Host = "bastion.example", User = "jump" } };

    private (WorkspaceContext Ctx, ConnectionsViewModel Vm, List<string> Statuses) NewVm(params ConnectionInfo[] connections)
    {
        Directory.CreateDirectory(_root);
        var ctx = new WorkspaceContext(
            new FakeProvider(),
            new JsonProjectStore(),
            new JsonSessionStore(),
            new SqliteQueryLog(Path.Combine(_root, Guid.NewGuid().ToString("N") + ".sqlite")),
            new FileRecentProjects(Path.Combine(_root, "recent.json")),
            new FakeSecretStore());
        var statuses = new List<string>();
        ctx.Status = statuses.Add;
        var manifest = new ProjectManifest();
        manifest.Connections.AddRange(connections);
        ctx.Project = new Project { Directory = _root, Manifest = manifest };
        var vm = new ConnectionsViewModel(ctx);
        vm.RefreshConnections();
        return (ctx, vm, statuses);
    }

    // ---- the lost-session sentence ---------------------------------------------------------------------

    [Fact]
    public async Task A_lost_aws_session_says_it_ended_and_that_the_next_query_reconnects()
    {
        var conn = OverAws();
        var (_, vm, statuses) = NewVm(conn);

        await vm.OnTunnelLostAsync(SessionKey.For(conn));

        // Exactly this: "ended", no cause (an idle timeout, the service and the network are not told apart),
        // and nothing that reads as a failure.
        Assert.Equal("The AWS session for 'prod' ended — the next query reconnects.", Assert.Single(statuses));
    }

    [Fact]
    public async Task A_lost_ssh_tunnel_keeps_the_sentence_it_always_had()
    {
        var conn = OverSsh();
        var (_, vm, statuses) = NewVm(conn);

        await vm.OnTunnelLostAsync(SessionKey.For(conn));

        Assert.Equal("The SSH tunnel for 'prod' dropped — the next query reconnects.", Assert.Single(statuses));
    }

    /// <summary>The sentence follows the connection as it is saved <b>now</b>: the event carries a session key,
    /// not a kind, so another connection's tunnel in the same project must not decide the wording.</summary>
    [Fact]
    public async Task The_sentence_is_worded_by_the_connection_the_key_names()
    {
        var aws = OverAws("orders");
        var ssh = OverSsh("billing");
        var (_, vm, statuses) = NewVm(ssh, aws);

        await vm.OnTunnelLostAsync(SessionKey.For(aws));
        await vm.OnTunnelLostAsync(SessionKey.For(ssh));

        Assert.Equal(
            [
                "The AWS session for 'orders' ended — the next query reconnects.",
                "The SSH tunnel for 'billing' dropped — the next query reconnects.",
            ],
            statuses);
    }

    /// <summary>§1.10's guard-table row, for the new kind: a transaction held on the pool went with the
    /// session, so it is rolled back and the sentence says so.</summary>
    [Fact]
    public async Task A_lost_aws_session_rolls_back_the_transaction_held_on_it_and_says_so()
    {
        var conn = OverAws();
        var (ctx, vm, statuses) = NewVm(conn);
        var tab = new EditorTabViewModel("t") { ConnectionId = conn.Id };
        ctx.Tabs.Add(tab);
        // A session built by hand: a transaction needs one to lease, and nothing here may connect.
        var factory = new FakeFactory();
        await using var session = new ConnectionSession(
            conn, factory, new FakeExecutor(), new FakeMetadata(factory), new FakeActivity());
        var (transaction, error) = await ctx.Transactions.OpenAsync(tab, conn, session, CancellationToken.None);
        Assert.Null(error);
        Assert.NotNull(transaction);

        await vm.OnTunnelLostAsync(SessionKey.For(conn));

        Assert.Null(ctx.Transactions.For(tab));
        Assert.Equal(
            "The AWS session for 'prod' ended; rolled back the uncommitted transaction held on it. The next query reconnects.",
            statuses.Last());
    }

    [Fact]
    public void The_rollback_is_counted_in_the_sentence_for_both_kinds()
    {
        Assert.Equal(
            "The AWS session for 'prod' ended; rolled back the uncommitted transaction held on it. The next query reconnects.",
            ConnectionsViewModel.TunnelLostText(OverAws(), rolled: 1));
        Assert.Equal(
            "The AWS session for 'prod' ended; rolled back the 3 uncommitted transactions held on it. The next query reconnects.",
            ConnectionsViewModel.TunnelLostText(OverAws(), rolled: 3));
        // Word for word what the SSH tunnel said before there was a second kind.
        Assert.Equal(
            "The SSH tunnel for 'prod' dropped; rolled back the uncommitted transaction held on it. The next query reconnects.",
            ConnectionsViewModel.TunnelLostText(OverSsh(), rolled: 1));
        Assert.Equal(
            "The SSH tunnel for 'prod' dropped; rolled back the 3 uncommitted transactions held on it. The next query reconnects.",
            ConnectionsViewModel.TunnelLostText(OverSsh(), rolled: 3));
    }

    /// <summary>A connection deleted — or saved without a tunnel — while the loss was on its way: which kind
    /// of tunnel it was is not known here, so the sentence names neither (§1.1).</summary>
    [Fact]
    public async Task A_connection_that_is_no_longer_saved_gets_a_sentence_naming_no_kind()
    {
        var gone = OverAws();
        var (_, vm, statuses) = NewVm();

        await vm.OnTunnelLostAsync(SessionKey.For(gone));

        Assert.Equal("The tunnel for 'a connection' ended — the next query reconnects.", Assert.Single(statuses));
        Assert.Equal("The tunnel for 'prod' ended — the next query reconnects.",
            ConnectionsViewModel.TunnelLostText(Conn(), rolled: 0));
    }

    // ---- SameNetwork -----------------------------------------------------------------------------------

    public static IEnumerable<object?[]> OtherRoutes() =>
    [
        [Bastion with { Profile = "work-admin" }],
        [Bastion with { Region = "eu-central-1" }],
        [Bastion with { Region = null }],
        [Bastion with { BastionName = "db-bastion-2" }],
        [Bastion with { BastionEnvironment = "staging" }],
        [Bastion with { BastionEnvironment = null }],
        // The same Host text read as an EC2 Name tag is another server.
        [Bastion with { HostIsNameTag = true }],
        // As written: AWS compares profile names and tag values case-sensitively.
        [Bastion with { BastionName = "DB-BASTION" }],
        [null],
    ];

    [Theory]
    [MemberData(nameof(OtherRoutes))]
    public void Another_profile_region_or_bastion_is_another_way_to_the_server(AwsTunnel? other)
    {
        var saved = OverAws();

        Assert.False(ConnectionsViewModel.SameNetwork(saved, saved with { AwsTunnel = other }));
        Assert.False(ConnectionsViewModel.SameNetwork(saved with { AwsTunnel = other }, saved));
    }

    [Fact]
    public void Gaining_an_aws_tunnel_is_another_way_to_the_server()
    {
        var direct = Conn();

        Assert.False(ConnectionsViewModel.SameNetwork(direct, direct with { AwsTunnel = Bastion }));
    }

    [Fact]
    public void Whitespace_around_the_same_values_is_the_same_route()
    {
        var saved = OverAws();
        var spaced = saved with
        {
            AwsTunnel = new AwsTunnel
            {
                Profile = " work ",
                Region = "eu-west-1  ",
                BastionName = "\tdb-bastion",
                BastionEnvironment = " prod ",
            },
        };

        Assert.True(ConnectionsViewModel.SameNetwork(saved, spaced));
        // A blank optional value is a missing one.
        var minimal = saved with { AwsTunnel = new AwsTunnel { Profile = "work", BastionName = "db-bastion" } };
        Assert.True(ConnectionsViewModel.SameNetwork(
            minimal, minimal with { AwsTunnel = minimal.AwsTunnel! with { Region = "  ", BastionEnvironment = "" } }));
        // And the same record is itself, as is one with no tunnel at all.
        Assert.True(ConnectionsViewModel.SameNetwork(saved, saved with { Name = "renamed" }));
        Assert.True(ConnectionsViewModel.SameNetwork(Conn(), Conn() with { Id = Guid.NewGuid() }));
    }

    /// <summary>What <c>SameNetwork</c> is for, through a save: a changed bastion replaces the tree node (its
    /// schema described a server reached another way); the same route retyped with spaces keeps it.</summary>
    [Fact]
    public async Task Saving_another_bastion_replaces_the_tree_node_and_the_same_route_keeps_it()
    {
        var conn = OverAws();
        var (_, vm, _) = NewVm(conn);
        var node = vm.ServerNodes.OfType<ServerNodeViewModel>().Single();

        await vm.AddOrUpdateConnectionAsync(
            conn with { AwsTunnel = Bastion with { BastionName = " db-bastion " } }, password: null);
        Assert.Same(node, vm.ServerNodes.OfType<ServerNodeViewModel>().Single());

        await vm.AddOrUpdateConnectionAsync(
            conn with { AwsTunnel = Bastion with { BastionName = "db-bastion-2" } }, password: null);
        Assert.NotSame(node, vm.ServerNodes.OfType<ServerNodeViewModel>().Single());
    }

    // ---- demo mode (§9.7) ------------------------------------------------------------------------------

    [Fact]
    public async Task A_demo_session_keeps_its_aws_login_cooldown_in_its_own_directory_and_takes_it_with_it()
    {
        var demo = DemoWorkspace.Create();
        var root = Path.GetDirectoryName(demo.ProjectDirectory)!;
        var file = Path.Combine(root, "aws-login-cooldown.json");
        var profile = "demo-profile-" + Guid.NewGuid().ToString("N");
        var at = new DateTimeOffset(2026, 12, 20, 9, 30, 0, TimeSpan.Zero);
        try
        {
            Assert.StartsWith(Path.Combine(Path.GetTempPath(), "bearing-demo"), root);
            Assert.False(File.Exists(file));   // nothing is written until a login fails

            demo.AwsLoginCooldown.MarkFailed(profile, at);

            Assert.True(File.Exists(file));
            Assert.Equal(at, demo.AwsLoginCooldown.FailedAt(profile));
            // The stamp is in that file — the store's one file — not held in the object: another store over
            // the same path reads it. (The data directory is not looked at here: asking for its path creates it.)
            Assert.Equal(at, new FileAwsLoginCooldown(file).FailedAt(profile));
        }
        finally
        {
            await demo.DisposeAsync();
        }

        Assert.False(File.Exists(file));
    }
}
