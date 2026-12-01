using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Bearing.App.Connections;
using Bearing.App.Settings;
using Bearing.App.ViewModels;
using Bearing.App.Workspace;
using Bearing.Core.Data;
using Bearing.Core.Workspace;
using Bearing.Persistence;
using Bearing.Sessions;
using Xunit;

namespace Bearing.App.Tests;

/// <summary>
/// The App half of "a saved password that has worked here is not asked for again when it is refused"
/// (spec 2026-12-01-verified-password-no-prompt): what forgets the record (a password typed in the dialog, a
/// different server or account, a deleted connection), Re-enter password… on the server row, and the sentence
/// the Connect button and a query run show instead of a prompt. The resolver's own rules are in
/// <see cref="VerifiedPasswordTests"/>.
/// </summary>
public class VerifiedPasswordAppTests : IDisposable
{
    private const string Saved = "saved-and-once-good";
    private const string Fresh = "typed-at-the-prompt";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "bearing-verified", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed record Rig(
        WorkspaceContext Ctx, ConnectionsViewModel Vm, FakeProvider Provider, FakeSecretStore Secrets,
        FakeVerifiedLogins Verified, FakeCredentialPrompt Prompt, ConnectionInfo Conn, List<string> Statuses);

    private static ConnectionInfo Conn(CredentialKind kind = CredentialKind.StoredPassword, string provider = "postgres")
        => new()
        {
            Id = Guid.NewGuid(),
            Name = "prod",
            ProviderId = provider,
            Host = "db.example",
            Port = 5432,
            Database = "app",
            User = "karlo",
            CredentialKind = kind,
        };

    /// <param name="verified">Whether the connection's saved password is recorded as having logged in.</param>
    /// <param name="withTab">Select a tab on the connection first (the Connect button and a query run act on it).</param>
    private Rig NewRig(bool verified, bool withTab = false, FakeProvider? provider = null,
        ConnectionInfo? conn = null, FakeSecretStore? secrets = null, FakeDialogs? dialogs = null,
        params string?[] answers)
    {
        Directory.CreateDirectory(_root);
        provider ??= new FakeProvider();
        conn ??= Conn();
        secrets ??= new FakeSecretStore();
        secrets.Seed(conn.Id, Saved);
        var verifiedLogins = verified ? new FakeVerifiedLogins(conn.Id) : new FakeVerifiedLogins();
        var prompt = new FakeCredentialPrompt(answers);
        var ctx = new WorkspaceContext(
            provider,
            new JsonProjectStore(),
            new JsonSessionStore(),
            new SqliteQueryLog(Path.Combine(_root, Guid.NewGuid().ToString("N") + ".sqlite")),
            new FileRecentProjects(Path.Combine(_root, "recent.json")),
            secrets,
            credentialPrompt: prompt,
            settings: SettingsService.InMemory(new AppSettings { AutosaveMode = AutosaveMode.Off }),
            verifiedLogins: verifiedLogins);
        var statuses = new List<string>();
        ctx.Status = text => { lock (statuses) statuses.Add(text); };
        ctx.Project = new Project { Directory = _root, Manifest = new ProjectManifest { Connections = { conn } } };
        if (withTab)
        {
            var tab = new EditorTabViewModel("t") { ConnectionId = conn.Id };
            ctx.Tabs.Add(tab);
            ctx.SelectedTab = tab;
        }
        var vm = new ConnectionsViewModel(ctx, dialogs);
        vm.RefreshConnections();
        return new Rig(ctx, vm, provider, secrets, verifiedLogins, prompt, conn, statuses);
    }

    private static string LastStatus(Rig rig)
    {
        lock (rig.Statuses) return rig.Statuses.Last();
    }

    // ---- what forgets the record ----------------------------------------------------------------------

    [Fact]
    public async Task A_password_saved_in_the_dialog_forgets_the_record()
    {
        var rig = NewRig(verified: true);

        await rig.Vm.AddOrUpdateConnectionAsync(rig.Conn, "typed-in-the-dialog");

        Assert.False(rig.Verified.IsVerified(rig.Conn.Id));
    }

    [Fact]
    public async Task A_password_emptied_in_the_dialog_forgets_the_record()
    {
        var rig = NewRig(verified: true);

        await rig.Vm.AddOrUpdateConnectionAsync(rig.Conn, "");

        Assert.False(rig.Verified.IsVerified(rig.Conn.Id));
    }

    public static TheoryData<string> LoginEdits => new() { "host", "port", "user", "kind", "engine", "database", "ssh" };

    [Theory]
    [MemberData(nameof(LoginEdits))]
    public async Task A_different_server_account_or_login_forgets_the_record(string edit)
    {
        var rig = NewRig(verified: true);
        var edited = edit switch
        {
            "host" => rig.Conn with { Host = "db2.example" },
            "port" => rig.Conn with { Port = 5433 },
            "user" => rig.Conn with { User = "someone-else" },
            "kind" => rig.Conn with { CredentialKind = CredentialKind.DomainPassword },
            "database" => rig.Conn with { Database = "other" },
            // Another SSH route: the same host:port can be a different server behind another bastion.
            "ssh" => rig.Conn with { SshTunnel = new SshTunnel { Host = "bastion.example", Port = 22, User = "jump" } },
            _ => rig.Conn with { ProviderId = "sqlserver" },
        };

        await rig.Vm.AddOrUpdateConnectionAsync(edited, password: null);

        Assert.False(rig.Verified.IsVerified(rig.Conn.Id));
    }

    [Fact]
    public async Task A_rename_with_no_password_typed_keeps_the_record()
    {
        var rig = NewRig(verified: true);

        await rig.Vm.AddOrUpdateConnectionAsync(rig.Conn with { Name = "production", StatementTimeoutSeconds = 30 }, password: null);

        Assert.True(rig.Verified.IsVerified(rig.Conn.Id));
        Assert.Equal(0, rig.Verified.Forgets);
    }

    [Fact]
    public async Task Deleting_the_connection_forgets_the_record()
    {
        var rig = NewRig(verified: true);

        await rig.Vm.DeleteConnectionAsync(rig.Conn.Id);

        Assert.False(rig.Verified.IsVerified(rig.Conn.Id));
    }

    // ---- a verified password refused: the server's error, no prompt ------------------------------------

    [Fact]
    public async Task The_connect_button_shows_the_refusal_and_the_way_to_re_enter_instead_of_asking()
    {
        var rig = NewRig(verified: true, withTab: true);
        rig.Provider.AcceptsPassword = p => p == "rotated-on-the-server";

        await rig.Vm.ToggleConnectionCommand.ExecuteAsync(null);

        Assert.Equal(0, rig.Prompt.Calls);
        var status = LastStatus(rig);
        Assert.Contains(PasswordReentryText.Hint, status);
        Assert.Contains("password authentication failed", status);   // the server's own sentence
        Assert.DoesNotContain(Saved, status);
        Assert.True(rig.Verified.IsVerified(rig.Conn.Id), "a refusal alone does not forget the record");
    }

    [Fact]
    public async Task An_unverified_refusal_from_the_connect_button_still_asks_and_says_why()
    {
        var rig = NewRig(verified: false, withTab: true, answers: Fresh);
        rig.Provider.AcceptsPassword = p => p == Fresh;

        await rig.Vm.ToggleConnectionCommand.ExecuteAsync(null);

        Assert.Equal(1, rig.Prompt.Calls);
        var message = Assert.Single(rig.Prompt.Messages);
        Assert.Contains("password authentication failed", message);
        Assert.Equal(ConnectionState.Connected, rig.Vm.State);
    }

    [Fact]
    public async Task A_query_run_on_a_verified_refused_connection_shows_the_hint_and_does_not_ask()
    {
        var rig = NewRig(verified: true, withTab: true);
        rig.Provider.AcceptsPassword = p => p == "rotated-on-the-server";
        var exec = new ExecutionViewModel(rig.Ctx, null);

        await exec.ExecuteAsync("select 1");

        Assert.Equal(0, rig.Prompt.Calls);
        Assert.Contains(rig.Statuses, s => s.Contains(PasswordReentryText.Hint, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_query_run_on_an_unverified_refused_connection_asks_once_with_the_servers_reason()
    {
        var rig = NewRig(verified: false, withTab: true, answers: Fresh);
        rig.Provider.AcceptsPassword = p => p == Fresh;
        var exec = new ExecutionViewModel(rig.Ctx, null);

        await exec.ExecuteAsync("select 1");

        Assert.Equal(1, rig.Prompt.Calls);
        var message = Assert.Single(rig.Prompt.Messages);
        Assert.NotNull(message);
        Assert.Contains("password authentication failed", message);
        Assert.Contains("db.example", message);
        Assert.Equal(Fresh, rig.Provider.LastPassword);
    }

    // ---- Re-enter password… -------------------------------------------------------------------------

    [Fact]
    public async Task Re_enter_asks_once_with_the_reason_connects_saves_and_records_the_new_password()
    {
        var rig = NewRig(verified: true, answers: Fresh);
        rig.Provider.AcceptsPassword = p => p == Fresh;

        await rig.Vm.ReenterPasswordAsync(rig.Conn.Id);

        Assert.Equal(1, rig.Prompt.Calls);
        var message = Assert.Single(rig.Prompt.Messages);
        Assert.Contains(PasswordReentryText.ReenterReason, message);
        Assert.Equal(Fresh, rig.Provider.LastPassword);
        Assert.Equal(Fresh, await rig.Secrets.GetPasswordAsync(rig.Conn.Id, CancellationToken.None));
        Assert.True(rig.Verified.IsVerified(rig.Conn.Id), "the new password logged in, so it is the verified one now");
        Assert.True(rig.Ctx.Sessions.IsLinked(rig.Conn.Id));
        Assert.Contains($"Connected to '{rig.Conn.Name}'.", rig.Statuses);
    }

    [Fact]
    public async Task Re_enter_replaces_a_live_session_rather_than_reusing_it()
    {
        var rig = NewRig(verified: true, answers: Fresh);
        rig.Provider.AcceptsPassword = p => p is Saved or Fresh;
        await rig.Ctx.Sessions.GetOrConnectAsync(rig.Conn, CancellationToken.None);   // live on the old password

        await rig.Vm.ReenterPasswordAsync(rig.Conn.Id);

        Assert.Equal(1, rig.Prompt.Calls);
        Assert.Equal(Fresh, rig.Provider.LastPassword);
    }

    [Fact]
    public async Task Re_enter_dismissed_says_so_and_leaves_nothing_for_background_work_to_ask_about()
    {
        var rig = NewRig(verified: true);   // no answer queued: the user dismisses the prompt
        rig.Provider.AcceptsPassword = p => p == "rotated-on-the-server";

        await rig.Vm.ReenterPasswordAsync(rig.Conn.Id);

        Assert.Equal(1, rig.Prompt.Calls);
        Assert.Contains("Password not changed.", rig.Statuses);
        Assert.False(rig.Ctx.Sessions.LastConnectFailed(rig.Conn.Id), "a dismissed prompt is not a failure");

        // Background work (a warm-up, a tree read) connects through the plain path. The refresh flag the
        // Re-enter set was consumed by the prompt it raised, so this reads the keychain and fails quietly.
        await Assert.ThrowsAsync<ConnectionFailedException>(
            () => rig.Ctx.Sessions.GetOrConnectAsync(rig.Conn, CancellationToken.None));
        Assert.Equal(1, rig.Prompt.Calls);
    }

    [Fact]
    public async Task Re_enter_on_an_ask_every_time_connection_does_nothing()
    {
        var conn = Conn(CredentialKind.Prompt);
        var rig = NewRig(verified: false, conn: conn, answers: Fresh);

        await rig.Vm.ReenterPasswordAsync(conn.Id);

        Assert.Equal(0, rig.Prompt.Calls);
        Assert.Equal(0, rig.Provider.FactoriesCreated);
    }

    // ---- who is offered it ----------------------------------------------------------------------------

    [Theory]
    [InlineData(CredentialKind.StoredPassword, true)]
    [InlineData(CredentialKind.DomainPassword, true)]
    [InlineData(CredentialKind.Prompt, false)]
    [InlineData(CredentialKind.EntraToken, false)]
    [InlineData(CredentialKind.Integrated, false)]
    public void The_server_row_offers_re_enter_only_for_a_saved_password(CredentialKind kind, bool offered)
    {
        var rig = NewRig(verified: false, conn: Conn(kind));

        var row = Assert.Single(rig.Vm.ServerNodes.OfType<ServerNodeViewModel>());

        Assert.Equal(offered, row.OffersPasswordReentry);
    }

    [Fact]
    public void An_engine_with_no_password_is_not_offered_re_enter()
    {
        var provider = new FakeProvider { Id = "dynamodb", SupportsPasswordCredentials = false };
        var rig = NewRig(verified: false, provider: provider, conn: Conn(CredentialKind.StoredPassword, "dynamodb"));

        var row = Assert.Single(rig.Vm.ServerNodes.OfType<ServerNodeViewModel>());

        Assert.False(row.OffersPasswordReentry);
    }

    [Fact]
    public void Rows_other_than_a_server_are_never_offered_re_enter()
        => Assert.False(new MessageNodeViewModel("", "Loading…").OffersPasswordReentry);

    // ---- the import, the demo ---------------------------------------------------------------------------

    [Fact]
    public async Task A_password_copied_in_by_the_import_forgets_the_record_of_that_connection_only()
    {
        // No keychain to copy into: the carry stops before touching any real store, and the records are
        // decided before it — a copied password has not logged in here, whatever the copy then does.
        var other = Conn() with { Name = "other" };
        var rig = NewRig(verified: true, secrets: new FakeSecretStore { CanStore = false });
        rig.Ctx.Project!.Manifest.Connections.Add(other);
        rig.Verified.MarkVerified(other.Id);

        await rig.Vm.CarryPasswordsAsync("bearing-test-profile-that-is-never-read",
            [new ConnectionsViewModel.ImportedConnection(Guid.NewGuid(), rig.Conn.Id)]);

        Assert.False(rig.Verified.IsVerified(rig.Conn.Id));
        Assert.True(rig.Verified.IsVerified(other.Id));
    }

    [Fact]
    public async Task A_demo_session_keeps_its_verified_logins_in_its_own_directory_and_takes_them_with_it()
    {
        var demo = Bearing.App.Demo.DemoWorkspace.Create();
        var root = Path.GetDirectoryName(demo.ProjectDirectory)!;
        var file = Path.Combine(root, "verified-logins.json");
        try
        {
            demo.VerifiedLogins.MarkVerified(Guid.NewGuid());

            Assert.True(File.Exists(file));   // in the demo's temp directory — never BearingPaths.DataDir (§9.7)
        }
        finally
        {
            await demo.DisposeAsync();
        }

        Assert.False(File.Exists(file));
    }

    // ---- the query run's other route, and refusals no password fixes ------------------------------------

    [Fact]
    public async Task A_query_whose_result_is_a_refused_login_on_a_verified_connection_shows_the_hint_and_does_not_ask()
    {
        // The pool opened, then the statement came back refused (a connection opened after the password changed
        // on the server): the refusal is a result, not a connect failure.
        var executor = new FakeExecutor { FailWith = "password authentication failed for user \"karlo\"", FailState = "28P01" };
        var rig = NewRig(verified: true, withTab: true, provider: new FakeProvider { Executor = executor });
        var exec = new ExecutionViewModel(rig.Ctx, null);

        await exec.ExecuteAsync("select 1");

        Assert.Equal(0, rig.Prompt.Calls);
        Assert.Single(executor.Executed);   // no retry
        Assert.Contains(rig.Statuses, s => s.Contains(PasswordReentryText.Hint, StringComparison.Ordinal));
    }

    private const string Blocked = "role \"karlo\" is not permitted to log in";

    private static FakeProvider BlockingProvider()
        => new() { RefusesLogin = new InvalidOperationException($"{FakeProvider.LoginBlockedState}: {Blocked}") };

    [Fact]
    public async Task A_refusal_no_password_fixes_never_asks_from_a_query_run()
    {
        var provider = BlockingProvider();
        var rig = NewRig(verified: false, withTab: true, provider: provider, answers: Fresh);
        var exec = new ExecutionViewModel(rig.Ctx, null);

        await exec.ExecuteAsync("select 1");

        Assert.Equal(0, rig.Prompt.Calls);
        Assert.Equal(1, provider.FactoriesCreated);
        Assert.Contains(rig.Statuses, s => s.Contains(Blocked, StringComparison.Ordinal));
        Assert.DoesNotContain(rig.Statuses, s => s.Contains("Reauthenticating", StringComparison.Ordinal));
        Assert.DoesNotContain(rig.Statuses, s => s.Contains(PasswordReentryText.Hint, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_refusal_no_password_fixes_never_asks_from_the_connect_button_and_shows_the_servers_sentence()
    {
        var provider = BlockingProvider();
        var rig = NewRig(verified: false, withTab: true, provider: provider, answers: Fresh);

        await rig.Vm.ToggleConnectionCommand.ExecuteAsync(null);

        Assert.Equal(0, rig.Prompt.Calls);
        Assert.Equal(1, provider.FactoriesCreated);
        Assert.Contains(Blocked, LastStatus(rig));
    }

    [Fact]
    public async Task A_refusal_no_password_fixes_never_asks_from_the_tree()
    {
        var rig = NewRig(verified: false, provider: BlockingProvider(), answers: Fresh);
        var row = Assert.Single(rig.Vm.ServerNodes.OfType<ServerNodeViewModel>());

        await row.EnsureChildrenAsync();

        Assert.Equal(0, rig.Prompt.Calls);
        var shown = Assert.IsType<MessageNodeViewModel>(Assert.Single(row.Children));
        Assert.Contains(Blocked, shown.Title + shown.Detail);
        Assert.DoesNotContain(PasswordReentryText.Hint, shown.Title + shown.Detail);
    }

    [Fact]
    public async Task A_verified_refusal_in_the_tree_shows_the_hint_and_does_not_ask()
    {
        var rig = NewRig(verified: true, answers: Fresh);
        rig.Provider.AcceptsPassword = p => p == "rotated-on-the-server";
        var row = Assert.Single(rig.Vm.ServerNodes.OfType<ServerNodeViewModel>());

        await row.EnsureChildrenAsync();

        Assert.Equal(0, rig.Prompt.Calls);
        var shown = Assert.IsType<MessageNodeViewModel>(Assert.Single(row.Children));
        Assert.Contains("password authentication failed", shown.Title + shown.Detail);
        Assert.Contains(PasswordReentryText.Hint, shown.Title + shown.Detail);
    }

    // ---- Re-enter: refused again, and an open transaction ---------------------------------------------

    [Fact]
    public async Task Re_enter_with_a_password_the_server_also_refuses_saves_and_records_nothing()
    {
        // The typed password is refused; the retry asks again and the user gives up.
        var rig = NewRig(verified: true, answers: "also-wrong");
        rig.Provider.AcceptsPassword = p => p == "rotated-on-the-server";

        await rig.Vm.ReenterPasswordAsync(rig.Conn.Id);
        var askedDuringReentry = rig.Prompt.Calls;

        Assert.Equal(Saved, await rig.Secrets.GetPasswordAsync(rig.Conn.Id, CancellationToken.None));
        Assert.Equal(0, rig.Verified.Marks);
        Assert.False(rig.Verified.IsVerified(rig.Conn.Id));

        // Background work connects through the plain path afterwards: nothing left over makes it ask.
        await Assert.ThrowsAsync<ConnectionFailedException>(
            () => rig.Ctx.Sessions.GetOrConnectAsync(rig.Conn, CancellationToken.None));
        Assert.Equal(askedDuringReentry, rig.Prompt.Calls);
    }

    [Fact]
    public async Task Re_enter_declined_over_an_open_transaction_changes_nothing()
    {
        var dialogs = new FakeDialogs { DiscardTransactionsAnswer = false };
        var rig = NewRig(verified: true, withTab: true, dialogs: dialogs, answers: Fresh);
        var session = await rig.Ctx.Sessions.GetOrConnectAsync(rig.Conn, CancellationToken.None);
        var tab = rig.Ctx.SelectedTab!;
        var (transaction, error) = await rig.Ctx.Transactions.OpenAsync(tab, rig.Conn, session, CancellationToken.None);
        Assert.Null(error);
        Assert.NotNull(transaction);

        await rig.Vm.ReenterPasswordAsync(rig.Conn.Id);

        Assert.Single(dialogs.TransactionPrompts);
        Assert.Equal(0, rig.Prompt.Calls);
        Assert.True(rig.Verified.IsVerified(rig.Conn.Id));
        Assert.True(rig.Ctx.Sessions.IsLinked(rig.Conn.Id));
        Assert.NotNull(rig.Ctx.Transactions.For(tab));
    }
}
