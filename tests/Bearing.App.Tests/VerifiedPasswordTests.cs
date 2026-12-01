using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Bearing.Core.Data;
using Bearing.Core.Workspace;
using Bearing.Sessions;
using Xunit;

namespace Bearing.App.Tests;

/// <summary>
/// Once a saved password has logged in on this machine, a later refused login does not raise the password
/// prompt as if the password were missing (<see cref="IVerifiedLogins"/>, <see cref="AuthRetry"/>). A refusal no
/// password can fix (<see cref="DbErrorKind.LoginBlocked"/>) never asks at all, and a prompt that does appear says
/// why. Driven through the real connect recipe (<see cref="ConnectionSessionManager"/>) with hand-rolled fakes.
/// </summary>
public class VerifiedPasswordTests
{
    private const string Saved = "the-saved-password";
    private const string Changed = "the-changed-password";

    private static ConnectionInfo Conn(CredentialKind kind = CredentialKind.StoredPassword) => new()
    {
        Id = Guid.NewGuid(),
        Name = "prod",
        ProviderId = "postgres",
        Host = "db.example",
        Port = 5432,
        Database = "app",
        User = "karlo",
        CredentialKind = kind,
    };

    private sealed record Rig(
        FakeProvider Provider, FakeSecretStore Store, ICredentialPrompt Prompt, FakeVerifiedLogins Verified,
        CredentialResolver Resolver, ConnectionSessionManager Sessions);

    private static Rig NewRig(
        ICredentialPrompt prompt, FakeVerifiedLogins? verified = null, FakeSecretStore? store = null,
        IEntraTokenProvider? tokens = null)
    {
        var provider = new FakeProvider();
        store ??= new FakeSecretStore();
        verified ??= new FakeVerifiedLogins();
        var resolver = new CredentialResolver(() => store, prompt,
            tokens ?? new FakeEntraTokens(_ => new Credential(null, null)), verified: verified);
        return new Rig(provider, store, prompt, verified, resolver,
            new ConnectionSessionManager(provider, () => resolver, runSweepTimer: false));
    }

    // ---- a verified connection that is refused ---------------------------------------------------------

    [Fact]
    public async Task A_refused_login_whose_saved_password_has_worked_here_does_not_ask()
    {
        var info = Conn();
        var prompt = new FakeCredentialPrompt(Changed);
        var rig = NewRig(prompt, new FakeVerifiedLogins(info.Id));
        rig.Store.Seed(info.Id, Saved);
        rig.Provider.AcceptsPassword = p => p == Changed;   // the password was changed on the server

        var ex = await Assert.ThrowsAsync<ConnectionFailedException>(
            () => rig.Sessions.ConnectForUserAsync(info, CancellationToken.None));

        Assert.Equal(0, prompt.Calls);
        Assert.Equal(1, rig.Provider.FactoriesCreated);   // one attempt, no retry
        Assert.Contains("password authentication failed", ex.Message);   // the server's own sentence
        Assert.True(ex.VerifiedRefusal);   // typed: the host words the hint, never reads it from the message
        Assert.False(ex.Declined);
        Assert.DoesNotContain(Saved, ex.Message);
    }

    [Fact]
    public void A_verified_connection_cannot_be_refreshed_and_an_unverified_one_can()
    {
        var info = Conn();
        var verified = new FakeVerifiedLogins();
        var rig = NewRig(new FakeCredentialPrompt(), verified);

        Assert.True(rig.Resolver.CanRefresh(info));
        verified.MarkVerified(info.Id);
        Assert.False(rig.Resolver.CanRefresh(info));
        Assert.True(rig.Resolver.IsVerified(info));
    }

    [Fact]
    public void A_record_on_an_engine_without_passwords_verifies_nothing()
    {
        var info = Conn();
        var resolver = new CredentialResolver(() => new FakeSecretStore(), new FakeCredentialPrompt(),
            new FakeEntraTokens(_ => new Credential(null, null)), takesPassword: _ => false,
            verified: new FakeVerifiedLogins(info.Id));

        Assert.False(resolver.IsVerified(info));
    }

    [Fact]
    public async Task Only_a_verified_refusal_is_marked_as_one()
    {
        var info = Conn();
        var verified = new FakeVerifiedLogins();
        var prompt = new FakeCredentialPrompt();   // no answers: an unverified refusal's prompt is dismissed
        var rig = NewRig(prompt, verified);
        rig.Store.Seed(info.Id, Saved);
        rig.Provider.AcceptsPassword = _ => false;

        var unverified = await Assert.ThrowsAsync<ConnectionFailedException>(
            () => rig.Sessions.ConnectForUserAsync(info, CancellationToken.None));
        Assert.False(unverified.VerifiedRefusal);

        verified.MarkVerified(info.Id);
        var verifiedRefusal = await Assert.ThrowsAsync<ConnectionFailedException>(
            () => rig.Sessions.ConnectForUserAsync(info, CancellationToken.None));
        Assert.True(verifiedRefusal.VerifiedRefusal);
        await rig.Sessions.DisposeAsync();
    }

    [Fact]
    public async Task A_record_is_ignored_while_the_keychain_cannot_be_reached_so_the_refusal_asks()
    {
        // Verified in an earlier session; today the keyring is down, so the attempt goes out without the saved
        // password. Saying "the saved password worked before, so Bearing did not ask" would be a cause nobody
        // checked — and the user would be stuck. The record is ignored and the refusal asks, as unverified.
        var info = Conn();
        var prompt = new FakeCredentialPrompt(Saved);
        var rig = NewRig(prompt, new FakeVerifiedLogins(info.Id), new FakeSecretStore { CanStore = false });
        rig.Provider.AcceptsPassword = p => p == Saved;

        Assert.False(rig.Resolver.IsVerified(info));
        Assert.True(rig.Resolver.CanRefresh(info));
        await rig.Sessions.ConnectForUserAsync(info, CancellationToken.None);

        Assert.Equal(1, prompt.Calls);
        var message = Assert.Single(prompt.Messages);
        Assert.NotNull(message);
        Assert.Contains("password authentication failed", message);   // the server's reason, not "missing"
        Assert.Equal(Saved, rig.Provider.LastPassword);
    }

    [Fact]
    public async Task A_connect_in_flight_with_the_old_keychain_password_cannot_verify_a_password_changed_meanwhile()
    {
        var info = Conn();
        var rig = NewRig(new FakeCredentialPrompt());
        rig.Store.Seed(info.Id, Saved);
        var used = await rig.Resolver.ResolveAsync(info, forceRefresh: false, CancellationToken.None);
        Assert.Equal(Saved, used.Secret);

        // The dialog saves a new password while that connect is still on its way.
        rig.Resolver.PasswordChanged(info.Id);
        await rig.Store.SetPasswordAsync(info.Id, Changed, CancellationToken.None);
        await rig.Resolver.SaveIfWorkedAsync(info, used);   // the old connect lands

        Assert.False(rig.Verified.IsVerified(info.Id));
        Assert.Equal(0, rig.Verified.Marks);
    }

    [Fact]
    public async Task A_reentry_whose_connect_never_resolved_leaves_nothing_to_ask_later()
    {
        // Re-enter password begins a re-entry, then connects; if that connect is served without resolving (it
        // joined one already in flight), EndReentry must leave no flag for background work to find.
        var info = Conn();
        var prompt = new FakeCredentialPrompt("typed");
        var rig = NewRig(prompt, new FakeVerifiedLogins(info.Id));
        rig.Store.Seed(info.Id, Saved);

        var generation = rig.Resolver.BeginReentry(info.Id, "You chose to re-enter the password.");
        Assert.False(rig.Verified.IsVerified(info.Id));   // the record goes with the re-entry
        rig.Resolver.EndReentry(info.Id, generation);
        var later = await rig.Resolver.ResolveAsync(info, forceRefresh: false, CancellationToken.None);

        Assert.Equal(0, prompt.Calls);
        Assert.Equal(Saved, later.Secret);
    }

    [Fact]
    public async Task Ending_a_reentry_keeps_a_refresh_a_later_refusal_asked_for()
    {
        // A refused login lands between the re-entry and its end: its refresh is the one its retry needs, and the
        // re-entry must not take it back — that retry still asks, once, with its own reason.
        var info = Conn();
        var prompt = new FakeCredentialPrompt("typed");
        var rig = NewRig(prompt);
        rig.Store.Seed(info.Id, Saved);

        var reentry = rig.Resolver.BeginReentry(info.Id, "You chose to re-enter the password.");
        Assert.True(rig.Resolver.InvalidateIfUnchanged(info.Id, reentry, "28P01: password authentication failed"));
        rig.Resolver.EndReentry(info.Id, reentry);
        var retried = await rig.Resolver.ResolveAsync(info, forceRefresh: false, CancellationToken.None);

        Assert.Equal(1, prompt.Calls);
        Assert.Equal("typed", retried.Secret);
        Assert.Contains("password authentication failed", Assert.Single(prompt.Messages));
    }

    // ---- an unverified connection that is refused ------------------------------------------------------

    [Fact]
    public async Task An_unverified_refused_login_asks_once_and_says_why()
    {
        var info = Conn();
        var prompt = new FakeCredentialPrompt(Changed);
        var rig = NewRig(prompt);
        rig.Store.Seed(info.Id, Saved);
        rig.Provider.AcceptsPassword = p => p == Changed;

        await rig.Sessions.ConnectForUserAsync(info, CancellationToken.None);

        Assert.Equal(1, prompt.Calls);
        Assert.Equal(Changed, rig.Provider.LastPassword);
        var message = Assert.Single(prompt.Messages);
        Assert.NotNull(message);
        Assert.Contains("password authentication failed", message);       // the server's reason
        Assert.Contains(ConnectionEndpoint.Full(info), message);          // which connection
        Assert.DoesNotContain(Saved, message);
    }

    [Fact]
    public async Task Re_entering_forgets_the_record_and_a_saved_success_records_it_again()
    {
        var info = Conn();
        var prompt = new FakeCredentialPrompt(Changed);
        var verified = new FakeVerifiedLogins();
        var rig = NewRig(prompt, verified);
        rig.Store.Seed(info.Id, Saved);
        rig.Provider.AcceptsPassword = p => p == Changed;

        await rig.Sessions.ConnectForUserAsync(info, CancellationToken.None);

        Assert.Equal(1, verified.Forgets);   // the answer dropped the record
        Assert.Equal(1, verified.Marks);     // the success, once the keychain held it, set it
        Assert.True(verified.IsVerified(info.Id));
        Assert.Equal(Changed, await rig.Store.GetPasswordAsync(info.Id, CancellationToken.None));
    }

    [Fact]
    public async Task A_typed_password_the_keychain_cannot_keep_is_not_recorded()
    {
        var info = Conn();
        var prompt = new FakeCredentialPrompt(Changed);
        var rig = NewRig(prompt, store: new FakeSecretStore { CanStore = false });
        rig.Provider.AcceptsPassword = p => p == Changed;

        await rig.Sessions.ConnectForUserAsync(info, CancellationToken.None);

        Assert.Equal(1, prompt.Calls);
        Assert.Equal(0, rig.Verified.Marks);
        Assert.False(rig.Verified.IsVerified(info.Id));
    }

    // ---- refusals no password can fix -------------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_login_no_password_can_fix_never_asks(bool verifiedBefore)
    {
        var info = Conn();
        var prompt = new FakeCredentialPrompt(Changed);
        var rig = NewRig(prompt, verifiedBefore ? new FakeVerifiedLogins(info.Id) : null);
        rig.Store.Seed(info.Id, Saved);
        var blocked = new InvalidOperationException($"{FakeProvider.LoginBlockedState}: role \"karlo\" is not permitted to log in");
        rig.Provider.TestThrows = blocked;

        var ex = await Assert.ThrowsAsync<ConnectionFailedException>(
            () => rig.Sessions.ConnectForUserAsync(info, CancellationToken.None));

        Assert.Equal(0, prompt.Calls);
        Assert.Equal(1, rig.Provider.FactoriesCreated);
        Assert.Same(blocked, ex.InnerException);   // propagated as the recipe threw it
        Assert.False(ex.VerifiedRefusal);
    }

    // ---- setting the record -------------------------------------------------------------------------------

    [Fact]
    public async Task A_login_with_the_keychain_password_is_recorded()
    {
        var info = Conn();
        var rig = NewRig(new FakeCredentialPrompt());
        rig.Store.Seed(info.Id, Saved);

        await rig.Sessions.GetOrConnectAsync(info, CancellationToken.None);

        Assert.True(rig.Verified.IsVerified(info.Id));
        Assert.Equal(1, rig.Verified.Marks);
    }

    [Fact]
    public async Task A_passwordless_login_is_not_recorded()
    {
        var info = Conn();
        var rig = NewRig(new FakeCredentialPrompt());   // nothing saved, and the server lets it in (trust auth)

        await rig.Sessions.GetOrConnectAsync(info, CancellationToken.None);

        Assert.Equal(0, rig.Verified.Marks);
    }

    [Fact]
    public async Task A_keychain_password_seen_on_a_store_that_cannot_keep_secrets_is_not_recorded()
    {
        var info = Conn();
        var store = new FakeSecretStore { CanStore = false };
        store.Seed(info.Id, Saved);   // written by a keyring that later went away
        var rig = NewRig(new FakeCredentialPrompt(), store: store);

        await rig.Sessions.GetOrConnectAsync(info, CancellationToken.None);

        Assert.Equal(0, rig.Verified.Marks);
    }

    [Theory]
    [InlineData(CredentialKind.Prompt)]
    [InlineData(CredentialKind.Integrated)]
    [InlineData(CredentialKind.EntraToken)]
    public async Task Kinds_without_a_saved_password_are_never_recorded(CredentialKind kind)
    {
        var info = Conn(kind);
        var rig = NewRig(new FakeCredentialPrompt(Saved),
            tokens: new FakeEntraTokens(_ => new Credential("token", DateTimeOffset.UtcNow.AddHours(1))));
        rig.Store.Seed(info.Id, Saved);

        await rig.Sessions.GetOrConnectAsync(info, CancellationToken.None);

        Assert.Equal(0, rig.Verified.Marks);
        Assert.False(rig.Resolver.IsVerified(info));
    }

    // ---- clearing the record ------------------------------------------------------------------------------

    [Fact]
    public async Task An_empty_keychain_drops_the_record_so_the_passwordless_refusal_asks()
    {
        var info = Conn();
        var prompt = new FakeCredentialPrompt(Saved);
        var verified = new FakeVerifiedLogins(info.Id);   // verified once, then the entry was removed outside Bearing
        var rig = NewRig(prompt, verified);
        rig.Provider.AcceptsPassword = p => p == Saved;

        await rig.Sessions.ConnectForUserAsync(info, CancellationToken.None);

        Assert.Equal(1, prompt.Calls);
        Assert.True(verified.Forgets >= 1);
        Assert.Equal(Saved, rig.Provider.LastPassword);
        Assert.True(verified.IsVerified(info.Id));   // the typed password worked and was saved
    }

    // ---- the prompt's reason ------------------------------------------------------------------------------

    [Fact]
    public async Task A_domain_account_with_nothing_saved_says_so_when_it_asks()
    {
        var info = Conn(CredentialKind.DomainPassword);
        var prompt = new FakeCredentialPrompt(Saved);
        var rig = NewRig(prompt);

        await rig.Sessions.GetOrConnectAsync(info, CancellationToken.None);

        Assert.Equal(1, prompt.Calls);
        var message = Assert.Single(prompt.Messages);
        Assert.NotNull(message);
        Assert.Contains("No password is saved for this connection on this machine.", message);
    }

    [Fact]
    public void A_reason_is_scrubbed_and_cut_short()
    {
        var reason = AuthRetry.ReasonOf(new InvalidOperationException(
            "Host=db;Password=hunter2;Username=karlo " + new string('x', 400)));

        Assert.DoesNotContain("hunter2", reason);
        Assert.True(reason.Length <= 300);
        Assert.EndsWith("…", reason);
    }

    // ---- one prompt per failure, still --------------------------------------------------------------------

    [Fact]
    public async Task Two_refusals_at_once_on_an_unverified_connection_end_in_one_prompt()
    {
        var info = Conn();
        var other = info with { Database = "reporting" };
        var prompt = new GatedPrompt();
        var rig = NewRig(prompt);
        rig.Provider.AcceptsPassword = p => p == Changed;

        var first = rig.Sessions.ConnectForUserAsync(info, CancellationToken.None);
        var second = rig.Sessions.ConnectForUserAsync(other, CancellationToken.None);
        await prompt.Asked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(100);   // every chance for the other caller to ask a second time
        prompt.Answer(Changed);

        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, prompt.Calls);
    }

    /// <summary>Holds its answer until the test gives it, so concurrent callers are in flight together.</summary>
    private sealed class GatedPrompt : ICredentialPrompt
    {
        private readonly TaskCompletionSource<string?> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Asked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;
        public int Calls => _calls;

        public Task<string?> RequestPasswordAsync(ConnectionInfo info, string? message, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            Asked.TrySetResult();
            return _answer.Task.WaitAsync(ct);
        }

        public void Answer(string? password) => _answer.TrySetResult(password);
    }
}
