using System;
using Bearing.Core.Data;
using Bearing.Sessions;

namespace Bearing.App.Connections;

/// <summary>
/// The connection dialog's AWS Session Manager fields as pure logic (§2.5): typed text in,
/// <see cref="AwsTunnel"/> out, and what stops it from being saved. Nothing here connects, starts a process or
/// reads a file — how the session is opened is <c>Bearing.Sessions.AwsTunnels</c>' (§2.6).
/// </summary>
public static class AwsTunnelForm
{
    /// <summary>
    /// The note under the fields. One copy, here, so the sentence the dialog shows is the one the tests read.
    /// It says what Bearing does and what it needs; the login sentence names the condition that is checked (the
    /// profile has SSO settings) and never promises a login for a profile with stored keys, which gets none.
    /// The lookup sentence says when the address is looked up (each session start) and what is found (one
    /// running EC2 instance) — and that a managed database is not one.
    /// </summary>
    public const string Note =
        "Host and Port on the Connection tab are the server as the bastion sees it. Bearing finds the running "
        + "bastion instance by its Name tag — and its Environment tag, when one is given — and opens a Session "
        + "Manager port-forwarding session through it. With \"Host is an EC2 Name tag\" on, Host is the server "
        + "instance's Name tag instead: each time a session starts, Bearing looks up the one running instance that "
        + "has it and forwards to its private IP address (EC2 instances only — not RDS). "
        + "With no Region, the AWS CLI uses the profile's own. "
        + "Needs AWS CLI v2 and the Session Manager plugin. When the AWS login has expired and the profile has "
        + "SSO settings, Bearing runs `aws sso login`, which opens the browser; a profile with stored keys is "
        + "never sent to a login. Verify Full through a tunnel checks 127.0.0.1 on PostgreSQL, SQL Server and MySQL.";

    /// <summary>The tunnel the boxes describe: every value trimmed, a blank Region or Environment tag left out
    /// (null — the CLI resolves the region; the bastion is found by its Name tag alone). A blank Profile or
    /// Name tag is built as blank, not refused: <see cref="Problem"/> says what is missing.</summary>
    /// <param name="hostIsNameTag">The "Host is an EC2 Name tag" box (<see cref="AwsTunnel.HostIsNameTag"/>).</param>
    public static AwsTunnel Build(string? profile, string? region, string? bastionName, string? bastionEnvironment,
        bool hostIsNameTag = false)
        => new()
        {
            Profile = (profile ?? "").Trim(),
            Region = AwsTunnel.Optional(region),
            BastionName = (bastionName ?? "").Trim(),
            BastionEnvironment = AwsTunnel.Optional(bastionEnvironment),
            HostIsNameTag = hostIsNameTag,
        };

    /// <summary>What the chosen AWS tunnel is missing, or null when it can be saved — and null for no AWS tunnel
    /// at all. <paramref name="databaseHost"/> is the Connection tab's host: a SQL Server named instance
    /// (<c>host\instance</c>) can't be reached through a port forward
    /// (<see cref="ConnectionEndpoint.IsNamedInstance"/>). With <see cref="AwsTunnel.HostIsNameTag"/> on, the
    /// host is a tag instead: it must be there, and it cannot hold a comma — the two things the connect would
    /// refuse (<c>ConnectionFactoryBuilder</c>) — and it names no instance. Save refuses while there is one.</summary>
    public static string? Problem(AwsTunnel? tunnel, string? databaseHost = null)
        => tunnel is null ? null
           : string.IsNullOrWhiteSpace(tunnel.Profile) ? "AWS profile is required."
           : string.IsNullOrWhiteSpace(tunnel.BastionName) ? "Bastion Name tag is required."
           : tunnel.HostIsNameTag ? NameTagProblem(databaseHost)
           : ConnectionEndpoint.IsNamedInstance(databaseHost)
               ? "A SQL Server named instance can't be reached through an AWS Session Manager tunnel — use the server's host and the instance's port."
           : null;

    /// <summary>The connect recipe's own rule (<see cref="AwsTunnels.FlawInNameTag"/>), in the dialog's words.</summary>
    private static string? NameTagProblem(string? host)
        => AwsTunnels.FlawInNameTag(host) switch
        {
            null => null,
            AwsTunnels.NameTagFlaw.Blank => "Host is required: with the lookup on, it is the server instance's Name tag.",
            AwsTunnels.NameTagFlaw.Comma => "A Name tag holding a comma can't be looked up.",
            // A flaw added to the rule later is still a problem here: Save never accepts what the connect refuses.
            _ => "Host can't be looked up as a Name tag.",
        };

    /// <summary>
    /// What a change of profile writes into the Region box, or null to leave the box alone.
    /// <para>
    /// The box is the control's to write only while it is blank or still holds what an earlier profile put there
    /// (<paramref name="lastFill"/>): then it takes the new profile's region, or goes blank when that profile
    /// sets none — so typing on from <c>dev</c> to <c>dev-eu</c> does not leave <c>dev</c>'s region behind. A
    /// region the user typed, or one loaded with a saved connection, is never overwritten.
    /// </para>
    /// </summary>
    /// <param name="region">The Region box as it is now.</param>
    /// <param name="lastFill">What the last profile change wrote there, or null when it wrote nothing.</param>
    /// <param name="profileRegion">The region the config file gives the profile now in the Profile box, or null
    /// when the profile is not listed or sets none.</param>
    public static string? RegionFill(string? region, string? lastFill, string? profileRegion)
    {
        var current = (region ?? "").Trim();
        var ours = current.Length == 0 || string.Equals(current, lastFill, StringComparison.Ordinal);
        if (!ours)
        {
            return null;
        }
        var fill = AwsTunnel.Optional(profileRegion) ?? "";

        return string.Equals(fill, current, StringComparison.Ordinal) ? null : fill;
    }
}
