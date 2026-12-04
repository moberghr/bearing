using Bearing.Persistence;
using System.Text.Json;
using System.Text.Json.Nodes;
using Bearing.Cli.Tools;
using Bearing.Core.Data;
using Bearing.Results;
using Xunit;

namespace Bearing.Cli.Tests;

/// <summary>
/// The command line itself: what each invocation is understood to mean, what it prints, and what it exits
/// with. An argument misread here is a query aimed at the wrong connection, so this is the surface that
/// most wants pinning.
/// </summary>
public class CliTests
{
    // ---- parsing ------------------------------------------------------------------------------

    [Fact]
    public void A_command_and_its_arguments_are_read_in_order()
    {
        var options = CliParser.Parse(["query", "reporting", "select 1", "--max-rows", "25"]);

        Assert.Null(options.Error);
        Assert.Equal(Commands.Query, options.Command);
        Assert.Equal(["reporting", "select 1"], options.Arguments);
        Assert.Equal(25, options.MaxRows);
    }

    [Fact]
    public void Options_may_come_before_or_after_the_command()
    {
        var before = CliParser.Parse(["--project", "/tmp/p", "--table", "tables", "reporting"]);
        var after = CliParser.Parse(["tables", "reporting", "--table", "--project", "/tmp/p"]);

        foreach (var options in new[] { before, after })
        {
            Assert.Null(options.Error);
            Assert.Equal(Commands.Tables, options.Command);
            Assert.Equal(["reporting"], options.Arguments);
            Assert.Equal("/tmp/p", options.ProjectDirectory);
            Assert.Equal(OutputFormat.Table, options.Format);
        }
    }

    [Fact]
    public void Json_is_the_format_unless_a_person_asks_otherwise()
    {
        // The default is what a script and an agent parse, and it is the one that stays stable.
        Assert.Equal(OutputFormat.Json, CliParser.Parse(["connections"]).Format);
        Assert.Equal(OutputFormat.Json, CliParser.Parse(["connections", "--json"]).Format);
        Assert.Equal(OutputFormat.Table, CliParser.Parse(["connections", "--table"]).Format);
        Assert.Equal(OutputFormat.Tsv, CliParser.Parse(["connections", "--tsv"]).Format);
    }

    /// <summary>
    /// The shape this exists for: a SQL string the shell split because it was not quoted. Accepting extra
    /// positionals would run `select` and silently drop the rest of the statement.
    /// </summary>
    [Fact]
    public void An_unquoted_sql_statement_is_refused_rather_than_truncated()
    {
        var options = CliParser.Parse(["query", "reporting", "select", "1", "from", "film"]);

        Assert.NotNull(options.Error);
        Assert.Contains("quoted", options.Error);
        Assert.Null(options.Command);
    }

    [Theory]
    [InlineData(new[] { "tables" }, "a connection name")]
    [InlineData(new[] { "describe", "reporting" }, "a table name")]
    [InlineData(new[] { "connections", "extra" }, "no arguments")]
    public void A_command_given_the_wrong_number_of_arguments_says_what_it_takes(string[] args, string expected)
    {
        var options = CliParser.Parse(args);

        Assert.NotNull(options.Error);
        Assert.Contains(expected, options.Error);
    }

    /// <summary>
    /// SQL that opens with a line comment is ordinary SQL, and it was being reported as an unknown option
    /// — a usage error with nothing the caller could do about it. Found by review.
    /// </summary>
    [Fact]
    public void Sql_that_starts_with_a_line_comment_is_not_mistaken_for_an_option()
    {
        var options = CliParser.Parse(["query", "db", "-- rows added today\nselect count(*) from film"]);

        Assert.Null(options.Error);
        Assert.Equal(Commands.Query, options.Command);
        Assert.StartsWith("-- rows added today", options.Arguments[1]);
    }

    [Fact]
    public void A_bare_double_dash_ends_the_options()
    {
        // The escape for the one shape the whitespace rule cannot help with: a comment-only statement.
        var options = CliParser.Parse(["query", "db", "--", "--just-a-comment"]);

        Assert.Null(options.Error);
        Assert.Equal(["db", "--just-a-comment"], options.Arguments);
    }

    [Fact]
    public void A_mistyped_option_is_still_reported()
    {
        // The whitespace rule must not turn every typo into SQL.
        Assert.NotNull(CliParser.Parse(["query", "db", "select 1", "--tabel"]).Error);
    }

    [Fact]
    public void An_unknown_command_or_option_is_named_in_the_error()
    {
        Assert.Contains("'vacuum'", CliParser.Parse(["vacuum", "reporting"]).Error);
        Assert.Contains("'--rows'", CliParser.Parse(["query", "r", "select 1", "--rows", "5"]).Error);
    }

    [Fact]
    public void An_option_missing_its_value_says_which_one()
    {
        Assert.Contains("--project", CliParser.Parse(["connections", "--project"]).Error);
        Assert.Contains("--max-rows", CliParser.Parse(["query", "r", "select 1", "--max-rows"]).Error);
    }

    /// <summary>
    /// An explicit number is honoured, not clamped. The small default is the protection; silently
    /// returning fewer rows than were asked for gives a result the caller cannot tell from the whole
    /// answer, which is the same defect as advice it cannot act on.
    /// </summary>
    [Fact]
    public void An_explicit_row_cap_is_honoured_and_a_nonsense_one_is_refused()
    {
        Assert.Equal(999_999, CliParser.Parse(["query", "r", "s", "--max-rows", "999999"]).MaxRows);

        var all = CliParser.Parse(["query", "r", "s", "--max-rows", "all"]);
        Assert.True(all.UnlimitedRows);
        Assert.Null(all.MaxRows);

        Assert.NotNull(CliParser.Parse(["query", "r", "s", "--max-rows", "0"]).Error);
        Assert.NotNull(CliParser.Parse(["query", "r", "s", "--max-rows", "lots"]).Error);
    }

    /// <summary>
    /// `bearing` on its own opens the window. The name is the app's before it is the command's, and typing
    /// an application's name is how people open applications — the commands are what the *arguments* select.
    /// </summary>
    [Fact]
    public void No_arguments_at_all_opens_the_app()
    {
        var options = CliParser.Parse([]);

        Assert.True(options.LaunchApp);
        Assert.False(options.Help);
        Assert.Null(options.Command);
    }

    [Fact]
    public void Options_without_a_command_print_the_help_rather_than_opening_a_window()
    {
        // Someone part-way through typing a command. Opening a window at them would be a strange answer,
        // and it is not what they asked for.
        var options = CliParser.Parse(["--project", "/tmp/p"]);

        Assert.True(options.Help);
        Assert.False(options.LaunchApp);
    }

    [Fact]
    public void Asking_for_help_is_not_asking_for_the_app()
    {
        Assert.True(CliParser.Parse(["--help"]).Help);
        Assert.False(CliParser.Parse(["--help"]).LaunchApp);
    }

    // ---- running ------------------------------------------------------------------------------

    [Fact]
    public async Task Each_command_reaches_the_host_with_what_it_was_given()
    {
        var host = new RecordingHost();

        await Cli.RunAsync(host, "query", "reporting", "select 1", "--max-rows", "25");

        Assert.Equal([Commands.Query], host.Calls);
        Assert.Equal("reporting", host.Connection);
        Assert.Equal("select 1", host.Sql);
        Assert.Equal(25, host.MaxRows);
    }

    [Fact]
    public async Task An_absent_row_cap_is_left_for_the_host_to_default()
    {
        var host = new RecordingHost();

        await Cli.RunAsync(host, "query", "reporting", "select 1");

        Assert.Null(host.MaxRows);
    }

    [Fact]
    public async Task A_schema_filter_reaches_the_tables_command_and_is_absent_otherwise()
    {
        var host = new RecordingHost();
        await Cli.RunAsync(host, "tables", "reporting", "--schema", "public");
        Assert.Equal("public", host.Schema);

        var unfiltered = new RecordingHost();
        await Cli.RunAsync(unfiltered, "tables", "reporting");
        Assert.Null(unfiltered.Schema);
    }

    /// <summary>
    /// The three exit codes are the interface for anything scripting this, and the distinction between the
    /// last two is the one that matters: a script retrying a usage error retries forever.
    /// </summary>
    [Fact]
    public async Task The_exit_code_says_which_kind_of_outcome_it_was()
    {
        Assert.Equal(CliRunner.Ok, (await Cli.RunAsync(new RecordingHost(), "connections")).ExitCode);
        Assert.Equal(CliRunner.Usage, (await Cli.RunAsync(new RecordingHost(), "explain", "x")).ExitCode);

        var refused = new RecordingHost { FailWith = "reporting is read-only - UPDATE not run." };
        Assert.Equal(CliRunner.Failed, (await Cli.RunAsync(refused, "query", "r", "update t set a=1")).ExitCode);
    }

    /// <summary>
    /// A caller that reads stdout must get data or nothing — never an explanation it could parse as data.
    /// </summary>
    [Fact]
    public async Task A_refusal_goes_to_stderr_and_leaves_stdout_empty()
    {
        var host = new RecordingHost { FailWith = "reporting is read-only - UPDATE not run." };

        var run = await Cli.RunAsync(host, "query", "reporting", "update t set a = 1");

        Assert.Empty(run.Out);
        Assert.Contains("read-only", run.Error);
    }

    [Fact]
    public async Task A_usage_error_is_reported_without_touching_the_host()
    {
        var host = new RecordingHost();

        var run = await Cli.RunAsync(host, "query", "reporting");

        Assert.Empty(host.Calls);
        Assert.Empty(run.Out);
        Assert.Contains("--help", run.Error);
    }

    [Fact]
    public async Task Help_names_every_command_and_says_the_access_is_read_only()
    {
        var run = await Cli.RunAsync(new RecordingHost(), "--help");

        Assert.Equal(CliRunner.Ok, run.ExitCode);
        foreach (var command in new[] { Commands.Connections, Commands.Tables, Commands.Describe, Commands.Query })
            Assert.Contains(command, run.Out);

        // The two facts a caller cannot discover by trying (§1.11).
        Assert.Contains("read-only", run.Out);
        Assert.Contains("refused", run.Out);
    }

    [Fact]
    public async Task A_bare_invocation_launches_the_app_and_touches_nothing_else()
    {
        var host = new RecordingHost();
        var app = new FakeAppLauncher();

        var run = await Cli.RunAsync(host, app);

        Assert.Equal(CliRunner.Ok, run.ExitCode);
        Assert.Equal(1, app.Launches);
        // No project is read and no connection is opened: a person typing `bearing` to open the app must not
        // be told their project file is unreadable.
        Assert.Empty(host.Calls);
        Assert.Empty(run.Out);
        Assert.Empty(run.Error);
    }

    [Fact]
    public async Task An_app_that_will_not_start_says_so_and_fails()
    {
        var app = new FakeAppLauncher { FailWith = "Could not find the Bearing app beside this command." };

        var run = await Cli.RunAsync(new RecordingHost(), app);

        Assert.Equal(CliRunner.Failed, run.ExitCode);
        Assert.Contains("Could not find", run.Error);
        Assert.Empty(run.Out);
    }

    [Fact]
    public async Task A_command_never_opens_the_app()
    {
        var app = new FakeAppLauncher();

        await Cli.RunAsync(new RecordingHost(), app, "connections");

        Assert.Equal(0, app.Launches);
    }

    // ---- opening a script -----------------------------------------------------------------------

    [Fact]
    public void A_sql_file_is_a_script_to_open_not_an_unknown_command()
    {
        var options = CliParser.Parse(["report.sql"]);

        Assert.Null(options.Error);
        Assert.Null(options.Command);
        Assert.False(options.LaunchApp);
        Assert.Equal(["report.sql"], options.OpenFiles);
    }

    [Fact]
    public void Several_scripts_open_together_in_the_order_given()
    {
        Assert.Equal(["b.sql", "dir/a.SQL"], CliParser.Parse(["b.sql", "dir/a.SQL"]).OpenFiles);
        // `--` is how a file whose name starts with a dash is opened.
        Assert.Equal(["-x.sql"], CliParser.Parse(["--", "-x.sql"]).OpenFiles);
    }

    /// <summary>A command name is still the command; `./query.sql` names the file.</summary>
    [Fact]
    public void A_command_wins_over_a_file_and_a_non_script_is_still_unknown()
    {
        Assert.Equal(Commands.Query, CliParser.Parse(["query", "prod", "select 1"]).Command);
        Assert.Empty(CliParser.Parse(["query", "prod", "--file", "x.sql"]).OpenFiles);
        Assert.Contains("Unknown command", CliParser.Parse(["notes.txt"]).Error);
        Assert.Contains("Unknown command", CliParser.Parse(["a.sql", "notes.txt"]).Error);
    }

    [Fact]
    public void Opening_a_script_names_an_option_it_was_given_rather_than_ignoring_it()
    {
        Assert.Contains("only --connection and --database", CliParser.Parse(["--project", "/p", "a.sql"]).Error);
        Assert.Contains("only --connection and --database", CliParser.Parse(["--table", "a.sql"]).Error);
        Assert.Contains("only --connection and --database",
            CliParser.Parse(["a.sql", "--connection", "prod", "--max-rows", "5"]).Error);
        Assert.Empty(CliParser.Parse(["--project", "/p", "a.sql"]).OpenFiles);
    }

    [Fact]
    public void A_script_can_be_opened_on_a_named_connection_and_database()
    {
        var options = CliParser.Parse(["a.sql", "b.sql", "--connection", "prod", "--database", "analytics"]);

        Assert.Null(options.Error);
        Assert.Equal(["a.sql", "b.sql"], options.OpenFiles);
        Assert.Equal("prod", options.OpenConnection);
        Assert.Equal("analytics", options.OpenDatabase);

        // Before the scripts too, and a value that ends in .sql is the value, not a script.
        var before = CliParser.Parse(["--connection", "x.sql", "a.sql"]);
        Assert.Equal(["a.sql"], before.OpenFiles);
        Assert.Equal("x.sql", before.OpenConnection);
        Assert.Null(before.OpenDatabase);
    }

    /// <summary>Either option works alone: a database by itself goes on whatever connection the tab gets.</summary>
    [Fact]
    public void A_database_alone_is_accepted_and_a_blank_value_is_a_missing_one()
    {
        var databaseOnly = CliParser.Parse(["a.sql", "--database", "db"]);
        Assert.Null(databaseOnly.Error);
        Assert.Equal(["a.sql"], databaseOnly.OpenFiles);
        Assert.Null(databaseOnly.OpenConnection);
        Assert.Equal("db", databaseOnly.OpenDatabase);

        Assert.Equal("--connection needs a connection name.", CliParser.Parse(["a.sql", "--connection", ""]).Error);
        Assert.Equal("--connection needs a connection name.", CliParser.Parse(["a.sql", "--connection"]).Error);
        Assert.Equal("--database needs a database name.",
            CliParser.Parse(["a.sql", "--connection", "prod", "--database", " "]).Error);
    }

    /// <summary>A query command's connection is its first argument; the open-only options are refused by
    /// name rather than ignored.</summary>
    [Fact]
    public void A_command_refuses_the_open_options_by_name()
    {
        Assert.Contains("does not take --connection", CliParser.Parse(["query", "prod", "select 1", "--connection", "x"]).Error);
        Assert.Contains("does not take --database", CliParser.Parse(["tables", "prod", "--database", "x"]).Error);
        Assert.Contains("does not take --connection", CliParser.Parse(["connections", "--connection", "x"]).Error);
    }

    [Fact]
    public async Task Opening_on_a_connection_hands_the_name_and_database_to_the_app_and_reads_nothing()
    {
        var host = new RecordingHost();
        var app = new FakeAppLauncher();

        var run = await Cli.RunAsync(host, app, "a.sql", "--connection", "prod", "--database", "db");

        Assert.Equal(CliRunner.Ok, run.ExitCode);
        var request = Assert.Single(app.Requests);
        Assert.Equal(["a.sql"], request.Paths);
        Assert.Equal("prod", request.Connection);
        Assert.Equal("db", request.Database);
        Assert.Empty(host.Calls);   // no project read, no exposure check: nothing is queried
        Assert.Empty(run.Out);
    }

    [Fact]
    public async Task Opening_a_script_hands_it_to_the_app_and_touches_nothing_else()
    {
        var host = new RecordingHost();
        var app = new FakeAppLauncher();

        var run = await Cli.RunAsync(host, app, "a.sql", "b.sql");

        Assert.Equal(CliRunner.Ok, run.ExitCode);
        Assert.Equal(["a.sql", "b.sql"], Assert.Single(app.Opened));
        Assert.Equal(0, app.Launches);
        Assert.Empty(host.Calls);
        Assert.Empty(run.Out);
    }

    [Fact]
    public async Task A_script_that_cannot_be_opened_says_why_and_fails()
    {
        var app = new FakeAppLauncher { FailWith = "No such file: /tmp/missing.sql" };

        var run = await Cli.RunAsync(new RecordingHost(), app, "missing.sql");

        Assert.Equal(CliRunner.Failed, run.ExitCode);
        Assert.Contains("No such file", run.Error);
    }

    /// <summary>The real launcher's checks that run before anything is sent or started.</summary>
    [Fact]
    public async Task The_launcher_refuses_a_missing_file_before_reaching_for_a_window()
    {
        var missing = Path.Combine(Path.GetTempPath(), $"bearing-{Guid.NewGuid():N}.sql");

        var failure = await new AppLauncher().OpenAsync(new ScriptOpenRequest([missing]));

        Assert.Equal($"No such file: {missing}", failure);
    }

    // ---- output -------------------------------------------------------------------------------

    [Fact]
    public async Task The_default_output_is_json_a_script_can_parse()
    {
        var host = new RecordingHost
        {
            Answer = new ConnectionsResponse([Exposed("reporting")]),
        };

        var run = await Cli.RunAsync(host, "connections");

        var parsed = JsonNode.Parse(run.Out)!;
        Assert.Equal("reporting", parsed["connections"]![0]!["name"]!.GetValue<string>());
    }

    [Fact]
    public async Task Non_ascii_text_is_printed_as_itself_rather_than_as_escape_sequences()
    {
        // The default JSON encoder escapes every non-ASCII character into \uXXXX. That is for embedding
        // JSON in HTML; here it would make a column of Croatian names unreadable to person and model alike.
        var host = new RecordingHost
        {
            Answer = new ConnectionsResponse([Exposed("račun pročitan")]),
        };

        var run = await Cli.RunAsync(host, "connections");

        Assert.Contains("račun pročitan", run.Out);
        Assert.DoesNotContain("\\u", run.Out);
    }

    [Fact]
    public async Task The_table_format_lays_the_same_json_out_for_a_person()
    {
        var host = new RecordingHost
        {
            Answer = new ConnectionsResponse(
                [Exposed("reporting"), Exposed("warehouse", "SQL Server")]),
        };

        var run = await Cli.RunAsync(host, "connections", "--table");

        var lines = run.Out.Split('\n');
        Assert.Contains("name", lines[0]);
        Assert.Contains("engine", lines[0]);
        Assert.StartsWith("----", lines[1]);
        Assert.Contains("reporting", run.Out);
        Assert.Contains("SQL Server", run.Out);
        // Not JSON — this is the whole point of the flag.
        Assert.DoesNotContain("{", run.Out);
    }

    /// <summary>
    /// An optional field present on one row and not another still gets a column. A header taken from the
    /// first row alone would drop <c>unavailable_reason</c> exactly when it is the thing worth reading.
    /// </summary>
    [Fact]
    public async Task A_column_only_some_rows_have_is_still_shown()
    {
        var host = new RecordingHost
        {
            Answer = new ConnectionsResponse(
            [
                Exposed("reporting"),
                Exposed("prompted") with
                {
                    Available = false,
                    UnavailableReason = "asks for its password each session",
                },
            ]),
        };

        var run = await Cli.RunAsync(host, "connections", "--table");

        Assert.Contains("unavailable_reason", run.Out);
        Assert.Contains("asks for its password", run.Out);
    }

    [Fact]
    public async Task A_result_set_prints_its_rows_and_says_when_it_was_cut_short()
    {
        var host = new RecordingHost
        {
            Answer = new QueryResponse(
            [
                new ResultSet(
                    [new ColumnHeader("id", "integer"), new ColumnHeader("title", "text")],
                    [new object?[] { 1, "ACADEMY" }, new object?[] { 2, null }],
                    RowCount: 2,
                    Truncated: true,
                    DurationMs: 88),
            ]),
        };

        var run = await Cli.RunAsync(host, "query", "reporting", "select 1", "--table");

        Assert.Contains("ACADEMY", run.Out);
        Assert.Contains("2 rows in 88 ms", run.Out);
        Assert.Contains("cut short", run.Out);
    }

    [Fact]
    public async Task An_empty_listing_says_so_rather_than_printing_a_bare_header()
    {
        var host = new RecordingHost { Answer = new ConnectionsResponse([]) };

        var run = await Cli.RunAsync(host, "connections", "--table");

        Assert.Contains("(none)", run.Out);
    }

    [Fact]
    public async Task The_listing_names_its_project_and_the_connections_nobody_exposed()
    {
        // An agent handed only `prod` cannot otherwise tell "there is no staging" from "staging exists and
        // was not exposed" — nor which project the default picked for it.
        var host = new RecordingHost
        {
            Answer = new ConnectionsResponse([Exposed("prod")])
            {
                Project = new ProjectSummary("Payments", "/work/payments"),
                NotExposed = ["stage", "dev"],
            },
        };

        var json = JsonNode.Parse((await Cli.RunAsync(host, "connections")).Out)!;
        Assert.Equal("Payments", json["project"]!["name"]!.GetValue<string>());
        Assert.Equal("/work/payments", json["project"]!["directory"]!.GetValue<string>());
        Assert.Equal(["stage", "dev"], json["not_exposed"]!.AsArray().Select(n => n!.GetValue<string>()));

        var table = (await Cli.RunAsync(host, "connections", "--table")).Out;
        Assert.Contains("project: Payments (/work/payments)", table);
        Assert.Contains("not exposed: stage, dev", table);
    }

    /// <summary>The one case the hint is for: nothing is exposed, and the listing must still say what is
    /// there rather than stopping at "(none)".</summary>
    [Fact]
    public async Task An_empty_listing_still_names_what_was_not_exposed()
    {
        var host = new RecordingHost { Answer = new ConnectionsResponse([]) { NotExposed = ["stage"] } };

        var run = await Cli.RunAsync(host, "connections", "--table");

        Assert.Contains("(none)", run.Out);
        Assert.Contains("not exposed: stage", run.Out);
    }

    [Fact]
    public async Task Tsv_separates_cells_with_tabs_and_escapes_what_would_break_a_row()
    {
        var host = new RecordingHost
        {
            Answer = new QueryResponse(
            [
                new ResultSet(
                    [new ColumnHeader("id", "integer"), new ColumnHeader("note", "text"), new ColumnHeader("tail", "text")],
                    [
                        new object?[] { 1, "two\tcells\nand a line", "" },
                        new object?[] { 2, null, @"C:\temp" },
                    ],
                    RowCount: 2,
                    Truncated: false,
                    DurationMs: 5),
            ]),
        };

        var run = await Cli.RunAsync(host, "query", "reporting", "select 1", "--tsv");
        var lines = run.Out.Split('\n').Select(l => l.TrimEnd('\r')).ToList();

        Assert.Equal("id\tnote\ttail", lines[0]);
        // The tab and newline inside the value are escaped, so the row is still one line of three cells —
        // and the empty last cell keeps its tab rather than being trimmed off.
        Assert.Equal("1\t" + @"two\tcells\nand a line" + "\t", lines[1]);
        // A null is \N and a backslash is doubled, so neither can be mistaken for the other or for "".
        Assert.Equal("2\t" + @"\N" + "\t" + @"C:\\temp", lines[2]);
        Assert.Contains("2 rows in 5 ms", run.Out);
    }

    /// <summary>
    /// A text[] and an hstore reach the renderer as whatever <c>CellValue</c> built for the JSON — a list and
    /// a dictionary — and fell through to <c>ToString</c>, printing the .NET type name in every row. Driven
    /// through <c>CellValue.For</c> rather than hand-built, so a change to its shapes is caught here too.
    /// </summary>
    [Theory]
    [InlineData("--tsv")]
    [InlineData("--table")]
    public async Task An_array_or_hstore_cell_prints_its_value_not_a_type_name(string format)
    {
        var host = new RecordingHost
        {
            Answer = new QueryResponse(
            [
                new ResultSet(
                    [new ColumnHeader("features", "text[]"), new ColumnHeader("attrs", "hstore")],
                    [
                        new object?[]
                        {
                            CellValue.For(new[] { "Trailers", null, "Deleted Scenes" }),
                            CellValue.For(new Dictionary<string, string?> { ["colour"] = "red" }),
                        },
                    ],
                    RowCount: 1,
                    Truncated: false,
                    DurationMs: 1),
            ]),
        };

        var run = await Cli.RunAsync(host, "query", "reporting", "select 1", format);

        Assert.DoesNotContain("System.", run.Out);
        Assert.Contains("""["Trailers",null,"Deleted Scenes"]""", run.Out);
        Assert.Contains("""{"colour":"red"}""", run.Out);
    }

    [Theory]
    [InlineData("--table")]
    [InlineData("--tsv")]
    public async Task Several_result_sets_print_one_after_another_with_a_gap_between(string format)
    {
        ResultSet Set(string column, object value) => new(
            [new ColumnHeader(column, "integer")], [new object?[] { value }], RowCount: 1, Truncated: false,
            DurationMs: 1);
        var host = new RecordingHost { Answer = new QueryResponse([Set("first", 1), Set("second", 2)]) };

        var run = await Cli.RunAsync(host, "query", "reporting", "select 1 as first; select 2 as second", format);
        var lines = Lines(run.Out);

        // Exactly one gap, between the two sets — not one before the first or after the last.
        var gap = Assert.Single(Enumerable.Range(0, lines.Count), i => lines[i] == "");
        Assert.StartsWith("first", lines[0]);
        Assert.StartsWith("second", lines[gap + 1]);
        Assert.Contains("(1 row in 1 ms)", lines[gap - 1]);
    }

    [Fact]
    public void Several_result_sets_in_json_are_one_array_in_statement_order()
    {
        ResultSet Set(string column) => new(
            [new ColumnHeader(column, "integer")], [new object?[] { 1 }], RowCount: 1, Truncated: false,
            DurationMs: 1);

        var json = JsonNode.Parse(CliRunner.Serialize(new QueryResponse([Set("first"), Set("second")])))!;

        var results = json["results"]!.AsArray();
        Assert.Equal(2, results.Count);
        Assert.Equal("first", results[0]!["columns"]![0]!["name"]!.GetValue<string>());
        Assert.Equal("second", results[1]!["columns"]![0]!["name"]!.GetValue<string>());
    }

    /// <summary>
    /// The server-notice field is additive: a result set that has none — every Postgres, SQL Server, MySQL and
    /// DynamoDB result — serialises byte for byte as it did before the field existed, fields in the same order. The
    /// second set is DynamoDB's request-budget page (message and <c>stopped_by</c>), the other optional pair.
    /// </summary>
    [Fact]
    public void A_result_set_without_a_notice_serialises_exactly_as_before()
    {
        IReadOnlyList<ColumnDescriptor> columns = [new ColumnDescriptor("id", "integer", typeof(int))];
        var plain = CellValue.SetOf(new QueryResult(
            columns, [[1]], RowCount: 1, TimeSpan.FromMilliseconds(5), Message: null, Error: null, Truncated: true));
        var budget = CellValue.SetOf(new QueryResult(
            columns, [[2]], RowCount: 1, TimeSpan.FromMilliseconds(7), Message: "Stopped after 10 requests.", Error: null,
            Truncated: true) { Continuation = "token" });

        var json = CliRunner.Serialize(new QueryResponse([plain, budget])).ReplaceLineEndings("\n");

        Assert.Equal(
            """
            {
              "results": [
                {
                  "columns": [
                    {
                      "name": "id",
                      "type": "integer"
                    }
                  ],
                  "rows": [
                    [
                      1
                    ]
                  ],
                  "row_count": 1,
                  "truncated": true,
                  "duration_ms": 5
                },
                {
                  "columns": [
                    {
                      "name": "id",
                      "type": "integer"
                    }
                  ],
                  "rows": [
                    [
                      2
                    ]
                  ],
                  "row_count": 1,
                  "truncated": true,
                  "duration_ms": 7,
                  "message": "Stopped after 10 requests.",
                  "stopped_by": "request_budget"
                }
              ]
            }
            """.ReplaceLineEndings("\n"),
            json);
    }

    /// <summary>A notice comes last in its result set, after every field that was there before it.</summary>
    [Fact]
    public void A_result_sets_notice_is_its_last_field()
    {
        var set = CellValue.SetOf(new QueryResult(
            [new ColumnDescriptor("id", "integer", typeof(int))], [[1]], RowCount: 1, TimeSpan.FromMilliseconds(5),
            Message: null, Error: null, Truncated: false) { Notice = " partial \n" });

        var fields = JsonNode.Parse(CliRunner.Serialize(new QueryResponse([set])))!["results"]![0]!.AsObject();

        Assert.Equal(["columns", "rows", "row_count", "truncated", "duration_ms", "notice"], fields.Select(f => f.Key));
        Assert.Equal("partial", fields["notice"]!.GetValue<string>());
    }

    [Fact]
    public void An_export_without_a_notice_serialises_exactly_as_before()
    {
        var json = CliRunner.Serialize(new ExportResponse("/work/out.csv", "csv", Results: 1, Rows: 3))
            .ReplaceLineEndings("\n");

        Assert.Equal(
            """
            {
              "written": "/work/out.csv",
              "format": "csv",
              "results": 1,
              "rows": 3,
              "truncated": false
            }
            """.ReplaceLineEndings("\n"),
            json);
    }

    [Theory]
    [InlineData("--table")]
    [InlineData("--tsv")]
    public async Task A_notice_is_printed_on_its_own_line_between_the_rows_and_the_summary(string format)
    {
        var host = new RecordingHost
        {
            Answer = new QueryResponse(
            [
                new ResultSet([new ColumnHeader("id", "long")], [new object?[] { 1L }], RowCount: 1, Truncated: false,
                    DurationMs: 4) { Notice = "Elasticsearch marked this answer as partial (is_partial), so rows may be missing." },
            ]),
        };

        var lines = Lines((await Cli.RunAsync(host, "query", "reporting", "from logs", format)).Out);

        Assert.Equal("notice: Elasticsearch marked this answer as partial (is_partial), so rows may be missing.", lines[^2]);
        Assert.Equal("(1 row in 4 ms)", lines[^1]);
    }

    [Fact]
    public async Task An_export_prints_each_notice_on_its_own_line_after_what_it_wrote()
    {
        var host = new RecordingHost
        {
            Answer = new ExportResponse("/work/out.xlsx", "xlsx", Results: 2, Rows: 9) { Notices = ["first", "second"] },
        };

        var lines = Lines((await Cli.RunAsync(host, "query", "reporting", "from logs", "--table")).Out);

        Assert.Equal(["Wrote 9 rows in 2 result sets to /work/out.xlsx (xlsx).", "notice: first", "notice: second"], lines);
    }

    // ---- tsv ----------------------------------------------------------------------------------

    [Theory]
    [InlineData("plain", "plain")]
    [InlineData("a\tb", @"a\tb")]
    [InlineData("a\nb", @"a\nb")]
    [InlineData("a\r\nb", @"a\r\nb")]
    [InlineData(@"C:\temp", @"C:\\temp")]
    // The backslash is escaped first, or this would come out as \\t and read back as a backslash and a t.
    [InlineData("\\\t", @"\\\t")]
    [InlineData(@"\N", @"\\N")]
    [InlineData("", "")]
    public void Escape_leaves_no_character_that_could_break_a_row(string value, string escaped)
    {
        Assert.Equal(escaped, TextTable.Escape(value));
        Assert.DoesNotContain('\t', TextTable.Escape(value));
        Assert.DoesNotContain('\n', TextTable.Escape(value));
        Assert.DoesNotContain('\r', TextTable.Escape(value));
    }

    /// <summary>A literal <c>\N</c> in the data and a null must not print the same — the whole reason the
    /// null has a spelling of its own.</summary>
    [Fact]
    public async Task Tsv_tells_a_null_from_the_text_backslash_n_and_from_an_empty_string()
    {
        var host = new RecordingHost
        {
            Answer = new QueryResponse(
            [
                new ResultSet(
                    [new ColumnHeader("v", "text")],
                    [new object?[] { null }, new object?[] { @"\N" }, new object?[] { "" }],
                    RowCount: 3,
                    Truncated: false,
                    DurationMs: 1),
            ]),
        };

        var lines = Lines((await Cli.RunAsync(host, "query", "reporting", "select 1", "--tsv")).Out);

        Assert.Equal(["v", TextTable.Null, @"\\N", ""], lines.Take(4));
    }

    [Fact]
    public async Task Tsv_escapes_a_column_name_as_well_as_a_value()
    {
        var host = new RecordingHost
        {
            Answer = new QueryResponse(
            [
                new ResultSet(
                    [new ColumnHeader("two\twords", "text"), new ColumnHeader("b", "text")],
                    [new object?[] { "x", "y" }],
                    RowCount: 1,
                    Truncated: false,
                    DurationMs: 1),
            ]),
        };

        var lines = Lines((await Cli.RunAsync(host, "query", "reporting", "select 1", "--tsv")).Out);

        Assert.Equal(@"two\twords" + "\tb", lines[0]);
    }

    [Fact]
    public async Task Tsv_has_no_rule_under_the_header()
    {
        var host = new RecordingHost { Answer = new ConnectionsResponse([Exposed("reporting")]) };

        var lines = Lines((await Cli.RunAsync(host, "connections", "--tsv")).Out);

        Assert.Equal("name\tengine\taccess\tavailable", lines[0]);
        Assert.Equal("reporting\tPostgreSQL\tread-only\ttrue", lines[1]);
        Assert.DoesNotContain(lines, l => l.StartsWith("---"));
    }

    /// <summary>
    /// A record list's optional column: a null on one row is <c>\N</c> under <c>--tsv</c>, where
    /// <c>--table</c> can only leave it blank.
    /// </summary>
    [Fact]
    public async Task Tsv_marks_an_absent_optional_field_as_null()
    {
        var host = new RecordingHost
        {
            Answer = new ConnectionsResponse(
                [Exposed("prod") with { Environment = "production" }, Exposed("scratch")]),
        };

        var lines = Lines((await Cli.RunAsync(host, "connections", "--tsv")).Out);

        Assert.EndsWith("\tproduction", lines[1]);
        Assert.EndsWith("\t" + TextTable.Null, lines[2]);
    }

    /// <summary>
    /// The runner trims what it prints, and under <c>--tsv</c> a trailing tab is a cell. The last line of
    /// the whole output ending in an empty value is the case the runner's own trim could reach.
    /// </summary>
    [Fact]
    public async Task Tsv_keeps_the_trailing_tab_of_an_empty_last_cell_on_the_last_line()
    {
        var host = new RecordingHost
        {
            Answer = new ConnectionsResponse(
                [Exposed("prod") with { Environment = "production" }, Exposed("scratch") with { Environment = "" }]),
        };

        var run = await Cli.RunAsync(host, "connections", "--tsv");

        Assert.EndsWith("scratch\tPostgreSQL\tread-only\ttrue\t", Lines(run.Out)[^1]);
    }

    [Fact]
    public async Task Tsv_names_the_project_and_the_unexposed_connections_too()
    {
        var host = new RecordingHost
        {
            Answer = new ConnectionsResponse([Exposed("prod")])
            {
                Project = new ProjectSummary("Payments", "/work/payments"),
                NotExposed = ["stage"],
            },
        };

        var lines = Lines((await Cli.RunAsync(host, "connections", "--tsv")).Out);

        Assert.Equal("project: Payments (/work/payments)", lines[0]);
        Assert.Equal("not exposed: stage", lines[^1]);
    }

    [Fact]
    public async Task A_nested_array_cell_nests_rather_than_flattening()
    {
        var host = new RecordingHost
        {
            Answer = new QueryResponse(
            [
                new ResultSet(
                    [new ColumnHeader("grid", "integer[]")],
                    [new object?[] { CellValue.For(new[] { new[] { 1, 2 }, new[] { 3 } }) }],
                    RowCount: 1,
                    Truncated: false,
                    DurationMs: 1),
            ]),
        };

        var lines = Lines((await Cli.RunAsync(host, "query", "reporting", "select 1", "--tsv")).Out);

        Assert.Equal("[[1,2],[3]]", lines[1]);
    }

    // ---- connections: project and unexposed ----------------------------------------------------

    [Fact]
    public async Task A_listing_with_no_project_omits_the_field_and_still_carries_an_empty_not_exposed()
    {
        var host = new RecordingHost { Answer = new ConnectionsResponse([Exposed("prod")]) };

        var json = JsonNode.Parse((await Cli.RunAsync(host, "connections")).Out)!.AsObject();

        Assert.False(json.ContainsKey("project"));
        Assert.Empty(json["not_exposed"]!.AsArray());
    }

    [Fact]
    public async Task The_table_says_nothing_about_unexposed_connections_when_there_are_none()
    {
        var host = new RecordingHost { Answer = new ConnectionsResponse([Exposed("prod")]) };

        var run = await Cli.RunAsync(host, "connections", "--table");

        Assert.DoesNotContain("not exposed", run.Out);
        Assert.DoesNotContain("project:", run.Out);
    }

    // ---- help ---------------------------------------------------------------------------------

    [Fact]
    public async Task Help_answers_the_questions_the_first_agent_had_to_guess_at()
    {
        var help = (await Cli.RunAsync(new RecordingHost(), "--help")).Out;

        Assert.Contains("--tsv", help);
        Assert.Contains(@"\N", help);
        Assert.Contains("not exposed", help);
        Assert.Contains("Several", help);
        Assert.Contains("statements run in order", help);
        Assert.Contains($"which `{Commands.Connections}` names", help);
        // Unexposed names are listed now, so "only exposed ones are visible" would be false.
        Assert.DoesNotContain("are visible", help);
    }

    /// <summary>
    /// Every command's description starts in the column its continuation lines are indented to. The source
    /// pads around <c>{Connections}</c>-style placeholders that print shorter than they are written, which
    /// is how every description in the list came to sit 2–10 columns off its own second line.
    /// </summary>
    [Fact]
    public void Help_lines_every_command_description_up_with_its_continuation_lines()
    {
        var lines = Lines(Commands.Help);
        var start = lines.IndexOf("Commands") + 1;
        var end = lines.IndexOf("Options");
        var block = lines[start..end].Where(l => l.Trim().Length > 0).ToList();

        var continuation = block.Where(l => l.StartsWith("    ")).Select(Indent).Distinct().ToList();
        var column = Assert.Single(continuation);

        foreach (var command in block.Where(l => !l.StartsWith("    ")))
        {
            var description = command.IndexOf("  ", 2, StringComparison.Ordinal);
            Assert.True(description > 0, command);
            Assert.True(column == Indent(command[description..]) + description, command);
        }

        static int Indent(string line) => line.Length - line.TrimStart(' ').Length;
    }

    /// <summary>The output's lines, without the empty one after the final line break — which is how the
    /// output ends, not a line of it.</summary>
    private static List<string> Lines(string output)
        => (output.EndsWith('\n') ? output[..^1] : output).Split('\n').Select(l => l.TrimEnd('\r')).ToList();

    private static ExposedConnection Exposed(string name, string engine = "PostgreSQL")
        => new(name, engine, Access: "read-only", Available: true);
    /// <summary>
    /// A timezone id has to resolve here exactly as it does in the app, or the same rows export in two
    /// different zones. <c>InvariantGlobalization</c> was set on this project and broke it silently:
    /// measured on this machine, <c>FindSystemTimeZoneById("Europe/Zagreb")</c> resolves with ICU and throws
    /// <c>TimeZoneNotFoundException</c> without it, which <see cref="DisplayZone.Resolve"/> turns into UTC
    /// by design.
    /// <para>
    /// This pins the resolution the CLI depends on; it does <b>not</b> catch the flag coming back, because a
    /// test host has its own runtimeconfig and never inherits the app's.
    /// <see cref="The_cli_does_not_ask_for_invariant_globalization"/> is the one that does.
    /// </para>
    /// </summary>
    [Theory]
    [InlineData("Europe/Zagreb")]
    [InlineData("America/New_York")]
    public void An_iana_timezone_id_resolves_to_something_other_than_utc(string id)
    {
        var zone = DisplayZone.Resolve(id);

        // Not Assert.Equal(id, zone.Id): the point is that it resolved at all, and a platform may report a
        // Windows id for the same zone. UTC is what the silent failure looks like.
        Assert.NotEqual(TimeZoneInfo.Utc, zone);
        Assert.NotEqual(TimeSpan.Zero, zone.BaseUtcOffset);
    }

    /// <summary>The two spellings that mean something of their own, and the fallback. An unknown id is UTC
    /// rather than an exception or the machine's zone — a typo must not shift every timestamp.</summary>
    [Fact]
    public void The_named_zones_and_the_fallback_are_unchanged()
    {
        Assert.Equal(TimeZoneInfo.Utc, DisplayZone.Resolve("UTC"));
        Assert.Equal(TimeZoneInfo.Local, DisplayZone.Resolve("system"));
        Assert.Equal(TimeZoneInfo.Utc, DisplayZone.Resolve(null));
        Assert.Equal(TimeZoneInfo.Utc, DisplayZone.Resolve("Not/A/Zone"));
    }

    /// <summary>
    /// Case-insensitive matching has to fold the same way the app does. Under invariant globalization
    /// <c>OrdinalIgnoreCase</c> folds ASCII only, so a connection named in another script matched here and
    /// not there — the second thing that flag broke.
    /// </summary>
    [Fact]
    public void Case_folding_is_not_ascii_only()
    {
        // Both are the connection-name comparison BearingHost.ResolveAsync makes. Under invariant mode
        // these fold ASCII only, so the accented pair stops matching and a connection typed in another
        // case resolves here and not in the app.
        Assert.Equal("Ärger", "ärger", StringComparer.OrdinalIgnoreCase);
        Assert.Equal("ÖSTERREICH", "österreich", StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The guard for the above, and it has to read the project file: the flag is written into the *app's*
    /// runtimeconfig, so nothing running in a test host can observe it. Re-adding it would silently render
    /// every exported timestamp in UTC while the app beside it used the user's zone.
    /// </summary>
    [SkippableFact]
    public void The_cli_does_not_ask_for_invariant_globalization()
    {
        var csproj = RepoFile("src/Bearing.Cli/Bearing.Cli.csproj");
        Skip.If(csproj is null, "Running outside the repository, so the project file is not there to read.");

        var text = File.ReadAllText(csproj!);

        Assert.DoesNotContain("<InvariantGlobalization>true", text, StringComparison.OrdinalIgnoreCase);
        // The reason, kept beside the property so removing one does not orphan the other.
        Assert.Contains("InvariantGlobalization", text);
    }

    /// <summary>A repo file by its path from the root, found by walking up from the test binary. Null when
    /// there is no repository above it, which is a reason to skip rather than to fail.</summary>
    private static string? RepoFile(string relative)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, relative);
            if (File.Exists(candidate)) return candidate;
        }

        return null;
    }

}
