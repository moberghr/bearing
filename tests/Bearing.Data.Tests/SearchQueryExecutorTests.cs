using System.Net.Http;
using System.Text;
using System.Text.Json;
using Bearing.Core.Data;
using Bearing.Data.Search;
using Xunit;

namespace Bearing.Data.Tests;

/// <summary>
/// The Elasticsearch / OpenSearch executor against a hand-rolled fake API that records every request (§4.1), SC10:
/// a batch runs statement by statement to the endpoint each language selects; a cursor becomes a continuation and
/// continuing sends the cursor alone (the fake counts statement re-sends — there must be none); a rejected cursor is
/// said, never re-run; ES|QL, PPL and cursor-less SQL answers come back whole; a server warning reaches
/// <see cref="QueryResult.Notice"/>, never <see cref="QueryResult.Message"/>; the statement timeout is ours and
/// the caller's cancel is not; a released continuation and a stream that ends with a cursor in hand send one close
/// of that cursor, and nothing they meet is thrown. The live proof is <c>SearchLiveTests</c>.
/// </summary>
public class SearchQueryExecutorTests
{
    private const string EsSql = "/_sql?format=json";
    private const string EsQl = "/_query?format=json";
    private const string OsSql = "/_plugins/_sql?format=jdbc";
    private const string Ppl = "/_plugins/_ppl?format=jdbc";

    // ---- the batch -------------------------------------------------------------------------------------

    [Fact]
    public async Task A_mixed_elasticsearch_script_sends_each_statement_alone_to_its_languages_endpoint()
    {
        var api = new FakeSearchApi(r => r.Path == EsQl ? Piped(SearchEngine.Elasticsearch, 1) : SqlFirst(SearchEngine.Elasticsearch, 1));
        var script = "SELECT a FROM logs;\n-- the piped one\nFROM logs | LIMIT 5;\nselect b from \"t;x\";";

        var results = await Executor(api, SearchEngine.Elasticsearch)
            .ExecuteAsync(script, new QueryOptions { MaxRows = 50 }, CancellationToken.None);

        Assert.Equal([EsSql, EsQl, EsSql], api.Requests.Select(r => r.Path));
        Assert.All(api.Requests, r => Assert.Equal(HttpMethod.Post, r.Method));
        Assert.Equal(["SELECT a FROM logs", "FROM logs | LIMIT 5", "select b from \"t;x\""], api.Requests.Select(r => r.Query));
        Assert.Equal([0, 1, 2], results.Select(r => r.StatementIndex));
        Assert.All(results, r => Assert.True(r.Success));
        // The SQL endpoint is asked for the caller's page; the piped one carries the query alone.
        Assert.Equal(50, api.Requests[0].Field("fetch_size")!.Value.GetInt32());
        Assert.Null(api.Requests[1].Field("fetch_size"));
    }

    [Fact]
    public async Task A_mixed_opensearch_script_sends_ppl_and_sql_to_their_own_endpoints()
    {
        var api = new FakeSearchApi(r => r.Path == Ppl ? Piped(SearchEngine.OpenSearch, 1) : SqlFirst(SearchEngine.OpenSearch, 1));

        var results = await Executor(api, SearchEngine.OpenSearch)
            .ExecuteAsync("source=logs | head 5;\nSELECT * FROM logs;\n| makeresults count=1", new QueryOptions(), CancellationToken.None);

        Assert.Equal([Ppl, OsSql, Ppl], api.Requests.Select(r => r.Path));
        Assert.Equal(["source=logs | head 5", "SELECT * FROM logs", "| makeresults count=1"], api.Requests.Select(r => r.Query));
        Assert.Equal([0, 1, 2], results.Select(r => r.StatementIndex));
    }

    [Fact]
    public async Task A_failure_in_the_second_statement_is_its_result_and_the_third_is_never_sent()
    {
        var api = new FakeSearchApi(r => r.Query == "SELECT nope FROM logs"
            ? Error(400, """{"error":{"type":"verification_exception","reason":"line 1:8: Unknown column [nope]"},"status":400}""")
            : SqlFirst(SearchEngine.Elasticsearch, 2));

        var results = await Executor(api, SearchEngine.Elasticsearch).ExecuteAsync(
            "SELECT a FROM logs; SELECT nope FROM logs; SELECT c FROM logs", new QueryOptions(), CancellationToken.None);

        Assert.Equal(2, results.Count);
        Assert.True(results[0].Success);
        Assert.Equal(2, results[0].Rows.Count);
        Assert.False(results[1].Success);
        Assert.Equal(1, results[1].StatementIndex);
        Assert.Empty(results[1].Columns);
        Assert.Equal(2, api.Requests.Count);
        Assert.DoesNotContain(api.Requests, r => r.Body.Contains("SELECT c", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_bare_semicolon_sends_nothing_but_keeps_its_statement_number()
    {
        var api = new FakeSearchApi(_ => SqlFirst(SearchEngine.Elasticsearch, 1));

        var results = await Executor(api, SearchEngine.Elasticsearch)
            .ExecuteAsync("SELECT 1;;SELECT 2", new QueryOptions(), CancellationToken.None);

        Assert.Equal([0, 2], results.Select(r => r.StatementIndex));
        Assert.Equal(["SELECT 1", "SELECT 2"], api.Requests.Select(r => r.Query));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  -- only a comment\n")]
    [InlineData(";")]
    public async Task A_script_with_no_statement_is_nothing_to_run_and_sends_nothing(string script)
    {
        var api = new FakeSearchApi(_ => SqlFirst(SearchEngine.Elasticsearch, 1));

        var result = Assert.Single(await Executor(api, SearchEngine.Elasticsearch)
            .ExecuteAsync(script, new QueryOptions(), CancellationToken.None));

        Assert.Equal(SearchQueryExecutor.NothingToRun, result.Error!.Message);
        Assert.Empty(api.Requests);
    }

    // ---- cursor and continuation -----------------------------------------------------------------------

    [Theory]
    [InlineData(nameof(SearchEngine.Elasticsearch))]
    [InlineData(nameof(SearchEngine.OpenSearch))]
    public async Task A_sql_cursor_continues_by_sending_the_cursor_alone_and_never_the_statement(string engineName)
    {
        var engine = Enum.Parse<SearchEngine>(engineName);
        const string statement = "SELECT n, name FROM logs WHERE n > 0";
        var path = engine == SearchEngine.Elasticsearch ? EsSql : OsSql;
        var api = new FakeSearchApi(r => r.Query is not null
            ? SqlFirst(engine, 2, cursor: "c1")
            : r.Cursor == "c1" ? SqlLater(engine, [[3, "\"c\""], [4, "\"d\""]], cursor: "c2") : SqlLater(engine, [[5, "\"e\""]], cursor: null));
        var executor = Executor(api, engine);

        var first = Assert.Single(await executor.ExecuteAsync(statement, new QueryOptions { MaxRows = 2 }, CancellationToken.None));

        Assert.True(first.Truncated);
        Assert.NotNull(first.Continuation);
        Assert.DoesNotContain("c1", first.Continuation!, StringComparison.Ordinal); // opaque, not the bare cursor
        Assert.Equal(2, api.Requests[0].Field("fetch_size")!.Value.GetInt32());

        var second = await executor.ExecuteContinuationAsync(first.Continuation, 2, CancellationToken.None);
        var third = await executor.ExecuteContinuationAsync(second.Continuation!, 2, CancellationToken.None);

        // Continuing sent the cursor alone, to the endpoint that issued it: 0 statement re-sends.
        Assert.Equal([path, path, path], api.Requests.Select(r => r.Path));
        // The body is JSON, so the statement is compared as the parsed query (its ">" travels escaped).
        Assert.Equal(1, api.Requests.Count(r => r.Query == statement));
        Assert.Equal(0, api.Requests.Skip(1).Count(r => r.Query is not null || r.Body.Contains("logs", StringComparison.Ordinal)));
        Assert.Equal(["""{"cursor":"c1"}""", """{"cursor":"c2"}"""], api.Requests.Skip(1).Select(r => r.Body));

        // The rows convert against the first page's layout.
        Assert.Equal(["n", "name"], second.Columns.Select(c => c.Name));
        Assert.Equal(typeof(long), second.Columns[0].ClrType);
        Assert.Equal([3L, 4L], second.Rows.Select(r => r[0]));
        Assert.Equal(["c", "d"], second.Rows.Select(r => r[1]));
        Assert.True(second.Truncated);
        Assert.Equal(0, second.StatementIndex);

        // The last page clears the continuation.
        Assert.Equal([5L], third.Rows.Select(r => r[0]));
        Assert.Null(third.Continuation);
        Assert.False(third.Truncated);
        Assert.Null(third.Message);
    }

    [Fact]
    public async Task A_rejected_cursor_says_it_was_not_rerun_with_the_servers_reason_and_sends_one_request()
    {
        const string statement = "SELECT n FROM logs";
        var api = new FakeSearchApi(r => r.Query is not null
            ? SqlFirst(SearchEngine.Elasticsearch, 1, cursor: "c1secret")
            : Error(404, """{"error":{"type":"search_context_missing_exception","reason":"No search context found for id [c1secret]"},"status":404}"""));
        var executor = Executor(api, SearchEngine.Elasticsearch);
        var first = Assert.Single(await executor.ExecuteAsync(statement, new QueryOptions { MaxRows = 1 }, CancellationToken.None));
        api.Requests.Clear();

        var result = await executor.ExecuteContinuationAsync(first.Continuation!, 1, CancellationToken.None);

        Assert.False(result.Success);
        Assert.StartsWith("Elasticsearch no longer accepts this result's cursor (HTTP 404)", result.Error!.Message);
        Assert.Contains("5 minutes", result.Error.Message);
        Assert.Contains("The statement was not run again", result.Error.Message);
        Assert.Contains("Elasticsearch said: No search context found for id [[cursor]]", result.Error.Message);
        Assert.DoesNotContain("c1secret", result.Error.Message); // the cursor is never shown (§1.3)
        Assert.Equal("search_context_missing_exception", result.Error.SqlState);
        Assert.Equal(0, result.StatementIndex);
        var sent = Assert.Single(api.Requests);
        Assert.Null(sent.Query);
        Assert.Equal("c1secret", sent.Cursor);
    }

    /// <summary>Decision D4, the shape Elasticsearch 9.5.6 was measured to send for a closed cursor: a generic
    /// reason, the real cause only in <c>root_cause[0]</c>. The sentence carries both, the cursor cut out.</summary>
    [Fact]
    public async Task A_closed_elasticsearch_cursor_shows_the_root_cause_after_the_generic_reason()
    {
        var api = new FakeSearchApi(r => r.Query is not null
            ? SqlFirst(SearchEngine.Elasticsearch, 1, cursor: "c1secret")
            : Error(404, """
                {"error":{"root_cause":[{"type":"search_context_missing_exception","reason":"No search context found for id [42]"}],
                 "type":"search_phase_execution_exception","reason":"all shards failed","phase":"query"},"status":404}
                """));
        var executor = Executor(api, SearchEngine.Elasticsearch);
        var first = Assert.Single(await executor.ExecuteAsync("SELECT n FROM logs", new QueryOptions { MaxRows = 1 }, CancellationToken.None));

        var result = await executor.ExecuteContinuationAsync(first.Continuation!, 1, CancellationToken.None);

        Assert.EndsWith("Elasticsearch said: all shards failed (No search context found for id [42])", result.Error!.Message);
        Assert.Equal("search_phase_execution_exception", result.Error.SqlState);
    }

    [Fact]
    public void A_cursor_cut_inside_a_bounded_root_cause_is_cut_out_too()
    {
        var cursor = "c1" + new string('Q', 400);
        var cutOff = cursor[..250] + "…";

        Assert.Equal("bad cursor [[cursor]]", SearchQueryExecutor.WithoutCursor($"bad cursor [{cursor}]", cursor));
        Assert.Equal("generic (bad [[cursor]…)", SearchQueryExecutor.WithoutCursor($"generic (bad [{cutOff})", cursor));
        Assert.Equal("no cursor here…", SearchQueryExecutor.WithoutCursor("no cursor here…", cursor));
    }

    [Fact]
    public async Task An_opensearch_rejected_cursor_names_the_clusters_keep_alive()
    {
        var api = new FakeSearchApi(r => r.Query is not null
            ? SqlFirst(SearchEngine.OpenSearch, 1, cursor: "c1")
            : Error(500, """{"error":{"type":"IllegalArgumentException","reason":"Invalid cursor"},"status":500}"""));
        var executor = Executor(api, SearchEngine.OpenSearch);
        var first = Assert.Single(await executor.ExecuteAsync("SELECT n FROM logs", new QueryOptions(), CancellationToken.None));

        var result = await executor.ExecuteContinuationAsync(first.Continuation!, 1, CancellationToken.None);

        Assert.Contains("plugins.sql.cursor.keep_alive", result.Error!.Message);
        Assert.EndsWith("OpenSearch said: Invalid cursor", result.Error.Message);
        Assert.Equal(2, api.Requests.Count);
    }

    [Theory]
    [InlineData("not-a-token")]
    [InlineData("")]
    [InlineData("search1.!!!")]
    public async Task A_foreign_or_damaged_token_is_an_error_and_sends_nothing(string token)
    {
        var api = new FakeSearchApi(_ => SqlFirst(SearchEngine.Elasticsearch, 1));

        var result = await Executor(api, SearchEngine.Elasticsearch).ExecuteContinuationAsync(token, 10, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(new SearchContinuationException().Message, result.Error!.Message);
        Assert.Empty(api.Requests);
    }

    [Fact]
    public async Task A_token_another_engines_connection_issued_is_refused_and_sends_nothing()
    {
        var openSearch = new FakeSearchApi(_ => SqlFirst(SearchEngine.OpenSearch, 1, cursor: "c1"));
        var first = Assert.Single(await Executor(openSearch, SearchEngine.OpenSearch)
            .ExecuteAsync("SELECT n FROM logs", new QueryOptions(), CancellationToken.None));
        var elastic = new FakeSearchApi(_ => SqlLater(SearchEngine.Elasticsearch, [[2, "\"b\""]], null));

        var result = await Executor(elastic, SearchEngine.Elasticsearch)
            .ExecuteContinuationAsync(first.Continuation!, 1, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Empty(elastic.Requests);
    }

    // ---- releasing a continuation (close-search-cursors D2, SC2) ---------------------------------------

    [Theory]
    [InlineData(nameof(SearchEngine.Elasticsearch), "/_sql/close")]
    [InlineData(nameof(SearchEngine.OpenSearch), "/_plugins/_sql/close")]
    public async Task A_release_sends_one_close_with_the_cursor_to_the_issuing_engines_close_path(string engineName, string close)
    {
        var engine = Enum.Parse<SearchEngine>(engineName);
        var api = new FakeSearchApi(r => r.Path == close ? Json("""{"succeeded":true}""") : SqlFirst(engine, 2, cursor: "c1secret"));
        var executor = Executor(api, engine);
        var token = await TokenAsync(executor, api);

        await executor.ReleaseContinuationAsync(token, CancellationToken.None);

        var sent = Assert.Single(api.Requests);
        Assert.Equal(HttpMethod.Post, sent.Method);
        Assert.Equal(close, sent.Path);
        Assert.Equal("""{"cursor":"c1secret"}""", sent.Body);
        Assert.Equal(SearchQueryExecutor.CloseResponseLimitBytes, sent.MaxResponseBytes);
    }

    [Theory]
    [InlineData("not-a-token")]
    [InlineData("")]
    [InlineData("search1.!!!")]
    [InlineData("eyJ0IjoiT3JkZXJzIiwibiI6ImFiYyJ9")] // DynamoDB's shape: bare base64url, no "search1." prefix
    public async Task A_release_of_a_token_this_class_did_not_write_sends_nothing(string token)
    {
        var api = new FakeSearchApi(_ => Json("""{"succeeded":true}"""));

        await Executor(api, SearchEngine.Elasticsearch).ReleaseContinuationAsync(token, CancellationToken.None);

        Assert.Empty(api.Requests);
    }

    [Fact]
    public async Task A_release_of_a_token_another_engines_connection_issued_sends_nothing()
    {
        var openSearch = new FakeSearchApi(_ => SqlFirst(SearchEngine.OpenSearch, 1, cursor: "c1"));
        var token = await TokenAsync(Executor(openSearch, SearchEngine.OpenSearch), openSearch);
        var elastic = new FakeSearchApi(_ => Json("""{"succeeded":true}"""));

        await Executor(elastic, SearchEngine.Elasticsearch).ReleaseContinuationAsync(token, CancellationToken.None);

        Assert.Empty(elastic.Requests);
    }

    /// <summary>A server error, a refused sign-in (thrown by the factory's 401 rule) and a transport failure: the close
    /// was sent once, and the release returns as if it had worked — it reports nothing.</summary>
    [Theory]
    [InlineData(500)]
    [InlineData(401)]
    [InlineData(0)]
    public async Task A_release_the_server_refuses_or_the_transport_fails_returns_quietly(int status)
    {
        var api = new FakeSearchApi(r => r.Query is not null
            ? SqlFirst(SearchEngine.Elasticsearch, 1, cursor: "c1")
            : status == 0
                ? throw new HttpRequestException("connection reset")
                : Error(status, """{"error":{"type":"illegal_argument_exception","reason":"no"},"status":500}""") with { Challenged = status == 401 });
        var executor = Executor(api, SearchEngine.Elasticsearch);
        var token = await TokenAsync(executor, api);

        await executor.ReleaseContinuationAsync(token, CancellationToken.None);

        Assert.Equal("/_sql/close", Assert.Single(api.Requests).Path);
    }

    [Fact]
    public async Task A_release_the_server_never_answers_ends_at_its_own_clock_not_the_statement_timeout()
    {
        var api = new FakeSearchApi(_ => SqlFirst(SearchEngine.Elasticsearch, 1, cursor: "c1"));
        var executor = new SearchQueryExecutor(Factory(api, SearchEngine.Elasticsearch, timeoutSeconds: 0))
        {
            ReleaseWithin = TimeSpan.FromMilliseconds(200),
        };
        var token = await TokenAsync(executor, api);
        api.Delay = Timeout.InfiniteTimeSpan;

        var started = DateTime.UtcNow;
        // Guarded from outside: without its own clock the release would never end, and the test must fail, not hang.
        await executor.ReleaseContinuationAsync(token, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        // No statement timeout is set, so only the release's own clock can have ended the wait.
        Assert.True(api.Canceled);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(20));
        Assert.Equal("/_sql/close", Assert.Single(api.Requests).Path);
        Assert.Equal(TimeSpan.FromSeconds(5), SearchQueryExecutor.ReleaseTimeout);
    }

    /// <summary>The release's own clock is a minute here and the wait is guarded at a few seconds, so only the
    /// caller's token — linked into the bound — can end it in time.</summary>
    [Fact]
    public async Task A_release_the_caller_cancels_returns_quietly()
    {
        var api = new FakeSearchApi(_ => SqlFirst(SearchEngine.Elasticsearch, 1, cursor: "c1"));
        var executor = new SearchQueryExecutor(Factory(api, SearchEngine.Elasticsearch))
        {
            ReleaseWithin = TimeSpan.FromMinutes(1),
        };
        var token = await TokenAsync(executor, api);
        api.Delay = Timeout.InfiniteTimeSpan;
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await executor.ReleaseContinuationAsync(token, cts.Token).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(api.Canceled);
        Assert.Equal("/_sql/close", Assert.Single(api.Requests).Path);
    }

    [Fact]
    public async Task A_release_with_an_already_cancelled_token_sends_nothing_and_returns_quietly()
    {
        var api = new FakeSearchApi(_ => SqlFirst(SearchEngine.Elasticsearch, 1, cursor: "c1"));
        var executor = Executor(api, SearchEngine.Elasticsearch);
        var token = await TokenAsync(executor, api);

        await executor.ReleaseContinuationAsync(token, new CancellationToken(canceled: true));

        Assert.Empty(api.Requests);
    }

    [Fact]
    public async Task A_release_on_a_disposed_connection_sends_nothing_and_returns_quietly()
    {
        var api = new FakeSearchApi(_ => SqlFirst(SearchEngine.Elasticsearch, 1, cursor: "c1"));
        var factory = Factory(api, SearchEngine.Elasticsearch);
        var executor = new SearchQueryExecutor(factory);
        var token = await TokenAsync(executor, api);
        await factory.DisposeAsync();

        await executor.ReleaseContinuationAsync(token, CancellationToken.None);

        Assert.Empty(api.Requests);
    }

    // ---- OpenSearch: fetch_size for a plain select only (decision D2) ---------------------------------

    [Theory]
    [InlineData("SELECT n, name FROM logs WHERE n > 0", true)]
    [InlineData("select * from `logs-2026.11.21` limit 100", false)]
    [InlineData("SELECT name, count(*) FROM logs GROUP BY name", false)]
    public async Task Opensearch_sql_asks_for_a_page_only_for_a_plain_select(string statement, bool pages)
    {
        var api = new FakeSearchApi(_ => SqlFirst(SearchEngine.OpenSearch, 3, cursor: pages ? "c1" : null));

        var result = Assert.Single(await Executor(api, SearchEngine.OpenSearch)
            .ExecuteAsync(statement, new QueryOptions { MaxRows = 2 }, CancellationToken.None));

        var sent = Assert.Single(api.Requests);
        Assert.Equal(OsSql, sent.Path);
        Assert.Equal(statement, sent.Query);
        Assert.Equal(pages ? 2 : (int?)null, sent.Field("fetch_size")?.GetInt32());
        // Without fetch_size the answer comes back whole: every row, no continuation.
        Assert.Equal(3, result.Rows.Count);
        Assert.Equal(pages, result.Truncated);
        Assert.Equal(pages, result.Continuation is not null);
    }

    [Fact]
    public async Task Elasticsearch_sql_asks_for_a_page_for_every_shape()
    {
        var api = new FakeSearchApi(_ => SqlFirst(SearchEngine.Elasticsearch, 1));

        await Executor(api, SearchEngine.Elasticsearch).ExecuteAsync(
            "SELECT name, count(*) FROM logs GROUP BY name; select * from \"logs-2026.11.21\" limit 100",
            new QueryOptions { MaxRows = 7 }, CancellationToken.None);

        Assert.All(api.Requests, r => Assert.Equal(7, r.Field("fetch_size")!.Value.GetInt32()));
    }

    [Theory]
    [InlineData("SELECT n, name FROM logs", true)]
    [InlineData("SELECT n, name FROM logs LIMIT 100", false)]
    public async Task A_stream_follows_the_same_rule(string statement, bool pages)
    {
        var api = new FakeSearchApi(_ => SqlFirst(SearchEngine.OpenSearch, 2));

        await Stream(Executor(api, SearchEngine.OpenSearch), statement, new QueryOptions { BatchRows = 5 });

        Assert.Equal(pages, Assert.Single(api.Requests).Field("fetch_size") is not null);
    }

    // ---- ES|QL partial answers (decision D3) -----------------------------------------------------------

    [Fact]
    public async Task An_esql_partial_answer_says_so_in_the_results_notice()
    {
        var api = new FakeSearchApi(_ => Json(
            """{"is_partial":true,"columns":[{"name":"n","type":"long"}],"values":[[1]]}""",
            "299 Elasticsearch-9.5.6-x \"No limit defined, adding default limit of [1000]\""));

        var result = Assert.Single(await Executor(api, SearchEngine.Elasticsearch)
            .ExecuteAsync("FROM logs", new QueryOptions(), CancellationToken.None));

        Assert.True(result.Success);
        Assert.Null(result.Message);
        Assert.Equal(
            $"{SearchProtocol.PartialAnswerSentence} No limit defined, adding default limit of [1000]", result.Notice);
    }

    // ---- whole answers ---------------------------------------------------------------------------------

    [Theory]
    [InlineData(nameof(SearchEngine.Elasticsearch), "FROM logs | LIMIT 25")]
    [InlineData(nameof(SearchEngine.OpenSearch), "source=logs | head 25")]
    [InlineData(nameof(SearchEngine.OpenSearch), "SELECT n, count(*) FROM logs GROUP BY n")]
    [InlineData(nameof(SearchEngine.Elasticsearch), "SELECT n FROM logs")]
    public async Task An_answer_without_a_cursor_is_returned_whole_even_past_max_rows(string engineName, string statement)
    {
        var engine = Enum.Parse<SearchEngine>(engineName);
        var api = new FakeSearchApi(r => r.Path is EsQl or Ppl ? Piped(engine, 25) : SqlFirst(engine, 25, cursor: null));

        var result = Assert.Single(await Executor(api, engine)
            .ExecuteAsync(statement, new QueryOptions { MaxRows = 10 }, CancellationToken.None));

        Assert.True(result.Success);
        Assert.Equal(25, result.Rows.Count);
        Assert.Equal(25, result.RowCount);
        Assert.False(result.Truncated);
        Assert.Null(result.Continuation);
        Assert.Null(result.Message);
    }

    [Fact]
    public async Task A_cursor_on_a_piped_answer_is_not_a_continuation()
    {
        // ES|QL has no paging; a "cursor" field there is not one.
        var api = new FakeSearchApi(_ => Json("""{"columns":[{"name":"n","type":"long"}],"values":[[1]],"cursor":"x"}"""));

        var result = Assert.Single(await Executor(api, SearchEngine.Elasticsearch)
            .ExecuteAsync("FROM logs", new QueryOptions { MaxRows = 1 }, CancellationToken.None));

        Assert.Null(result.Continuation);
        Assert.False(result.Truncated);
    }

    // ---- notices ---------------------------------------------------------------------------------------

    [Fact]
    public async Task A_warning_header_reaches_notice_and_never_message()
    {
        var api = new FakeSearchApi(_ => Json(
            """{"columns":[{"name":"n","type":"long"}],"values":[[1]]}""",
            "299 Elasticsearch-9.1.0-abc123 \"No limit defined, adding default limit of [1000]\""));

        var result = Assert.Single(await Executor(api, SearchEngine.Elasticsearch)
            .ExecuteAsync("FROM logs", new QueryOptions(), CancellationToken.None));

        Assert.Equal("No limit defined, adding default limit of [1000]", result.Notice);
        Assert.Null(result.Message);
    }

    [Fact]
    public async Task A_warning_on_a_continuing_sql_result_still_leaves_message_null()
    {
        var api = new FakeSearchApi(r => r.Query is not null
            ? SqlFirst(SearchEngine.Elasticsearch, 1, cursor: "c1", warning: "299 Elasticsearch-9 \"first\"")
            : SqlLater(SearchEngine.Elasticsearch, [[2, "\"b\""]], null, warning: "299 Elasticsearch-9 \"later\""));
        var executor = Executor(api, SearchEngine.Elasticsearch);

        var first = Assert.Single(await executor.ExecuteAsync("SELECT n FROM logs", new QueryOptions(), CancellationToken.None));
        var second = await executor.ExecuteContinuationAsync(first.Continuation!, 1, CancellationToken.None);

        Assert.Equal("first", first.Notice);
        Assert.Null(first.Message);
        Assert.Equal("later", second.Notice);
        Assert.Null(second.Message);
    }

    [Fact]
    public async Task No_warning_means_no_notice()
    {
        var api = new FakeSearchApi(_ => Piped(SearchEngine.OpenSearch, 2));

        var result = Assert.Single(await Executor(api, SearchEngine.OpenSearch)
            .ExecuteAsync("source=logs", new QueryOptions(), CancellationToken.None));

        Assert.Null(result.Notice);
        Assert.Null(result.Message);
    }

    [Fact]
    public async Task An_answer_with_no_columns_says_what_the_server_answered()
    {
        var api = new FakeSearchApi(_ => Json("""{"schema":[],"datarows":[]}"""));

        var result = Assert.Single(await Executor(api, SearchEngine.OpenSearch)
            .ExecuteAsync("DELETE FROM logs WHERE n = 1", new QueryOptions(), CancellationToken.None));

        Assert.True(result.Success);
        Assert.Empty(result.Columns);
        Assert.Equal(SearchQueryExecutor.NoColumnsSentence(SearchEngine.OpenSearch, "SQL", 0), result.Message);
        Assert.Equal("SQL statement sent; OpenSearch answered with no columns and no rows.", result.Message);
    }

    // ---- values and errors -----------------------------------------------------------------------------

    [Fact]
    public async Task A_later_page_value_that_does_not_fit_fails_that_page_naming_the_column()
    {
        var api = new FakeSearchApi(r => r.Query is not null
            ? SqlFirst(SearchEngine.Elasticsearch, 1, cursor: "c1")
            : SqlLater(SearchEngine.Elasticsearch, [["\"private cell text\"", "\"b\""]], null));
        var executor = Executor(api, SearchEngine.Elasticsearch);
        var first = Assert.Single(await executor.ExecuteAsync("SELECT n, name FROM logs", new QueryOptions(), CancellationToken.None));

        var result = await executor.ExecuteContinuationAsync(first.Continuation!, 1, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("Column \"n\" (long)", result.Error!.Message);
        Assert.Contains("holds text that does not fit", result.Error.Message);
        Assert.DoesNotContain("private cell text", result.Error.Message);
        Assert.Empty(result.Rows);
    }

    [Theory]
    [InlineData(nameof(SearchEngine.Elasticsearch), "FROM logs | KEEP nope", "ES|QL: ")]
    [InlineData(nameof(SearchEngine.Elasticsearch), "SELECT nope FROM logs", "SQL: ")]
    [InlineData(nameof(SearchEngine.OpenSearch), "source=logs | fields nope", "PPL: ")]
    [InlineData(nameof(SearchEngine.OpenSearch), "SELECT nope FROM logs", "SQL: ")]
    public async Task A_server_error_is_led_by_the_language_it_was_sent_as(string engineName, string statement, string lead)
    {
        var engine = Enum.Parse<SearchEngine>(engineName);
        var api = new FakeSearchApi(_ => Error(
            400, """{"error":{"type":"verification_exception","reason":"line 1:8: Unknown column [nope]"},"status":400}"""));

        var result = Assert.Single(await Executor(api, engine).ExecuteAsync(statement, new QueryOptions(), CancellationToken.None));

        Assert.StartsWith(lead + "line 1:8: Unknown column [nope]", result.Error!.Message);
        Assert.Equal(8, result.Error.Position);
        Assert.Equal(DbErrorKind.SyntaxOrShape, SearchErrors.ClassifyState(result.Error.SqlState));
    }

    [Fact]
    public async Task An_error_position_counts_from_the_start_of_the_script()
    {
        // The second statement starts at offset 10; the server's 1:18 is in the text that was sent.
        var api = new FakeSearchApi(r => r.Path == EsQl
            ? Error(400, """{"error":{"type":"verification_exception","reason":"line 1:18: Unknown column [nope]"},"status":400}""")
            : SqlFirst(SearchEngine.Elasticsearch, 1));

        var results = await Executor(api, SearchEngine.Elasticsearch)
            .ExecuteAsync("SELECT 1;\nFROM logs | KEEP nope", new QueryOptions(), CancellationToken.None);

        Assert.Equal(10 + 18, results[1].Error!.Position);
        Assert.Equal('n', "SELECT 1;\nFROM logs | KEEP nope"[results[1].Error!.Position!.Value - 1]);
    }

    // ---- timeout and cancel ----------------------------------------------------------------------------

    [Theory]
    [InlineData(nameof(SearchEngine.Elasticsearch))]
    [InlineData(nameof(SearchEngine.OpenSearch))]
    public async Task A_one_second_statement_timeout_cancels_the_request_with_the_timeout_sentence(string engineName)
    {
        var engine = Enum.Parse<SearchEngine>(engineName);
        var api = new FakeSearchApi(_ => SqlFirst(engine, 1)) { Delay = Timeout.InfiniteTimeSpan };

        var started = DateTime.UtcNow;
        var result = Assert.Single(await Executor(api, engine, timeoutSeconds: 1)
            .ExecuteAsync("SELECT n FROM logs", new QueryOptions(), CancellationToken.None));

        Assert.False(result.Success);
        Assert.Equal(SearchErrors.TimeoutSentence(engine, 1), result.Error!.Message);
        Assert.Equal(SearchErrors.TimeoutCode, result.Error.SqlState);
        Assert.Equal(DbErrorKind.Canceled, SearchErrors.ClassifyState(result.Error.SqlState));
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(20));
        Assert.True(api.Canceled);
    }

    [Fact]
    public async Task A_continuation_is_held_to_the_statement_timeout_too()
    {
        var api = new FakeSearchApi(_ => SqlFirst(SearchEngine.Elasticsearch, 1, cursor: "c1"));
        var executor = Executor(api, SearchEngine.Elasticsearch, timeoutSeconds: 1);
        var first = Assert.Single(await executor.ExecuteAsync("SELECT n FROM logs", new QueryOptions(), CancellationToken.None));
        api.Delay = Timeout.InfiniteTimeSpan;

        var result = await executor.ExecuteContinuationAsync(first.Continuation!, 1, CancellationToken.None);

        Assert.Equal(SearchErrors.TimeoutCode, result.Error!.SqlState);
        Assert.Equal(0, result.StatementIndex);
    }

    [Fact]
    public async Task The_callers_own_cancel_is_thrown_as_a_cancel_not_worded_as_the_timeout()
    {
        var api = new FakeSearchApi(_ => SqlFirst(SearchEngine.Elasticsearch, 1)) { Delay = Timeout.InfiniteTimeSpan };
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Executor(api, SearchEngine.Elasticsearch, timeoutSeconds: 30)
            .ExecuteAsync("SELECT n FROM logs", new QueryOptions(), cts.Token));

        var error = SearchErrors.ToQueryError(thrown, SearchEngine.Elasticsearch, 30);
        Assert.Equal(SearchErrors.CanceledCode, error.SqlState);
        Assert.DoesNotContain("statement timeout", error.Message);
        Assert.Equal(DbErrorKind.Canceled, SearchErrors.Classify(thrown));
    }

    [Fact]
    public async Task A_servers_own_timeout_error_is_the_servers_not_ours()
    {
        var api = new FakeSearchApi(_ => Error(
            504, """{"error":{"type":"timeout_exception","reason":"Timed out waiting for the search"},"status":504}"""));

        var result = Assert.Single(await Executor(api, SearchEngine.Elasticsearch, timeoutSeconds: 30)
            .ExecuteAsync("SELECT n FROM logs", new QueryOptions(), CancellationToken.None));

        Assert.Equal("SQL: Timed out waiting for the search", result.Error!.Message);
        Assert.Equal("timeout_exception", result.Error.SqlState);
        Assert.NotEqual(SearchErrors.TimeoutCode, result.Error.SqlState);
    }

    // ---- streaming -------------------------------------------------------------------------------------

    [Fact]
    public async Task A_stream_follows_the_cursor_to_the_end_with_the_columns_on_every_batch()
    {
        var api = new FakeSearchApi(r => r.Query is not null
            ? SqlFirst(SearchEngine.Elasticsearch, 3, cursor: "c1")
            : r.Cursor == "c1"
                ? SqlLater(SearchEngine.Elasticsearch, [[3, "\"d\""], [4, "\"e\""], [5, "\"f\""]], "c2")
                : SqlLater(SearchEngine.Elasticsearch, [[6, "\"g\""], [7, "\"h\""]], null));

        var batches = await Stream(Executor(api, SearchEngine.Elasticsearch), "SELECT n, name FROM logs",
            new QueryOptions { MaxRows = null, BatchRows = 4 });

        Assert.Equal([4, 4, 0], batches.Select(b => b.Rows.Count));
        Assert.All(batches, b => Assert.Equal(["n", "name"], b.Columns.Select(c => c.Name)));
        Assert.False(batches[^1].Truncated);
        Assert.Equal([0L, 1L, 2L, 3L, 4L, 5L, 6L, 7L], batches.SelectMany(b => b.Rows).Select(r => r[0]));
        Assert.Equal(1, api.Requests.Count(r => r.Query is not null));
        Assert.Equal(["c1", "c2"], api.Requests.Where(r => r.Cursor is not null).Select(r => r.Cursor));
    }

    [Fact]
    public async Task A_stream_holds_its_cap_exactly_and_says_truncated_on_the_tail()
    {
        var api = new FakeSearchApi(r => r.Query is not null
            ? SqlFirst(SearchEngine.Elasticsearch, 3, cursor: "c1")
            : SqlLater(SearchEngine.Elasticsearch, [[3, "\"d\""], [4, "\"e\""], [5, "\"f\""]], "c2"));

        var batches = await Stream(Executor(api, SearchEngine.Elasticsearch), "SELECT n, name FROM logs",
            new QueryOptions { MaxRows = 5, BatchRows = 4 });

        Assert.Equal(5, batches.Sum(b => b.Rows.Count));
        Assert.True(batches[^1].Truncated);
        Assert.All(batches.Take(batches.Count - 1), b => Assert.False(b.Truncated));
        // The cap was reached after one continuation; the cursor that page handed back is closed, not read.
        Assert.Equal([EsSql, EsSql, "/_sql/close"], api.Requests.Select(r => r.Path));
        Assert.Equal("""{"cursor":"c2"}""", api.Requests[^1].Body);
    }

    // ---- a stream closes the cursor it still holds (close-search-cursors D2, SC3) -----------------------

    [Theory]
    [InlineData(nameof(SearchEngine.Elasticsearch), "/_sql/close")]
    [InlineData(nameof(SearchEngine.OpenSearch), "/_plugins/_sql/close")]
    public async Task A_stream_whose_first_page_fills_its_cap_closes_that_cursor_once(string engineName, string close)
    {
        var engine = Enum.Parse<SearchEngine>(engineName);
        var api = new FakeSearchApi(_ => SqlFirst(engine, 3, cursor: "c1"));

        var batches = await Stream(Executor(api, engine), "SELECT n, name FROM logs", new QueryOptions { MaxRows = 3, BatchRows = 10 });

        Assert.True(Assert.Single(batches).Truncated);
        Assert.Equal(3, batches[0].Rows.Count);
        Assert.Equal(2, api.Requests.Count);
        Assert.Equal(close, api.Requests[1].Path);
        Assert.Equal("""{"cursor":"c1"}""", api.Requests[1].Body);
        Assert.Equal(SearchQueryExecutor.CloseResponseLimitBytes, api.Requests[1].MaxResponseBytes);
    }

    /// <summary>The second continuation fails; the cursor in hand is the one the last good page handed back
    /// (<c>c2</c>), and its close — which fails too — does not replace the stream's own exception.</summary>
    [Fact]
    public async Task A_stream_whose_later_page_fails_closes_the_cursor_in_hand_and_still_throws_its_own_failure()
    {
        var api = new FakeSearchApi(r => r.Query is not null
            ? SqlFirst(SearchEngine.Elasticsearch, 2, cursor: "c1")
            : r.Path == "/_sql/close"
                ? throw new HttpRequestException("the close failed")
                : r.Cursor == "c1"
                    ? SqlLater(SearchEngine.Elasticsearch, [[2, "\"c\""]], "c2")
                    : throw new HttpRequestException("the page failed"));

        var thrown = await Assert.ThrowsAsync<HttpRequestException>(() => Stream(
            Executor(api, SearchEngine.Elasticsearch), "SELECT n, name FROM logs", new QueryOptions { BatchRows = 10 }));

        Assert.Equal("the page failed", thrown.Message);
        Assert.Equal([EsSql, EsSql, EsSql, "/_sql/close"], api.Requests.Select(r => r.Path));
        Assert.Equal("""{"cursor":"c2"}""", api.Requests[^1].Body);
    }

    [Fact]
    public async Task A_stream_whose_later_page_the_server_refuses_still_throws_the_cursor_sentence_and_sends_the_close()
    {
        var api = new FakeSearchApi(r => r.Query is not null
            ? SqlFirst(SearchEngine.Elasticsearch, 2, cursor: "c1")
            : r.Path == "/_sql/close"
                ? Json("""{"succeeded":true}""")
                : Error(500, """{"error":{"type":"illegal_argument_exception","reason":"shard gone"},"status":500}"""));

        var thrown = await Assert.ThrowsAsync<SearchServerException>(() => Stream(
            Executor(api, SearchEngine.Elasticsearch), "SELECT n, name FROM logs", new QueryOptions { BatchRows = 10 }));

        Assert.StartsWith("Elasticsearch no longer accepts this result's cursor (HTTP 500)", thrown.Message);
        Assert.Equal("/_sql/close", api.Requests[^1].Path);
        Assert.Equal("""{"cursor":"c1"}""", api.Requests[^1].Body);
    }

    /// <summary>A later page brings a new cursor (<c>c2</c>) and a value that does not fit the column the first page
    /// fixed: the stream throws its misfit, and the close carries <c>c2</c> — the cursor that page brought, which the
    /// server now holds open — not <c>c1</c>, the one it was read with. (A first page cannot misfit: its layout is
    /// settled from its own values, so the case exists only on a later page.)</summary>
    [Fact]
    public async Task A_stream_whose_later_page_does_not_fit_closes_the_cursor_that_page_brought()
    {
        var api = new FakeSearchApi(r => r.Path == "/_sql/close"
            ? Json("""{"succeeded":true}""")
            : r.Query is not null
                ? SqlFirst(SearchEngine.Elasticsearch, 2, cursor: "c1")
                : SqlLater(SearchEngine.Elasticsearch, [["\"not a number\"", "\"c\""]], "c2"));

        await Assert.ThrowsAsync<SearchValueMisfitException>(() => Stream(
            Executor(api, SearchEngine.Elasticsearch), "SELECT n, name FROM logs", new QueryOptions { BatchRows = 10 }));

        Assert.Equal([EsSql, EsSql, "/_sql/close"], api.Requests.Select(r => r.Path));
        Assert.Equal("""{"cursor":"c2"}""", api.Requests[^1].Body);
    }

    [Fact]
    public async Task A_stream_the_consumer_stops_reading_early_closes_its_cursor_once()
    {
        var api = new FakeSearchApi(r => r.Query is not null ? SqlFirst(SearchEngine.Elasticsearch, 3, cursor: "c1") : Json("{}"));
        var executor = Executor(api, SearchEngine.Elasticsearch);

        var read = 0;
        await foreach (var batch in executor.StreamRowsAsync(
            "SELECT n, name FROM logs", new QueryOptions { BatchRows = 2 }, CancellationToken.None))
        {
            read += batch.Rows.Count;
            break;
        }

        Assert.Equal(2, read);
        Assert.Equal([EsSql, "/_sql/close"], api.Requests.Select(r => r.Path));
        Assert.Equal("""{"cursor":"c1"}""", api.Requests[1].Body);
    }

    /// <summary>The caller's cancel is why this stream ended, so the close cannot ride the caller's token: it is
    /// sent anyway, on its own clock, and the caller still sees its cancel.</summary>
    [Fact]
    public async Task A_stream_the_caller_cancels_still_sends_the_close_on_its_own_clock()
    {
        var api = new FakeSearchApi(r => r.Query is not null ? SqlFirst(SearchEngine.Elasticsearch, 3, cursor: "c1") : Json("{}"));
        var executor = new SearchQueryExecutor(Factory(api, SearchEngine.Elasticsearch))
        {
            ReleaseWithin = TimeSpan.FromMilliseconds(200),
        };
        using var cts = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in executor.StreamRowsAsync(
                "SELECT n, name FROM logs", new QueryOptions { BatchRows = 2 }, cts.Token))
            {
                api.Delay = Timeout.InfiniteTimeSpan;
                cts.Cancel();
            }
        });

        Assert.Equal([EsSql, EsSql, "/_sql/close"], api.Requests.Select(r => r.Path));
        Assert.Equal("""{"cursor":"c1"}""", api.Requests[^1].Body);
        // The page request rode the caller's cancelled token; the close did not.
        Assert.True(api.Requests[1].ArrivedCanceled);
        Assert.False(api.Requests[^1].ArrivedCanceled);
    }

    [Fact]
    public async Task A_stream_read_to_its_end_sends_no_close()
    {
        var api = new FakeSearchApi(r => r.Query is not null
            ? SqlFirst(SearchEngine.OpenSearch, 2, cursor: "c1")
            : SqlLater(SearchEngine.OpenSearch, [[2, "\"c\""]], null));

        var batches = await Stream(Executor(api, SearchEngine.OpenSearch), "SELECT n, name FROM logs",
            new QueryOptions { MaxRows = 3, BatchRows = 10 });

        Assert.Equal(3, batches.Sum(b => b.Rows.Count));
        Assert.False(batches[^1].Truncated);
        Assert.Equal([OsSql, OsSql], api.Requests.Select(r => r.Path));
    }

    // ---- a batch that ends by an exception closes what it collected (close-search-cursors D2) -----------

    /// <summary>The first statement answers with a cursor; the caller cancels while the second is in flight. The
    /// batch throws, so the first result never reaches the caller: its cursor is closed by the executor — once, on
    /// the close's own clock, not on the caller's cancelled token — and the caller still sees its cancel.</summary>
    [Fact]
    public async Task A_batch_cancelled_in_its_second_statement_closes_the_first_statements_cursor_on_its_own_clock()
    {
        using var cts = new CancellationTokenSource();
        FakeSearchApi api = null!;
        api = new FakeSearchApi(r =>
        {
            if (r.Query != "SELECT a FROM logs") return Json("""{"succeeded":true}""");

            // Every request after this one is held until its token is cancelled: the second statement by the
            // caller, the close by its own clock.
            api.Delay = Timeout.InfiniteTimeSpan;
            cts.CancelAfter(TimeSpan.FromMilliseconds(100));

            return SqlFirst(SearchEngine.Elasticsearch, 2, cursor: "c1");
        });
        var executor = new SearchQueryExecutor(Factory(api, SearchEngine.Elasticsearch))
        {
            ReleaseWithin = TimeSpan.FromMilliseconds(200),
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => executor
            .ExecuteAsync("SELECT a FROM logs; SELECT b FROM logs", new QueryOptions(), cts.Token)
            .WaitAsync(TimeSpan.FromSeconds(20)));

        Assert.Equal([EsSql, EsSql, "/_sql/close"], api.Requests.Select(r => r.Path));
        Assert.Equal("SELECT b FROM logs", api.Requests[1].Query);
        var close = api.Requests[^1];
        Assert.Equal("""{"cursor":"c1"}""", close.Body);
        Assert.False(close.ArrivedCanceled);
    }

    /// <summary>A batch that stops at an error <b>returns</b>: the caller holds every result, the first one's
    /// continuation included, and it is the caller's to read on or release — the executor closes nothing.</summary>
    [Fact]
    public async Task A_batch_that_returns_at_an_error_hands_the_earlier_cursor_to_the_caller_and_closes_nothing()
    {
        var api = new FakeSearchApi(r => r.Query == "SELECT nope FROM logs"
            ? Error(400, """{"error":{"type":"verification_exception","reason":"line 1:8: Unknown column [nope]"},"status":400}""")
            : SqlFirst(SearchEngine.Elasticsearch, 2, cursor: "c1"));

        var results = await Executor(api, SearchEngine.Elasticsearch).ExecuteAsync(
            "SELECT a FROM logs; SELECT nope FROM logs", new QueryOptions(), CancellationToken.None);

        Assert.Equal(2, results.Count);
        Assert.True(results[0].Success);
        Assert.NotNull(results[0].Continuation);
        Assert.False(results[1].Success);
        Assert.Equal([EsSql, EsSql], api.Requests.Select(r => r.Path));
    }

    /// <summary>A lone statement the caller cancels collected nothing before it: the cancel is thrown and nothing
    /// else is sent.</summary>
    [Fact]
    public async Task A_lone_statement_the_caller_cancels_throws_and_closes_nothing()
    {
        var api = new FakeSearchApi(_ => SqlFirst(SearchEngine.Elasticsearch, 2, cursor: "c1")) { Delay = Timeout.InfiniteTimeSpan };
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Executor(api, SearchEngine.Elasticsearch)
            .ExecuteAsync("SELECT a FROM logs", new QueryOptions(), cts.Token)
            .WaitAsync(TimeSpan.FromSeconds(20)));

        Assert.Equal([EsSql], api.Requests.Select(r => r.Path));
    }

    [Fact]
    public async Task A_stream_of_a_piped_answer_trims_to_its_cap()
    {
        var api = new FakeSearchApi(_ => Piped(SearchEngine.OpenSearch, 7));

        var batches = await Stream(Executor(api, SearchEngine.OpenSearch), "source=logs",
            new QueryOptions { MaxRows = 5, BatchRows = 10 });

        var tail = Assert.Single(batches);
        Assert.Equal(5, tail.Rows.Count);
        Assert.True(tail.Truncated);
    }

    [Fact]
    public async Task A_stream_of_an_empty_result_still_yields_a_tail_with_its_columns()
    {
        var api = new FakeSearchApi(_ => SqlFirst(SearchEngine.Elasticsearch, 0));

        var batches = await Stream(Executor(api, SearchEngine.Elasticsearch), "SELECT n, name FROM logs", new QueryOptions());

        var tail = Assert.Single(batches);
        Assert.Empty(tail.Rows);
        Assert.Equal(["n", "name"], tail.Columns.Select(c => c.Name));
        Assert.False(tail.Truncated);
    }

    [Fact]
    public async Task A_stream_throws_a_server_error_led_by_its_language()
    {
        var api = new FakeSearchApi(_ => Error(400, """{"error":{"type":"parsing_exception","reason":"line 1:1: bad"},"status":400}"""));

        var thrown = await Assert.ThrowsAsync<SearchServerException>(
            () => Stream(Executor(api, SearchEngine.Elasticsearch), "FROM logs |", new QueryOptions()));

        Assert.StartsWith("ES|QL: line 1:1: bad", thrown.Message);
    }

    [Fact]
    public async Task A_stream_throws_the_timeout_naming_it()
    {
        var api = new FakeSearchApi(_ => SqlFirst(SearchEngine.OpenSearch, 1)) { Delay = Timeout.InfiniteTimeSpan };

        var thrown = await Assert.ThrowsAsync<TimeoutException>(
            () => Stream(Executor(api, SearchEngine.OpenSearch, timeoutSeconds: 1), "SELECT n FROM logs", new QueryOptions()));

        Assert.Equal(SearchErrors.TimeoutSentence(SearchEngine.OpenSearch, 1), thrown.Message);
    }

    /// <summary>R2-9: a streamed read is exactly one statement — two, none, or a bare <c>;</c> is refused before
    /// anything is sent.</summary>
    [Theory]
    [InlineData("SELECT n FROM logs; SELECT m FROM logs")]
    [InlineData("")]
    [InlineData(";")]
    [InlineData("  -- only a comment\n")]
    public async Task A_stream_of_anything_but_exactly_one_statement_is_refused_and_sends_nothing(string sql)
    {
        var api = new FakeSearchApi(_ => SqlFirst(SearchEngine.Elasticsearch, 1));

        var refused = await Assert.ThrowsAsync<NotSupportedException>(
            () => Stream(Executor(api, SearchEngine.Elasticsearch), sql, new QueryOptions()));

        Assert.StartsWith("A streamed read runs exactly one statement", refused.Message);
        Assert.Empty(api.Requests);
    }

    // ---- the response ceiling --------------------------------------------------------------------------

    /// <summary>R2-8: every request the executor makes is held to the 64 MB ceiling — first page, continuation and
    /// stream alike.</summary>
    [Fact]
    public async Task Every_request_is_held_to_the_default_response_ceiling()
    {
        var api = new FakeSearchApi(r => r.Query is not null
            ? SqlFirst(SearchEngine.Elasticsearch, 1, cursor: "c1")
            : SqlLater(SearchEngine.Elasticsearch, [[2, "\"b\""]], null));
        var executor = Executor(api, SearchEngine.Elasticsearch);

        var first = Assert.Single(await executor.ExecuteAsync("SELECT n, name FROM logs", new QueryOptions(), CancellationToken.None));
        await executor.ExecuteContinuationAsync(first.Continuation!, 1, CancellationToken.None);
        await Stream(executor, "SELECT n, name FROM logs", new QueryOptions { BatchRows = 10 });

        Assert.Equal(4, api.Requests.Count); // first page, continuation, stream's first page and its cursor
        Assert.All(api.Requests, r => Assert.Equal(SearchConnectionFactory.DefaultResponseLimitBytes, r.MaxResponseBytes));
    }

    /// <summary>R2-8: an answer over the ceiling is the result's error, in the factory's sentence — on a first page
    /// and on a continuation.</summary>
    [Fact]
    public async Task An_answer_over_the_ceiling_is_the_results_error_in_the_too_large_sentence()
    {
        var api = new FakeSearchApi(_ => SqlFirst(SearchEngine.Elasticsearch, 1, cursor: "c1"));
        var executor = Executor(api, SearchEngine.Elasticsearch);
        var first = Assert.Single(await executor.ExecuteAsync("SELECT n FROM logs", new QueryOptions(), CancellationToken.None));
        api.Throw = new SearchResponseTooLargeException(SearchConnectionFactory.DefaultResponseLimitBytes);

        var statement = Assert.Single(await executor.ExecuteAsync("SELECT n FROM logs", new QueryOptions(), CancellationToken.None));
        var continuation = await executor.ExecuteContinuationAsync(first.Continuation!, 1, CancellationToken.None);

        var sentence = SearchErrors.TooLargeSentence(SearchConnectionFactory.DefaultResponseLimitBytes);
        Assert.Equal("The server's answer is larger than 64 MB, the most Bearing reads for one request.", sentence);
        Assert.False(statement.Success);
        Assert.Equal(sentence, statement.Error!.Message);
        Assert.False(continuation.Success);
        Assert.Equal(sentence, continuation.Error!.Message);
        Assert.Equal(0, continuation.StatementIndex);
    }

    // ---- what these engines do not offer ---------------------------------------------------------------

    [Theory]
    [InlineData(nameof(SearchEngine.Elasticsearch))]
    [InlineData(nameof(SearchEngine.OpenSearch))]
    public async Task Offset_paging_counting_generated_writes_and_variables_are_not_available_and_send_nothing(string engineName)
    {
        var engine = Enum.Parse<SearchEngine>(engineName);
        var api = new FakeSearchApi(_ => SqlFirst(engine, 1));
        IQueryExecutor executor = Executor(api, engine);
        QueryParameter[] parameters = [new("id", "1", QueryParameterKind.Text)];

        var page = await executor.ExecutePageAsync("SELECT n FROM logs LIMIT 10", CancellationToken.None);
        var pageWithValues = await executor.ExecutePageAsync("SELECT n FROM logs WHERE n = @bearing_id", parameters, CancellationToken.None);
        var count = await executor.CountAsync("SELECT count(*) FROM logs", CancellationToken.None);
        var writes = await executor.ExecuteWriteAsync([new SqlWriteCommand("update logs set n = 1", [])], CancellationToken.None);
        var withVariables = Assert.Single(await executor.ExecuteAsync(
            "SELECT n FROM logs WHERE n = @bearing_id", new QueryOptions { Parameters = parameters }, CancellationToken.None));

        Assert.Equal(SearchQueryExecutor.OffsetPagingUnavailable(engine), page.Error!.Message);
        Assert.Equal(SearchQueryExecutor.OffsetPagingUnavailable(engine), pageWithValues.Error!.Message);
        Assert.Null(count);
        Assert.Equal(SearchQueryExecutor.GeneratedWritesUnavailable(engine), Assert.Single(writes).Error!.Message);
        Assert.Equal(SearchQueryExecutor.VariablesUnavailable(engine), withVariables.Error!.Message);
        Assert.Contains(SearchErrors.EngineName(engine), withVariables.Error.Message);
        await Assert.ThrowsAsync<NotSupportedException>(() => Stream(
            (SearchQueryExecutor)executor, "SELECT n FROM logs WHERE n = @bearing_id", new QueryOptions { Parameters = parameters }));
        Assert.Empty(api.Requests);
    }

    // ---- older Elasticsearch (#209) --------------------------------------------------------------------

    /// <summary>6.8 as measured: SQL, its cursor and its close all under <c>/_xpack/sql</c>; the server is asked once.</summary>
    [Fact]
    public async Task On_6_8_sql_its_continuation_and_its_close_go_to_xpack_sql()
    {
        var api = new FakeSearchApi(r => r.Query is not null
            ? SqlFirst(SearchEngine.Elasticsearch, 2, cursor: "c1")
            : r.Path == "/_xpack/sql/close" ? Json("""{"succeeded":true}""") : SqlLater(SearchEngine.Elasticsearch, [[3, "\"c\""]], cursor: "c2"));
        api.Root = RootOf("6.8.23");
        var executor = Executor(api, SearchEngine.Elasticsearch);

        var first = Assert.Single(await executor.ExecuteAsync("SELECT n, name FROM logs", new QueryOptions { MaxRows = 2 }, CancellationToken.None));
        var second = await executor.ExecuteContinuationAsync(first.Continuation!, 2, CancellationToken.None);
        await executor.ReleaseContinuationAsync(second.Continuation!, CancellationToken.None);

        Assert.True(second.Success);
        Assert.Equal(["/_xpack/sql?format=json", "/_xpack/sql?format=json", "/_xpack/sql/close"], api.Requests.Select(r => r.Path));
        Assert.Equal("""{"cursor":"c2"}""", api.Requests[2].Body);
        Assert.Equal(1, api.RootRequests);
    }

    [Fact]
    public async Task On_6_8_a_stream_reads_and_closes_its_cursor_under_xpack_sql()
    {
        var api = new FakeSearchApi(r => r.Query is not null
            ? SqlFirst(SearchEngine.Elasticsearch, 2, cursor: "c1")
            : Json("""{"succeeded":true}"""));
        api.Root = RootOf("6.8.23");

        await Stream(Executor(api, SearchEngine.Elasticsearch), "SELECT n FROM logs", new QueryOptions { MaxRows = 2, BatchRows = 2 });

        Assert.Equal(["/_xpack/sql?format=json", "/_xpack/sql/close"], api.Requests.Select(r => r.Path));
    }

    /// <summary>ES|QL before 8.11 answers <c>/_query</c> with a 405 naming an HTTP method (measured on 6.8); Bearing
    /// says why instead, sends nothing, and the batch stops there as at any failure.</summary>
    [Theory]
    [InlineData("8.10.4")]
    [InlineData("7.17.0")]
    public async Task Esql_before_8_11_is_refused_with_nothing_sent_and_the_batch_stops(string number)
    {
        var api = new FakeSearchApi(_ => SqlFirst(SearchEngine.Elasticsearch, 1));
        api.Root = RootOf(number);

        var results = await Executor(api, SearchEngine.Elasticsearch).ExecuteAsync(
            "SELECT a FROM logs; FROM logs | LIMIT 5; SELECT b FROM logs", new QueryOptions(), CancellationToken.None);

        Assert.Equal(2, results.Count);
        Assert.True(results[0].Success);
        Assert.Equal(1, results[1].StatementIndex);
        Assert.Equal(new SearchServer(Version.Parse(number), "default").EsqlUnavailableSentence(SearchEngine.Elasticsearch), results[1].Error!.Message);
        Assert.Equal(["SELECT a FROM logs"], api.Requests.Select(r => r.Query));
        var streamed = await Assert.ThrowsAsync<NotSupportedException>(() => Stream(
            Executor(api, SearchEngine.Elasticsearch), "FROM logs | LIMIT 5", new QueryOptions()));
        Assert.Equal(results[1].Error!.Message, streamed.Message);
        Assert.Single(api.Requests);
    }

    [Fact]
    public async Task A_stream_refuses_sql_on_an_oss_build_and_fails_below_6_8_with_nothing_sent()
    {
        var api = new FakeSearchApi(_ => SqlFirst(SearchEngine.Elasticsearch, 1));
        api.Root = RootOf("7.10.2", flavor: "oss");

        var oss = await Assert.ThrowsAsync<NotSupportedException>(() => Stream(
            Executor(api, SearchEngine.Elasticsearch), "SELECT a FROM logs", new QueryOptions()));
        api.Root = RootOf("6.4.0");
        var old = await Assert.ThrowsAsync<SearchServerTooOldException>(() => Stream(
            Executor(api, SearchEngine.Elasticsearch), "SELECT a FROM logs", new QueryOptions()));

        Assert.StartsWith("This server reports the OSS build of Elasticsearch 7.10.2", oss.Message);
        Assert.Equal("This server reports Elasticsearch 6.4.0. Bearing works with Elasticsearch 6.8 and later.", old.Message);
        Assert.Empty(api.Requests);
    }

    /// <summary>The root, when not known yet, is a request under the statement timeout like any other on the stream:
    /// our clock firing comes out as the timeout naming the setting.</summary>
    [Fact]
    public async Task A_stream_whose_root_outlasts_the_statement_timeout_is_the_timeout()
    {
        var api = new FakeSearchApi(_ => SqlFirst(SearchEngine.Elasticsearch, 1)) { RootDelay = Timeout.InfiniteTimeSpan };

        var timeout = await Assert.ThrowsAsync<TimeoutException>(() => Stream(
            Executor(api, SearchEngine.Elasticsearch, timeoutSeconds: 1), "SELECT a FROM logs", new QueryOptions()));

        Assert.Equal(SearchErrors.TimeoutSentence(SearchEngine.Elasticsearch, 1), timeout.Message);
        Assert.Empty(api.Requests);
    }

    /// <summary>The AWS case of #209 end to end on a statement: a 401 with no challenge is the server's own reason,
    /// and the provider does not classify it as a sign-in failure — so the App's password retry does not ask.</summary>
    [Fact]
    public async Task A_statement_answered_401_without_a_challenge_is_the_servers_reason_and_not_a_sign_in()
    {
        var api = new FakeSearchApi(_ => Error(401, """{"Message":"Your request: '/_sql' is not allowed."}"""));

        var result = Assert.Single(await Executor(api, SearchEngine.Elasticsearch)
            .ExecuteAsync("SELECT a FROM logs", new QueryOptions(), CancellationToken.None));

        Assert.EndsWith("It said: Your request: '/_sql' is not allowed.", result.Error!.Message);
        Assert.NotEqual(DbErrorKind.Authentication, SearchProvider.Elasticsearch().Classify(result.Error));
    }

    /// <summary>A release on an executor whose factory has not read the server yet asks the root first (on the close's
    /// clock): a 6.8 token is closed under /_xpack/sql; a root that fails sends no close and the release stays quiet.</summary>
    [Fact]
    public async Task A_release_on_a_fresh_connection_asks_the_root_and_closes_where_the_server_serves_sql()
    {
        var api = new FakeSearchApi(r => r.Query is not null ? SqlFirst(SearchEngine.Elasticsearch, 1, cursor: "c1") : Json("""{"succeeded":true}"""));
        api.Root = RootOf("6.8.23");
        var token = await TokenAsync(Executor(api, SearchEngine.Elasticsearch), api);
        var roots = api.RootRequests;

        await Executor(api, SearchEngine.Elasticsearch).ReleaseContinuationAsync(token, CancellationToken.None);

        Assert.Equal("/_xpack/sql/close", Assert.Single(api.Requests).Path);
        Assert.Equal(roots + 1, api.RootRequests);

        api.Requests.Clear();
        api.Root = Error(503, """{"error":{"type":"x","reason":"busy"}}""");
        await Executor(api, SearchEngine.Elasticsearch).ReleaseContinuationAsync(token, CancellationToken.None);

        Assert.Empty(api.Requests);
    }

    [Fact]
    public async Task Esql_from_8_11_is_sent()
    {
        var api = new FakeSearchApi(_ => Piped(SearchEngine.Elasticsearch, 1));
        api.Root = RootOf("8.11.0");

        var result = Assert.Single(await Executor(api, SearchEngine.Elasticsearch)
            .ExecuteAsync("FROM logs | LIMIT 5", new QueryOptions(), CancellationToken.None));

        Assert.True(result.Success);
        Assert.Equal([EsQl], api.Requests.Select(r => r.Path));
    }

    /// <summary>An OSS build has no Elasticsearch SQL and answers it as a request for an index named <c>_xpack</c>
    /// (measured on 6.8.23-oss); Bearing says so and sends nothing.</summary>
    [Fact]
    public async Task Sql_on_an_oss_build_is_refused_with_nothing_sent()
    {
        var api = new FakeSearchApi(_ => SqlFirst(SearchEngine.Elasticsearch, 1));
        api.Root = RootOf("6.8.23", flavor: "oss");

        var result = Assert.Single(await Executor(api, SearchEngine.Elasticsearch)
            .ExecuteAsync("SELECT a FROM logs", new QueryOptions(), CancellationToken.None));

        Assert.StartsWith("This server reports the OSS build of Elasticsearch 6.8.23", result.Error!.Message);
        Assert.Empty(api.Requests);
    }

    [Fact]
    public async Task A_statement_to_a_server_below_6_8_fails_naming_its_version_and_sends_nothing()
    {
        var api = new FakeSearchApi(_ => SqlFirst(SearchEngine.Elasticsearch, 1));
        api.Root = RootOf("6.2.4");

        var result = Assert.Single(await Executor(api, SearchEngine.Elasticsearch)
            .ExecuteAsync("SELECT a FROM logs", new QueryOptions(), CancellationToken.None));

        Assert.Equal("This server reports Elasticsearch 6.2.4. Bearing works with Elasticsearch 6.8 and later.", result.Error!.Message);
        Assert.Empty(api.Requests);
    }

    [Fact]
    public async Task On_opensearch_the_server_is_never_asked()
    {
        var api = new FakeSearchApi(_ => SqlFirst(SearchEngine.OpenSearch, 1));
        api.Root = RootOf("6.0.0", flavor: "oss");

        var result = Assert.Single(await Executor(api, SearchEngine.OpenSearch)
            .ExecuteAsync("SELECT a FROM logs", new QueryOptions(), CancellationToken.None));

        Assert.True(result.Success);
        Assert.Equal(0, api.RootRequests);
        Assert.Equal([OsSql], api.Requests.Select(r => r.Path));
    }

    // ---- helpers ---------------------------------------------------------------------------------------

    private static SearchQueryExecutor Executor(FakeSearchApi api, SearchEngine engine, int timeoutSeconds = 0)
        => new(Factory(api, engine, timeoutSeconds));

    private static SearchConnectionFactory Factory(FakeSearchApi api, SearchEngine engine, int timeoutSeconds = 0)
        => new(api, engine, new ConnectionInfo
        {
            Id = Guid.NewGuid(),
            Name = "search",
            ProviderId = engine == SearchEngine.Elasticsearch ? "elasticsearch" : "opensearch",
            Host = "127.0.0.1",
            Port = 9200,
            StatementTimeoutSeconds = timeoutSeconds,
        });

    /// <summary>The continuation of a SQL first page the fake answered with a cursor; the fake's record of that
    /// request is cleared, so a test sees only what came after.</summary>
    private static async Task<string> TokenAsync(SearchQueryExecutor executor, FakeSearchApi api)
    {
        var first = Assert.Single(await executor.ExecuteAsync("SELECT n FROM logs", new QueryOptions(), CancellationToken.None));
        Assert.NotNull(first.Continuation);
        api.Requests.Clear();

        return first.Continuation!;
    }

    private static async Task<List<RowBatch>> Stream(SearchQueryExecutor executor, string sql, QueryOptions options)
    {
        var batches = new List<RowBatch>();
        await foreach (var batch in executor.StreamRowsAsync(sql, options, CancellationToken.None))
        {
            batches.Add(batch);
        }

        return batches;
    }

    /// <summary>A SQL first page with columns <c>n</c> (long) and <c>name</c> (keyword) and <paramref name="rows"/>
    /// rows numbered from 0, in the engine's own shape.</summary>
    private static SearchResponse SqlFirst(SearchEngine engine, int rows, string? cursor = null, string? warning = null)
    {
        var columns = engine == SearchEngine.Elasticsearch ? "columns" : "schema";
        var data = engine == SearchEngine.Elasticsearch ? "rows" : "datarows";
        var values = string.Join(",", Enumerable.Range(0, rows).Select(i => $"[{i},\"r{i}\"]"));
        var tail = cursor is null ? "" : $",\"cursor\":\"{cursor}\"";

        return Json(
            $$"""{"{{columns}}":[{"name":"n","type":"long"},{"name":"name","type":"keyword"}],"{{data}}":[{{values}}]{{tail}}}""",
            warning is null ? [] : [warning]);
    }

    /// <summary>A continuation page in the engine's shape: rows only, each value as raw JSON text.</summary>
    private static SearchResponse SqlLater(SearchEngine engine, object[][] rows, string? cursor, string? warning = null)
    {
        var data = engine == SearchEngine.Elasticsearch ? "rows" : "datarows";
        var values = string.Join(",", rows.Select(r => "[" + string.Join(",", r.Select(v => v.ToString())) + "]"));
        var tail = cursor is null ? "" : $",\"cursor\":\"{cursor}\"";

        return Json($$"""{"{{data}}":[{{values}}]{{tail}}}""", warning is null ? [] : [warning]);
    }

    /// <summary>An ES|QL or PPL answer with one long column <c>n</c> and <paramref name="rows"/> rows.</summary>
    private static SearchResponse Piped(SearchEngine engine, int rows)
    {
        var columns = engine == SearchEngine.Elasticsearch ? "columns" : "schema";
        var data = engine == SearchEngine.Elasticsearch ? "values" : "datarows";
        var values = string.Join(",", Enumerable.Range(0, rows).Select(i => $"[{i}]"));

        return Json($$"""{"{{columns}}":[{"name":"n","type":"long"}],"{{data}}":[{{values}}]}""");
    }

    private static SearchResponse Json(string body, params string[] warnings)
        => new(200, Encoding.UTF8.GetBytes(body), warnings);

    private static SearchResponse Error(int status, string body) => new(status, Encoding.UTF8.GetBytes(body), []);

    /// <summary>A <c>GET /</c> answer reporting <paramref name="number"/> and <paramref name="flavor"/>.</summary>
    private static SearchResponse RootOf(string number, string flavor = "default")
        => Json($$$"""{"version":{"number":"{{{number}}}","build_flavor":"{{{flavor}}}"},"tagline":"You Know, for Search"}""");

    /// <summary>One request as the fake saw it: the method, the path and the body as text, and whether its token was
    /// already cancelled when it arrived (a real transport would not have sent it).</summary>
    private sealed record Sent(HttpMethod Method, string Path, string Body, long MaxResponseBytes, bool ArrivedCanceled = false)
    {
        public JsonElement? Field(string name)
        {
            using var document = JsonDocument.Parse(Body);

            return document.RootElement.TryGetProperty(name, out var value) ? value.Clone() : null;
        }

        /// <summary>The <c>query</c> the body carries, or null for a cursor request.</summary>
        public string? Query => Field("query")?.GetString();

        /// <summary>The <c>cursor</c> the body carries, or null for a statement.</summary>
        public string? Cursor => Field("cursor")?.GetString();
    }

    /// <summary>
    /// The whole transport, as <see cref="ISearchApi"/>: records every request and answers with what the test's
    /// responder says. <see cref="Delay"/> holds each answer back until the request's token is cancelled (or the
    /// delay passes), and <see cref="Canceled"/> says whether that happened. <c>GET /</c> (what the server is, #209) is
    /// answered at once with <see cref="Root"/> and counted in <see cref="RootRequests"/>, never in
    /// <see cref="Requests"/>, and neither delayed nor thrown.
    /// </summary>
    private sealed class FakeSearchApi(Func<Sent, SearchResponse> respond) : ISearchApi
    {
        public List<Sent> Requests { get; } = [];

        public TimeSpan? Delay { get; set; }

        public bool Canceled { get; private set; }

        /// <summary>Thrown for every request (after it is recorded) instead of answering.</summary>
        public Exception? Throw { get; set; }

        /// <summary>The answer to <c>GET /</c>: a 9.5.6 server unless the test says otherwise.</summary>
        public SearchResponse Root { get; set; } = RootOf("9.5.6");

        public int RootRequests { get; private set; }

        /// <summary>Holds the root's answer back until the request's token is cancelled (or the delay passes).</summary>
        public TimeSpan? RootDelay { get; set; }

        public async Task<SearchResponse> SendAsync(
            HttpMethod method, string pathAndQuery, byte[]? jsonBody, long maxResponseBytes, CancellationToken ct)
        {
            if (pathAndQuery == "/")
            {
                RootRequests++;
                if (RootDelay is { } rootDelay)
                {
                    await Task.Delay(rootDelay, ct);
                }

                return Root;
            }

            var sent = new Sent(
                method, pathAndQuery, jsonBody is null ? "" : Encoding.UTF8.GetString(jsonBody), maxResponseBytes,
                ct.IsCancellationRequested);
            Requests.Add(sent);
            if (Throw is { } failure)
            {
                throw failure;
            }

            if (Delay is { } delay)
            {
                try
                {
                    await Task.Delay(delay, ct);
                }
                catch (OperationCanceledException)
                {
                    Canceled = true;
                    throw;
                }
            }

            return respond(sent);
        }

        public void Dispose()
        {
        }
    }
}
