using System;
using Bearing.App.Connections;
using Bearing.App.ViewModels;
using Xunit;

namespace Bearing.App.Tests;

/// <summary>
/// What a tab says about its connection (docs/redesign SPEC §3.4): the status icon only when something is
/// wrong, and the hover card's environment label and detail line. Pure VM — whether the card reads well
/// is eyeball QA.
/// </summary>
public class TabConnectionCardTests
{
    private static EditorTabViewModel Tab() => new("q.sql");

    [Fact]
    public void A_tab_with_no_connection_shows_no_problem()
        => Assert.False(Tab().HasConnectionProblem);

    [Theory]
    [InlineData(ConnectionState.Disconnected, false)]   // not opened yet is not a problem (DECISIONS #5)
    [InlineData(ConnectionState.Connecting, false)]
    [InlineData(ConnectionState.Connected, false)]
    [InlineData(ConnectionState.Failed, true)]
    public void Only_a_failed_connection_is_a_problem(ConnectionState state, bool expected)
    {
        var tab = Tab();
        tab.ConnectionId = Guid.NewGuid();
        tab.ConnectionState = state;
        Assert.Equal(expected, tab.HasConnectionProblem);
    }

    [Fact]
    public void The_problem_flag_follows_the_state()
    {
        var tab = Tab();
        tab.ConnectionId = Guid.NewGuid();
        tab.ConnectionState = ConnectionState.Connected;
        var raised = false;
        tab.PropertyChanged += (_, e) => raised |= e.PropertyName == nameof(EditorTabViewModel.HasConnectionProblem);

        tab.ConnectionState = ConnectionState.Failed;

        Assert.True(raised);
        Assert.True(tab.HasConnectionProblem);
    }

    [Theory]
    [InlineData("production", "Production")]
    [InlineData(" ", null)]
    [InlineData(null, null)]
    public void The_environment_label_is_capitalised(string? environment, string? expected)
    {
        var tab = Tab();
        tab.ConnectionEnvironment = string.IsNullOrWhiteSpace(environment) ? null : environment;
        Assert.Equal(expected, tab.EnvironmentLabel);
    }

    [Fact]
    public void The_detail_line_names_database_mode_and_read_only()
    {
        var tab = Tab();
        Assert.Null(tab.ConnectionDetail);

        tab.ConnectionId = Guid.NewGuid();
        tab.DatabaseName = "pagila";
        Assert.Equal("pagila · auto-commit", tab.ConnectionDetail);

        tab.IsManualCommit = true;
        tab.IsConnectionReadOnly = true;
        Assert.Equal("pagila · manual commit · read-only", tab.ConnectionDetail);
    }
}
