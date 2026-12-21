using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Bearing.Core.Data;

namespace Bearing.Sessions;

/// <summary>
/// The one connect recipe shared by <see cref="ConnectionSessionManager"/> (query sessions) and
/// <see cref="SchemaBrowser"/> (metadata reads): resolve the credential (stored password / prompt / Entra
/// token, keyed by connection id so a database-cloned <see cref="ConnectionInfo"/> reuses the same
/// credential), resolve the provider, and create a connection factory. The returned
/// <see cref="Credential"/> carries an optional expiry the caller records for disconnect-before-expiry.
/// Callers keep their own pooling/lifecycle.
/// </summary>
internal static class ConnectionFactoryBuilder
{
    /// <param name="userAsked">The user asked for this connect (Connect / Reconnect). Only an AWS Session
    /// Manager tunnel reads it: such a connect may open the browser for a login inside the cooldown
    /// (<see cref="AwsTunnels.OpenAsync"/>). A query run, a tree expand or a warm-up passes false.</param>
    public static async Task<(IDbProvider Provider, IDbConnectionFactory Factory, Credential Credential, ITunnelHandle? Tunnel)> BuildAsync(
        IProviderRegistry providers, CredentialResolver? credentials, ConnectionInfo info,
        bool forceRefresh, CancellationToken ct, bool userAsked = false)
    {
        var credential = credentials is null
            ? new Credential(null, null)
            : await credentials.ResolveAsync(info, forceRefresh, ct);
        var provider = providers.Get(info.ProviderId);
        var target = credential.ApplyTo(info);
        var tunnel = await RouteAsync(credentials, provider, target, ct, userAsked: userAsked);
        try
        {
            return (provider, CreateFactory(provider, target, credential.Secret, tunnel), credential, tunnel);
        }
        catch
        {
            if (tunnel is not null)
            {
                await tunnel.DisposeAsync();
            }
            throw;
        }
    }

    /// <summary>
    /// Build a throwaway factory with the credential the caller has in hand — the connection dialog's Test, with
    /// a typed password and SSH secret not saved yet — test it, and tear it all down. Same route as
    /// <see cref="BuildAsync"/>, so a test reaches the server the way a connect will. Test is the user asking,
    /// and an AWS Session Manager session it opens is its own: never the pools', and ended here.
    /// </summary>
    public static async Task<bool> TestAsync(IProviderRegistry providers, CredentialResolver? credentials,
        ConnectionInfo info, string? password, string? sshSecret, CancellationToken ct)
    {
        var provider = providers.Get(info.ProviderId);
        var tunnel = await RouteAsync(credentials, provider, info, ct, sshSecret, userAsked: true, ownSession: true);
        try
        {
            var factory = CreateFactory(provider, info, password, tunnel);
            try
            {
                return await factory.TestConnectionAsync(ct);
            }
            finally
            {
                await factory.DisposeAsync();
            }
        }
        finally
        {
            if (tunnel is not null)
            {
                await tunnel.DisposeAsync();
            }
        }
    }

    /// <summary>
    /// The one place a factory is created from a routed connection: without a tunnel the two-argument
    /// overload, with one the three-argument overload handing the provider the connection <b>as it is</b> and the
    /// tunnel's loopback end. What the provider does with the two is its own business — the default member
    /// rewrites the host and port (what the driver of a TCP engine dials), an HTTP engine keeps the real host
    /// for its certificate, <c>Host</c> header and signature. Only the factory sees the loopback end (§1.12).
    /// </summary>
    internal static IDbConnectionFactory CreateFactory(
        IDbProvider provider, ConnectionInfo info, string? password, ITunnelHandle? tunnel)
        => CreateFactory(provider, info, password, tunnel?.Endpoint);

    /// <summary><see cref="CreateFactory(IDbProvider, ConnectionInfo, string?, ITunnelHandle?)"/> for a loopback
    /// end already in hand (null = no tunnel).</summary>
    internal static IDbConnectionFactory CreateFactory(
        IDbProvider provider, ConnectionInfo info, string? password, TunnelEndpoint? tunnel)
        => tunnel is null
            ? provider.CreateConnectionFactory(info, password)
            : provider.CreateConnectionFactory(info, password, tunnel);

    /// <summary>
    /// For a connection with an <see cref="ConnectionInfo.SshTunnel"/> or an <see cref="ConnectionInfo.AwsTunnel"/>,
    /// a freshly opened tunnel (or a lease on a shared one); null for a direct connection. <paramref name="info"/>
    /// is never rewritten: the caller hands it, as it is, and the tunnel to
    /// <see cref="CreateFactory(IDbProvider, ConnectionInfo, string?, ITunnelHandle?)"/>, owns the tunnel and
    /// disposes it after the factory built on it. Only the factory sees the loopback end; sessions, messages and
    /// pool identity keep the real host.
    /// <para>
    /// A connection naming <b>both</b> tunnels is refused — only a hand-edited project can — never routed through
    /// one of them with the other silently ignored.
    /// </para>
    /// </summary>
    internal static async Task<ITunnelHandle?> RouteAsync(
        CredentialResolver? credentials, IDbProvider provider, ConnectionInfo info, CancellationToken ct,
        string? typedSshSecret = null, bool userAsked = false, bool ownSession = false)
    {
        if (info.SshTunnel is null && info.AwsTunnel is null)
        {
            return null;
        }
        if (info.SshTunnel is not null && info.AwsTunnel is not null)
        {
            throw new ConnectionFailedException(
                $"'{info.Name}' names both an SSH tunnel and an AWS Session Manager tunnel. Remove one of them from "
                + "the connection.");
        }
        var aws = info.AwsTunnel is not null;
        if (!provider.SupportsTunnel)
        {
            // Only a hand-edited project.json gets here (the dialog neither shows nor saves a tunnel for such an
            // engine). Refused, not ignored: a connection that says it goes through a bastion must not quietly go
            // direct.
            throw new ConnectionFailedException(
                $"'{info.Name}' names {TunnelKind(aws)}, which {provider.DisplayName} connections can't use: they reach "
                + "an HTTPS endpoint, not a host and port. Remove the tunnel from the connection.");
        }
        if (aws && info.AwsTunnel!.HostIsNameTag)
        {
            RequireUsableNameTag(provider, info);
        }
        if (credentials is null)
        {
            throw new ConnectionFailedException($"'{info.Name}' needs {TunnelKind(aws)}, and nothing here can open one.");
        }
        var (host, port) = ForwardTarget(provider, info);
        return aws
            ? await credentials.Aws.OpenAsync(info, host, port, userAsked, ct, ownSession)
            : await credentials.Ssh.OpenAsync(info, host, port, ct, typedSshSecret);
    }

    private static string TunnelKind(bool aws) => aws ? "an AWS Session Manager tunnel" : "an SSH tunnel";

    /// <summary>
    /// For an AWS tunnel whose Host is looked up as an EC2 Name tag (<see cref="AwsTunnel.HostIsNameTag"/>): what
    /// makes that impossible, refused here — before any <c>aws</c> call — in its own sentence. The dialog offers
    /// none of the three, so only a hand-edited project or a pasted connection gets here.
    /// <list type="bullet">
    /// <item>An engine that still uses Host as a name through a tunnel (<see cref="IDbProvider.TunnelUsesHostName"/>):
    /// a tag is not the name its certificate, <c>Host</c> header or signature is for.</item>
    /// <item>A blank Host, or one holding a comma: <see cref="AwsTunnels.FlawInNameTag"/>, the one copy of
    /// that rule, which the dialog asks too.</item>
    /// </list>
    /// </summary>
    private static void RequireUsableNameTag(IDbProvider provider, ConnectionInfo info)
    {
        var lead = $"'{info.Name}' looks its Host up as an EC2 Name tag";
        if (provider.TunnelUsesHostName)
        {
            throw new ConnectionFailedException(
                $"{lead}, which {provider.DisplayName} connections can't use through a tunnel: they need the server's "
                + "own host name for the certificate and the request. Turn the lookup off and give the host.");
        }
        switch (AwsTunnels.FlawInNameTag(info.Host))
        {
            case null:
                return;
            case AwsTunnels.NameTagFlaw.Blank:
                throw new ConnectionFailedException($"{lead}, and Host is blank.");
            case AwsTunnels.NameTagFlaw.Comma:
                throw new ConnectionFailedException($"{lead}, and a Name tag holding a comma can't be looked up.");
            default:
                // A flaw added to the rule later is still a refusal here, never a tag passed on to the lookup.
                throw new ConnectionFailedException($"{lead}, and Host can't be looked up as a Name tag.");
        }
    }

    /// <summary>
    /// Where the tunnel should forward to: the connection's host and port as the SSH server — or the AWS bastion
    /// — sees them. A port of 0 (SQL Server's "default") is the engine's declared default port, since a forward
    /// needs a real one. A SQL Server named instance (<c>host\instance</c>) is refused: its port is found through
    /// the SQL Browser service over UDP, which a TCP forward cannot carry, and the loopback address would drop
    /// the instance name anyway. Not asked of a Host that is an EC2 Name tag
    /// (<see cref="AwsTunnel.HostIsNameTag"/>): that text is a tag, looked up when the session starts, and names
    /// no instance.
    /// </summary>
    internal static (string Host, int Port) ForwardTarget(IDbProvider provider, ConnectionInfo info)
    {
        var aws = info.AwsTunnel is not null && info.SshTunnel is null;
        var host = info.Host.Trim();
        var nameTag = aws && info.AwsTunnel!.HostIsNameTag;
        if (!nameTag && ConnectionEndpoint.IsNamedInstance(host))
        {
            throw new ConnectionFailedException(
                $"'{info.Name}' names a SQL Server instance ({host}), which can't be reached through {TunnelKind(aws)}: "
                + "its port is looked up through the SQL Browser service. Give the server's host and the instance's port instead.");
        }
        if (info.Port is > 0 and <= 65535)
        {
            return (host, info.Port);
        }
        var declared = provider.ConnectionFields
            .FirstOrDefault(f => string.Equals(f.Key, "Port", StringComparison.OrdinalIgnoreCase))?.Default;
        if (int.TryParse(declared, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is > 0 and <= 65535)
        {
            return (host, port);
        }
        throw new ConnectionFailedException(
            $"'{info.Name}' has no port to forward to through the {(aws ? "AWS Session Manager" : "SSH")} tunnel.");
    }
}
