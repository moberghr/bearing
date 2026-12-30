using System;
using Bearing.App.Connections;
using Bearing.Core.Data;
using Bearing.Sessions;
using Xunit;

namespace Bearing.App.Tests;

/// <summary>
/// The endpoint spelling shared by the tree row, the toolbar tooltip, the credential prompt and the
/// connect-failure message (#79). Tested here because the failure it guards against is drift between those
/// four, which no single call site can catch.
/// </summary>
public class ConnectionEndpointTests
{
    private static ConnectionInfo Conn(string host = "localhost", int port = 5432,
                                       string database = "app", string user = "karlo")
        => new()
        {
            Id = Guid.NewGuid(),
            Name = "c",
            ProviderId = "postgres",
            Host = host,
            Port = port,
            Database = database,
            User = user,
        };

    [Fact]
    public void A_tunnel_to_the_bastions_own_loopback_names_the_bastion_not_this_machine()
    {
        var info = Conn(host: "127.0.0.1", port: 3306) with { SshTunnel = new SshTunnel { Host = "db.example.com", User = "u" } };
        Assert.Equal("db.example.com:3306 via ssh", ConnectionEndpoint.HostPort(info));
        Assert.Equal("db.example.com:3306/app via ssh", ConnectionEndpoint.Address(info));
    }

    [Fact]
    public void A_tunnel_to_another_host_keeps_the_target_and_names_the_bastion()
    {
        var info = Conn(host: "10.0.0.5", port: 3306) with { SshTunnel = new SshTunnel { Host = "bastion", User = "u" } };
        Assert.Equal("10.0.0.5:3306 via ssh bastion", ConnectionEndpoint.HostPort(info));
    }

    [Fact]
    public void An_aws_tunnel_keeps_the_target_and_names_the_bastion_by_its_tag()
    {
        var info = Conn(host: "10.0.0.5", port: 1433) with
        {
            AwsTunnel = new AwsTunnel { Profile = "prod", BastionName = " db-bastion ", BastionEnvironment = "prod" },
        };
        Assert.Equal("10.0.0.5:1433 via aws db-bastion", ConnectionEndpoint.HostPort(info));
        Assert.Equal("10.0.0.5:1433/app via aws db-bastion", ConnectionEndpoint.Address(info));
        Assert.Equal("karlo@10.0.0.5:1433/app via aws db-bastion", ConnectionEndpoint.Full(info));
    }

    [Fact]
    public void An_aws_tunnel_to_the_bastions_own_loopback_names_the_bastion_not_this_machine()
    {
        var info = Conn(host: "localhost", port: 5432) with
        {
            AwsTunnel = new AwsTunnel { Profile = "prod", BastionName = "db-bastion" },
        };
        Assert.Equal("db-bastion:5432 via aws", ConnectionEndpoint.HostPort(info));
        Assert.Equal("db-bastion:5432/app via aws", ConnectionEndpoint.Address(info));
    }

    [Fact]
    public void An_aws_tunnel_with_no_bastion_name_yet_adds_nothing()
    {
        var info = Conn(host: "10.0.0.5", port: 1433) with { AwsTunnel = new AwsTunnel { Profile = "prod", BastionName = " " } };
        Assert.Equal("10.0.0.5:1433", ConnectionEndpoint.HostPort(info));
    }

    [Fact]
    public void HostPort_always_shows_the_port_even_when_it_is_the_default()
        => Assert.Equal("localhost:5432", ConnectionEndpoint.HostPort(Conn()));

    [Fact]
    public void HostPort_distinguishes_two_instances_on_one_host()
    {
        Assert.NotEqual(
            ConnectionEndpoint.HostPort(Conn(port: 5432)),
            ConnectionEndpoint.HostPort(Conn(port: 5434)));
    }

    [Fact]
    public void Address_appends_the_database()
        => Assert.Equal("db.example:5433/reporting",
            ConnectionEndpoint.Address(Conn("db.example", 5433, "reporting")));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Address_drops_the_slash_when_there_is_no_database(string database)
        => Assert.Equal("localhost:5432", ConnectionEndpoint.Address(Conn(database: database)));

    [Fact]
    public void Full_is_what_a_bug_report_would_paste()
        => Assert.Equal("karlo@localhost:5434/app", ConnectionEndpoint.Full(Conn(port: 5434)));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Full_drops_the_at_sign_when_there_is_no_user(string user)
        => Assert.Equal("localhost:5432/app", ConnectionEndpoint.Full(Conn(user: user)));

    [Fact]
    public void Full_names_az_login_in_place_of_a_user_it_does_not_know_yet()
        => Assert.Equal("(az login)@localhost:5432/app", ConnectionEndpoint.Full(Conn(user: "") with
        {
            CredentialKind = CredentialKind.EntraToken,
            UserFromEntraLogin = true,
        }));

    /// <summary>The failure message builds its endpoint from the same parts; this pins the two together so a
    /// change to one spelling is a visible change to the other.</summary>
    [Fact]
    public void Address_matches_the_spelling_the_connect_failure_message_uses()
    {
        var info = Conn("db.example", 5433, "reporting");
        Assert.Equal($"{info.Host}:{info.Port}/{info.Database}", ConnectionEndpoint.Address(info));
    }

    /// <summary>
    /// An Amazon DynamoDB connection stores its region as <c>Host</c>, its profile as <c>User</c> and no port, so
    /// the existing rule (zero is dropped, a blank database drops its slash, a blank user drops its at-sign)
    /// already spells it <c>profile@region</c> — pinned here so the spelling is a decision, not an accident.
    /// </summary>
    [Fact]
    public void A_dynamodb_connection_reads_as_profile_at_region()
    {
        var info = Conn(host: "eu-west-1", port: 0, database: "", user: "dev") with { ProviderId = "dynamodb" };

        Assert.Equal("eu-west-1", ConnectionEndpoint.HostPort(info));
        Assert.Equal("eu-west-1", ConnectionEndpoint.Address(info));
        Assert.Equal("dev@eu-west-1", ConnectionEndpoint.Full(info));
    }

    [Fact]
    public void A_dynamodb_connection_with_a_blank_profile_reads_as_the_region_alone()
        => Assert.Equal("eu-west-1",
            ConnectionEndpoint.Full(Conn(host: "eu-west-1", port: 0, database: "", user: "") with { ProviderId = "dynamodb" }));

    /// <summary>The second exception to "the port is always shown", alongside a port of zero. A SQL Server
    /// named instance is resolved by the SQL Browser service, which hands back whatever dynamic port that
    /// instance listens on — so the configured port is not the address, and printing it sends the reader to
    /// check a number that had nothing to do with their failure.</summary>
    [Fact]
    public void A_named_instance_drops_the_port()
    {
        var info = Conn(host: @"SQLPROD\SALES", port: 1433, database: "sales");
        Assert.Equal(@"SQLPROD\SALES", ConnectionEndpoint.HostPort(info));
        Assert.Equal(@"SQLPROD\SALES/sales", ConnectionEndpoint.Address(info));
        Assert.True(ConnectionEndpoint.IsNamedInstance(@"SQLPROD\SALES"));
        Assert.False(ConnectionEndpoint.IsNamedInstance("sqlprod"));
        Assert.False(ConnectionEndpoint.IsNamedInstance(null));
    }
}
