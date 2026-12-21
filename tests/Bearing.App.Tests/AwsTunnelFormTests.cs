using Bearing.App.Connections;
using Bearing.Core.Data;
using Xunit;

namespace Bearing.App.Tests;

/// <summary>
/// The Tunnel tab's AWS Session Manager fields as pure logic: what the boxes build, what stops a save, and
/// what a change of profile may write into the Region box. The control and the dialog are wired to these in
/// <c>Ui/ConnectionEditorTests</c>.
/// </summary>
public class AwsTunnelFormTests
{
    private static readonly AwsTunnel Complete = new()
    {
        Profile = "work",
        Region = "eu-west-1",
        BastionName = "db-bastion",
        BastionEnvironment = "prod",
    };

    // ---- Build ---------------------------------------------------------------------------------------

    [Fact]
    public void Build_trims_every_value()
    {
        var built = AwsTunnelForm.Build("  work ", " eu-west-1  ", "\tdb-bastion ", " prod ");

        Assert.Equal(Complete, built);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void A_blank_region_or_environment_tag_is_left_out(string? blank)
    {
        var built = AwsTunnelForm.Build("work", blank, "db-bastion", blank);

        // Null, not "": no --region is passed and no Environment filter is sent (AwsTunnel's own meaning of
        // a missing optional), and the project file gains no empty entry.
        Assert.Null(built.Region);
        Assert.Null(built.BastionEnvironment);
        Assert.Equal("work", built.Profile);
        Assert.Equal("db-bastion", built.BastionName);
    }

    [Fact]
    public void Blank_required_boxes_build_a_blank_record_rather_than_none()
    {
        // Picking "AWS Session Manager" with nothing typed is still an AWS tunnel — one Problem refuses —
        // never a connection saved as direct.
        var built = AwsTunnelForm.Build(null, null, null, null);

        Assert.Equal("", built.Profile);
        Assert.Equal("", built.BastionName);
        Assert.Null(built.Region);
        Assert.Null(built.BastionEnvironment);
    }

    // ---- Problem -------------------------------------------------------------------------------------

    [Fact]
    public void A_complete_tunnel_has_no_problem()
    {
        Assert.Null(AwsTunnelForm.Problem(Complete, "db.internal"));
        Assert.Null(AwsTunnelForm.Problem(Complete));
        // The two optional values really are optional.
        Assert.Null(AwsTunnelForm.Problem(Complete with { Region = null, BastionEnvironment = null }, "db.internal"));
    }

    [Fact]
    public void No_aws_tunnel_has_no_problem_whatever_the_host()
    {
        Assert.Null(AwsTunnelForm.Problem(null));
        // A named instance is only a problem behind a tunnel.
        Assert.Null(AwsTunnelForm.Problem(null, @"sql01\REPORTING"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void A_missing_profile_is_a_problem(string profile)
        => Assert.Equal("AWS profile is required.", AwsTunnelForm.Problem(Complete with { Profile = profile }, "db.internal"));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void A_missing_bastion_name_is_a_problem(string name)
        => Assert.Equal("Bastion Name tag is required.",
            AwsTunnelForm.Problem(Complete with { BastionName = name }, "db.internal"));

    [Fact]
    public void The_profile_is_named_before_the_bastion_when_both_are_missing()
        => Assert.Equal("AWS profile is required.", AwsTunnelForm.Problem(new AwsTunnel(), "db.internal"));

    [Fact]
    public void A_sql_server_named_instance_is_a_problem_in_the_aws_tunnels_own_words()
    {
        var problem = AwsTunnelForm.Problem(Complete, @"sql01\REPORTING");

        Assert.Equal(
            "A SQL Server named instance can't be reached through an AWS Session Manager tunnel — use the server's host and the instance's port.",
            problem);
        // Not the SSH tab's sentence with the word swapped out by accident.
        Assert.DoesNotContain("SSH", problem);
        Assert.NotEqual(SshTunnelForm.Problem(new SshTunnel { Host = "bastion", User = "jump" }, @"sql01\REPORTING"), problem);
    }

    [Fact]
    public void What_is_missing_is_said_before_the_named_instance()
        => Assert.Equal("AWS profile is required.",
            AwsTunnelForm.Problem(Complete with { Profile = "" }, @"sql01\REPORTING"));

    // ---- RegionFill ----------------------------------------------------------------------------------

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void A_blank_region_takes_the_profiles_region(string? blank)
        => Assert.Equal("eu-west-1", AwsTunnelForm.RegionFill(blank, lastFill: null, profileRegion: "eu-west-1"));

    [Fact]
    public void A_typed_region_is_left_alone()
    {
        Assert.Null(AwsTunnelForm.RegionFill("ap-south-1", lastFill: null, profileRegion: "eu-west-1"));
        // Also when an earlier profile filled something else and the user then typed over it.
        Assert.Null(AwsTunnelForm.RegionFill("ap-south-1", lastFill: "us-east-1", profileRegion: "eu-west-1"));
        // And it is not cleared by a profile that sets no region.
        Assert.Null(AwsTunnelForm.RegionFill("ap-south-1", lastFill: null, profileRegion: null));
    }

    [Fact]
    public void A_region_an_earlier_profile_filled_follows_the_next_profile()
    {
        Assert.Equal("us-east-1", AwsTunnelForm.RegionFill("eu-west-1", lastFill: "eu-west-1", profileRegion: "us-east-1"));
        // Typing on to a profile that is not listed, or sets no region, takes the earlier fill back out.
        Assert.Equal("", AwsTunnelForm.RegionFill("eu-west-1", lastFill: "eu-west-1", profileRegion: null));
        Assert.Equal("", AwsTunnelForm.RegionFill("eu-west-1", lastFill: "eu-west-1", profileRegion: "  "));
    }

    [Fact]
    public void Nothing_is_written_when_the_box_already_holds_what_would_be_written()
    {
        Assert.Null(AwsTunnelForm.RegionFill("", lastFill: null, profileRegion: null));
        Assert.Null(AwsTunnelForm.RegionFill("eu-west-1", lastFill: "eu-west-1", profileRegion: "eu-west-1"));
    }

    // ---- Host as an EC2 Name tag ---------------------------------------------------------------------

    private static readonly AwsTunnel ByTag = Complete with { HostIsNameTag = true };

    [Fact]
    public void The_host_lookup_is_built_from_its_box_and_is_off_unless_it_is_ticked()
    {
        Assert.False(AwsTunnelForm.Build("work", null, "db-bastion", null).HostIsNameTag);
        Assert.Equal(
            new AwsTunnel { Profile = "work", BastionName = "db-bastion", HostIsNameTag = true },
            AwsTunnelForm.Build(" work ", "", " db-bastion ", " ", hostIsNameTag: true));
    }

    [Theory]
    [InlineData("db-server")]
    // A tag, not a host: a backslash in it names no SQL Server instance.
    [InlineData(@"db\server")]
    public void With_the_lookup_on_a_host_that_can_be_asked_for_as_a_tag_has_no_problem(string host)
        => Assert.Null(AwsTunnelForm.Problem(ByTag, host));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void With_the_lookup_on_a_blank_host_is_a_problem(string? host)
        => Assert.Equal("Host is required: with the lookup on, it is the server instance's Name tag.",
            AwsTunnelForm.Problem(ByTag, host));

    /// <summary>The same two things the connect would refuse (<c>ConnectionFactoryBuilder</c>), said before a
    /// save: the CLI's filter syntax reads a comma as "or".</summary>
    [Fact]
    public void With_the_lookup_on_a_comma_in_the_host_is_a_problem()
        => Assert.Equal("A Name tag holding a comma can't be looked up.", AwsTunnelForm.Problem(ByTag, "db-a,db-b"));

    /// <summary>A comma is only a problem in a tag: with the lookup off Host is a host, used as written.</summary>
    [Fact]
    public void With_the_lookup_off_a_comma_in_the_host_is_not_the_tunnels_problem()
        => Assert.Null(AwsTunnelForm.Problem(Complete, "db-a,db-b"));

    /// <summary>The dialog and the connect recipe ask one rule, so what the dialog accepts the connect does not
    /// refuse.</summary>
    [Theory]
    [InlineData(null, "Blank")]
    [InlineData("  ", "Blank")]
    [InlineData("db-a,db-b", "Comma")]
    [InlineData("db-server", null)]
    [InlineData(@"db\server", null)]
    public void The_one_name_tag_rule_says_what_is_wrong_with_a_host(string? host, string? flaw)
        => Assert.Equal(flaw, Bearing.Sessions.AwsTunnels.FlawInNameTag(host)?.ToString());

    [Fact]
    public void A_missing_profile_or_bastion_is_named_before_what_is_wrong_with_the_tag()
    {
        Assert.Equal("AWS profile is required.", AwsTunnelForm.Problem(ByTag with { Profile = "" }, ""));
        Assert.Equal("Bastion Name tag is required.", AwsTunnelForm.Problem(ByTag with { BastionName = "" }, "db-a,db-b"));
    }

    /// <summary>What the box means, when the lookup happens and what it does not find — pinned like the rest of
    /// the note.</summary>
    [Fact]
    public void The_note_says_what_a_name_tag_in_host_does_and_that_it_finds_ec2_instances_only()
    {
        Assert.Contains("With \"Host is an EC2 Name tag\" on, Host is the server instance's Name tag instead", AwsTunnelForm.Note);
        Assert.Contains("each time a session starts, Bearing looks up the one running instance that has it", AwsTunnelForm.Note);
        Assert.Contains("forwards to its private IP address (EC2 instances only — not RDS)", AwsTunnelForm.Note);
    }

    // ---- The note ------------------------------------------------------------------------------------

    /// <summary>The note's facts (spec Behaviour 12, decision D9). Pinned so a rewording that drops one — or
    /// that promises a login to a stored-key profile — is a deliberate edit of this test.</summary>
    [Fact]
    public void The_note_says_what_the_host_means_what_is_needed_and_who_gets_a_login()
    {
        Assert.Contains("Host and Port on the Connection tab are the server as the bastion sees it.", AwsTunnelForm.Note);
        Assert.Contains("Needs AWS CLI v2 and the Session Manager plugin.", AwsTunnelForm.Note);
        Assert.Contains("and the profile has SSO settings, Bearing runs `aws sso login`", AwsTunnelForm.Note);
        Assert.Contains("a profile with stored keys is never sent to a login", AwsTunnelForm.Note);
        Assert.Contains("Verify Full through a tunnel checks 127.0.0.1 on PostgreSQL, SQL Server and MySQL.", AwsTunnelForm.Note);
        // §1.9c: nothing here may claim what Bearing does with a secret; the aws process resolves the profile.
        Assert.DoesNotContain("secret", AwsTunnelForm.Note);
        Assert.DoesNotContain("credentials", AwsTunnelForm.Note);
    }
}
