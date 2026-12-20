using Bearing.Core.Data;
using Bearing.Core.Workspace;
using Bearing.Data;
using Xunit;

namespace Bearing.Cli.Tests;

/// <summary>
/// How the <c>bearing</c> command resolves a secret (<see cref="Program.Credentials"/>): the App's arrangement,
/// with the registry saying which engines take no password. A hand-edited DynamoDB entry still naming
/// <see cref="CredentialKind.StoredPassword"/> must never reach the keychain (§1.1); every other engine reads it
/// as before. And where an AWS login's notice goes: the stderr writer the command was given, never stdout — and
/// the cooldown store it was given is the one a login is held against, so a test touches no real data directory.
/// </summary>
public class CredentialWiringTests
{
    private static ConnectionInfo Saved(string providerId) => new()
    {
        Id = Guid.NewGuid(),
        Name = "hand-edited",
        ProviderId = providerId,
        Host = "eu-west-1",
        CredentialKind = CredentialKind.StoredPassword,
    };

    [Fact]
    public async Task A_dynamodb_entry_naming_a_stored_password_never_reads_the_keychain()
    {
        var store = new CountingSecretStore();
        var credentials = Program.Credentials(new ProviderRegistry(), () => store, new MemoryCooldown(), TextWriter.Null);
        var info = Saved("dynamodb");

        var resolved = await credentials.ResolveAsync(info, forceRefresh: false, CancellationToken.None);
        var forced = await credentials.ResolveAsync(info, forceRefresh: true, CancellationToken.None);

        Assert.Null(resolved.Secret);
        Assert.Null(forced.Secret);
        Assert.Equal(0, store.Reads);
        Assert.False(credentials.CanRefresh(info));
    }

    [Theory]
    [InlineData("postgres")]
    [InlineData("sqlserver")]
    [InlineData("mysql")]
    [InlineData("an-engine-nobody-registered")]
    public async Task An_engine_that_takes_a_password_still_reads_it_from_the_keychain(string providerId)
    {
        var store = new CountingSecretStore { Password = "from-the-keychain" };
        var credentials = Program.Credentials(new ProviderRegistry(), () => store, new MemoryCooldown(), TextWriter.Null);

        var resolved = await credentials.ResolveAsync(Saved(providerId), forceRefresh: false, CancellationToken.None);

        Assert.Equal("from-the-keychain", resolved.Secret);
        Assert.Equal(1, store.Reads);
    }

    /// <summary>
    /// The notice ("AWS login needed…") and what <c>aws sso login</c> itself prints both reach the writer the
    /// command was handed as stderr. It is the only writer the wiring is given — it has no stdout to write to,
    /// which stays the command's answer (§1.11e). Whether a login runs is <c>AwsTunnels</c>' decision and is tested there.
    /// </summary>
    [Fact]
    public void An_aws_login_notice_and_the_logins_own_lines_go_to_the_stderr_writer_it_was_given()
    {
        var stderr = new StringWriter();
        var credentials = Program.Credentials(new ProviderRegistry(), () => null, new MemoryCooldown(), stderr);

        credentials.Aws.Notice!("AWS login needed for profile 'prod' — continue in the browser tab that just opened.");
        credentials.Aws.LoginOutput!("https://device.sso.example/ and enter the code ABCD-EFGH");

        Assert.Equal(
            [
                "AWS login needed for profile 'prod' — continue in the browser tab that just opened.",
                "https://device.sso.example/ and enter the code ABCD-EFGH",
            ],
            stderr.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public void The_cooldown_store_it_was_given_is_the_one_logins_are_held_against()
    {
        var cooldown = new MemoryCooldown();

        var credentials = Program.Credentials(new ProviderRegistry(), () => null, cooldown, TextWriter.Null);

        Assert.Same(cooldown, credentials.Aws.Cooldown);
    }

    /// <summary>A stderr nobody reads any more (a closed pipe) must not turn the notice into a failed connect.</summary>
    [Fact]
    public void A_stderr_that_cannot_be_written_does_not_throw_out_of_the_notice()
    {
        var writer = new ThrowingWriter();
        var credentials = Program.Credentials(new ProviderRegistry(), () => null, new MemoryCooldown(), writer);

        credentials.Aws.Notice!("AWS login needed for profile 'prod'.");
        credentials.Aws.LoginOutput!("a line");

        Assert.Equal(2, writer.Attempts);   // both were tried, and neither failure came back out
    }

    private sealed class ThrowingWriter : TextWriter
    {
        public int Attempts { get; private set; }
        public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;
        public override void WriteLine(string? value)
        {
            Attempts++;
            throw new IOException("The pipe is being closed.");
        }
    }

    private sealed class MemoryCooldown : IAwsLoginCooldown
    {
        private readonly Dictionary<string, DateTimeOffset> _stamps = new(StringComparer.Ordinal);
        public DateTimeOffset? FailedAt(string profile) => _stamps.TryGetValue(profile, out var at) ? at : null;
        public void MarkFailed(string profile, DateTimeOffset at) => _stamps[profile] = at;
        public void Clear(string profile) => _stamps.Remove(profile);
    }

    /// <summary>Hand-rolled (§4.1): answers one password and counts how often it was asked.</summary>
    private sealed class CountingSecretStore : ISecretStore
    {
        public string? Password { get; init; }
        public int Reads { get; private set; }

        public bool IsSecure => true;
        public bool CanStore => true;

        public Task<string?> GetPasswordAsync(Guid connectionId, CancellationToken ct)
        {
            Reads++;
            return Task.FromResult(Password);
        }

        public Task SetPasswordAsync(Guid connectionId, string password, CancellationToken ct) => Task.CompletedTask;

        public Task DeleteAsync(Guid connectionId, CancellationToken ct) => Task.CompletedTask;
    }
}
