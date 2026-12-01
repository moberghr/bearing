namespace Bearing.Core.Workspace;

/// <summary>
/// A per-machine record that a connection's saved password has logged in at least once. Once it has, a later
/// refused login is not treated as "the password is missing": nobody is asked for it again until the user
/// chooses to re-enter it.
/// <para>
/// Holds connection ids and the date each was first verified — <b>never a password or a hash of one</b> (§1.1).
/// It is machine-local state: not part of <c>project.json</c>, an export or the clipboard, because "this password
/// worked here" says nothing about another machine's keychain.
/// </para>
/// <para>
/// Best-effort (§5.2): implementations never throw from these members. A record that could not be written is
/// still honoured for the rest of the session.
/// </para>
/// </summary>
public interface IVerifiedLogins
{
    /// <summary>Whether <paramref name="connectionId"/>'s saved password has logged in on this machine.</summary>
    bool IsVerified(Guid connectionId);

    /// <summary>Record that <paramref name="connectionId"/>'s saved password just logged in.</summary>
    void MarkVerified(Guid connectionId);

    /// <summary>Drop the record — the password changed, was removed, or the connection now points elsewhere.</summary>
    void Forget(Guid connectionId);
}
