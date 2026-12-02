using System;
using System.Threading;
using System.Threading.Tasks;
using Bearing.App.Connections;
using Bearing.App.ViewModels;
using Bearing.Core.Data;
using Bearing.Sessions;
using Xunit;

namespace Bearing.App.Tests;

/// <summary>
/// "Not opened yet" and "something is wrong" are different answers (§1.1's rule, keep absences typed):
/// <see cref="IConnectionSessionManager.LastConnectFailed"/> separates them, and only the second turns a tab's
/// icon red (<see cref="ConnectionState.Failed"/>).
/// </summary>
public class ConnectFailureStateTests
{
    private static ConnectionInfo Conn(CredentialKind kind = CredentialKind.StoredPassword) => new()
    {
        Id = Guid.NewGuid(),
        Name = "c",
        ProviderId = "postgres",
        Host = "h",
        Port = 5432,
        Database = "app",
        User = "u",
        CredentialKind = kind,
    };

    [Fact]
    public async Task A_never_tried_connection_has_not_failed()
    {
        await using var mgr = new ConnectionSessionManager(new FakeProvider(), () => null);
        Assert.False(mgr.LastConnectFailed(Conn().Id));
    }

    [Fact]
    public async Task A_refused_connect_is_recorded_and_a_later_success_clears_it()
    {
        var provider = new FakeProvider { TestResult = false };
        await using var mgr = new ConnectionSessionManager(provider, () => null);
        var info = Conn();
        var raised = 0;
        mgr.LinkChanged += id => { if (id == info.Id) raised++; };

        await Assert.ThrowsAsync<ConnectionFailedException>(() => mgr.GetOrConnectAsync(info, CancellationToken.None));
        Assert.True(mgr.LastConnectFailed(info.Id));
        Assert.True(raised > 0, "a new failure must tell the indicators");

        provider.TestResult = true;
        await mgr.GetOrConnectAsync(info, CancellationToken.None);
        Assert.False(mgr.LastConnectFailed(info.Id));
    }

    [Fact]
    public async Task A_dismissed_password_prompt_is_not_a_failure()
    {
        var resolver = new CredentialResolver(() => null, new FakeCredentialPrompt(), new ThrowingEntraTokens()); // no answers queued = the user cancels
        await using var mgr = new ConnectionSessionManager(new FakeProvider(), () => resolver);
        var info = Conn(CredentialKind.Prompt);

        var ex = await Assert.ThrowsAsync<ConnectionFailedException>(() => mgr.GetOrConnectAsync(info, CancellationToken.None));
        Assert.True(ex.Declined);
        Assert.False(mgr.LastConnectFailed(info.Id));
    }

    [Fact]
    public async Task A_deliberate_disconnect_acknowledges_the_failure()
    {
        var provider = new FakeProvider { TestResult = false };
        await using var mgr = new ConnectionSessionManager(provider, () => null);
        var info = Conn();
        await Assert.ThrowsAsync<ConnectionFailedException>(() => mgr.GetOrConnectAsync(info, CancellationToken.None));

        await mgr.EvictConnectionAsync(info.Id);

        Assert.False(mgr.LastConnectFailed(info.Id));
    }

    [Theory]
    [InlineData(ConnectionState.Disconnected, false)]
    [InlineData(ConnectionState.Connecting, false)]
    [InlineData(ConnectionState.Connected, false)]
    [InlineData(ConnectionState.Failed, true)]
    public void Only_a_failed_connection_marks_the_tab(ConnectionState state, bool expected)
    {
        var tab = new EditorTabViewModel("q.sql") { ConnectionId = Guid.NewGuid(), ConnectionState = state };
        Assert.Equal(expected, tab.HasConnectionProblem);
    }
}
