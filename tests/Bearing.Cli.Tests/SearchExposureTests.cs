using System.Runtime.CompilerServices;
using Bearing.Cli.Tools;
using Bearing.Core.Data;
using Bearing.Core.Logging;
using Bearing.Core.Schema;
using Bearing.Core.Workspace;
using Bearing.Data.Search;
using Bearing.Persistence;
using Bearing.Sessions;
using Bearing.Sql;
using Xunit;

namespace Bearing.Cli.Tests;

/// <summary>
/// What the <c>bearing</c> command does with an exposed <b>Elasticsearch</b> or <b>OpenSearch</b> connection
/// (SC20, Behaviour 11): the engine's allow-list runs, a write, a denied pipe command and a dot-prefixed index
/// are refused in the policy's own words and logged, an export follows a SQL cursor to the end, and
/// <c>--max-rows</c> trims an ES|QL or PPL answer the server sent whole.
/// <para>
/// No server: the real host, the real session manager and each engine's real dialect and traits (chosen by the
/// provider id), over a hand-rolled provider whose executor answers SQL a page at a time by continuation and a
/// piped statement whole, and counts every call (§4.1). <c>src/Bearing.Cli</c> has no search-specific code —
/// these tests are the proof that the dialect- and trait-driven paths hold for these engines. For a refusal the
/// executor's call count is the assertion that matters: a refused statement never reaches it.
/// </para>
/// </summary>
public class SearchExposureTests : IAsyncLifetime
{
    private const string Es = SearchProvider.ElasticsearchId;
    private const string Os = SearchProvider.OpenSearchId;

    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "bearing-search-exposure", Guid.NewGuid().ToString("N"));

    private readonly RecordingQueryLog _log = new();
    private FakeSearchProvider? _provider;
    private ConnectionSessionManager? _sessions;

    private FakeSearchProvider Provider => _provider ?? throw new InvalidOperationException("No host yet.");
    private FakeSearchExecutor Executor => Provider.Executor;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_sessions is not null) await _sessions.DisposeAsync();
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
    }

    // ---- listing and the catalog ------------------------------------------------------------------

    [Theory]
    [InlineData(Es, "Elasticsearch")]
    [InlineData(Os, "OpenSearch")]
    public async Task An_exposed_connection_is_listed_as_available_under_its_engine(string engine, string displayName)
    {
        var host = await HostAsync(engine);

        var listed = Assert.Single(((ConnectionsResponse)await host.ListConnectionsAsync(CancellationToken.None))
            .Connections);

        Assert.Equal(NameOf(engine), listed.Name);
        Assert.Equal(displayName, listed.Engine);
        Assert.True(listed.Available);
        Assert.Null(listed.UnavailableReason);
    }

    [Theory]
    [InlineData(Es)]
    [InlineData(Os)]
    public async Task Tables_lists_indices_and_aliases_from_the_catalog_and_runs_no_statement(string engine)
    {
        var host = await HostAsync(engine);

        var tables = (TablesResponse)await host.ListTablesAsync(NameOf(engine), null, CancellationToken.None);

        Assert.Equal(
            ["logs-2026.11.21:table", "orders:table", "recent-orders:view"],
            tables.Tables.Select(t => $"{t.Name}:{t.Kind}"));
        Assert.Equal(0, Executor.Calls);
        Assert.Empty(_log.Entries);   // catalog reads are not the record of what someone ran (§1.11d)
    }

    /// <summary>An index name holds dashes and dots freely; <c>describe</c> takes the whole name when the
    /// schema-qualified reading names nothing (there are no schemas here).</summary>
    [Theory]
    [InlineData(Es, "logs-2026.11.21")]
    [InlineData(Es, "\"logs-2026.11.21\"")]
    [InlineData(Os, "logs-2026.11.21")]
    [InlineData(Os, "  logs-2026.11.21 ")]
    public async Task Describe_finds_an_index_whose_name_holds_a_dash_and_dots(string engine, string asked)
    {
        var host = await HostAsync(engine);

        var table = (TableResponse)await host.DescribeTableAsync(NameOf(engine), asked, CancellationToken.None);

        Assert.Equal(FakeSearchProvider.DottedIndex, table.Name);
        Assert.Equal(["@timestamp", "message"], table.Columns.Select(c => c.Name));
        Assert.Equal(0, Executor.Calls);
    }

    [Theory]
    [InlineData(Es)]
    [InlineData(Os)]
    public async Task Describe_lists_an_alias_with_its_dotted_field_paths(string engine)
    {
        var host = await HostAsync(engine);

        var table = (TableResponse)await host.DescribeTableAsync(NameOf(engine), "recent-orders", CancellationToken.None);

        Assert.Equal("view", table.Kind);
        Assert.Equal(["id", "customer.name", "total"], table.Columns.Select(c => c.Name));
    }

    // ---- the allow-lists run ---------------------------------------------------------------------

    [Theory]
    [InlineData(Es, "select * from orders")]
    [InlineData(Es, "show tables")]
    [InlineData(Es, "describe \"orders\"")]
    [InlineData(Es, "from orders | limit 5")]
    [InlineData(Es, "row a = 1")]
    [InlineData(Es, "ts orders | limit 5")]
    [InlineData(Es, "desc orders")]
    [InlineData(Os, "select * from orders")]
    [InlineData(Os, "index=orders | head 5")]
    [InlineData(Os, "show tables like '%'")]
    [InlineData(Os, "describe tables like 'orders'")]
    [InlineData(Os, "source=orders | head 5")]
    [InlineData(Os, "search source=orders")]
    [InlineData(Os, "source = orders")]
    public async Task A_statement_on_the_engines_allow_list_runs_and_is_logged(string engine, string sql)
    {
        var host = await HostAsync(engine);

        var response = (QueryResponse)await host.QueryAsync(new RunRequest(NameOf(engine), sql), CancellationToken.None);

        Assert.Single(response.Results);
        Assert.Equal(1, Executor.Executes);
        Assert.Equal([sql], Executor.Sent);
        var entry = Assert.Single(_log.Entries);
        Assert.True(entry.Success);
        Assert.Equal(sql, entry.SqlText);
        Assert.Equal(QueryOrigin.Cli, entry.Origin);
    }

    /// <summary>A dot that ends a path is a field, not an index, and a string in a <c>WHERE</c> names no
    /// source: both are near-misses of the dot-index refusal and must run.</summary>
    [Theory]
    [InlineData(Es, "select a.b from orders")]
    [InlineData(Es, "select * from orders where name = '.x'")]
    [InlineData(Es, "select \"customer.name\" from orders")]
    [InlineData(Os, "select a.b from orders")]
    [InlineData(Os, "select * from orders where name = '.x'")]
    [InlineData(Os, "source=orders | where name = '.x'")]
    public async Task A_dotted_field_or_a_dotted_string_is_not_a_dot_index_and_runs(string engine, string sql)
    {
        var host = await HostAsync(engine);

        await host.QueryAsync(new RunRequest(NameOf(engine), sql), CancellationToken.None);

        Assert.Equal(1, Executor.Executes);
        Assert.True(Assert.Single(_log.Entries).Success);
    }

    /// <summary>A doubled <c>;</c> leaves an empty statement behind the read; it is skipped, not refused as
    /// "no statement" (decision D5), and the run goes out once.</summary>
    [Theory]
    [InlineData(Es)]
    [InlineData(Os)]
    public async Task A_read_followed_by_a_doubled_semicolon_runs(string engine)
    {
        var host = await HostAsync(engine);

        var response = (QueryResponse)await host.QueryAsync(
            new RunRequest(NameOf(engine), "select 1;;"), CancellationToken.None);

        Assert.Single(response.Results);
        Assert.Equal(["select 1;;"], Executor.Sent);
        Assert.True(Assert.Single(_log.Entries).Success);
    }

    /// <summary>The language is read from each statement's own first word, so one script can hold both; each
    /// statement is judged alone and comes back as its own result set.</summary>
    [Theory]
    [InlineData(Es, "select * from orders; from orders | limit 5")]
    [InlineData(Os, "select * from orders; source=orders | head 5")]
    public async Task A_script_mixing_sql_and_a_piped_statement_runs_each_as_its_own_result(string engine, string sql)
    {
        var host = await HostAsync(engine);

        var response = (QueryResponse)await host.QueryAsync(new RunRequest(NameOf(engine), sql), CancellationToken.None);

        Assert.Equal(2, response.Results.Count);
        Assert.Equal(FakeSearchExecutor.PageSize, response.Results[0].RowCount);   // the SQL statement's first page
        Assert.True(response.Results[0].Truncated);
        Assert.Equal(FakeSearchExecutor.WholeRows, response.Results[1].RowCount);  // the piped answer, whole
        Assert.False(response.Results[1].Truncated);
        Assert.Equal([sql], Executor.Sent);
    }

    // ---- refusals: logged, and never sent ----------------------------------------------------------

    [Fact]
    public async Task An_opensearch_delete_is_refused_as_a_write()
    {
        const string sql = "delete from orders where id = 1";

        var failure = await RefusedAsync(Os, sql);

        Assert.Equal(
            "'agent-opensearch' is exposed to external tools for reads only, so DELETE will not run. Its owner can "
            + "widen that in Bearing, or run the statement there themselves.",
            failure);
    }

    [Fact]
    public async Task An_esql_into_command_is_refused_as_a_write()
    {
        var failure = await RefusedAsync(Es, "from orders | into copy");

        Assert.Equal(
            "'agent-elasticsearch' is exposed to external tools for reads only, so INTO will not run. Its owner "
            + "can widen that in Bearing, or run the statement there themselves.",
            failure);
    }

    /// <summary>An unknown first word is not a read — which is all Bearing knows about it. The sentence lists
    /// the engine's reads and claims no write it never found (§1.1). A statement led by PPL's <c>rest</c> is
    /// one of these: the allow-list refuses it before the dialect's own <c>rest</c> sentence is asked.</summary>
    [Theory]
    [InlineData(Es, "foo bar", "'FOO' is not a read. A connection exposed to external tools runs only DESC, "
        + "DESCRIBE, FROM, ROW, SELECT, SHOW, TS — anything else is refused, including statements that would "
        + "change how this session behaves.")]
    [InlineData(Os, "foo bar", "'FOO' is not a read. A connection exposed to external tools runs only DESCRIBE, "
        + "INDEX, SEARCH, SELECT, SHOW, SOURCE — anything else is refused, including statements that would "
        + "change how this session behaves.")]
    [InlineData(Os, "rest get /_cluster/settings", "'REST' is not a read. A connection exposed to external tools "
        + "runs only DESCRIBE, INDEX, SEARCH, SELECT, SHOW, SOURCE — anything else is refused, including statements "
        + "that would change how this session behaves.")]
    public async Task An_unknown_first_word_is_refused_as_not_a_read_without_claiming_a_write(
        string engine, string sql, string sentence)
    {
        var failure = await RefusedAsync(engine, sql);

        Assert.Equal($"{NameOf(engine)}: {sentence}", failure);
        Assert.DoesNotContain("writes", failure);
        Assert.DoesNotContain("will not run", failure);
    }

    [Theory]
    [InlineData(Es, "from orders | completion prompt", "'COMPLETION' is not available through an exposed "
        + "connection: it sends rows to an inference endpoint, outside the data.")]
    [InlineData(Es, "from orders | rerank \"q\" on message", "'RERANK' is not available through an exposed "
        + "connection: it may call an inference endpoint, outside the data.")]
    [InlineData(Os, "source=orders | ml action='train' algorithm='rcf'", "'ml' is not available through an "
        + "exposed connection: it runs a machine-learning job on the cluster.")]
    [InlineData(Os, "source=orders | kmeans centroids=3", "'kmeans' is not available through an exposed "
        + "connection: it runs a machine-learning job on the cluster.")]
    [InlineData(Os, "source=orders | ad time_field='ts'", "'ad' is not available through an exposed "
        + "connection: it runs a machine-learning job on the cluster.")]
    [InlineData(Os, "source=orders | rest", "'rest' is not available through an exposed connection: it reads "
        + "the cluster's management endpoints rather than an index.")]
    public async Task A_denied_pipe_command_is_refused_by_name(string engine, string sql, string sentence)
    {
        var failure = await RefusedAsync(engine, sql);

        Assert.Equal(
            $"{NameOf(engine)}: {sentence} This stops accidents and is not a boundary — a role without the "
            + "privilege is.",
            failure);
    }

    [Theory]
    [InlineData(Es, "select * from \".security\"", ".security")]
    [InlineData(Es, "from .kibana | limit 1", ".kibana")]
    [InlineData(Os, "select * from .opendistro_security", ".opendistro_security")]
    [InlineData(Os, "source=.opendistro_security", ".opendistro_security")]
    public async Task A_statement_naming_a_dot_prefixed_index_is_refused(string engine, string sql, string index)
    {
        var failure = await RefusedAsync(engine, sql);

        Assert.Equal(
            $"{NameOf(engine)}: '{index}' is not readable through an exposed connection: a name beginning with '.' "
            + "is, by convention, a hidden or system index. This stops accidents and is not a boundary — a role "
            + "without read access to it is.",
            failure);
    }

    /// <summary>One refused statement refuses the whole script — wherever it stands in it — before anything is
    /// sent, so the allowed statement beside it does not run either.</summary>
    [Theory]
    [InlineData(Es, "select * from orders; from orders | completion prompt", "'COMPLETION'")]
    [InlineData(Es, "from .kibana | limit 1; select * from orders", "'.kibana'")]
    [InlineData(Os, "select * from orders; source=orders | kmeans centroids=3", "'kmeans'")]
    [InlineData(Os, "source=orders | head 5; delete from orders", "DELETE")]
    public async Task A_script_with_one_refused_statement_sends_nothing(string engine, string sql, string named)
    {
        var failure = await RefusedAsync(engine, sql);

        Assert.Contains(named, failure);
    }

    [Theory]
    [InlineData(Es)]
    [InlineData(Os)]
    public async Task Explain_is_refused_as_not_served_and_nothing_is_sent(string engine)
    {
        var host = await HostAsync(engine);

        var failure = await Assert.ThrowsAsync<CommandFailure>(() => host.ExplainAsync(
            new RunRequest(NameOf(engine), "select * from orders"), CancellationToken.None));

        Assert.Equal(
            $"'{NameOf(engine)}' does not serve query plans through bearing — its engine reports them in a form this "
            + "command cannot read. Run the query itself, or ask for the plan in Bearing.",
            failure.Message);
        Assert.Equal(0, Executor.Calls);
    }

    // ---- paging: the first page, the cursor followed, the cap -----------------------------------------

    [Theory]
    [InlineData(Es)]
    [InlineData(Os)]
    public async Task A_sql_query_returns_the_first_page_and_says_it_was_cut_short(string engine)
    {
        var host = await HostAsync(engine);

        var response = (QueryResponse)await host.QueryAsync(
            new RunRequest(NameOf(engine), "select * from orders"), CancellationToken.None);

        var set = Assert.Single(response.Results);
        Assert.Equal(FakeSearchExecutor.PageSize, set.RowCount);
        Assert.True(set.Truncated);
        Assert.Null(set.StoppedBy);
        Assert.Equal(0, Executor.Continuations);   // a plain query is the first page, not the read
    }

    [Theory]
    [InlineData(Es, "orders.csv")]
    [InlineData(Es, "orders.xlsx")]
    [InlineData(Os, "orders.csv")]
    [InlineData(Os, "orders.xlsx")]
    public async Task An_export_of_a_sql_result_follows_the_cursor_to_the_last_row(string engine, string file)
    {
        var host = await HostAsync(engine);
        var path = Path.Combine(_root, file);

        var export = (ExportResponse)await host.QueryAsync(
            new RunRequest(NameOf(engine), "select * from orders") { OutPath = path }, CancellationToken.None);

        Assert.Equal(FakeSearchExecutor.Items, export.Rows);
        Assert.False(export.Truncated);
        Assert.True(File.Exists(path));
        Assert.Equal(1, Executor.Executes);
        Assert.Equal(2, Executor.Continuations);   // three pages: the first, then two by cursor
        Assert.Equal(0, Executor.Streams);
        Assert.Equal(FakeSearchExecutor.Items, Assert.Single(_log.Entries).RowCount);

        if (file.EndsWith(".csv", StringComparison.Ordinal))
        {
            var lines = File.ReadAllLines(path);
            Assert.Equal(FakeSearchExecutor.Items + 1, lines.Length);   // the header and every row
            Assert.Equal(FakeSearchExecutor.Items, lines.Skip(1).Distinct().Count());
        }
    }

    [Theory]
    [InlineData(Es, "orders.csv")]
    [InlineData(Os, "orders.xlsx")]
    public async Task An_export_capped_by_max_rows_stops_there_and_says_it_was_cut_short(string engine, string file)
    {
        var host = await HostAsync(engine);
        var path = Path.Combine(_root, file);

        var export = (ExportResponse)await host.QueryAsync(
            new RunRequest(NameOf(engine), "select * from orders") { OutPath = path, MaxRows = 15 },
            CancellationToken.None);

        Assert.Equal(15, export.Rows);
        Assert.True(export.Truncated);
        Assert.Equal([15], Executor.ExecuteAsks);
        Assert.Equal([5], Executor.ContinuationAsks);
    }

    /// <summary>The executor never pages ES|QL or PPL: the server's answer comes back whole, whatever
    /// <c>--max-rows</c> said. The command holds the caller's cap itself and says the result was cut.</summary>
    [Theory]
    [InlineData(Es, "from orders | limit 50")]
    [InlineData(Os, "source=orders | head 50")]
    public async Task Max_rows_trims_a_piped_answer_the_server_returned_whole(string engine, string sql)
    {
        var host = await HostAsync(engine);

        var response = (QueryResponse)await host.QueryAsync(
            new RunRequest(NameOf(engine), sql) { MaxRows = 3 }, CancellationToken.None);

        var set = Assert.Single(response.Results);
        Assert.Equal(3, set.RowCount);
        Assert.Equal(3, set.Rows.Count);
        Assert.True(set.Truncated);
        Assert.Equal([3], Executor.ExecuteAsks);
        Assert.Equal(0, Executor.Continuations);
    }

    [Theory]
    [InlineData(Es, "from orders | limit 50", "whole.csv")]
    [InlineData(Es, "from orders | limit 50", "whole.xlsx")]
    [InlineData(Os, "source=orders | head 50", "whole.csv")]
    public async Task Max_rows_trims_a_piped_answer_in_an_export_too(string engine, string sql, string file)
    {
        var host = await HostAsync(engine);
        var path = Path.Combine(_root, file);

        var export = (ExportResponse)await host.QueryAsync(
            new RunRequest(NameOf(engine), sql) { OutPath = path, MaxRows = 3 }, CancellationToken.None);

        Assert.Equal(3, export.Rows);
        Assert.True(export.Truncated);
    }

    [Theory]
    [InlineData(Es, "from orders | limit 50")]
    [InlineData(Os, "source=orders | head 50")]
    public async Task An_export_of_a_piped_answer_writes_every_row_it_returned(string engine, string sql)
    {
        var host = await HostAsync(engine);
        var path = Path.Combine(_root, "whole.csv");

        var export = (ExportResponse)await host.QueryAsync(
            new RunRequest(NameOf(engine), sql) { OutPath = path }, CancellationToken.None);

        Assert.Equal(FakeSearchExecutor.WholeRows, export.Rows);
        Assert.False(export.Truncated);
        Assert.Equal(0, Executor.Continuations);
    }

    // ---- a cursor the command will not read on is released before it exits -----------------------------
    //
    // Every continuation the command ends up holding goes to IQueryExecutor.ReleaseContinuationAsync, awaited
    // (the process exits right after), started together, and never changing the answer, the exit code or the log.

    [Theory]
    [InlineData(Es)]
    [InlineData(Os)]
    public async Task A_query_that_stops_at_the_first_page_releases_that_pages_cursor_once_and_answers_as_before(
        string engine)
    {
        var host = await HostAsync(engine);

        var response = await host.QueryAsync(
            new RunRequest(NameOf(engine), "select * from orders"), CancellationToken.None);

        Assert.Equal([FakeSearchExecutor.CursorAt(FakeSearchExecutor.PageSize)], Executor.Released);
        var set = Assert.Single(((QueryResponse)response).Results);
        Assert.Equal(FakeSearchExecutor.PageSize, set.RowCount);
        Assert.True(set.Truncated);
        Assert.Null(set.StoppedBy);
        Assert.DoesNotContain("cursor", CliRunner.Serialize(response));
        Assert.DoesNotContain("cursor", TextTable.Render(response));
    }

    [Fact]
    public async Task A_query_with_two_statements_that_both_have_more_rows_releases_both_cursors()
    {
        var host = await HostAsync(Es);

        var response = (QueryResponse)await host.QueryAsync(
            new RunRequest(NameOf(Es), "select * from orders; select * from orders"), CancellationToken.None);

        Assert.All(response.Results, set => Assert.True(set.Truncated));
        Assert.Equal(
            [FakeSearchExecutor.CursorAt(10), FakeSearchExecutor.CursorAt(10, statementIndex: 1)],
            Executor.Released.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(Es, "from orders | limit 50")]
    [InlineData(Os, "source=orders | head 50")]
    public async Task A_query_whose_answer_has_no_cursor_releases_nothing(string engine, string sql)
    {
        var host = await HostAsync(engine);

        await host.QueryAsync(new RunRequest(NameOf(engine), sql), CancellationToken.None);

        Assert.Empty(Executor.Released);
    }

    /// <summary>The cap trims a first page that came back larger than asked (<see cref="BearingHost.Capped"/>) and drops its
    /// cursor with the rows — so the cursor is the command's to close, not something left for the next page.</summary>
    [Fact]
    public async Task A_cursor_dropped_with_the_rows_the_cap_trimmed_is_released()
    {
        var host = await HostAsync(Es);
        Executor.IgnoreRowCap = true;

        var response = (QueryResponse)await host.QueryAsync(
            new RunRequest(NameOf(Es), "select * from orders") { MaxRows = 3 }, CancellationToken.None);

        var set = Assert.Single(response.Results);
        Assert.Equal(3, set.RowCount);
        Assert.True(set.Truncated);
        Assert.Equal([FakeSearchExecutor.CursorAt(FakeSearchExecutor.PageSize)], Executor.Released);
    }

    [Theory]
    [InlineData(Es, "orders.csv", 15)]
    [InlineData(Es, "orders.xlsx", 15)]
    [InlineData(Os, "orders.csv", 15)]
    [InlineData(Os, "orders.xlsx", 15)]
    [InlineData(Es, "orders.csv", FakeSearchExecutor.PageSize)]   // the cap falls on a page boundary
    public async Task An_export_that_stops_at_max_rows_releases_the_cursor_it_was_holding(
        string engine, string file, int cap)
    {
        var host = await HostAsync(engine);
        var path = Path.Combine(_root, file);

        var export = (ExportResponse)await host.QueryAsync(
            new RunRequest(NameOf(engine), "select * from orders") { OutPath = path, MaxRows = cap },
            CancellationToken.None);

        Assert.Equal(cap, export.Rows);
        Assert.True(export.Truncated);
        Assert.Equal([FakeSearchExecutor.CursorAt(cap)], Executor.Released);
        Assert.True(File.Exists(path));
    }

    [Theory]
    [InlineData(Es, "orders.csv")]
    [InlineData(Es, "orders.xlsx")]
    [InlineData(Os, "orders.csv")]
    [InlineData(Os, "orders.xlsx")]
    public async Task An_export_read_to_the_last_row_releases_nothing(string engine, string file)
    {
        var host = await HostAsync(engine);

        var export = (ExportResponse)await host.QueryAsync(
            new RunRequest(NameOf(engine), "select * from orders") { OutPath = Path.Combine(_root, file) },
            CancellationToken.None);

        Assert.Equal(FakeSearchExecutor.Items, export.Rows);
        Assert.False(export.Truncated);
        Assert.Empty(Executor.Released);
    }

    /// <summary>A continuation page the server refuses ends the read. The streamed CSV throws it and the workbook
    /// path hands it back as a failed result; either way the cursor the request used is still the command's to
    /// close, and so is the cursor of every statement it never got to follow.</summary>
    [Fact]
    public async Task A_streamed_export_whose_next_page_fails_releases_the_cursor_it_was_holding()
    {
        var host = await HostAsync(Es);
        Executor.FailContinuations = true;

        await Assert.ThrowsAsync<CommandFailure>(() => host.QueryAsync(
            new RunRequest(NameOf(Es), "select * from orders") { OutPath = Path.Combine(_root, "orders.csv") },
            CancellationToken.None));

        Assert.Equal([FakeSearchExecutor.CursorAt(10)], Executor.Released);
        Assert.False(Assert.Single(_log.Entries).Success);
    }

    [Fact]
    public async Task A_workbook_export_whose_next_page_fails_releases_the_cursor_in_hand_and_those_not_yet_followed()
    {
        var host = await HostAsync(Es);
        Executor.FailContinuations = true;

        await Assert.ThrowsAsync<CommandFailure>(() => host.QueryAsync(
            new RunRequest(NameOf(Es), "select * from orders; select * from orders")
            {
                OutPath = Path.Combine(_root, "orders.xlsx"),
            },
            CancellationToken.None));

        Assert.Equal(
            [FakeSearchExecutor.CursorAt(10), FakeSearchExecutor.CursorAt(10, statementIndex: 1)],
            Executor.Released.Order(StringComparer.Ordinal));
        Assert.Equal(1, Executor.Continuations);   // the second statement was never followed
    }

    /// <summary>A close is not a statement: the log holds the one entry the query always had, with its own text,
    /// row count and outcome, and nothing in it names a cursor.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("orders.csv")]
    public async Task The_release_is_not_written_to_the_query_log(string? file)
    {
        var host = await HostAsync(Es);
        var cap = file is null ? (int?)null : 15;

        await host.QueryAsync(
            new RunRequest(NameOf(Es), "select * from orders")
            {
                OutPath = file is null ? null : Path.Combine(_root, file),
                MaxRows = cap,
            },
            CancellationToken.None);

        Assert.NotEmpty(Executor.Released);
        var entry = Assert.Single(_log.Entries);
        Assert.True(entry.Success);
        Assert.Equal("select * from orders", entry.SqlText);
        Assert.Equal(cap ?? FakeSearchExecutor.PageSize, entry.RowCount);
        Assert.Null(entry.ErrorMessage);
        Assert.Equal(QueryOrigin.Cli, entry.Origin);
        Assert.DoesNotContain("cursor", entry.ToString());
    }

    /// <summary>The close goes out only once the statement's log entry is written — so its clock had stopped, and the
    /// logged duration is the statement's, never the close's (up to 5 s on a server that does not answer) — and once
    /// an export's file is in place, on the plain query, the workbook and the streamed CSV alike. Pinned by what the
    /// command had done when the release was asked for, not by timing.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("orders.csv")]
    [InlineData("orders.xlsx")]
    public async Task The_release_is_sent_after_the_statement_is_logged_and_the_file_is_in_place(string? file)
    {
        var host = await HostAsync(Es);
        var path = file is null ? null : Path.Combine(_root, file);
        var seen = new List<(int Logged, bool FileInPlace)>();
        Executor.WhenReleaseAsked = () => seen.Add((_log.Entries.Count, path is null || File.Exists(path)));

        await host.QueryAsync(
            new RunRequest(NameOf(Es), "select * from orders") { OutPath = path, MaxRows = path is null ? null : 15 },
            CancellationToken.None);

        Assert.Equal([(1, true)], seen);
        Assert.Single(Executor.Released);
    }

    /// <summary>The same when a page fails: the failure is logged first, then the cursor the failed request used is
    /// released, on the streamed CSV and on the workbook.</summary>
    [Theory]
    [InlineData("orders.csv")]
    [InlineData("orders.xlsx")]
    public async Task A_failed_export_logs_its_failure_before_the_release_goes_out(string file)
    {
        var host = await HostAsync(Es);
        Executor.FailContinuations = true;
        var logged = new List<int>();
        Executor.WhenReleaseAsked = () => logged.Add(_log.Entries.Count);

        await Assert.ThrowsAsync<CommandFailure>(() => host.QueryAsync(
            new RunRequest(NameOf(Es), "select * from orders") { OutPath = Path.Combine(_root, file) },
            CancellationToken.None));

        Assert.Equal([1], logged);
        Assert.False(Assert.Single(_log.Entries).Success);
        Assert.Equal([FakeSearchExecutor.CursorAt(10)], Executor.Released);
    }

    /// <summary>The executor's promise never to throw is its own. The command wraps the call, so a release that
    /// throws, returns a faulted task or returns a cancelled one changes nothing the caller sees.</summary>
    [Theory]
    [InlineData(nameof(FakeSearchExecutor.ReleaseMode.ThrowsSynchronously))]
    [InlineData(nameof(FakeSearchExecutor.ReleaseMode.ReturnsFaultedTask))]
    [InlineData(nameof(FakeSearchExecutor.ReleaseMode.ReturnsCancelledTask))]
    public async Task A_release_that_fails_does_not_change_the_answer_or_the_log(string mode)
    {
        var host = await HostAsync(Es);
        var request = new RunRequest(NameOf(Es), "select * from orders");

        var healthy = CliRunner.Serialize(await host.QueryAsync(request, CancellationToken.None));
        Executor.OnRelease = Enum.Parse<FakeSearchExecutor.ReleaseMode>(mode);
        var failing = CliRunner.Serialize(await host.QueryAsync(request, CancellationToken.None));

        Assert.Equal(healthy, failing);
        Assert.Equal(2, Executor.Released.Count);   // it was asked both times
        Assert.Equal(2, _log.Entries.Count);
        Assert.All(_log.Entries, entry =>
        {
            Assert.True(entry.Success);
            Assert.Null(entry.ErrorMessage);
        });
    }

    [Theory]
    [InlineData("orders.csv")]
    [InlineData("orders.xlsx")]
    public async Task An_export_whose_release_throws_still_writes_its_file_and_answers(string file)
    {
        var host = await HostAsync(Es);
        Executor.OnRelease = FakeSearchExecutor.ReleaseMode.ThrowsSynchronously;
        var path = Path.Combine(_root, file);

        var export = (ExportResponse)await host.QueryAsync(
            new RunRequest(NameOf(Es), "select * from orders") { OutPath = path, MaxRows = 15 },
            CancellationToken.None);

        Assert.Equal(15, export.Rows);
        Assert.True(export.Truncated);
        Assert.True(File.Exists(path));
        Assert.Equal([FakeSearchExecutor.CursorAt(15)], Executor.Released);
        Assert.True(Assert.Single(_log.Entries).Success);
    }

    /// <summary>Awaited, not fire-and-forget (a process that exits abandons a request still in flight), and started
    /// together so the wait is one bound rather than one per statement: both releases have been asked for while
    /// neither has finished, and the command has not.</summary>
    [Fact]
    public async Task Releases_are_started_together_and_the_command_waits_for_them()
    {
        var host = await HostAsync(Es);
        var gate = new TaskCompletionSource();
        Executor.ReleaseGate = gate.Task;

        var run = host.QueryAsync(
            new RunRequest(NameOf(Es), "select * from orders; select * from orders"), CancellationToken.None);

        var deadline = DateTime.UtcNow.AddSeconds(10);
        var asked = 0;
        while ((asked = Executor.Released.Count) < 2 && DateTime.UtcNow < deadline)
            await Task.Delay(10);

        Assert.Equal(2, asked);   // the second was asked for while the first was still pending
        Assert.False(run.IsCompleted);

        gate.SetResult();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
    }

    /// <summary>Ctrl+C: a command whose own token is cancelled releases nothing — it is on its way out, and a
    /// request begun now would only hold the exit.</summary>
    [Fact]
    public async Task A_cancelled_command_releases_nothing()
    {
        var host = await HostAsync(Es);
        using var cancel = new CancellationTokenSource();
        Executor.AfterExecute = cancel.Cancel;

        var response = (QueryResponse)await host.QueryAsync(
            new RunRequest(NameOf(Es), "select * from orders"), cancel.Token);

        Assert.True(Assert.Single(response.Results).Truncated);
        Assert.True(cancel.IsCancellationRequested);
        Assert.Empty(Executor.Released);
    }

    // ---- server notices (user decision 2026-11-21: the command carries them) --------------------------

    /// <summary>A partial ES|QL answer is not truncated — there is nothing more to read — so its notice is the only
    /// thing that tells a script the rows may be incomplete. It reaches the JSON as <c>notice</c>, trimmed, with the
    /// server's text exactly, and never as the result's message.</summary>
    [Theory]
    [InlineData(Es, "from orders", FakeSearchExecutor.PartialAnswerNotice)]
    [InlineData(Es, "from orders", FakeSearchExecutor.DefaultLimitNotice)]
    [InlineData(Os, "source=orders", FakeSearchExecutor.PartialAnswerNotice)]
    public async Task A_server_notice_is_carried_on_its_result_set(string engine, string sql, string notice)
    {
        var host = await HostAsync(engine);
        Executor.Notice = $"  {notice} ";

        var response = (QueryResponse)await host.QueryAsync(new RunRequest(NameOf(engine), sql), CancellationToken.None);

        var set = Assert.Single(response.Results);
        Assert.Equal(notice, set.Notice);
        Assert.Null(set.Message);
        Assert.False(set.Truncated);
        var json = System.Text.Json.Nodes.JsonNode.Parse(CliRunner.Serialize(response))!;
        Assert.Equal(notice, json["results"]![0]!["notice"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(Es, "from orders")]
    [InlineData(Os, "select * from orders")]
    public async Task A_result_the_server_said_nothing_about_has_no_notice_field(string engine, string sql)
    {
        var host = await HostAsync(engine);

        var response = (QueryResponse)await host.QueryAsync(new RunRequest(NameOf(engine), sql), CancellationToken.None);

        Assert.Null(Assert.Single(response.Results).Notice);
        Assert.DoesNotContain("notice", CliRunner.Serialize(response));
        Assert.DoesNotContain("notice", TextTable.Render(response));
        Assert.DoesNotContain("notice", TextTable.Render(response, tabs: true));
    }

    /// <summary><c>--table</c> says the notice on one line under the rows, before the summary line — where the
    /// result's message goes; <c>--tsv</c> puts it in the same place, and its data rows are untouched.</summary>
    [Fact]
    public async Task Table_and_tsv_say_the_notice_on_one_line_under_the_rows()
    {
        var host = await HostAsync(Es);
        Executor.Notice = FakeSearchExecutor.PartialAnswerNotice;

        var response = (QueryResponse)await host.QueryAsync(
            new RunRequest(NameOf(Es), "from orders"), CancellationToken.None);

        var table = Lines(TextTable.Render(response));
        Assert.Equal($"notice: {FakeSearchExecutor.PartialAnswerNotice}", table[^2]);
        Assert.Equal("(8 rows in 1 ms)", table[^1]);
        Assert.Equal(2 + FakeSearchExecutor.WholeRows + 2, table.Count);   // header, rule, rows, notice, summary

        var tsv = Lines(TextTable.Render(response, tabs: true));
        Assert.Equal("id\tcustomer.name", tsv[0]);
        Assert.Equal(
            Enumerable.Range(0, FakeSearchExecutor.WholeRows).Select(i => $"{i}\twhole-{i:D3}"),
            tsv.Skip(1).Take(FakeSearchExecutor.WholeRows));
        Assert.Equal($"notice: {FakeSearchExecutor.PartialAnswerNotice}", tsv[^2]);
        Assert.Equal("(8 rows in 1 ms)", tsv[^1]);
    }

    [Fact]
    public async Task Tsv_escapes_a_notice_so_it_stays_on_one_line()
    {
        var host = await HostAsync(Es);
        Executor.Notice = "first\nsecond\tthird";

        var response = (QueryResponse)await host.QueryAsync(
            new RunRequest(NameOf(Es), "from orders"), CancellationToken.None);

        Assert.Equal(@"notice: first\nsecond\tthird", Lines(TextTable.Render(response, tabs: true))[^2]);
    }

    /// <summary>Each statement of a run carries its own result's notice, and a result without one carries none.</summary>
    [Fact]
    public async Task A_two_statement_run_carries_each_results_own_notice()
    {
        var host = await HostAsync(Es);
        Executor.FirstPageNotice = FakeSearchExecutor.DefaultLimitNotice;
        Executor.Notice = FakeSearchExecutor.PartialAnswerNotice;

        var response = (QueryResponse)await host.QueryAsync(
            new RunRequest(NameOf(Es), "select * from orders; from orders | limit 5; select 1"), CancellationToken.None);

        Assert.Equal(
            [FakeSearchExecutor.DefaultLimitNotice, FakeSearchExecutor.PartialAnswerNotice, FakeSearchExecutor.DefaultLimitNotice],
            response.Results.Select(r => r.Notice));

        var json = System.Text.Json.Nodes.JsonNode.Parse(CliRunner.Serialize(response))!["results"]!.AsArray();
        Assert.Equal(FakeSearchExecutor.DefaultLimitNotice, json[0]!["notice"]!.GetValue<string>());
        Assert.Equal(FakeSearchExecutor.PartialAnswerNotice, json[1]!["notice"]!.GetValue<string>());

        var table = TextTable.Render(response);
        Assert.Contains($"notice: {FakeSearchExecutor.DefaultLimitNotice}", table);
        Assert.Contains($"notice: {FakeSearchExecutor.PartialAnswerNotice}", table);
    }

    [Fact]
    public async Task In_a_run_only_the_result_with_a_notice_carries_one()
    {
        var host = await HostAsync(Es);
        Executor.Notice = FakeSearchExecutor.PartialAnswerNotice;

        var response = (QueryResponse)await host.QueryAsync(
            new RunRequest(NameOf(Es), "select * from orders; from orders | limit 5"), CancellationToken.None);

        Assert.Equal([null, FakeSearchExecutor.PartialAnswerNotice], response.Results.Select(r => r.Notice));
        var json = System.Text.Json.Nodes.JsonNode.Parse(CliRunner.Serialize(response))!["results"]!.AsArray();
        Assert.False(json[0]!.AsObject().ContainsKey("notice"));
    }

    /// <summary>An export's response lists the distinct notices of every page it wrote — the first page's, then a
    /// later page's, repeats dropped — and the file itself is the rows alone (§1.6).</summary>
    [Theory]
    [InlineData(Es, "orders.csv")]
    [InlineData(Es, "orders.xlsx")]
    [InlineData(Os, "orders.csv")]
    [InlineData(Os, "orders.xlsx")]
    public async Task An_export_response_lists_the_notices_of_every_page_it_wrote(string engine, string file)
    {
        const string later = "a later page's warning";
        var host = await HostAsync(engine);
        Executor.FirstPageNotice = FakeSearchExecutor.DefaultLimitNotice;
        Executor.ContinuationNotice = later;   // on both continuation pages
        var path = Path.Combine(_root, file);

        var export = (ExportResponse)await host.QueryAsync(
            new RunRequest(NameOf(engine), "select * from orders") { OutPath = path }, CancellationToken.None);

        Assert.Equal([FakeSearchExecutor.DefaultLimitNotice, later], export.Notices);
        Assert.Equal(FakeSearchExecutor.Items, export.Rows);
        Assert.Equal(2, Executor.Continuations);

        var json = System.Text.Json.Nodes.JsonNode.Parse(CliRunner.Serialize(export))!;
        Assert.Equal(
            [FakeSearchExecutor.DefaultLimitNotice, later],
            json["notices"]!.AsArray().Select(n => n!.GetValue<string>()));

        var table = Lines(TextTable.Render(export));
        Assert.StartsWith("Wrote 25 rows in 1 result set to ", table[0]);
        Assert.Equal([$"notice: {FakeSearchExecutor.DefaultLimitNotice}", $"notice: {later}"], table.Skip(1));

        if (file.EndsWith(".csv", StringComparison.Ordinal))
        {
            var lines = File.ReadAllLines(path);
            Assert.Equal(FakeSearchExecutor.Items + 1, lines.Length);
            Assert.Equal("id,customer.name", lines[0]);
            Assert.DoesNotContain(lines, l => l.Contains("limit", StringComparison.Ordinal) || l.Contains("warning"));
        }
    }

    /// <summary>A piped answer arrives whole on the first page: its notice is the export's, on the streamed CSV
    /// path and the workbook path alike.</summary>
    [Theory]
    [InlineData(Es, "from orders | limit 50", "whole.csv")]
    [InlineData(Es, "from orders | limit 50", "whole.xlsx")]
    [InlineData(Os, "source=orders | head 50", "whole.csv")]
    public async Task An_export_of_a_partial_piped_answer_says_so_in_its_response(string engine, string sql, string file)
    {
        var host = await HostAsync(engine);
        Executor.Notice = FakeSearchExecutor.PartialAnswerNotice;
        var path = Path.Combine(_root, file);

        var export = (ExportResponse)await host.QueryAsync(
            new RunRequest(NameOf(engine), sql) { OutPath = path }, CancellationToken.None);

        Assert.Equal([FakeSearchExecutor.PartialAnswerNotice], export.Notices);
        Assert.False(export.Truncated);
        Assert.Equal(FakeSearchExecutor.WholeRows, export.Rows);
    }

    /// <summary>A two-statement workbook lists both results' notices, in result order.</summary>
    [Fact]
    public async Task A_workbook_of_two_results_lists_each_results_notice_in_order()
    {
        var host = await HostAsync(Es);
        Executor.Notice = FakeSearchExecutor.PartialAnswerNotice;
        Executor.FirstPageNotice = FakeSearchExecutor.DefaultLimitNotice;
        var path = Path.Combine(_root, "two.xlsx");

        var export = (ExportResponse)await host.QueryAsync(
            new RunRequest(NameOf(Es), "from orders | limit 5; select * from orders") { OutPath = path },
            CancellationToken.None);

        Assert.Equal(2, export.Results);
        Assert.Equal([FakeSearchExecutor.PartialAnswerNotice, FakeSearchExecutor.DefaultLimitNotice], export.Notices);
    }

    [Theory]
    [InlineData(Es, "orders.csv")]
    [InlineData(Os, "orders.xlsx")]
    public async Task An_export_with_no_notice_has_no_notices_field(string engine, string file)
    {
        var host = await HostAsync(engine);

        var export = (ExportResponse)await host.QueryAsync(
            new RunRequest(NameOf(engine), "select * from orders") { OutPath = Path.Combine(_root, file) },
            CancellationToken.None);

        Assert.Null(export.Notices);
        Assert.DoesNotContain("notice", CliRunner.Serialize(export));
        Assert.Single(Lines(TextTable.Render(export)));
    }

    // ---- the forced settings ------------------------------------------------------------------------

    /// <summary><see cref="ExternalAccessPolicy.ForExternalHost"/>'s three settings reach the session these
    /// engines open, whatever the saved record says: read-only on, manual commit off, and a timeout — the preset
    /// when none was set.</summary>
    [Theory]
    [InlineData(Es)]
    [InlineData(Os)]
    public async Task The_session_is_opened_read_only_without_manual_commit_and_with_the_preset_timeout(string engine)
    {
        var host = await HostAsync(engine, c => c with { ReadOnly = false, ManualCommit = true, StatementTimeoutSeconds = SessionPolicy.NoTimeout });

        await host.QueryAsync(new RunRequest(NameOf(engine), "select * from orders"), CancellationToken.None);

        var opened = Assert.Single(Provider.Opened);
        Assert.True(opened.ReadOnly);
        Assert.False(opened.ManualCommit);
        Assert.Equal(SessionPolicy.PresetTimeoutSeconds, opened.StatementTimeoutSeconds);
    }

    [Theory]
    [InlineData(Es)]
    [InlineData(Os)]
    public async Task A_timeout_the_owner_set_is_kept(string engine)
    {
        var host = await HostAsync(engine, c => c with { StatementTimeoutSeconds = 120 });

        await host.QueryAsync(new RunRequest(NameOf(engine), "select * from orders"), CancellationToken.None);

        var opened = Assert.Single(Provider.Opened);
        Assert.True(opened.ReadOnly);
        Assert.Equal(120, opened.StatementTimeoutSeconds);
    }

    // ---- fixtures -----------------------------------------------------------------------------------

    private static string NameOf(string engine) => $"agent-{engine}";

    /// <summary>The rendered lines, without the empty one after the final line break.</summary>
    private static List<string> Lines(string output)
        => (output.EndsWith('\n') ? output[..^1] : output).Split('\n').Select(l => l.TrimEnd('\r')).ToList();

    /// <summary>Run <paramref name="sql"/>, expect a refusal, and assert it was logged as one and nothing was
    /// sent. Returns the refusal's sentence.</summary>
    private async Task<string> RefusedAsync(string engine, string sql)
    {
        var host = await HostAsync(engine);

        var failure = await Assert.ThrowsAsync<CommandFailure>(
            () => host.QueryAsync(new RunRequest(NameOf(engine), sql), CancellationToken.None));

        var entry = Assert.Single(_log.Entries);
        Assert.False(entry.Success);
        Assert.Equal(sql, entry.SqlText);
        Assert.Equal(failure.Message, entry.ErrorMessage);
        Assert.Equal(QueryOrigin.Cli, entry.Origin);
        Assert.Equal(0, Executor.Calls);
        Assert.Empty(Provider.Opened);   // refused before a connection was even opened

        return failure.Message;
    }

    private async Task<BearingHost> HostAsync(string engine, Func<ConnectionInfo, ConnectionInfo>? edit = null)
    {
        var directory = Path.Combine(_root, "project");
        var store = new JsonProjectStore();
        var project = await store.CreateAsync(directory, "Agent", CancellationToken.None);

        var connection = new ConnectionInfo
        {
            Id = Guid.NewGuid(),
            Name = NameOf(engine),
            ProviderId = engine,
            Host = "search.internal.example",
            Port = SearchConnectionFactory.DefaultPort,
            Database = "search.internal.example",
            User = "reader",
            ExternalAccess = ExternalAccess.ReadOnly,
        };
        project.Manifest.Connections.Add(edit is null ? connection : edit(connection));
        await store.SaveAsync(project, CancellationToken.None);

        _provider = new FakeSearchProvider(engine);
        _sessions = new ConnectionSessionManager(
            _provider, () => null, idleTimeout: null, clock: null, runSweepTimer: false);

        return new BearingHost(store, directory, _provider, _sessions, _log);
    }
}

/// <summary>
/// A provider registered under a search engine's id — so the host takes that engine's traits and dialect —
/// over a catalog shaped the way <c>SearchMetadataReader</c> builds one: every relation in schema <c>""</c>,
/// indices as tables and an alias as a view, fields flattened to dotted paths, no keys. Records the
/// <see cref="ConnectionInfo"/> each factory is built from, so a test can see the settings the session got.
/// </summary>
internal sealed class FakeSearchProvider(string id) : IDbProvider, IProviderRegistry
{
    /// <summary>An index whose name holds a dash and dots — ordinary for a dated index.</summary>
    public const string DottedIndex = "logs-2026.11.21";

    private const long LogsId = 1;
    private const long OrdersId = 2;
    private const long RecentId = 3;

    public FakeSearchExecutor Executor { get; } = new(ProviderTraits.For(id).Dialect);

    /// <summary>The connection each factory was built from, in order.</summary>
    public List<ConnectionInfo> Opened { get; } = [];

    public string Id => id;
    public string DisplayName => id == SearchProvider.OpenSearchId ? "OpenSearch" : "Elasticsearch";
    public IReadOnlyList<ConnectionField> ConnectionFields => [];
    public bool EnforcesReadOnlyOnServer => false;
    public bool SupportsSessionTimeZone => false;
    public bool SupportsIntegratedAuth => false;
    public bool SupportsEntraToken => false;
    public bool SupportsPasswordCredentials => true;
    public bool SupportsAwsProfile => id == SearchProvider.OpenSearchId;
    public bool SupportsManualCommit => false;
    public bool SupportsTlsModes => true;
    public bool SupportsServerActivity => false;

    public IDbProvider Get(string providerId) => this;
    public IReadOnlyCollection<IDbProvider> All => [this];

    public DbErrorKind Classify(QueryError error) => DbErrorKind.Unknown;
    public DbErrorKind ClassifyException(Exception exception) => DbErrorKind.Unknown;

    public IDbConnectionFactory CreateConnectionFactory(ConnectionInfo info, string? password)
    {
        Opened.Add(info);

        return new Factory();
    }

    public IMetadataReader CreateMetadataReader(IDbConnectionFactory factory) => new Metadata();
    public IQueryExecutor CreateQueryExecutor(IDbConnectionFactory factory) => Executor;

    public ITransactionScope CreateTransactionScope(IDbConnectionFactory factory)
        => throw new NotSupportedException("No transactions on this engine.");

    public IServerActivity CreateServerActivity(IDbConnectionFactory factory) => new NoActivity();

    private static readonly SchemaSnapshot Snapshot = new(
        "search.internal.example",
        [""],
        [
            new TableInfo(LogsId, "", DottedIndex, RelationKind.Table),
            new TableInfo(OrdersId, "", "orders", RelationKind.Table),
            new TableInfo(RecentId, "", "recent-orders", RelationKind.View),
        ],
        [
            new ColumnInfo(LogsId, 1, "@timestamp", "date", NotNull: false, IsPrimaryKey: false),
            new ColumnInfo(LogsId, 2, "message", "text", NotNull: false, IsPrimaryKey: false),
            new ColumnInfo(OrdersId, 1, "id", "long", NotNull: false, IsPrimaryKey: false),
            new ColumnInfo(OrdersId, 2, "customer.name", "keyword", NotNull: false, IsPrimaryKey: false),
            new ColumnInfo(OrdersId, 3, "total", "double", NotNull: false, IsPrimaryKey: false),
            new ColumnInfo(RecentId, 1, "id", "long", NotNull: false, IsPrimaryKey: false),
            new ColumnInfo(RecentId, 2, "customer.name", "keyword", NotNull: false, IsPrimaryKey: false),
            new ColumnInfo(RecentId, 3, "total", "double", NotNull: false, IsPrimaryKey: false),
        ],
        [],
        searchPath: [""]);

    private sealed class Factory : IDbConnectionFactory
    {
        public Task<bool> TestConnectionAsync(CancellationToken ct) => Task.FromResult(true);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Metadata : IMetadataReader
    {
        public Task<IReadOnlyList<string>> GetDatabasesAsync(CancellationToken ct)
            => Task.FromResult<IReadOnlyList<string>>(["search.internal.example"]);

        public Task<ISchemaSnapshot> LoadSnapshotAsync(string database, CancellationToken ct)
            => Task.FromResult<ISchemaSnapshot>(Snapshot);

        public Task<TableDetails> GetTableDetailsAsync(long tableId, CancellationToken ct)
            => Task.FromResult(TableDetails.Empty);

        public Task<IReadOnlyList<RoutineInfo>> GetRoutinesAsync(CancellationToken ct)
            => Task.FromResult<IReadOnlyList<RoutineInfo>>([]);

        public Task<string> GetViewDefinitionAsync(long tableId, CancellationToken ct) => Task.FromResult("");

        public Task<IReadOnlyList<RelationSize>> GetRelationSizesAsync(CancellationToken ct)
            => Task.FromResult<IReadOnlyList<RelationSize>>([]);

        public Task<IReadOnlyList<DatabaseSize>> GetDatabaseSizesAsync(CancellationToken ct)
            => Task.FromResult<IReadOnlyList<DatabaseSize>>([]);

        public Task<string> GetRoutineDefinitionAsync(long routineId, CancellationToken ct) => Task.FromResult("");

        public Task<DatabaseObjectKinds> GetDatabaseObjectsAsync(CancellationToken ct)
            => Task.FromResult(DatabaseObjectKinds.Empty);

        public Task<IReadOnlyList<RoleInfo>> GetRolesAsync(CancellationToken ct)
            => Task.FromResult<IReadOnlyList<RoleInfo>>([]);

        public Task<RoleGrants> GetRoleGrantsAsync(string roleName, CancellationToken ct)
            => Task.FromResult(RoleGrants.NotVisible);

        public Task<IReadOnlyList<SchemaObjectInfo>> GetTablespacesAsync(CancellationToken ct)
            => Task.FromResult<IReadOnlyList<SchemaObjectInfo>>([]);
    }

    private sealed class NoActivity : IServerActivity
    {
        public Task<ServerActivity> GetActivityAsync(ActivityFilter filter, CancellationToken ct)
            => throw new NotSupportedException();

        public Task<bool> CancelBackendAsync(int pid, CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> TerminateBackendAsync(int pid, CancellationToken ct) => throw new NotSupportedException();
    }
}

/// <summary>
/// The real search executor's contract, without a server: the script is split by the engine's own dialect and
/// each statement answers in its own language's shape. A SQL statement pages a fixed table of
/// <see cref="Items"/> rows, <see cref="PageSize"/> at most per call and never more than the cap asked, with a
/// cursor while rows remain; a piped statement (ES|QL, PPL) comes back whole — <see cref="WholeRows"/> rows,
/// no cursor, not truncated, whatever the cap — and an empty statement (a doubled <c>;</c>) answers nothing.
/// Every call is counted, so a refusal can assert that nothing was sent.
/// </summary>
internal sealed class FakeSearchExecutor(ISqlDialect dialect) : IQueryExecutor
{
    public const int Items = 25;
    public const int PageSize = 10;
    public const int WholeRows = 8;

    /// <summary>The warning Elasticsearch sends with an ES|QL statement that has no <c>LIMIT</c>.</summary>
    public const string DefaultLimitNotice = "No limit defined, adding default limit of [1000]";

    /// <summary>The executor's lead sentence for an ES|QL answer marked <c>is_partial</c>
    /// (<c>SearchProtocol.PartialAnswerSentence</c>, internal to <c>Bearing.Data</c>, so spelled out here).</summary>
    public const string PartialAnswerNotice =
        "Elasticsearch marked this answer as partial (is_partial), so rows may be missing.";

    private static readonly IReadOnlyList<ColumnDescriptor> Columns =
    [
        new("id", "long", typeof(long)),
        new("customer.name", "keyword", typeof(string)),
    ];

    public int Executes { get; private set; }
    public int Continuations { get; private set; }
    public int Streams { get; private set; }
    public int Others { get; private set; }
    public int Calls => Executes + Continuations + Streams + Others;

    /// <summary>The script each first-page call was sent, in order.</summary>
    public List<string> Sent { get; } = [];

    /// <summary>The row cap each first-page call was given, in order (null = none).</summary>
    public List<int?> ExecuteAsks { get; } = [];

    /// <summary>The row count each continuation call asked for, in order.</summary>
    public List<int> ContinuationAsks { get; } = [];

    /// <summary>Set to have every piped answer carry this server warning as its <see cref="QueryResult.Notice"/>.</summary>
    public string? Notice { get; set; }

    /// <summary>Set to have a SQL statement's first page carry this as its <see cref="QueryResult.Notice"/>.</summary>
    public string? FirstPageNotice { get; set; }

    /// <summary>Set to have every continuation page carry this as its <see cref="QueryResult.Notice"/>.</summary>
    public string? ContinuationNotice { get; set; }

    /// <summary>Every continuation the command released, in the order the calls arrived. Not part of
    /// <see cref="Calls"/>: a release is not a statement, and a refusal asserts that no statement was sent.</summary>
    public List<string> Released { get; } = [];

    /// <summary>How <see cref="ReleaseContinuationAsync"/> answers; the real executor never fails, so this is how a
    /// test shows the command does not depend on that.</summary>
    public ReleaseMode OnRelease { get; set; }

    /// <summary>When set, a release does not finish until this task does — to show the command waits for it, and
    /// that it starts every release before waiting for any.</summary>
    public Task? ReleaseGate { get; set; }

    /// <summary>Runs when a release is asked for, before it answers — where a test reads what the command had already
    /// done (the log entry written, the file in place) at the moment the close went out.</summary>
    public Action? WhenReleaseAsked { get; set; }

    /// <summary>Set to have the first page ignore the row cap it was asked for (as a filtered DynamoDB read can),
    /// so the command has rows to trim and a cursor to drop with them.</summary>
    public bool IgnoreRowCap { get; set; }

    /// <summary>Set to have every continuation call answer with a server error instead of a page.</summary>
    public bool FailContinuations { get; set; }

    /// <summary>Runs after a first-page call has built its answer, before it returns — where a test cancels the
    /// command's own token.</summary>
    public Action? AfterExecute { get; set; }

    public enum ReleaseMode
    {
        Succeeds,
        ThrowsSynchronously,
        ReturnsFaultedTask,
        ReturnsCancelledTask,
    }

    public Task<IReadOnlyList<QueryResult>> ExecuteAsync(string sql, QueryOptions options, CancellationToken ct)
    {
        Executes++;
        Sent.Add(sql);
        ExecuteAsks.Add(options.MaxRows);

        var results = new List<QueryResult>();
        var index = 0;
        foreach (var span in dialect.SplitStatements(sql))
        {
            var text = span.Text.Trim().TrimEnd(';').Trim();
            if (text.Length > 0)
            {
                results.Add(IsPiped(text)
                    ? Whole(index)
                    : Page(0, IgnoreRowCap ? PageSize : options.MaxRows ?? PageSize, index) with { Notice = FirstPageNotice });
            }

            index++;
        }

        AfterExecute?.Invoke();

        return Task.FromResult<IReadOnlyList<QueryResult>>(results);
    }

    public Task<QueryResult> ExecuteContinuationAsync(string continuation, int maxRows, CancellationToken ct)
    {
        Continuations++;
        ContinuationAsks.Add(maxRows);

        if (FailContinuations)
        {
            return Task.FromResult(new QueryResult(
                [], [], 0, TimeSpan.Zero, null, new QueryError("the cursor could not be read", null, null), Truncated: false));
        }

        var offset = int.Parse(continuation["cursor:".Length..].Split(':')[0]);

        return Task.FromResult(Page(offset, maxRows, statementIndex: 0) with { Notice = ContinuationNotice });
    }

    /// <summary>Not <c>async</c>, so <see cref="ReleaseMode.ThrowsSynchronously"/> throws from the call itself, as an
    /// implementation that fails before it returns a task would.</summary>
    public Task ReleaseContinuationAsync(string continuation, CancellationToken ct)
    {
        Released.Add(continuation);
        WhenReleaseAsked?.Invoke();

        return OnRelease switch
        {
            ReleaseMode.ThrowsSynchronously => throw new InvalidOperationException("the close failed"),
            ReleaseMode.ReturnsFaultedTask => Task.FromException(new InvalidOperationException("the close failed")),
            ReleaseMode.ReturnsCancelledTask => Task.FromCanceled(new CancellationToken(canceled: true)),
            _ => ReleaseGate ?? Task.CompletedTask,
        };
    }

    public IAsyncEnumerable<RowBatch> StreamRowsAsync(string sql, QueryOptions options, CancellationToken ct)
    {
        Streams++;

        return Empty(ct);
    }

    public Task<QueryResult> ExecutePageAsync(string pageSql, IReadOnlyList<QueryParameter> parameters, CancellationToken ct)
    {
        Others++;

        throw new NotSupportedException();
    }

    public Task<long?> CountAsync(string countSql, IReadOnlyList<QueryParameter> parameters, CancellationToken ct)
    {
        Others++;

        return Task.FromResult<long?>(null);
    }

    public Task<IReadOnlyList<QueryResult>> ExecuteWriteAsync(IReadOnlyList<SqlWriteCommand> commands, CancellationToken ct)
    {
        Others++;

        throw new NotSupportedException();
    }

    /// <summary>Piped by the engine's own reading of the statement — a top-level <c>|</c> or a piped lead word
    /// (<c>FROM</c>, <c>ROW</c>, <c>source=</c>, <c>search</c>).</summary>
    private bool IsPiped(string text)
    {
        var engine = dialect.Id == SearchProvider.OpenSearchId ? SearchEngine.OpenSearch : SearchEngine.Elasticsearch;

        return SearchScan.Statements(engine, text).FirstOrDefault()?.Language == SearchLanguage.Piped;
    }

    private QueryResult Whole(int statementIndex)
    {
        var rows = Enumerable.Range(0, WholeRows)
            .Select(i => new object?[] { (long)i, $"whole-{i:D3}" })
            .ToList();

        return new QueryResult(Columns, rows, rows.Count, TimeSpan.FromMilliseconds(1), null, null, Truncated: false)
        {
            StatementIndex = statementIndex,
            Notice = Notice,
        };
    }

    private static QueryResult Page(int offset, int maxRows, int statementIndex)
    {
        var take = Math.Min(Math.Min(Math.Max(1, maxRows), PageSize), Items - offset);
        var rows = Enumerable.Range(offset, take)
            .Select(i => new object?[] { (long)i, $"customer-{i:D3}" })
            .ToList();
        var end = offset + take;

        return new QueryResult(Columns, rows, rows.Count, TimeSpan.FromMilliseconds(1), null, null, Truncated: end < Items)
        {
            StatementIndex = statementIndex,
            Continuation = end < Items ? CursorAt(end, statementIndex) : null,
        };
    }

    /// <summary>The cursor after <paramref name="end"/> rows: <c>cursor:N</c> for the first statement, and
    /// <c>cursor:N:sK</c> for statement K, so two statements' cursors can be told apart.</summary>
    public static string CursorAt(int end, int statementIndex = 0)
        => statementIndex == 0 ? $"cursor:{end}" : $"cursor:{end}:s{statementIndex}";

    private static async IAsyncEnumerable<RowBatch> Empty([EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask;

        yield break;
    }
}
