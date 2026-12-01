using System;
using Bearing.Sessions;

namespace Bearing.App.Connections;

/// <summary>
/// What the app says about a saved password that has logged in here before and was then refused
/// (<see cref="ConnectionFailedException.VerifiedRefusal"/>, <see cref="CredentialResolver.IsVerified"/>). The
/// decision not to ask is the Sessions layer's; the wording is the app's, because only the app has the
/// Re-enter password… menu item it points at (the CLI never verifies anything).
/// </summary>
public static class PasswordReentryText
{
    /// <summary>Said after the server's own sentence, so the refusal does not read as "the password is missing".</summary>
    public const string Hint =
        "The saved password has worked here before, so Bearing did not ask for it again — if it has changed, "
        + "choose Re-enter password… on the connection's menu.";

    /// <summary>The reason the password prompt shows when the user chose Re-enter password….</summary>
    public const string ReenterReason = "You chose to re-enter the password.";

    /// <summary><paramref name="message"/> with <see cref="Hint"/> after it when <paramref name="verifiedRefusal"/>.</summary>
    public static string Append(string message, bool verifiedRefusal)
        => verifiedRefusal ? $"{message} {Hint}" : message;

    /// <summary>The message of <paramref name="ex"/> — with <see cref="Hint"/> when anything in its chain is a
    /// <see cref="ConnectionFailedException"/> marked as a verified refusal.</summary>
    public static string For(Exception ex, string message) => Append(message, IsVerifiedRefusal(ex));

    /// <summary>Whether <paramref name="ex"/>, or anything it wraps, is a verified refusal.</summary>
    public static bool IsVerifiedRefusal(Exception ex)
    {
        for (Exception? e = ex; e is not null; e = e.InnerException)
            if (e is ConnectionFailedException { VerifiedRefusal: true }) return true;
        return false;
    }
}
