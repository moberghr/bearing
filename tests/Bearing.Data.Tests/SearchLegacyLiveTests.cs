using Bearing.Core.Data;
using Bearing.Core.Schema;
using Bearing.Data.Search;
using Bearing.Testing;
using Xunit;

namespace Bearing.Data.Tests;

/// <summary>
/// The Elasticsearch provider against Elasticsearch 6.8.23 (<c>bearing-elasticsearch6-test</c> on 19203,
/// <c>./build/test-db-search.sh</c>) — the oldest server Bearing works with (#209, SC6). Through the real provider:
/// the connection test reads the version, the catalog takes the 6.x paths (no <c>expand_wildcards</c> on
/// <c>_cat/indices</c>, typeless mappings) and leaves a closed index out, SQL pages and closes under
/// <c>/_xpack/sql</c>, and ES|QL is refused with nothing sent. Skips without its container — a skip is not a pass.
/// Fixtures are made over raw HTTP (<see cref="SearchTestServer.LegacyFixtures"/>) and removed when the test is done.
/// </summary>
public class SearchLegacyLiveTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    private const string Properties =
        """{"id":{"type":"keyword"},"n":{"type":"long"},"user":{"properties":{"name":{"type":"keyword"}}},"title":{"type":"text","fields":{"keyword":{"type":"keyword"}}}}""";

    [SkippableFact]
    public async Task The_connection_test_passes_and_reads_the_servers_version()
    {
        await SearchTestServer.RequireLegacyAsync();
        await using var factory = (SearchConnectionFactory)SearchTestServer.Factory(SearchTestServer.LegacyInfo());

        Assert.True(await factory.TestConnectionAsync(None));
        var server = await factory.ServerAsync(None);

        Assert.Equal(6, server.Version!.Major);
        Assert.Equal(8, server.Version.Minor);
        Assert.Equal("default", server.Flavor);
    }

    [SkippableFact]
    public async Task The_snapshot_lists_an_open_index_with_its_columns_an_alias_and_no_closed_index()
    {
        await SearchTestServer.RequireLegacyAsync();
        await using var fx = SearchTestServer.LegacyFixtures();
        var index = await fx.CreateIndexAsync("schema", Properties);
        await fx.BulkAsync(index, ["""{"id":"a","n":1,"user":{"name":"x"},"title":"one"}"""]);
        var alias = await fx.CreateAliasAsync(index, "alias");
        var closed = await fx.CreateIndexAsync("closed", Properties);
        await fx.CloseIndexAsync(closed);

        var provider = SearchTestServer.Provider(SearchProvider.ElasticsearchId);
        await using var factory = SearchTestServer.Factory(SearchTestServer.LegacyInfo());
        var reader = provider.CreateMetadataReader(factory);
        var snapshot = await reader.LoadSnapshotAsync(Assert.Single(await reader.GetDatabasesAsync(None)), None);

        var table = Assert.Single(snapshot.Tables, t => t.Name == index);
        Assert.Equal(RelationKind.Table, table.Kind);
        Assert.Equal(
            [("id", "keyword"), ("n", "long"), ("title", "text"), ("title.keyword", "keyword"), ("user.name", "keyword")],
            snapshot.ColumnsOf(table.Id).Select(c => (c.Name, c.DataType)).OrderBy(c => c.Name, StringComparer.Ordinal));
        var view = Assert.Single(snapshot.Tables, t => t.Name == alias);
        Assert.Equal(RelationKind.View, view.Kind);
        Assert.Equal(
            snapshot.ColumnsOf(table.Id).Select(c => (c.Name, c.DataType)),
            snapshot.ColumnsOf(view.Id).Select(c => (c.Name, c.DataType)));
        Assert.DoesNotContain(snapshot.Tables, t => t.Name == closed);

        var sizes = await reader.GetRelationSizesAsync(None);
        Assert.Equal(1, Assert.Single(sizes, s => s.TableId == table.Id).EstimatedRows);
        Assert.DoesNotContain(sizes, s => s.TableId == SearchMetadataReader.StableId(closed));
    }

    [SkippableFact]
    public async Task Sql_pages_from_the_xpack_cursor_and_a_released_cursor_is_closed()
    {
        await SearchTestServer.RequireLegacyAsync();
        await using var fx = SearchTestServer.LegacyFixtures();
        var index = await fx.CreateIndexAsync("rows", """{"id":{"type":"keyword"},"n":{"type":"long"}}""");
        await fx.BulkAsync(index, Enumerable.Range(0, 5).Select(i => $$$"""{"id":"d{{{i}}}","n":{{{i}}}}"""));

        var provider = SearchTestServer.Provider(SearchProvider.ElasticsearchId);
        await using var factory = SearchTestServer.Factory(SearchTestServer.LegacyInfo());
        var executor = provider.CreateQueryExecutor(factory);

        var first = Assert.Single(await executor.ExecuteAsync($"select id, n from {index} order by n", new QueryOptions { MaxRows = 2 }, None));
        Assert.True(first.Success, first.Error?.Message);
        Assert.Equal([0L, 1L], first.Rows.Select(r => (long)r[1]!));
        Assert.NotNull(first.Continuation);

        var second = await executor.ExecuteContinuationAsync(first.Continuation!, 2, None);
        Assert.True(second.Success, second.Error?.Message);
        Assert.Equal([2L, 3L], second.Rows.Select(r => (long)r[1]!));
        Assert.NotNull(second.Continuation);

        await executor.ReleaseContinuationAsync(second.Continuation!, None);
        var after = await executor.ExecuteContinuationAsync(second.Continuation!, 2, None);

        Assert.False(after.Success);
        Assert.StartsWith("Elasticsearch no longer accepts this result's cursor", after.Error!.Message);
    }

    [SkippableFact]
    public async Task Esql_is_refused_naming_the_version_and_sql_still_runs_after_it_in_a_new_run()
    {
        await SearchTestServer.RequireLegacyAsync();
        var provider = SearchTestServer.Provider(SearchProvider.ElasticsearchId);
        await using var factory = SearchTestServer.Factory(SearchTestServer.LegacyInfo());
        var executor = provider.CreateQueryExecutor(factory);

        var refused = Assert.Single(await executor.ExecuteAsync("FROM anything | LIMIT 1", new QueryOptions(), None));
        var sql = Assert.Single(await executor.ExecuteAsync("SELECT 1 AS one", new QueryOptions(), None));

        Assert.False(refused.Success);
        Assert.StartsWith("ES|QL needs Elasticsearch 8.11 or later, and this server reports 6.8.", refused.Error!.Message);
        Assert.EndsWith("so the statement was not sent. Write it in Elasticsearch SQL instead.", refused.Error.Message);
        Assert.Equal(DbErrorKind.Unknown, provider.Classify(refused.Error));
        Assert.True(sql.Success, sql.Error?.Message);
        Assert.Equal(1, Convert.ToInt32(sql.Rows.Single()[0]));
    }
}
