using System.Text;
using Bearing.Data.Search;
using Xunit;

namespace Bearing.Data.Tests;

/// <summary>
/// What a server's <c>GET /</c> says and every decision Bearing takes from it (#209, SC1): the floor at 6.8, the
/// <c>_cat/indices</c> parameter from 7.7, typeless mappings and <c>/_xpack/sql</c> on 6.x, ES|QL from 8.11, no SQL on
/// an OSS build — each at its boundary. An unknown server and every OpenSearch server get what Bearing did before.
/// Pure — no server (§2.5). The root bodies are the measured containers' (2026-12-20), trimmed.
/// </summary>
public class SearchServerTests
{
    private const string Es68Default = """
        {"name":"grW_g8w","cluster_name":"docker-cluster","version":{"number":"6.8.23","build_flavor":"default",
         "build_type":"docker","lucene_version":"7.7.3"},"tagline":"You Know, for Search"}
        """;

    private const string Es68Oss = """
        {"name":"yUahEyx","version":{"number":"6.8.23","build_flavor":"oss","build_type":"docker"},"tagline":"You Know, for Search"}
        """;

    private const string OpenSearch3 = """
        {"name":"n","version":{"distribution":"opensearch","number":"3.10.0","build_type":"tar"},"tagline":"The OpenSearch Project: https://opensearch.org/"}
        """;

    [Fact]
    public void The_root_of_a_measured_6_8_server_reads_as_version_and_flavor()
    {
        var server = SearchServer.Parse(Utf8(Es68Default));

        Assert.Equal(new Version(6, 8, 23), server.Version);
        Assert.Equal("default", server.Flavor);
        Assert.Equal("oss", SearchServer.Parse(Utf8(Es68Oss)).Flavor);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"tagline":"You Know, for Search"}""")]
    [InlineData("""{"version":"6.8.23"}""")]
    [InlineData("""{"version":{"number":""}}""")]
    [InlineData("""{"version":{"number":"seven"}}""")]
    [InlineData("""{"version":{"number":"7"}}""")]
    [InlineData("""{"version":{"number":6.8}}""")]
    public void A_root_bearing_cannot_read_is_unknown_and_never_throws(string body)
    {
        var server = SearchServer.Parse(Utf8(body));

        Assert.Null(server.Version);
    }

    /// <summary>The Elasticsearch provider pointed at an OpenSearch server: its number is not an Elasticsearch version,
    /// so nothing is refused or re-routed on it (an OpenSearch 2.19 is not "Elasticsearch 2.19").</summary>
    [Theory]
    [InlineData("opensearch")]
    [InlineData("OpenSearch")]
    public void A_root_naming_another_distribution_has_no_version_bearing_reads(string distribution)
    {
        var server = SearchServer.Parse(Utf8($$$"""{"version":{"distribution":"{{{distribution}}}","number":"2.19.0"}}"""));

        Assert.Null(server.Version);
        Assert.Null(server.RefusalSentence(SearchEngine.Elasticsearch));
        Assert.Equal(new Version(9, 5, 6),
            SearchServer.Parse(Utf8("""{"version":{"distribution":"elasticsearch","number":"9.5.6"}}""")).Version);
    }

    [Theory]
    [InlineData("6.8", false)]
    [InlineData("6.7", true)]
    public void A_two_part_number_at_the_floor_is_read_as_such(string number, bool refused)
        => Assert.Equal(refused, SearchServer.Parse(Utf8($$$"""{"version":{"number":"{{{number}}}"}}""")).RefusalSentence(SearchEngine.Elasticsearch) is not null);

    [Fact]
    public void The_oss_flavor_is_matched_whatever_its_case_and_whatever_the_version()
    {
        var upper = SearchServer.Parse(Utf8("""{"version":{"number":"7.10.2","build_flavor":"OSS"}}"""));
        var unknownVersion = SearchServer.Parse(Utf8("""{"version":{"number":"x","build_flavor":"oss"}}"""));

        Assert.NotNull(upper.SqlUnavailableSentence(SearchEngine.Elasticsearch));
        Assert.Equal(
            "This server reports the OSS build of Elasticsearch an unknown version (build flavor \"oss\"), which has no "
            + "Elasticsearch SQL, so the statement was not sent.",
            unknownVersion.SqlUnavailableSentence(SearchEngine.Elasticsearch));
    }

    [Theory]
    [InlineData("6.8.23", "6.8.23")]
    [InlineData("8.12.0-SNAPSHOT", "8.12.0")]
    [InlineData("7.10", "7.10")]
    [InlineData(" 9.5.6 ", "9.5.6")]
    [InlineData("8.11.0.1", "8.11.0")]
    public void The_version_is_read_from_the_start_of_the_number(string number, string expected)
        => Assert.Equal(Version.Parse(expected), SearchServer.VersionOf(number));

    [Theory]
    [InlineData("6.7.2", true)]
    [InlineData("5.6.16", true)]
    [InlineData("6.8.0", false)]
    [InlineData("6.8.23", false)]
    [InlineData("9.5.6", false)]
    public void Elasticsearch_below_6_8_is_refused_naming_the_version(string number, bool refused)
    {
        var sentence = Server(number).RefusalSentence(SearchEngine.Elasticsearch);

        if (refused)
        {
            Assert.Equal(
                $"This server reports Elasticsearch {number}. Bearing works with Elasticsearch 6.8 and later.", sentence);
        }
        else
        {
            Assert.Null(sentence);
        }
    }

    [Theory]
    [InlineData("6.8.23", false)]
    [InlineData("7.6.2", false)]
    [InlineData("7.7.0", true)]
    [InlineData("9.5.6", true)]
    public void Cat_indices_takes_expand_wildcards_from_7_7(string number, bool expands)
        => Assert.Equal(expands, Server(number).ExpandsWildcardsOnCat(SearchEngine.Elasticsearch));

    [Theory]
    [InlineData("6.8.23", true)]
    [InlineData("7.0.0", false)]
    [InlineData("8.0.0", false)]
    public void Typeless_mappings_and_xpack_sql_are_for_6_x_only(string number, bool six)
    {
        Assert.Equal(six, Server(number).NeedsTypelessMappings(SearchEngine.Elasticsearch));
        Assert.Equal(six, Server(number).ServesSqlUnderXpack(SearchEngine.Elasticsearch));
    }

    [Theory]
    [InlineData("8.10.4", true)]
    [InlineData("8.11.0", false)]
    [InlineData("9.5.6", false)]
    public void Esql_is_refused_below_8_11_and_offers_sql_where_the_server_has_it(string number, bool refused)
    {
        var sentence = Server(number).EsqlUnavailableSentence(SearchEngine.Elasticsearch);

        if (refused)
        {
            Assert.Equal(
                $"ES|QL needs Elasticsearch 8.11 or later, and this server reports {number}, so the statement was not "
                + "sent. Write it in Elasticsearch SQL instead.",
                sentence);
        }
        else
        {
            Assert.Null(sentence);
        }
    }

    [Fact]
    public void An_oss_build_has_no_sql_and_its_esql_refusal_does_not_offer_any()
    {
        var oss = SearchServer.Parse(Utf8(Es68Oss));

        Assert.Equal(
            "This server reports the OSS build of Elasticsearch 6.8.23 (build flavor \"oss\"), which has no "
            + "Elasticsearch SQL, so the statement was not sent.",
            oss.SqlUnavailableSentence(SearchEngine.Elasticsearch));
        Assert.EndsWith("so the statement was not sent.", oss.EsqlUnavailableSentence(SearchEngine.Elasticsearch));
        Assert.Null(SearchServer.Parse(Utf8(Es68Default)).SqlUnavailableSentence(SearchEngine.Elasticsearch));
    }

    [Fact]
    public void An_unknown_server_gets_what_bearing_did_before_it_read_versions()
    {
        var unknown = SearchServer.Unknown;
        var engine = SearchEngine.Elasticsearch;

        Assert.Null(unknown.RefusalSentence(engine));
        Assert.True(unknown.ExpandsWildcardsOnCat(engine));
        Assert.False(unknown.NeedsTypelessMappings(engine));
        Assert.False(unknown.ServesSqlUnderXpack(engine));
        Assert.Null(unknown.SqlUnavailableSentence(engine));
        Assert.Null(unknown.EsqlUnavailableSentence(engine));
    }

    [Theory]
    [InlineData("6.8.23", "oss")]
    [InlineData("1.3.0", null)]
    public void On_opensearch_no_report_changes_a_request(string number, string? flavor)
    {
        var server = new SearchServer(Version.Parse(number), flavor);
        var engine = SearchEngine.OpenSearch;

        Assert.Null(server.RefusalSentence(engine));
        Assert.True(server.ExpandsWildcardsOnCat(engine));
        Assert.False(server.NeedsTypelessMappings(engine));
        Assert.False(server.ServesSqlUnderXpack(engine));
        Assert.Null(server.SqlUnavailableSentence(engine));
        Assert.Null(server.EsqlUnavailableSentence(engine));
        // An OpenSearch root names its distribution, so its number is not read as an Elasticsearch version.
        Assert.Null(SearchServer.Parse(Utf8(OpenSearch3)).Version);
    }

    private static SearchServer Server(string number) => new(Version.Parse(number), "default");

    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);
}
