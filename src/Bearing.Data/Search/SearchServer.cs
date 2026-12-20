using System.Globalization;
using System.Text.Json;

namespace Bearing.Data.Search;

/// <summary>
/// What an Elasticsearch server says it is at <c>GET /</c> — <c>version.number</c> and <c>version.build_flavor</c> —
/// and every decision Bearing takes from it (issue #209). Pure, so each boundary is a unit test (§2.5); the factory
/// fetches and caches it (<see cref="SearchConnectionFactory.ServerAsync"/>).
/// <para>
/// <b>Elasticsearch only.</b> On OpenSearch nothing here changes a request: every decision answers what Bearing did
/// before this class existed, whatever the server reported.
/// </para>
/// <para>
/// <b>Unknown is not old (§1.1).</b> A root that is not served, not the JSON shape, or carries no readable
/// <c>version.number</c> is <see cref="Unknown"/>, and an unknown server gets today's requests — never a refusal on a
/// guess. What each version does was measured against 6.8.23 (default and OSS builds), 7.6.2, 9.5.6 and OpenSearch
/// 3.10.0 containers on 2026-12-20 (the spec's table): <c>_cat/indices</c> refuses <c>expand_wildcards</c> before
/// 7.7; a 6.x mapping nests a type level unless <c>include_type_name=false</c> is sent; 6.x serves SQL at
/// <c>/_xpack/sql</c> and answers <c>POST /_sql</c> with 405; ES|QL (<c>/_query</c>) arrived in 8.11; an OSS build
/// has no SQL at all.
/// </para>
/// </summary>
/// <param name="Version">The reported version, or null when the root said none Bearing could read.</param>
/// <param name="Flavor">The reported <c>build_flavor</c> (<c>default</c>, <c>oss</c>), or null when absent.</param>
internal sealed record SearchServer(Version? Version, string? Flavor)
{
    /// <summary>The oldest Elasticsearch Bearing works with.</summary>
    internal static readonly Version Floor = new(6, 8);

    /// <summary>The first release whose <c>_cat/indices</c> takes <c>expand_wildcards</c> (elastic/elasticsearch#53248; 7.6.2 measured refusing it, 9.5.6 taking it, 7.7 itself not probed).</summary>
    internal static readonly Version CatExpandsWildcards = new(7, 7);

    /// <summary>The first release with ES|QL.</summary>
    internal static readonly Version EsqlSince = new(8, 11);

    /// <summary>The flavor of a build without X-Pack — and so without Elasticsearch SQL.</summary>
    internal const string OssFlavor = "oss";

    /// <summary>A root that said nothing readable: every decision is the one Bearing took before it read versions.</summary>
    public static SearchServer Unknown { get; } = new(null, null);

    /// <summary>
    /// The version and flavor in a <c>GET /</c> body. Anything that is not the JSON shape — not JSON, no
    /// <c>version</c> object, a <c>number</c> that does not start with <c>major.minor</c> — leaves that part null;
    /// it never throws. A suffix (<c>8.12.0-SNAPSHOT</c>) is ignored.
    /// </summary>
    public static SearchServer Parse(byte[] body)
    {
        try
        {
            using var document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 16 });
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("version", out var version)
                || version.ValueKind != JsonValueKind.Object)
            {
                return Unknown;
            }

            // A server that names another distribution (OpenSearch reports "opensearch") is not an Elasticsearch whose
            // version these decisions are about: its number is not read, so nothing is refused or re-routed on it.
            var distribution = Text(version, "distribution");
            var number = distribution is null || string.Equals(distribution, "elasticsearch", StringComparison.OrdinalIgnoreCase)
                ? VersionOf(Text(version, "number"))
                : null;

            return new SearchServer(number, Text(version, "build_flavor"));
        }
        catch (JsonException)
        {
            return Unknown;
        }
    }

    /// <summary><c>major.minor[.patch]</c> from the start of <paramref name="number"/>, or null.</summary>
    internal static Version? VersionOf(string? number)
    {
        if (string.IsNullOrWhiteSpace(number)) return null;

        var parts = new List<int>(3);
        foreach (var part in number.Trim().Split('.', 3))
        {
            var digits = new string(part.TakeWhile(char.IsAsciiDigit).ToArray());
            if (digits.Length == 0 || !int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var value))
            {
                break;
            }

            parts.Add(value);
            if (digits.Length != part.Length) break;
        }

        return parts.Count switch
        {
            >= 3 => new Version(parts[0], parts[1], parts[2]),
            2 => new Version(parts[0], parts[1]),
            _ => null,
        };
    }

    /// <summary>The version as the server wrote its parts (<c>6.8.23</c>), for sentences.</summary>
    internal string VersionText => Version?.ToString() ?? "an unknown version";

    private bool IsElasticsearchBelow(SearchEngine engine, Version version)
        => engine == SearchEngine.Elasticsearch && Version is { } reported && reported < version;

    /// <summary>The sentence a server below <see cref="Floor"/> is refused with, or null when it is not refused.</summary>
    public string? RefusalSentence(SearchEngine engine)
        => IsElasticsearchBelow(engine, Floor)
            ? $"This server reports Elasticsearch {VersionText}. Bearing works with Elasticsearch {Floor} and later."
            : null;

    /// <summary>Whether <c>_cat/indices</c> takes <c>expand_wildcards</c>: not before 7.7 (it answers 400).</summary>
    public bool ExpandsWildcardsOnCat(SearchEngine engine) => !IsElasticsearchBelow(engine, CatExpandsWildcards);

    /// <summary>Whether a get-mapping request needs <c>include_type_name=false</c> to be answered without a type level:
    /// on 6.x. Never sent elsewhere — 8.0 removed the parameter (per its release notes; not probed here).</summary>
    public bool NeedsTypelessMappings(SearchEngine engine)
        => engine == SearchEngine.Elasticsearch && Version is { Major: 6 };

    /// <summary>Whether Elasticsearch SQL is served at <c>/_xpack/sql</c> rather than <c>/_sql</c>: on 6.x.</summary>
    public bool ServesSqlUnderXpack(SearchEngine engine)
        => engine == SearchEngine.Elasticsearch && Version is { Major: 6 };

    /// <summary>
    /// The sentence an Elasticsearch SQL statement is refused with before it is sent, or null: an OSS build has no
    /// SQL, and would answer the request as one for an index named <c>_xpack</c> or <c>_sql</c> (measured).
    /// </summary>
    public string? SqlUnavailableSentence(SearchEngine engine)
        => engine == SearchEngine.Elasticsearch && string.Equals(Flavor, OssFlavor, StringComparison.OrdinalIgnoreCase)
            ? $"This server reports the OSS build of Elasticsearch {VersionText} (build flavor \"oss\"), which has no "
              + "Elasticsearch SQL, so the statement was not sent."
            : null;

    /// <summary>The sentence an ES|QL statement is refused with before it is sent, or null: ES|QL arrived in 8.11, and
    /// an older server answers <c>/_query</c> with a 405 that names an HTTP method (measured on 6.8). Elasticsearch
    /// SQL is offered instead only where the server has it.</summary>
    public string? EsqlUnavailableSentence(SearchEngine engine)
        => IsElasticsearchBelow(engine, EsqlSince)
            ? $"ES|QL needs Elasticsearch {EsqlSince} or later, and this server reports {VersionText}, so the statement "
              + "was not sent." + (SqlUnavailableSentence(engine) is null ? " Write it in Elasticsearch SQL instead." : "")
            : null;

    private static string? Text(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
           && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()!.Trim()
            : null;
}
