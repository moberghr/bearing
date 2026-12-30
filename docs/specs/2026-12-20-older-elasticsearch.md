# Elasticsearch 6.8 – 7.x, and a 401 that is not a sign-in challenge

Issue #209, on `fix/older-elasticsearch-support`. Scope: `behavior-change` (no Core contract; Data/Search only, plus
the test containers and docs). Spec mode: standard. Decided with the user on 2026-12-20: **state a floor (6.8) and
refuse below it; support the 6.8–7.x catalog and X-Pack SQL; no Open Distro SQL.**

## Problem

The Search providers were measured against Elasticsearch 9.5.6 and OpenSearch 3.10.0 only, and nothing reads the
server's version. An older Elasticsearch meets the differences one call at a time, with sentences that name the
wrong cause:

1. `_cat/indices?…&expand_wildcards=open` is a 400 before 7.7.
2. A 6.x get-mapping answer nests a type level, so every index would list no columns, silently.
3. Elasticsearch SQL is at `/_xpack/sql` on 6.x. `POST /_sql` reads `_sql` as an index name and answers 405.
4. ES|QL (`/_query`) does not exist before 8.11. Before that, the server answers a misleading 405.
5. An OSS-build server has no Elasticsearch SQL at all. It answers "Invalid index name [_xpack]".
6. Any 401 is given the sign-in sentence and classified `Authentication`, which makes `AuthRetry` prompt for a
   password. AWS answers a blocked path with `401 {"Message":"Your request: '/_sql' is not allowed."}` and no
   challenge, and no password will fix that.

## Measured (2026-12-20, containers)

| Probe | 6.8.23 (default) | 6.8.23 (oss) | 7.6.2 | 9.5.6 | OS 3.10.0 |
|---|---|---|---|---|---|
| `_cat/indices?…&expand_wildcards=open` | 400 unrecognized parameter | — | 400 | 200 | 200 |
| `_cat/indices?h=index,status,…` (no param) | 200, closed listed `status:"close"` | — | same | same | same |
| `/*/_mapping?expand_wildcards=open` | 200, **typed** `mappings._doc.properties` | — | 200 typeless | 200 | 200 |
| `…&include_type_name=false` | 200, typeless | — | 200 typeless | (not sent) | (not sent) |
| `_alias` | 200, same shape | — | same | | |
| `_data_stream` | 400 (already "none") | — | 400 | | |
| `POST /_sql` | 405 | 405 | 200 | 200 | |
| `POST /_xpack/sql` (fetch_size, page_timeout) | 200, cursor pages | 400 invalid index `_xpack` | 200 | | |
| `POST /_xpack/sql/close` | 200 `{"succeeded":true}` | | | | |
| SQL parse error | 400 `parsing_exception`, `line 1:1:` | | | | |
| `POST /_query` (ES\|QL) | 405 | | | | |
| `GET /` `version.build_flavor` | `default` | `oss` | | `default` | (`distribution: opensearch`) |
| 401 (no creds / wrong password / bad API key) | | | | `WWW-Authenticate: Basic…, Bearer…, ApiKey` on all three | |

Not measured: an AWS domain (its 401 is quoted from the user's report, not reproduced), and whether AWS reports
`build_flavor: oss` on its 6.8 OSS domains.

## Design

### D1 — `SearchServer`: what `GET /` says (new, pure)

`src/Bearing.Data/Search/SearchServer.cs`: `SearchServer(Version? Version, string? Flavor)`, with
`SearchServer.Unknown` meaning "the root said nothing readable" (not served, a 2xx that isn't the JSON shape, no
`version.number`). `Parse(byte[])` reads `version.number` (leading `major.minor[.patch]`, a suffix such as
`-SNAPSHOT` ignored) and `version.build_flavor`. Every decision is a pure function of the engine and the server,
and **applies to Elasticsearch only**. On OpenSearch every answer is today's.

| Decision | Rule (Elasticsearch, version known) | Unknown version |
|---|---|---|
| `RefusalSentence` | below **6.8** → "This server reports Elasticsearch {v}. Bearing works with Elasticsearch 6.8 and later." | none |
| `ExpandsWildcardsOnCat` | false below 7.7 | true |
| `TypelessMappingsParameter` | `include_type_name=false` on 6.x | none |
| SQL path | `/_xpack/sql` (close `/_xpack/sql/close`) on 6.x | `/_sql` |
| `SqlUnavailableSentence` | flavor `oss` (any version) → no Elasticsearch SQL, statement not sent | none |
| `EsqlUnavailableSentence` | below **8.11** → ES\|QL needs 8.11, statement not sent | none |

Unknown keeps today's behaviour, so a server whose root says nothing is not refused on a guess (§1.1).

### D2 — The factory reads the server once

`SearchConnectionFactory.ServerAsync(ct)` returns the cached `SearchServer`. The first call sends `GET /` through
the one door. A 2xx is parsed. A root this caller is not served is `Unknown`. That's kept for 403/404/405, which
describe the server. It's asked again for any other 4xx, and for a 401 without a challenge, which may recover. A
5xx/429 root throws `RootUnreadSentence`, so paths aren't chosen on a guess. A challenged 401 and a transport
failure throw as for any request. Nothing that threw is cached, and two first calls may both send `GET /`
(harmless). On OpenSearch nothing is sent. *(Amended 2026-12-20 from review: 5xx/429 throw; 401 and other 4xx
not kept; the test's fresh answer replaces a kept one; a `distribution` other than `elasticsearch` has no version.)*

`TestConnectionAsync` (the session's connect and the dialog's Test) primes the same cache from the `GET /` it
already sends, then refuses below the floor with `SearchServerTooOldException` (its sentence). That's classified
`Unknown`, so it's not a sign-in failure. The schema browser's reader is built without a test, so the reader and
the executor call `ServerAsync` and refuse the same way. After a session's connect, that costs no request.

### D3 — A 401 without a challenge is not a sign-in failure

- `SearchResponse` gains `Challenged`: the answer carried a `WWW-Authenticate` header (`HttpSearchApi`). It
  defaults to false.
- `Judge`: a 401 **with** a challenge keeps today's `SearchSignInException` and sentence (`Authentication`). A 401
  **without** one throws `SearchServerException(401, …)` with
  `NoChallengeError`: "{Engine} answered HTTP 401 without asking for sign-in, so different credentials may
  not help. It said: {reason}". The reason is the server's, scrubbed. Its code is `HTTP 401`,
  classified `Unknown`, so `AuthRetry` does not prompt.
- `SearchErrors.ReadEnvelope` reads a top-level string `Message` / `message` as the reason when there is no
  `error`. That's AWS's shape, and it beats a raw JSON excerpt.
- Consequence, stated in the rules: a server configured not to send a challenge (OpenSearch security with
  `challenge: false`) now gets this sentence for a wrong password, instead of the sign-in one, and no re-prompt.

### D4 — Catalog paths by version

- `_cat/indices` always asks for `h=index,status,docs.count,store.size`, and adds `&expand_wildcards=open` only
  when `ExpandsWildcardsOnCat`. `ParseIndices` leaves out a row whose `status` is present and not `open`. That's
  the same answer as the parameter, measured on every version above. A row without `status` is kept, as today.
- `/*/_mapping?expand_wildcards=open` adds `&include_type_name=false` on 6.x.
- **A typed shape is never read as "no columns":** `SearchMappings.Fields` throws (→ the reader's "could not read
  as the expected JSON" sentence) when `mappings` has no `properties` but a member other than `_meta` is an
  object holding `properties`.

### D5 — Endpoints by version; refusals before sending

- `SearchEndpoint` gains `ClosePath`. `SearchProtocol.EndpointFor(engine, language, server)` gives Elasticsearch
  SQL `/_xpack/sql?format=json` + `/_xpack/sql/close` on 6.x. `ClosePath(endpoint)` reads the field.
- `SearchContinuation.Endpoint` goes away. The executor resolves a token's endpoint through the factory's server,
  the same session that issued it (§5.8), so the cursor goes back to the path that issued it. The token format is
  unchanged.
- `SearchQueryExecutor`: each statement checks the floor first, then the per-language refusal (OSS SQL, ES|QL
  below 8.11). A refused statement is a failed result with the sentence, and nothing is sent. The batch stops
  there, as at any failure. `StreamRowsAsync` throws the same sentence (`NotSupportedException`; below the floor `SearchServerTooOldException`).

### D6 — Containers and live tests

- `build/test-db-search.sh` gains `bearing-elasticsearch6-test` (`elasticsearch:6.8.23`, default flavor, security
  off) on **19203**, `-Xmx512m`. `SearchTestServer.LegacyEndpoint` reads `BEARING_TEST_ELASTICSEARCH6_ENDPOINT`.
  The CI comment's heap figure is updated.
- New `SearchLegacyLiveTests`: connect and test, snapshot (open index with dotted and multi-field columns,
  alias as view, closed index absent, no streams), SQL pages through the cursor, a released cursor is closed,
  ES|QL refused with the sentence. `SearchLiveTests` gains a closed index that is not listed (both engines).
- 7.0–7.6 are covered by the D1 unit tests and the one 7.6.2 probe above, not by a live container.

## Success criteria

| ID | Criterion | Verification |
|---|---|---|
| SC1 | `SearchServer.Parse` reads number/flavor; every D1 decision at its boundaries (6.7/6.8, 7.6/7.7, 8.10/8.11, oss, unknown, OpenSearch unaffected) | `SearchServerTests` |
| SC2 | Test refuses < 6.8 with the version sentence, not `Authentication`; the cache is primed by Test; `ServerAsync` sends `GET /` once; 403/404/405 root → Unknown | `SearchConnectionFactoryTests` |
| SC3 | 401 with a challenge = sign-in as today; without = `NoChallengeSentence` with AWS's `Message`, classified Unknown; over the real transport the header is read | `SearchConnectionFactoryTests`, `SearchErrorsTests` |
| SC4 | Reader: paths per version; closed rows left out; typed shape is an error, not empty columns | `SearchMetadataReaderTests`, `SearchMappingsTests` |
| SC5 | Executor: 6.x SQL to `/_xpack/sql`, continuation and close to the issuing path; OSS SQL and ES\|QL < 8.11 refused unsent; floor refused unsent | `SearchProtocolTests`, `SearchQueryExecutorTests` |
| SC6 | Live on 6.8.23: snapshot, paging, close, ES\|QL refusal; closed index absent on 9.5.6 and 3.10.0 | `SearchLegacyLiveTests`, `SearchLiveTests`: 0 skipped |
| SC7 | Rules and README say the floor, the 401 rule and what was measured | grep §5.1c, §1.9d, §4.2, README |
| SC8 | Full suite green | `dotnet test` |

## Out of scope

Open Distro SQL (`/_opendistro/_sql`), an Elasticsearch connection to an OpenSearch server or the reverse, 7.x in
CI, a server version shown in the UI, and the AWS OSS domain's SQL (a 6.8 OSS domain gets the OSS sentence if it
reports `oss`, else the honest 401/400 the server sends).

## Risks

- An Elasticsearch index created in 5.x and still on 6.8 with several types: `include_type_name=false` then fails
  that read, with the call named. It's not silent.
- A proxy that rewrites `GET /` (or a fake `version.number`) steers the decisions. Accepted: Bearing goes by what
  the server says it is.
- Without a challenge, no re-prompt (D3's consequence).
