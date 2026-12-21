using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Bearing.Core.Data;
using Bearing.Data.Aws;
using Bearing.Sessions;
using Xunit;

namespace Bearing.App.Tests;

/// <summary>
/// The AWS CLI's process layer, without the AWS CLI: the argument lists it is given, how its output is read
/// (the cause line, the three failures it words recognisably, the instance id), where <c>aws</c> is looked
/// for — and, on real child shells standing in for it, when a Session Manager session counts as ready (D8).
/// <para>
/// Nothing here starts <c>aws</c> or needs an AWS account. The session lines are the ones measured on
/// 2026-12-20 (<c>docs/plans/2026-12-20-aws-ssm-tunnel-probe.md</c>) with a made-up session id, host and
/// resolver; the plugin's version warning is the text CLI 2.36.37 ships.
/// </para>
/// </summary>
[Collection(ProcessTreeTests.Collection)]
public class AwsCliTests
{
    /// <summary>
    /// The bounds the app and the command really run with. Every other test here shortens them, so without this
    /// one a default could be changed — the 750 ms a session must stay up after its ready line set to zero,
    /// say — and nothing would notice except a live run (user decision 2026-12-20, spec Behaviour 4c, M9).
    /// </summary>
    [Fact]
    public void The_installed_cli_runs_with_the_bounds_the_spec_names()
    {
        Assert.Equal(TimeSpan.FromSeconds(30), AwsCli.DefaultCallTimeout);
        Assert.Equal(TimeSpan.FromSeconds(30), AwsCli.DefaultReadyTimeout);
        Assert.Equal(TimeSpan.FromSeconds(5), AwsCli.DefaultProbeFrom);
        Assert.Equal(TimeSpan.FromMilliseconds(750), AwsCli.DefaultSettle);
        Assert.Equal(TimeSpan.FromMinutes(5), AwsCli.DefaultLoginTimeout);

        Assert.Equal(
            (AwsCli.DefaultCallTimeout, AwsCli.DefaultReadyTimeout, AwsCli.DefaultProbeFrom, AwsCli.DefaultSettle,
                AwsCli.DefaultLoginTimeout),
            new AwsCli().Bounds);
    }

    private const string SessionId = "tester-0123456789abcdef0";
    private const string InstanceId = "i-0123456789abcdef0";
    private const string Host = "db.internal.example";

    // Not real: each has the shape of the thing (DynamoDbErrorTextTests uses the same).
    private const string FakeKeyId = "AKIAFAKEKEYID1234567";
    private const string FakeSecret = "wJalrXUtnFEMI/K7MDENG/bPxRfiCYFAKESECRET";

    private const string ReadyLine = "Waiting for connections...";
    private const string UnresolvedCause = $"lookup {Host} on 10.0.0.2:53: no such host";
    private const string NotConnectedLine =
        $"aws: [ERROR]: An error occurred (TargetNotConnected) when calling the StartSession operation: {InstanceId} is not connected.";
    private const string NoRegionLine =
        "aws: [ERROR]: An error occurred (NoRegion): You must specify a region. You can also configure your region by running \"aws configure\".";
    private const string NoProfileLine = "aws: [ERROR]: The config profile (work) could not be found";
    private const string NoPluginLine =
        "aws: [ERROR]: SessionManagerPlugin is not found. Please refer to SessionManager Documentation here: http://docs.aws.amazon.com/console/systems-manager/session-manager-plugin-not-found";

    private static readonly string[] VersionWarning =
    [
        "",
        "WARNING: An outdated SessionManagerPlugin version detected. Please upgrade it to the latest version. ",
        "For more information, refer:",
        "  https://docs.aws.amazon.com/systems-manager/latest/userguide/session-manager-working-with-install-plugin.html",
        "",
    ];

    private static readonly string[] StartedLines =
    [
        $"Starting session with SessionId: {SessionId}",
        $"Port 11433 opened for sessionId {SessionId}.",
        ReadyLine,
    ];

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    private static readonly AwsTunnel Tunnel = new() { Profile = "work", BastionName = "db-bastion" };

    // ---- Arguments (SC2) ------------------------------------------------------------------------------

    [Fact]
    public void The_lookup_filters_on_the_name_tag_and_running_and_passes_no_region_when_none_is_set()
        => Assert.Equal(
            [
                "ec2", "describe-instances", "--filters",
                "Name=tag:Name,Values=db-bastion",
                "Name=instance-state-name,Values=running",
                "--query", "Reservations[].Instances[].InstanceId",
                "--output", "text",
                "--profile", "work",
            ],
            AwsCli.LookupArguments(Tunnel));

    [Fact]
    public void The_lookup_adds_the_environment_filter_and_the_region_when_they_are_set()
        => Assert.Equal(
            [
                "ec2", "describe-instances", "--filters",
                "Name=tag:Name,Values=db-bastion",
                "Name=tag:Environment,Values=prod",
                "Name=instance-state-name,Values=running",
                "--query", "Reservations[].Instances[].InstanceId",
                "--output", "text",
                "--profile", "work",
                "--region", "eu-west-1",
            ],
            AwsCli.LookupArguments(Tunnel with { BastionEnvironment = "prod", Region = "eu-west-1" }));

    [Fact]
    public void Blank_optional_values_are_left_out_and_the_rest_is_trimmed()
        => Assert.Equal(
            AwsCli.LookupArguments(Tunnel),
            AwsCli.LookupArguments(new AwsTunnel { Profile = " work ", BastionName = " db-bastion ", BastionEnvironment = "  ", Region = "" }));

    // ---- The server lookup: a Host that is an EC2 Name tag ---------------------------------------------

    [Fact]
    public void The_server_lookup_filters_on_the_tag_and_running_and_asks_for_the_id_and_the_private_address()
        => Assert.Equal(
            [
                "ec2", "describe-instances", "--filters",
                "Name=tag:Name,Values=db-server",
                "Name=instance-state-name,Values=running",
                "--query", "Reservations[].Instances[].[InstanceId,PrivateIpAddress]",
                "--output", "text",
                "--profile", "work",
            ],
            AwsCli.ServerLookupArguments(Tunnel, "db-server"));

    /// <summary>The Environment tag is the bastion's: the server is asked for by its Name tag alone.</summary>
    [Fact]
    public void The_server_lookup_passes_the_region_when_set_trims_the_tag_and_never_asks_the_bastions_environment_tag()
        => Assert.Equal(
            [
                "ec2", "describe-instances", "--filters",
                "Name=tag:Name,Values=db-server",
                "Name=instance-state-name,Values=running",
                "--query", "Reservations[].Instances[].[InstanceId,PrivateIpAddress]",
                "--output", "text",
                "--profile", "work",
                "--region", "eu-west-1",
            ],
            AwsCli.ServerLookupArguments(Tunnel with { BastionEnvironment = "prod", Region = "eu-west-1" }, " db-server "));

    private static string Said(ServerLookup lookup) => lookup switch
    {
        ServerLookup.Found found => "found " + found.Address,
        ServerLookup.NoneMatched => "none",
        ServerLookup.SeveralMatched several => "several " + several.Count,
        ServerLookup.NoAddress => "no address",
        ServerLookup.Failed failed => "failed " + failed.Problem.Kind,
        _ => "?",
    };

    [Theory]
    // As measured: the id, a tab, the address, CRLF.
    [InlineData("i-0aaa\t10.0.0.5\r\n", "found 10.0.0.5")]
    [InlineData("i-0123456789abcdef0 192.168.20.7\n", "found 192.168.20.7")]
    // Nothing printed, or nothing that is an instance.
    [InlineData("", "none")]
    [InlineData("\r\n", "none")]
    [InlineData("None\r\n", "none")]
    [InlineData("something else entirely 10.0.0.5\n", "none")]
    // More than one instance is counted, never chosen from — whatever their addresses are.
    [InlineData("i-0aaa\t10.0.0.5\r\ni-0bbb\t10.0.0.6\r\n", "several 2")]
    [InlineData("i-0aaa\t10.0.0.5\ni-0bbb\tNone\ni-0ccc\t10.0.0.7\n", "several 3")]
    // One instance, and what stands for its address is not a dotted-quad IPv4 address.
    [InlineData("i-0aaa\tNone\r\n", "no address")]
    [InlineData("i-0aaa\r\n", "no address")]
    [InlineData("i-0aaa\t1\r\n", "no address")]
    [InlineData("i-0aaa\t10.0.5\r\n", "no address")]
    [InlineData("i-0aaa\tdb.internal\r\n", "no address")]
    [InlineData("i-0aaa\tfd00::5\r\n", "no address")]
    // Four dotted parts that parse — as an IPv6 address. Only the address family tells it apart.
    [InlineData("i-0aaa\t::ffff:10.0.0.5\r\n", "no address")]
    [InlineData("i-0aaa\t10.0.0.5;x\r\n", "no address")]
    public void The_server_lookups_output_is_one_address_or_a_typed_absence(string output, string expected)
        => Assert.Equal(expected, Said(AwsCli.ReadServerLookup(output)));

    [Fact]
    public void The_identity_check_runs_under_the_profile_with_the_region_only_when_set()
    {
        Assert.Equal(["sts", "get-caller-identity", "--profile", "work"], AwsCli.IdentityArguments(Tunnel));
        Assert.Equal(
            ["sts", "get-caller-identity", "--profile", "work", "--region", "eu-west-1"],
            AwsCli.IdentityArguments(Tunnel with { Region = " eu-west-1 " }));
    }

    [Fact]
    public void The_session_forwards_to_the_remote_host_with_its_parameters_as_json_in_one_argument()
        => Assert.Equal(
            [
                "ssm", "start-session",
                "--target", InstanceId,
                "--document-name", "AWS-StartPortForwardingSessionToRemoteHost",
                "--parameters", """{"host":["db.internal.example"],"portNumber":["1433"],"localPortNumber":["11433"]}""",
                "--profile", "work",
            ],
            AwsCli.SessionArguments(Tunnel, InstanceId, Host, 1433, 11433));

    [Fact]
    public void The_session_passes_the_region_only_when_set()
    {
        var arguments = AwsCli.SessionArguments(Tunnel with { Region = "eu-west-1" }, InstanceId, Host, 1433, 11433);

        Assert.Equal(["--profile", "work", "--region", "eu-west-1"], arguments.TakeLast(4));
        Assert.DoesNotContain("--region", AwsCli.SessionArguments(Tunnel, InstanceId, Host, 1433, 11433));
    }

    [Fact]
    public void A_host_that_needs_escaping_stays_inside_the_json_string()
    {
        var parameters = AwsCli.SessionArguments(Tunnel, InstanceId, "a\"],\"portNumber\":[\"22", 1433, 11433)[7];

        using var json = System.Text.Json.JsonDocument.Parse(parameters);
        Assert.Equal("a\"],\"portNumber\":[\"22", json.RootElement.GetProperty("host")[0].GetString());
        Assert.Equal("1433", json.RootElement.GetProperty("portNumber")[0].GetString());
    }

    [Fact]
    public void The_sso_question_and_the_login_name_the_profile()
    {
        Assert.Equal(["configure", "get", "sso_session", "--profile", "work"], AwsCli.SsoSettingArguments(" work ", "sso_session"));
        Assert.Equal(["configure", "get", "sso_start_url", "--profile", "work"], AwsCli.SsoSettingArguments("work", "sso_start_url"));
        Assert.Equal(["sso", "login", "--profile", "work"], AwsCli.LoginArguments(" work "));
    }

    // ---- The cause line (SC14, spec Behaviour 4c) -----------------------------------------------------

    [Fact]
    public void A_host_the_bastion_cannot_resolve_gives_the_plugins_stdout_line_without_its_session_id()
    {
        string[] stdout = [.. StartedLines, $"SessionId: {SessionId} : {UnresolvedCause}"];

        var cause = AwsCli.CauseLine(stdout, VersionWarning);

        Assert.Equal(UnresolvedCause, cause);
    }

    [Fact]
    public void The_version_warning_is_never_the_cause()
    {
        Assert.Null(AwsCli.CauseLine([], VersionWarning));
        // The same block without the blank lines around it, as a reader that drops them would hand it over.
        Assert.Null(AwsCli.CauseLine([], [.. VersionWarning.Where(line => line.Length > 0)]));
    }

    [Fact]
    public void A_line_after_the_version_warning_is_still_read()
        => Assert.Equal(
            "An error occurred (ExpiredTokenException) when calling the StartSession operation: The security token included in the request is expired",
            AwsCli.CauseLine(
                [],
                [.. VersionWarning, "An error occurred (ExpiredTokenException) when calling the StartSession operation: The security token included in the request is expired", ""]));

    [Fact]
    public void The_clis_error_line_wins_over_the_plugins_output_and_over_later_lines()
    {
        string[] stdout = [.. StartedLines, $"SessionId: {SessionId} : {UnresolvedCause}"];
        string[] stderr = [.. VersionWarning, NotConnectedLine, "something printed afterwards"];

        Assert.Equal(NotConnectedLine, AwsCli.CauseLine(stdout, stderr));
    }

    [Theory]
    [InlineData($"Starting session with SessionId: {SessionId}")]
    [InlineData($"Port 11433 opened for sessionId {SessionId}.")]
    [InlineData($"Connection accepted for session [{SessionId}]")]
    [InlineData($"Cannot perform start session: {SessionId} was closed")]
    public void A_line_that_still_holds_a_session_id_gives_no_cause(string last)
    {
        string[] stdout = [$"Starting session with SessionId: {SessionId}", last];

        Assert.Null(AwsCli.CauseLine(stdout, VersionWarning));
    }

    [Fact]
    public void A_session_id_in_the_clis_error_line_gives_no_cause_either()
        => Assert.Null(AwsCli.CauseLine(
            [$"Starting session with SessionId: {SessionId}"],
            [$"aws: [ERROR]: could not resume {SessionId}"]));

    [Fact]
    public void The_ready_line_itself_is_never_the_cause()
    {
        Assert.Null(AwsCli.CauseLine([ReadyLine], []));
        Assert.Equal("the plugin said why", AwsCli.CauseLine(["the plugin said why", ReadyLine, ""], []));
    }

    [Fact]
    public void Nothing_printed_gives_no_cause()
        => Assert.Null(AwsCli.CauseLine([], ["", "  "]));

    [Fact]
    public void The_cause_is_scrubbed_of_key_material()
    {
        var cause = AwsCli.CauseLine([], [$"aws: [ERROR]: refused for {FakeKeyId} aws_secret_access_key={FakeSecret}"]);

        Assert.NotNull(cause);
        Assert.DoesNotContain(FakeKeyId, cause);
        Assert.DoesNotContain(FakeSecret, cause);
        Assert.StartsWith("aws: [ERROR]: refused for ***", cause);
    }

    [Fact]
    public void The_scrub_removes_an_access_key_id_and_a_labelled_secret()
    {
        var scrubbed = AwsErrorText.Scrub($"key {FakeKeyId}, secret_access_key={FakeSecret}; session_token: abcDEF123 done");

        Assert.Equal("key ***, secret_access_key=***; session_token=*** done", scrubbed);
    }

    // ---- Classification (SC4) -------------------------------------------------------------------------

    [Theory]
    [InlineData(NoPluginLine, nameof(AwsCliProblemKind.PluginNotFound))]
    [InlineData(NoRegionLine, nameof(AwsCliProblemKind.RegionMissing))]
    [InlineData(NoProfileLine, nameof(AwsCliProblemKind.ProfileNotFound))]
    public void What_the_cli_words_recognisably_gets_its_own_kind_and_no_detail(string line, string kind)
    {
        var problem = AwsCli.Classify([], [.. VersionWarning, line]);

        // By name: the kind is internal, and a public theory cannot take it as a parameter.
        Assert.Equal(kind, problem.Kind.ToString());
        Assert.Null(problem.Detail);
    }

    [Fact]
    public void Anything_else_is_other_with_its_cause_line()
    {
        var problem = AwsCli.Classify([], [NotConnectedLine]);

        Assert.Equal(new AwsCliProblem(AwsCliProblemKind.Other, NotConnectedLine), problem);
    }

    [Fact]
    public void Other_with_nothing_that_may_be_shown_has_no_detail()
        => Assert.Equal(new AwsCliProblem(AwsCliProblemKind.Other), AwsCli.Classify([$"Port 11433 opened for sessionId {SessionId}."], VersionWarning));

    [Theory]
    [InlineData("i-0bbb\ti-0aaa\r\n", "i-0aaa")]
    [InlineData("i-0ccc\ni-0bbb\n", "i-0bbb")]
    [InlineData("i-0123456789abcdef0\r\n", "i-0123456789abcdef0")]
    [InlineData("", null)]
    [InlineData("None\r\n", null)]
    [InlineData("something else entirely", null)]
    public void The_lowest_instance_id_is_taken_and_only_an_instance_id(string output, string? expected)
        => Assert.Equal(expected, AwsCli.LowestInstanceId(output));

    [Theory]
    [InlineData(0, "my-sso\r\n", "", true)]
    [InlineData(0, "", "", false)]
    [InlineData(1, "", "", false)]
    [InlineData(1, "", "something went wrong", null)]
    [InlineData(255, "", NoProfileLine, null)]
    [InlineData(253, "", "", null)]
    public void An_sso_setting_is_printed_or_absent_or_unanswered(int exit, string stdout, string stderr, bool? expected)
        => Assert.Equal(expected, AwsCli.PrintsAValue(exit, stdout, stderr));

    // ---- Finding aws ----------------------------------------------------------------------------------

    [Fact]
    public void On_windows_aws_exe_is_found_in_a_path_directory_as_a_full_path()
    {
        const string path = @"C:\Windows\system32;""C:\Program Files\Amazon\AWSCLIV2\"";C:\tools";

        var aws = AwsCli.Resolve(path, file => file == @"C:\Program Files\Amazon\AWSCLIV2\aws.exe", isWindows: true);

        Assert.Equal(@"C:\Program Files\Amazon\AWSCLIV2\aws.exe", aws);
    }

    [Fact]
    public void On_windows_the_first_path_directory_wins()
        => Assert.Equal(@"C:\a\aws.exe", AwsCli.Resolve(@"C:\a;C:\b", _ => true, isWindows: true));

    [Fact]
    public void On_windows_an_aws_cmd_shim_reads_as_not_found()
        => Assert.Null(AwsCli.Resolve(@"C:\Python\Scripts", file => file == @"C:\Python\Scripts\aws.cmd", isWindows: true));

    [Fact]
    public void On_windows_the_usual_unix_directories_are_not_searched()
        => Assert.Null(AwsCli.Resolve(null, file => file == "/usr/local/bin/aws", isWindows: true));

    [Theory]
    [InlineData("/usr/bin:/bin:/usr/sbin:/sbin", "/opt/homebrew/bin/aws")]   // launchd's PATH, a Homebrew install
    [InlineData("/usr/bin:/bin", "/usr/local/bin/aws")]
    [InlineData(null, "/usr/bin/aws")]
    [InlineData("/home/me/.local/bin/:/usr/bin", "/home/me/.local/bin/aws")]
    public void Elsewhere_aws_is_found_on_the_path_or_in_the_usual_directories(string? path, string installed)
        => Assert.Equal(installed, AwsCli.Resolve(path, file => file == installed, isWindows: false));

    [Fact]
    public void Elsewhere_the_path_comes_before_the_usual_directories()
        => Assert.Equal("/custom/aws", AwsCli.Resolve("/custom", _ => true, isWindows: false));

    [Fact]
    public void Nowhere_to_be_found_is_null()
    {
        Assert.Null(AwsCli.Resolve("/usr/bin:/bin", _ => false, isWindows: false));
        Assert.Null(AwsCli.Resolve(@"C:\Windows", _ => false, isWindows: true));
    }

    [Fact]
    public void The_child_path_gains_the_usual_directories_it_lacks()
    {
        Assert.Equal("/usr/bin:/bin:/opt/homebrew/bin:/usr/local/bin", AwsCli.ChildPath("/usr/bin:/bin"));
        Assert.Equal("/opt/homebrew/bin:/usr/local/bin:/usr/bin", AwsCli.ChildPath(null));
    }

    // ---- Ready detection on real child processes (D8, SC14) -------------------------------------------

    [Fact]
    public async Task The_ready_line_and_staying_up_through_the_settle_window_is_ready()
    {
        var cli = Cli(ChildScript.Out(ReadyLine).Then(ChildScript.Wait(30)), settle: TimeSpan.FromMilliseconds(300));
        using var session = Start(cli);

        Assert.Null(await session.Started.WaitAsync(Bound));
        Assert.False(session.Exited.IsCompleted);

        session.Dispose();
        await session.Exited.WaitAsync(Bound);
    }

    [Fact]
    public async Task The_ready_line_followed_by_an_exit_inside_the_window_is_a_failed_start_with_the_cause_from_stdout()
    {
        // The probe's unresolvable host: version warning on stderr, the ready line, then — about a second
        // later, well inside the 10 s window — the cause on stdout and exit code 0.
        var script = Lines(ChildScript.Err, VersionWarning)
            .Then(Lines(ChildScript.Out, StartedLines))
            .Then(ChildScript.Wait(1))
            .Then(ChildScript.Out($"SessionId: {SessionId} : {UnresolvedCause}"))
            .Then(ChildScript.Exit(0));
        var cli = Cli(script, settle: TimeSpan.FromSeconds(10));
        using var session = Start(cli);

        var problem = await session.Started.WaitAsync(Bound);

        Assert.Equal(new AwsCliProblem(AwsCliProblemKind.Other, UnresolvedCause), problem);
        await session.Exited.WaitAsync(Bound);

        // And it really is exit code 0 that was read as a failure.
        var (exit, _, _) = await CliProcess.RunAsync(ChildShell.StartInfo(script), Bound, CancellationToken.None);
        Assert.Equal(0, exit);
    }

    [Fact]
    public async Task A_listening_port_is_ready_without_the_ready_line()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var cli = Cli(ChildScript.Wait(30), probeFrom: TimeSpan.FromMilliseconds(100));
        using var session = Start(cli, port);

        Assert.Null(await session.Started.WaitAsync(Bound));
        Assert.False(session.Exited.IsCompleted);
    }

    [Fact]
    public async Task An_early_exit_reports_the_clis_error_line()
    {
        var script = Lines(ChildScript.Err, VersionWarning).Then(ChildScript.Err(NotConnectedLine)).Then(ChildScript.Exit(254));
        using var session = Start(Cli(script));

        var problem = await session.Started.WaitAsync(Bound);

        Assert.Equal(new AwsCliProblem(AwsCliProblemKind.Other, NotConnectedLine), problem);
        await session.Exited.WaitAsync(Bound);
    }

    [Fact]
    public async Task An_early_exit_for_a_missing_region_is_classified()
    {
        using var session = Start(Cli(ChildScript.Err(NoRegionLine).Then(ChildScript.Exit(253))));

        Assert.Equal(new AwsCliProblem(AwsCliProblemKind.RegionMissing), await session.Started.WaitAsync(Bound));
    }

    [Fact]
    public async Task A_silent_process_times_out_and_is_killed()
    {
        // Probing from the start as well: a port nothing listens on must not pass for ready.
        var cli = Cli(ChildScript.Wait(30), ready: TimeSpan.FromSeconds(2), probeFrom: TimeSpan.FromMilliseconds(50));
        using var session = Start(cli, FreePort());

        Assert.Equal(new AwsCliProblem(AwsCliProblemKind.TimedOut), await session.Started.WaitAsync(Bound));
        await session.Exited.WaitAsync(Bound);
    }

    [Fact]
    public async Task Disposing_before_the_session_is_ready_ends_it_and_completes_both_tasks()
    {
        using var session = Start(Cli(ChildScript.Wait(30)));

        session.Dispose();
        session.Dispose();

        await session.Exited.WaitAsync(Bound);
        Assert.Equal(new AwsCliProblem(AwsCliProblemKind.Other), await session.Started.WaitAsync(Bound));
    }

    [Fact]
    public async Task A_cli_that_cannot_be_started_is_a_session_that_never_started()
    {
        using var missing = new AwsCli(_ => ChildShell.Missing()).StartSession(Tunnel, InstanceId, Host, 1433, 11433);
        using var notFound = new AwsCli(_ => null).StartSession(Tunnel, InstanceId, Host, 1433, 11433);

        Assert.Equal(new AwsCliProblem(AwsCliProblemKind.CliNotFound), await missing.Started.WaitAsync(Bound));
        Assert.Equal(new AwsCliProblem(AwsCliProblemKind.CliNotFound), await notFound.Started.WaitAsync(Bound));
        Assert.True(missing.Exited.IsCompleted);
        Assert.True(notFound.Exited.IsCompleted);
    }

    [Fact]
    public void The_session_is_started_with_the_session_arguments()
    {
        IReadOnlyList<string>? asked = null;
        var cli = new AwsCli(arguments =>
        {
            asked = arguments;

            return null;
        });

        using var session = cli.StartSession(Tunnel, InstanceId, Host, 1433, 11433);

        Assert.Equal(AwsCli.SessionArguments(Tunnel, InstanceId, Host, 1433, 11433), asked);
    }

    // ---- The calls that run to their end --------------------------------------------------------------

    [Fact]
    public async Task The_lookup_runs_the_lookup_arguments_and_takes_the_lowest_instance_id()
    {
        IReadOnlyList<string>? asked = null;
        var cli = new AwsCli(arguments =>
        {
            asked = arguments;

            return ChildShell.StartInfo(ChildScript.Out("i-0bbb i-0aaa"));
        });

        var found = await cli.FindBastionAsync(Tunnel, CancellationToken.None).WaitAsync(Bound);

        Assert.Equal(new BastionLookup.Found("i-0aaa"), found);
        Assert.Equal(AwsCli.LookupArguments(Tunnel), asked);
    }

    [Fact]
    public async Task A_lookup_that_prints_nothing_and_exits_zero_matched_nothing()
        => Assert.IsType<BastionLookup.NoneMatched>(
            await Cli(ChildScript.Exit(0)).FindBastionAsync(Tunnel, CancellationToken.None).WaitAsync(Bound));

    [Fact]
    public async Task A_lookup_that_fails_is_classified_from_stderr()
    {
        var unknownProfile = await Cli(ChildScript.Err(NoProfileLine).Then(ChildScript.Exit(255)))
            .FindBastionAsync(Tunnel, CancellationToken.None).WaitAsync(Bound);
        var other = await Cli(ChildScript.Out("i-0aaa").Then(ChildScript.Err(NotConnectedLine)).Then(ChildScript.Exit(254)))
            .FindBastionAsync(Tunnel, CancellationToken.None).WaitAsync(Bound);

        Assert.Equal(new BastionLookup.Failed(new AwsCliProblem(AwsCliProblemKind.ProfileNotFound)), unknownProfile);
        // A failed call's stdout is never an answer, and never its cause.
        Assert.Equal(new BastionLookup.Failed(new AwsCliProblem(AwsCliProblemKind.Other, NotConnectedLine)), other);
    }

    [Fact]
    public async Task A_lookup_that_outlives_its_bound_or_cannot_start_says_which()
    {
        var slow = await Cli(ChildScript.Wait(30), call: TimeSpan.FromMilliseconds(300))
            .FindBastionAsync(Tunnel, CancellationToken.None).WaitAsync(Bound);
        var missing = await new AwsCli(_ => ChildShell.Missing()).FindBastionAsync(Tunnel, CancellationToken.None).WaitAsync(Bound);

        Assert.Equal(new BastionLookup.Failed(new AwsCliProblem(AwsCliProblemKind.TimedOut)), slow);
        Assert.Equal(new BastionLookup.Failed(new AwsCliProblem(AwsCliProblemKind.CliNotFound)), missing);
    }

    [Fact]
    public async Task A_cancelled_lookup_throws_the_cancellation()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Cli(ChildScript.Wait(30)).FindBastionAsync(Tunnel, cancel.Token).WaitAsync(Bound));
    }

    [Fact]
    public async Task The_server_lookup_runs_its_arguments_and_returns_the_one_address()
    {
        IReadOnlyList<string>? asked = null;
        var cli = new AwsCli(arguments =>
        {
            asked = arguments;

            return ChildShell.StartInfo(ChildScript.Out("i-0aaa 10.0.0.5"));
        });

        var found = await cli.FindServerAsync(Tunnel, "db-server", CancellationToken.None).WaitAsync(Bound);

        Assert.Equal(new ServerLookup.Found("10.0.0.5"), found);
        Assert.Equal(AwsCli.ServerLookupArguments(Tunnel, "db-server"), asked);
    }

    [Fact]
    public async Task A_server_lookup_that_prints_nothing_matched_nothing_and_one_that_prints_two_instances_picks_neither()
    {
        var none = await Cli(ChildScript.Exit(0)).FindServerAsync(Tunnel, "db-server", CancellationToken.None).WaitAsync(Bound);
        var two = await Cli(ChildScript.Out("i-0aaa 10.0.0.5").Then(ChildScript.Out("i-0bbb 10.0.0.6")))
            .FindServerAsync(Tunnel, "db-server", CancellationToken.None).WaitAsync(Bound);

        Assert.IsType<ServerLookup.NoneMatched>(none);
        Assert.Equal(new ServerLookup.SeveralMatched(2), two);
    }

    [Fact]
    public async Task A_server_lookup_that_fails_is_classified_from_stderr_and_its_stdout_is_never_an_answer()
    {
        var unknownProfile = await Cli(ChildScript.Err(NoProfileLine).Then(ChildScript.Exit(255)))
            .FindServerAsync(Tunnel, "db-server", CancellationToken.None).WaitAsync(Bound);
        var other = await Cli(ChildScript.Out("i-0aaa 10.0.0.5").Then(ChildScript.Err(NotConnectedLine)).Then(ChildScript.Exit(254)))
            .FindServerAsync(Tunnel, "db-server", CancellationToken.None).WaitAsync(Bound);

        Assert.Equal(new ServerLookup.Failed(new AwsCliProblem(AwsCliProblemKind.ProfileNotFound)), unknownProfile);
        Assert.Equal(new ServerLookup.Failed(new AwsCliProblem(AwsCliProblemKind.Other, NotConnectedLine)), other);
    }

    [Fact]
    public async Task A_server_lookup_that_outlives_its_bound_or_cannot_start_says_which()
    {
        var slow = await Cli(ChildScript.Wait(30), call: TimeSpan.FromMilliseconds(300))
            .FindServerAsync(Tunnel, "db-server", CancellationToken.None).WaitAsync(Bound);
        var missing = await new AwsCli(_ => ChildShell.Missing())
            .FindServerAsync(Tunnel, "db-server", CancellationToken.None).WaitAsync(Bound);

        Assert.Equal(new ServerLookup.Failed(new AwsCliProblem(AwsCliProblemKind.TimedOut)), slow);
        Assert.Equal(new ServerLookup.Failed(new AwsCliProblem(AwsCliProblemKind.CliNotFound)), missing);
    }

    [Fact]
    public async Task A_cancelled_server_lookup_throws_the_cancellation()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Cli(ChildScript.Wait(30)).FindServerAsync(Tunnel, "db-server", cancel.Token).WaitAsync(Bound));
    }

    [Fact]
    public async Task The_identity_check_is_null_when_it_works_and_the_problem_when_it_does_not()
    {
        IReadOnlyList<string>? asked = null;
        var works = new AwsCli(arguments =>
        {
            asked = arguments;

            return ChildShell.StartInfo(ChildScript.Out("an account and an ARN").Then(ChildScript.Exit(0)));
        });
        var refused = Cli(ChildScript.Err("aws: [ERROR]: An error occurred (ExpiredToken) when calling the GetCallerIdentity operation: The security token included in the request is expired").Then(ChildScript.Exit(254)));

        Assert.Null(await works.CheckIdentityAsync(Tunnel, CancellationToken.None).WaitAsync(Bound));
        Assert.Equal(AwsCli.IdentityArguments(Tunnel), asked);

        var problem = await refused.CheckIdentityAsync(Tunnel, CancellationToken.None).WaitAsync(Bound);
        Assert.Equal(AwsCliProblemKind.Other, problem?.Kind);
        Assert.StartsWith("aws: [ERROR]: An error occurred (ExpiredToken)", problem?.Detail);
    }

    [Theory]
    [InlineData("sso_session", true)]      // the first question answers
    [InlineData("sso_start_url", true)]    // only the second does
    [InlineData("neither", false)]         // a stored-key profile: both print nothing and exit 1 (measured)
    public async Task A_profile_has_sso_settings_when_either_question_prints_a_value(string printedFor, bool expected)
    {
        var asked = new List<string>();
        var cli = new AwsCli(arguments =>
        {
            asked.Add(arguments[2]);

            return ChildShell.StartInfo(arguments[2] == printedFor
                ? ChildScript.Out("a-value-that-is-not-kept")
                : ChildScript.Exit(1));
        });

        // A value for the first question settles it: the second is not asked.
        string[] expectedQuestions = printedFor == "sso_session" ? ["sso_session"] : ["sso_session", "sso_start_url"];

        Assert.Equal(expected, await cli.HasSsoSettingsAsync("work", CancellationToken.None).WaitAsync(Bound));
        Assert.Equal(expectedQuestions, asked);
    }

    [Fact]
    public async Task A_question_that_cannot_be_answered_counts_as_having_sso_settings()
    {
        var missing = new AwsCli(_ => ChildShell.Missing());
        var slow = Cli(ChildScript.Wait(30), call: TimeSpan.FromMilliseconds(300));
        var failing = Cli(ChildScript.Err(NoProfileLine).Then(ChildScript.Exit(255)));

        Assert.True(await missing.HasSsoSettingsAsync("work", CancellationToken.None).WaitAsync(Bound));
        Assert.True(await slow.HasSsoSettingsAsync("work", CancellationToken.None).WaitAsync(Bound));
        Assert.True(await failing.HasSsoSettingsAsync("work", CancellationToken.None).WaitAsync(Bound));
    }

    // ---- Login ----------------------------------------------------------------------------------------

    [Fact]
    public async Task A_login_that_exits_zero_worked_and_its_lines_are_handed_over_scrubbed()
    {
        IReadOnlyList<string>? asked = null;
        var lines = new List<string>();
        var cli = new AwsCli(arguments =>
        {
            asked = arguments;

            return ChildShell.StartInfo(
                ChildScript.Out("Attempting to automatically open the SSO authorization page in your default browser.")
                    .Then(ChildScript.Out($"a line that should not carry {FakeKeyId}"))
                    .Then(ChildScript.Exit(0)));
        });

        var worked = await cli.SsoLoginAsync("work", lines.Add, CancellationToken.None).WaitAsync(Bound);

        Assert.True(worked);
        Assert.Equal(AwsCli.LoginArguments("work"), asked);
        Assert.Equal(
            ["Attempting to automatically open the SSO authorization page in your default browser.", "a line that should not carry ***"],
            lines);
    }

    [Fact]
    public async Task A_login_that_exits_non_zero_or_cannot_start_or_outlives_its_bound_did_not_work()
    {
        var failed = Cli(ChildScript.Err("aws: [ERROR]: the login was refused").Then(ChildScript.Exit(255)));
        var missing = new AwsCli(_ => ChildShell.Missing());
        var slow = Cli(ChildScript.Wait(3), login: TimeSpan.FromMilliseconds(300));

        Assert.False(await failed.SsoLoginAsync("work", null, CancellationToken.None).WaitAsync(Bound));
        Assert.False(await missing.SsoLoginAsync("work", null, CancellationToken.None).WaitAsync(Bound));
        Assert.False(await slow.SsoLoginAsync("work", null, CancellationToken.None).WaitAsync(Bound));
    }

    [Fact]
    public async Task Cancelling_a_login_ends_the_aws_process_alone_and_what_it_started_lives_on()
    {
        // Stands in for aws and the browser it opened: a shell that starts a second shell and waits for it.
        // The second prints "started", waits about two seconds and writes done.txt; the first would then write
        // root.txt. Cancelled in between: done.txt appears (the child lived on), root.txt never (the root died).
        var folder = Directory.CreateTempSubdirectory("bearing-aws-login-").FullName;
        var script = new ChildScript(
            """cmd /d /s /c "echo started& ping -n 3 127.0.0.1 >nul& echo done> done.txt"& echo root> root.txt""",
            """sh -c "echo started; sleep 2; echo done > done.txt"; echo root > root.txt""");
        var cli = new AwsCli(_ => ChildShell.StartInfo(script, folder));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancel = new CancellationTokenSource();
        try
        {
            var login = cli.SsoLoginAsync("work", line => { if (line == "started") { started.TrySetResult(); } }, cancel.Token);
            await started.Task.WaitAsync(Bound);

            cancel.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => login.WaitAsync(Bound));
            Assert.True(await AppearsAsync(Path.Combine(folder, "done.txt")), "what the login started did not outlive the cancel");
            await Task.Delay(TimeSpan.FromMilliseconds(500));
            Assert.False(File.Exists(Path.Combine(folder, "root.txt")), "the login process itself outlived the cancel");
        }
        finally
        {
            // The second shell ends by itself within seconds; the folder goes once it has let go of it.
            await AppearsAsync(Path.Combine(folder, "done.txt"));
            try { Directory.Delete(folder, recursive: true); } catch (IOException) { /* a temp folder, left to the OS */ }
        }
    }

    // ---- The shared runner (CliProcess, also under AzCli) ---------------------------------------------

    [Fact]
    public async Task A_run_returns_the_exit_code_and_both_streams()
    {
        var script = ChildScript.Out("to stdout").Then(ChildScript.Err("to stderr")).Then(ChildScript.Exit(3));

        var (exit, stdout, stderr) = await CliProcess.RunAsync(ChildShell.StartInfo(script), Bound, CancellationToken.None);

        Assert.Equal(3, exit);
        Assert.Equal("to stdout", stdout.Trim());
        Assert.Equal("to stderr", stderr.Trim());
    }

    [Fact]
    public async Task A_run_that_outlives_its_timeout_is_a_timeout_and_a_cancelled_one_a_cancellation()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        await Assert.ThrowsAsync<CliTimeoutException>(
            () => CliProcess.RunAsync(ChildShell.StartInfo(ChildScript.Wait(30)), TimeSpan.FromMilliseconds(300), CancellationToken.None).WaitAsync(Bound));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CliProcess.RunAsync(ChildShell.StartInfo(ChildScript.Wait(30)), Bound, cancel.Token).WaitAsync(Bound));
    }

    [Fact]
    public async Task A_program_that_does_not_exist_is_a_start_failure_carrying_the_systems_refusal()
    {
        var failure = await Assert.ThrowsAsync<CliStartException>(
            () => CliProcess.RunAsync(ChildShell.Missing(), Bound, CancellationToken.None));

        Assert.IsType<System.ComponentModel.Win32Exception>(failure.InnerException);
    }

    // ---- Helpers --------------------------------------------------------------------------------------

    /// <summary>An <see cref="AwsCli"/> whose every call runs <paramref name="script"/> in a child shell.
    /// The probe is off (60 s) and the bounds generous unless a test shortens them.</summary>
    private static AwsCli Cli(
        ChildScript script, TimeSpan? call = null, TimeSpan? ready = null, TimeSpan? probeFrom = null,
        TimeSpan? settle = null, TimeSpan? login = null)
        => new(
            _ => ChildShell.StartInfo(script),
            callTimeout: call,
            readyTimeout: ready ?? Bound,
            probeFrom: probeFrom ?? TimeSpan.FromSeconds(60),
            settle: settle ?? TimeSpan.FromMilliseconds(300),
            loginTimeout: login);

    private static IAwsSession Start(AwsCli cli, int? localPort = null)
        => cli.StartSession(Tunnel, InstanceId, Host, 1433, localPort ?? FreePort());

    private static ChildScript Lines(Func<string, ChildScript> print, IEnumerable<string> lines)
        => lines.Select(line => print(line.Trim())).Aggregate((script, next) => script.Then(next));

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task<bool> AppearsAsync(string file)
    {
        var until = Stopwatch.StartNew();
        while (!File.Exists(file))
        {
            if (until.Elapsed > Bound)
            {
                return false;
            }
            await Task.Delay(TimeSpan.FromMilliseconds(100));
        }

        return true;
    }
}
