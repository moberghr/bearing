using Bearing.Persistence;
using Xunit;

namespace Bearing.Persistence.Tests;

/// <summary>
/// The launch encoding of `bearing file.sql --connection prod --database db`: what the command passes to a fresh
/// `bearing-app`, and what that window reads back. Both sides use these two methods, so a round trip is the
/// contract.
/// </summary>
public class ScriptOpenRequestTests
{
    private static readonly string Cwd = Path.Combine(Path.GetTempPath(), "bearing-cwd");

    [Fact]
    public void A_request_survives_the_trip_through_launch_arguments()
    {
        var sent = new ScriptOpenRequest([Path.Combine(Cwd, "a.sql"), Path.Combine(Cwd, "b.sql")], "Prod EU", "analytics");

        var read = ScriptOpenRequest.FromArguments(sent.ToArguments(), Cwd);

        Assert.Equal(sent.Paths, read.Paths);
        Assert.Equal("Prod EU", read.Connection);
        Assert.Equal("analytics", read.Database);
        Assert.Null(read.Problem);
    }

    /// <summary>A connection called `x.sql` is a connection, not a fourth script.</summary>
    [Fact]
    public void An_option_value_is_never_a_script_whatever_it_ends_in()
    {
        var read = ScriptOpenRequest.FromArguments(["a.sql", "--connection", "x.sql", "--database", "y.SQL"], Cwd);

        Assert.Equal([Path.Combine(Cwd, "a.sql")], read.Paths);
        Assert.Equal("x.sql", read.Connection);
        Assert.Equal("y.SQL", read.Database);
    }

    [Fact]
    public void A_plain_launch_names_no_connection_and_passes_other_switches_by()
    {
        var read = ScriptOpenRequest.FromArguments(["--demo", "a.sql", "notes.txt"], Cwd);

        Assert.Equal([Path.Combine(Cwd, "a.sql")], read.Paths);
        Assert.Null(read.Connection);
        Assert.Null(read.Problem);
        Assert.Equal(["a.sql"], new ScriptOpenRequest(["a.sql"]).ToArguments());
    }

    /// <summary>Shapes the command never produces: the scripts still open, with no connection — never half
    /// of what was named — and the window is told why.</summary>
    [Fact]
    public void A_database_alone_is_a_request_of_its_own()
    {
        var read = ScriptOpenRequest.FromArguments(["a.sql", "--database", "db"], Cwd);

        Assert.Null(read.Problem);
        Assert.Null(read.Connection);
        Assert.Equal("db", read.Database);
        Assert.True(read.NamesTarget);
        Assert.False(new ScriptOpenRequest(["a.sql"]).NamesTarget);
    }

    [Theory]
    [InlineData(new[] { "a.sql", "--database", "" }, "without a value")]
    [InlineData(new[] { "a.sql", "--connection", "" }, "without a value")]
    [InlineData(new[] { "a.sql", "--connection", "  " }, "without a value")]
    [InlineData(new[] { "a.sql", "--connection", "prod", "--database" }, "without a value")]
    public void A_malformed_launch_opens_the_scripts_and_names_no_connection(string[] args, string problem)
    {
        var read = ScriptOpenRequest.FromArguments(args, Cwd);

        Assert.Equal([Path.Combine(Cwd, "a.sql")], read.Paths);
        Assert.Null(read.Connection);
        Assert.Null(read.Database);
        Assert.Contains(problem, read.Problem);
    }

    [Fact]
    public void Making_scripts_absolute_leaves_option_values_and_switches_alone()
    {
        var args = ScriptOpenRequest.WithAbsoluteScripts(
            ["--demo", "a.sql", "--connection", "x.sql", "--database", "rel/db.sql"], Cwd);

        Assert.Equal(["--demo", Path.Combine(Cwd, "a.sql"), "--connection", "x.sql", "--database", "rel/db.sql"], args);
    }
}
