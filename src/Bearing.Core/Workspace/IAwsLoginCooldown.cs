namespace Bearing.Core.Workspace;

/// <summary>
/// When an automatic <c>aws sso login</c> last failed, per AWS profile — so a connect nobody asked for does not
/// open a browser tab again straight away, and a script looping the <c>bearing</c> command does not open one per
/// run.
/// <para>
/// Holds profile names and times — <b>never a key, a token or anything else about the profile</b> (§1.1,
/// §1.9c). Machine-local state shared by the app and the command; not part of <c>project.json</c>.
/// </para>
/// <para>
/// The store only keeps times. How long a stamp counts, and that one in the future does not, is decided by
/// whoever asks. Best-effort (§5.2): implementations never throw from these members.
/// </para>
/// </summary>
public interface IAwsLoginCooldown
{
    /// <summary>When a login for <paramref name="profile"/> last failed, or null when none is recorded.</summary>
    DateTimeOffset? FailedAt(string profile);

    /// <summary>Record that a login for <paramref name="profile"/> failed at <paramref name="at"/>.</summary>
    void MarkFailed(string profile, DateTimeOffset at);

    /// <summary>Drop <paramref name="profile"/>'s record — a login for it succeeded.</summary>
    void Clear(string profile);
}
