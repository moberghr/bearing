namespace Bearing.App.Connections;

/// <summary>
/// A connection's server state, drawn by <c>Controls/ConnectionBeacon</c>. Independent of the environment
/// colour: green when <see cref="Connected"/>, blue while <see cref="Connecting"/>, red only when
/// <see cref="Failed"/>, and a neutral mark when merely <see cref="Disconnected"/>.
/// </summary>
public enum ConnectionState
{
    /// <summary>Not linked, and nothing went wrong: never opened, closed on purpose, or a cancelled attempt.</summary>
    Disconnected,
    Connecting,
    Connected,
    /// <summary>
    /// Not linked because the latest attempt failed, or a tunnel dropped
    /// (<c>IConnectionSessionManager.LastConnectFailed</c>). The one state that is a problem: tabs show their
    /// icon only in this one, so a fresh start with nothing opened yet is not a strip of red.
    /// </summary>
    Failed,
}
