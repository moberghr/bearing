namespace Bearing.Core.Data;

/// <summary>
/// Reach the database through an AWS bastion with Session Manager, no SSH: Bearing finds the bastion EC2
/// instance by its tags, has the <c>aws</c> CLI open a port-forwarding session to the connection's
/// <c>Host:Port</c> <b>as the bastion sees it</b>, and the driver connects to the loopback port that session
/// opens.
/// <para>
/// No secret lives here, and none is kept anywhere else for it: the <c>aws</c> process resolves the profile
/// itself (§1.9c). A profile name, a region, two tag values and one switch are all this record holds.
/// </para>
/// </summary>
public sealed record AwsTunnel
{
    /// <summary>The AWS CLI profile the lookup and the session run under.</summary>
    public string Profile { get; init; } = "";

    /// <summary>The region to pass to the CLI. Null or blank = none is passed and the CLI resolves it (the
    /// profile's <c>region</c>, <c>AWS_REGION</c>).</summary>
    public string? Region { get; init; }

    /// <summary>The bastion instance's <c>Name</c> tag. Required.</summary>
    public string BastionName { get; init; } = "";

    /// <summary>The bastion instance's <c>Environment</c> tag. Null or blank = that filter is left out.</summary>
    public string? BastionEnvironment { get; init; }

    /// <summary>
    /// True when the connection's <c>Host</c> is not a host but the <c>Name</c> tag of the EC2 instance the
    /// server runs on: every time a session is started, the one running instance carrying that tag is looked up
    /// and the session forwards to its private IPv4 address. False (the default, and what a record saved before
    /// this existed reads as): <c>Host</c> is the server as the bastion sees it, used as written.
    /// <para>
    /// EC2 instances only — a managed database (RDS) is not an instance and is not found. Not offered for an
    /// engine that still needs the host as a name through a tunnel
    /// (<see cref="IDbProvider.TunnelUsesHostName"/>); a connect naming it there is refused.
    /// </para>
    /// </summary>
    public bool HostIsNameTag { get; init; }

    /// <summary>Whether two tunnel settings reach the server the same way: all four values, trimmed, a blank
    /// optional one equal to a missing one, and whether Host is looked up as a tag. Tag values and profile names
    /// are compared as written — AWS treats both as case-sensitive. Null equals null (both without an AWS
    /// tunnel).</summary>
    public static bool SameRoute(AwsTunnel? a, AwsTunnel? b)
        => (a is null && b is null)
           || (a is not null && b is not null
               && string.Equals(a.Profile.Trim(), b.Profile.Trim(), StringComparison.Ordinal)
               && string.Equals(Optional(a.Region), Optional(b.Region), StringComparison.Ordinal)
               && string.Equals(a.BastionName.Trim(), b.BastionName.Trim(), StringComparison.Ordinal)
               && string.Equals(Optional(a.BastionEnvironment), Optional(b.BastionEnvironment), StringComparison.Ordinal)
               // The same Host text is another server when one of the two reads it as a tag.
               && a.HostIsNameTag == b.HostIsNameTag);

    /// <summary>An optional value as it is used: trimmed, null when nothing is left.</summary>
    public static string? Optional(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
