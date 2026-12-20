namespace Bearing.Core.Data;

/// <summary>
/// Reach the database through an AWS bastion with Session Manager, no SSH: Bearing finds the bastion EC2
/// instance by its tags, has the <c>aws</c> CLI open a port-forwarding session to the connection's
/// <c>Host:Port</c> <b>as the bastion sees it</b>, and the driver connects to the loopback port that session
/// opens.
/// <para>
/// No secret lives here, and none is kept anywhere else for it: the <c>aws</c> process resolves the profile
/// itself (§1.9c). A profile name, a region and two tag values are all this record holds.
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

    /// <summary>Whether two tunnel settings reach the server the same way: all four values, trimmed, a blank
    /// optional one equal to a missing one. Tag values and profile names are compared as written — AWS treats
    /// both as case-sensitive. Null equals null (both without an AWS tunnel).</summary>
    public static bool SameRoute(AwsTunnel? a, AwsTunnel? b)
        => (a is null && b is null)
           || (a is not null && b is not null
               && string.Equals(a.Profile.Trim(), b.Profile.Trim(), StringComparison.Ordinal)
               && string.Equals(Optional(a.Region), Optional(b.Region), StringComparison.Ordinal)
               && string.Equals(a.BastionName.Trim(), b.BastionName.Trim(), StringComparison.Ordinal)
               && string.Equals(Optional(a.BastionEnvironment), Optional(b.BastionEnvironment), StringComparison.Ordinal));

    /// <summary>An optional value as it is used: trimmed, null when nothing is left.</summary>
    public static string? Optional(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
