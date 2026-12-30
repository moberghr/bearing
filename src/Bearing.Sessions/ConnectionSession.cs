using System;
using System.Threading.Tasks;
using Bearing.Core.Data;
using Bearing.Core.Schema;

namespace Bearing.Sessions;

/// <summary>
/// One live connection: the factory (owns the pool), an executor and metadata reader built on it,
/// and the lazily-loaded schema snapshot for completion. Shared by every editor tab that targets the same
/// connection <i>and database</i> (see <see cref="Key"/>). Disposing it tears down the underlying pool.
/// </summary>
public sealed class ConnectionSession : IAsyncDisposable
{
    public ConnectionSession(ConnectionInfo info, IDbConnectionFactory factory, IQueryExecutor executor, IMetadataReader metadata,
        IServerActivity activity, DateTimeOffset? credentialExpiresAt = null, bool supportsActivity = true)
    {
        ConnectionId = info.Id;
        Info = info;
        Factory = factory;
        Executor = executor;
        Metadata = metadata;
        Activity = activity;
        SupportsActivity = supportsActivity;
        CredentialExpiresAt = credentialExpiresAt;
    }

    public Guid ConnectionId { get; }

    /// <summary>This session's identity in the manager's maps: connection id + the database the pool is
    /// bound to. Two databases on one server are two sessions, not one that gets rebuilt on every switch.</summary>
    public SessionKey Key => SessionKey.For(Info);

    /// <summary>The settings snapshot this session was built from; used to detect edits that require a rebuild.</summary>
    public ConnectionInfo Info { get; }

    /// <summary>When the credential this session was built with expires (short-lived Entra tokens), or null
    /// for a fixed password. Drives disconnect-before-expiry in <see cref="ConnectionSessionManager"/>.</summary>
    public DateTimeOffset? CredentialExpiresAt { get; }

    /// <summary>The user name this pool actually logs in as: <see cref="Info"/>'s own, or the one az named for
    /// a connection that stores none (<see cref="Credential.ApplyTo"/>). Null or empty when neither names one
    /// (integrated authentication).</summary>
    public string? LoginUser { get; init; }

    public IDbConnectionFactory Factory { get; }
    public IQueryExecutor Executor { get; }
    public IMetadataReader Metadata { get; }

    /// <summary>The server's sessions, and the two actions on one (#101). Reached from a leased session so a
    /// panel polling it can never be the reason a connection is opened (§1.5).</summary>
    public IServerActivity Activity { get; }

    /// <summary>Whether <see cref="Activity"/> answers at all — <c>IDbProvider.SupportsServerActivity</c>,
    /// carried here because the panel has the session and not the provider. False means the engine has no
    /// implementation, which is a different thing from a server with no sessions.</summary>
    public bool SupportsActivity { get; }

    /// <summary>Schema for completion; null until the first <see cref="IConnectionSessionManager.EnsureSchemaAsync"/>.</summary>
    public ISchemaSnapshot? Snapshot { get; internal set; }

    // Lifetime bookkeeping — all mutated only under the manager's lock. A session is disposed only
    // when it is no longer live AND has no active leases, so a running query is never pulled out from
    // under. LeaseCount > 0 also exempts it from idle eviction.
    internal int LeaseCount;
    internal DateTime LastUsedUtc;
    /// <summary>Removed from the live map (evicted / rebuilt / swept) but kept alive until its last lease
    /// releases; disposed then. New requests build a fresh session rather than reuse a retired one.</summary>
    internal bool Retired;

    /// <summary>The tunnel the factory dials through — an SSH forward or an AWS Session Manager session
    /// (<see cref="ITunnelHandle"/>) — or null for a direct connection. Disposed after the factory, so the
    /// pool's sockets close before the forward under them does.</summary>
    public IAsyncDisposable? Tunnel { get; init; }

    /// <summary>The tunnel under this pool has ended, so its loopback port leads nowhere.</summary>
    internal bool TunnelLost => Tunnel is ITunnelHandle { IsAlive: false };

    /// <summary>Whether losing the tunnel marks the connection failed: yes unless the handle says otherwise
    /// (<see cref="ITunnelHandle.LossIsFailure"/> — an AWS Session Manager session, which the service ends by
    /// design). A session with no handle to ask keeps the answer it had before the question existed.</summary>
    internal bool TunnelLossIsFailure => Tunnel is not ITunnelHandle { LossIsFailure: false };

    public async ValueTask DisposeAsync()
    {
        try { await Factory.DisposeAsync(); }
        finally
        {
            if (Tunnel is not null)
            {
                await Tunnel.DisposeAsync();
            }
        }
    }
}
