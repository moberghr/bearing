using System;
using Bearing.Core.Data;

namespace Bearing.Sessions;

/// <summary>
/// A way to the server that is not the server itself: a loopback port something else keeps open — an SSH
/// forward (<see cref="SshTunnelHandle"/>) or an AWS Session Manager session (<see cref="AwsTunnelHandle"/>).
/// Whoever builds a pool or a schema reader on one holds it, disposes it <b>after</b> the factory built on it,
/// and drops what it built when the tunnel ends on its own.
/// </summary>
public interface ITunnelHandle : IAsyncDisposable
{
    /// <summary>Where the driver dials: always a loopback address. Only the connection factory sees it —
    /// sessions, messages and pool identity keep the real host (§1.12).</summary>
    TunnelEndpoint Endpoint { get; }

    /// <summary>False once the tunnel has ended (or the handle was disposed): nothing more reaches the server
    /// through <see cref="Endpoint"/>.</summary>
    bool IsAlive { get; }

    /// <summary>Run <paramref name="onLost"/> once when the tunnel ends on its own — straight away if it
    /// already has. Not run for a dispose. Runs on whatever thread noticed the loss.</summary>
    void WhenLost(Action onLost);

    /// <summary>
    /// Whether a tunnel ending on its own is a failure to show on the connection. True for SSH: a dropped SSH
    /// session is something that broke. False for AWS Session Manager: the service ends an idle session by
    /// design, so the pool is evicted and the connection reads Disconnected until the next query reconnects.
    /// </summary>
    bool LossIsFailure { get; }
}
