using System;

namespace Bearing.Sessions;

/// <summary>Thrown when a connection cannot be established; carries a user-facing message.</summary>
public sealed class ConnectionFailedException : Exception
{
    public ConnectionFailedException(string message, Exception? inner = null) : base(message, inner) { }

    /// <summary>
    /// The user declined to go on (dismissed the password prompt) — nothing about the server was learned.
    /// Kept typed, not read from the message: a declined attempt must not mark the connection as failed
    /// (<see cref="IConnectionSessionManager.LastConnectFailed"/>).
    /// </summary>
    public bool Declined { get; init; }
}
