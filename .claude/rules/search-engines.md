---
paths:
  - "src/Bearing.Data/{Aws,Search}/**"
  - "src/Bearing.Sql/{SearchScan,ElasticsearchDialect,OpenSearchDialect}.cs"
  - "src/Bearing.App/Results/Continuation*.cs"
  - "tests/**/{AwsSigV4,Continuation,ElasticsearchDialect,OpenSearchDialect,Search}*.cs"
  - "build/test-db-search.sh"
---

# Elasticsearch / OpenSearch (§1.9d, §5.1c)

## §1.9d — Elasticsearch / OpenSearch
- **Transport is the typed `TlsMode`** (§1.4): `Disable` http; `Require` https accepting any certificate — **never
  call it verified**; `VerifyCa` trusted chain, host name unchecked; `VerifyFull` the platform's validation.
  `Prefer` is https under Require's rule and falls back to http **only on a TLS handshake failure** (not a refusal,
  timeout, HTTP error or certificate), settled by the first answered request. **The fallback never carries a secret
  off loopback** (PR #205 review): anyone on the path can make a handshake fail, and Basic puts the password itself
  on the wire (unlike Postgres' `prefer`, where SCRAM/md5 do not). With a password, an API key or an AWS profile and
  a non-loopback host the fallback is refused before any http request (`SearchConnectionFactory.RefusedFallback`,
  `SecretNoTlsSentence` / `AwsNoTlsSentence`); only `SearchAuthMethod.None` still falls back there. The sentence
  says the handshake failed, never why. `Disable` stays a choice — DO NOT widen the fallback. OS trust store only.
  **Redirects are never followed** (a 3xx is an error that says so). Port 0 is the default 9200; any other port outside 1–65535 fails
  the connect (`PortOutOfRangeSentence`), never replaced. A connect timeout (15 s, TCP + TLS) is the transport's
  sentence, never "canceled": `SearchTransportException` is terminal in `SearchErrors.Classify` / `ToQueryError`.
  Through an SSH tunnel the socket dials the loopback end but the request names the **real host** — certificate,
  SNI, `Host` and signature are the real server's (`IDbProvider.CreateConnectionFactory(…, TunnelEndpoint)`,
  `ITunnelHandle.Endpoint` — an SSH forward's or an AWS Session Manager session's, §1.13; the old host-rewriting
  `Route` is gone).
- **Sign-in is chosen by the credential kind and the Authentication field, never by whether a secret is present**
  (the dialog's Test hands over the password box whatever the kind): Basic; `Authorization: ApiKey <secret>` with no
  user (Elasticsearch, Authentication "API key"); no header when user and secret are both blank (`SearchAuthMethod.None`,
  so a 401 says the connection has no user or password, not that credentials were refused); `AwsProfile` is
  never Basic or ApiKey. The API key and the password live in `ISecretStore` like any password (§1.1). **A 401 with a
  `WWW-Authenticate` challenge is `Authentication`** (Elasticsearch sends one on every sign-in failure, measured on
  9.5.6); **a 401 without one did not ask for sign-in** (AWS refusing a path, #209): the server's scrubbed reason
  (`SearchErrors.NoChallengeError`, a top-level `Message` read too), code `HTTP 401`, `Unknown` — so no password
  prompt (`AuthRetry`). A server configured to send no challenge therefore gets that sentence, and no re-prompt,
  for a wrong password too (known consequence). 403 is a privilege. A saved change to how a pool signs in — the credential kind, Elasticsearch's
  Authentication, OpenSearch's Region (`ProviderTraits.PoolOptions`) — fails the App's `SamePool` and evicts the live
  pool (tree and schema kept); the other engines' `SamePool` is unchanged. Error text goes through `SearchErrors.Scrub` (`Authorization` values,
  tokens, `api_key=`/`password=`, URL user-info, SigV4 `Credential=`/`Signature=`, then DynamoDB's scrub).
- **AWS profile on OpenSearch (user decision 2026-11-21): Bearing's signer asks the AWS SDK for the resolved
  credentials on every request and signs with them in memory; they are never stored in a Bearing field, logged,
  shown or put in a message; sign-in errors are built from the profile name alone. This is the one place Bearing
  code holds an AWS secret — §1.9c's "no Bearing code calls `GetCredentials`" stays true for DynamoDB and for the
  editor.** (`AwsProfileCredentialSource` keeps the SDK's own credentials object; the keys it hands out live for one
  request in `AwsSigV4SearchAuth`.) Service `aoss` for a `.aoss.` / `.aoss-fips.` host, else `es`; region from
  `Options["Region"]`, else the host name, else the connect is refused. **No signed request over plain http off
  loopback** — `Disable`, or `Prefer` falling back, is refused for a non-loopback host before any http request.
- **Read-only is client-side only** (`EnforcesReadOnlyOnServer` false, §1.9a): `WriteRefusal` is Bearing's whole
  guarantee; the boundary is a role or API key (Elasticsearch), a role or IAM policy (OpenSearch) without write
  privileges (`ProviderTraits.WriteBoundary`). The write guard (`SearchScan.Describe`, each statement in its own
  language) flags OpenSearch `DELETE`, an ES|QL `INTO`, a PPL `ml`, `kmeans` or `ad` in a command position (fork
  branches included; `ml action='train'` stores a model — risky by the conservative default, never named a write,
  since Bearing cannot tell which call writes) and **any first word that is not a known read** — widening only
  (§1.2). A field or index merely named `ml` is not flagged. A statement with no code (a bare `;`) is not described.
- **The `bearing` command:** allow-lists Elasticsearch `SELECT SHOW DESCRIBE DESC FROM ROW TS`, OpenSearch `SELECT
  SHOW DESCRIBE SEARCH SOURCE INDEX`. Refused by name on top (`ExternalDeniedStatement`): ES|QL `COMPLETION`,
  `RERANK` (inference) and `INTO`; PPL `ml`, `kmeans`, `ad` and `rest` (also as a first word); any index name
  starting with `.` (bare, quoted or backticked — in ES|QL also `.7days`, which the lexer reads as a number and the
  server as a name, `Measured_17`; a string only where it names an index: the source, or after a pipe
  the operand of ES|QL `LOOKUP JOIN`, PPL `lookup` / `join` — `SearchScan.NamesAJoinedIndex`; a string in `WHERE` /
  `EVAL` or an `ENRICH` policy is not checked). Accident prevention, not a boundary (§1.11b). A dialect's own refusal sentence (one ending in `.`) is returned as written by
  `ExternalSqlPolicy`, never wrapped in the credentials sentence. `explain` is refused.
- The continuation (cursor + column layout) is memory-only — never logged, persisted or shown (§1.3). Closing one
  (§5.1c) builds no message and logs nothing, failure included; the App's release goes only to a session already
  live (never connects, never prompts), so a cursor with none, a cancelled `bearing` command's, and one at a process
  exit that outruns the release are left to expire on the server. The `bearing` command's close is a
  Bearing-originated request on a path that takes nothing but the cursor that connection opened — not a statement,
  so the allow-list (§1.11a) does not govern it and the query log does not record it. A later-page
  value that does not fit its column fails the page naming the column, its type and the **kind** of value ("a JSON
  array", "text", …) — never the value: that error reaches the query log through the command's exports, where
  literal redaction does not apply (`SearchValueMisfitException`). Server-authored error text (scrubbed) stays. Query-log
  redaction reads each statement in its own language (`SearchScan.RedactLiterals`: an ES|QL `"x"` is a string, an
  Elasticsearch SQL `"x"` a name).
- **Not verified against a real AWS domain, OpenSearch Serverless or Elastic Cloud** — SigV4 is tested against AWS's
  published vectors and loopback round trips; live tests run on Elasticsearch 9.5.6 / OpenSearch 3.10.0 containers.

## §5.1c — Elasticsearch / OpenSearch (`Bearing.Data/Search`)
Providers `elasticsearch` and `opensearch`, **query-only**, over one implementation (`SearchProvider`,
`SearchEngine`) on plain `HttpClient` + JSON — no client library, no package. Two ids because a provider is paired
with its dialect by id (`ProviderTraits`), and the two differ in quoting, endpoints, statement lists and sign-in.
Measured against Elasticsearch 9.5.6 and OpenSearch 3.10.0 containers (`SearchLiveTests`), and Elasticsearch 6.8.23
(`SearchLegacyLiveTests`). Security: §1.9d.
- **Versions (#209, user decision 2026-12-20): Elasticsearch 6.8 and later.** `GET /` is read once per factory
  (`SearchConnectionFactory.ServerAsync`, primed by the connection test; Elasticsearch only — OpenSearch is never
  asked and no `SearchServer` decision applies to it; the `status` filter, the typed-mapping guard and the 401 rule below are shared by both engines). Every decision is the pure `SearchServer`'s: below **6.8** refused naming the
  version (`SearchServerTooOldException`, at Test and before any reader/executor request); `_cat/indices` without
  `expand_wildcards` below **7.7** (it answers 400); mappings with `include_type_name=false` on **6.x** (else typed;
  sent on 6.x only — 8.0 removed it); SQL, its cursor and its close under **`/_xpack/sql`** on 6.x (`POST /_sql` is a
  405 there); **ES|QL refused unsent below 8.11**; **SQL refused unsent on an OSS build** (`build_flavor: oss`). An
  unknown version (an unreadable body, a `distribution` other than `elasticsearch`, a root answering 403/404/405 —
  kept — or another 4xx or a 401 without a challenge — asked again next call) is today's requests, never a refusal
  on a guess; a root answering 5xx/429 fails the call naming `GET /` (`RootUnreadSentence`) rather than guess the
  paths. The connection test's fresh root answer replaces a kept one. 7.0–7.6 were
  probed once (7.6.2), not in the live suite. No Open Distro SQL.
- **One door:** every request (executor, reader, Test) goes through `SearchConnectionFactory.SendAsync` — scheme,
  `Prefer`, redirects, 401 and signing live there; never hold the `HttpClient` around it. Answers cap at 64 MB
  (declared, chunked and decompressed bytes alike). Port 0 = 9200; any other port outside 1–65535 is refused.
- **Four endpoints:** Elasticsearch SQL `/_sql`, ES|QL `/_query`, OpenSearch SQL `/_plugins/_sql`, PPL
  `/_plugins/_ppl`. One statement per request, no trailing `;` (Elasticsearch answers 400 to one); a batch stops
  at its first failure; a bare `;` sends nothing but keeps its `StatementIndex`.
- **Language per statement, from its first word** (no tab mode): an unknown first word is piped when it has a
  top-level `|`, else SQL. Decided in `SearchScan` (`Sql`) **and** `SearchBatch` (`Data` may not reference `Sql`)
  — **two copies kept equal by `SearchScanParityTests`; change them together.** Block comments nest in
  Elasticsearch SQL and ES|QL, not in OpenSearch SQL or PPL (measured).
- **Paging is the server's SQL cursor**, in `QueryResult.Continuation` (`SearchContinuation`: engine, cursor, column
  layout — never the statement). Continuing sends **only the cursor**, to the endpoint that issued it; a rejected
  cursor is `CursorRejectedSentence`, nothing re-run. Elasticsearch asks `page_timeout` 5 m and pages every SQL
  shape. OpenSearch's cursor lifetime is a cluster setting (`plugins.sql.cursor.keep_alive`), and `fetch_size` is
  sent **only for a plain select** (`SearchBatch.IsPlainSelect`) — with it, other shapes go to the legacy engine,
  which mislabels types — so any other shape arrives whole, capped by `plugins.query.size_limit`, with no cursor
  and no Bearing notice. **The cut gives no signal (measured, `Measured_15…`):** with the limit at 5 over 30
  documents, SQL `LIMIT`/`DISTINCT`/`GROUP BY` and PPL `fields`/`stats` answer 5 rows with `total` = `size` = 5, no
  cursor and no warning — so nothing is said; never guess from a row count. ES|QL, PPL and cursor-less answers are returned **whole**, `Truncated` false: `MaxRows`
  is not applied (cutting would hide rows nothing can fetch again); a host that must cap trims and says so
  (`BearingHost.Capped`). Count is never offered.
- **A cursor nobody will read on is closed** (`IQueryExecutor.ReleaseContinuationAsync`, `/_sql/close`,
  `/_plugins/_sql/close`): best-effort and silent — one request through the one door (plus `GET /` when the server is not known yet, on its own 5 s bound; a failed one sends no close), own 5 s bound, never throws;
  the default member does nothing (DynamoDB). Closed: the cursor `StreamRowsAsync` holds when it stops early; the
cursors of a batch's earlier statements when `ExecuteAsync` ends by an exception (own clock; a batch that returns,
error included, hands them to the caller); every
  cursor the `bearing` command ends up holding (awaited before exit); in the App, the cursor of a result no tab
  holds any more (`Results/ContinuationReleases` — reachability over every tab, parked ones included, swept when a
  run settles, a page lands, a tab or project is removed and after Back; a zone's ✕, a zone taken into the pane, a
  script reload or a moved tab wait for the next sweep), and every tracked cursor at quit. A tab in transit to
  another project (`WorkspaceViewModel.Detach` … `Adopt`, in no tab list meanwhile) counts as holding its results
  (`WorkspaceContext.InTransit`, held strongly; the sweep walks `TabsHoldingResults`); it is not in `AllTabs`. The
  mover ends the transit on every path (`ExternalScripts.MoveToProjectAsync`'s `finally`): adopted, it already has;
  dropped (the target already shows the file) or thrown, it ends it and sweeps, so that tab's cursors go at once. The command releases after its clock stops and its log entry is written, never inside the timed
  span (`FollowContinuationsAsync` / `ContinuedRowsAsync` hand their tokens out). **Not closed:** with no
  live session (a release never connects or prompts — it expires on the server); a cancelled `bearing` command;
  a project switch, disconnect, eviction, lost tunnel or connection edit (the result stays on screen). Quit is an
  attempt, not a guarantee: `DisposeSessionsAsync` starts the releases while the sessions are live
  (`ContinuationReleases.StartReleasingAll`, swallowed if it throws) and then disposes every session **at once,
  without waiting** — no engine's cleanup waits on a close; one the disposal cuts off expires on the server. A released result has no token and is **cut short**, never complete (`ResultSetViewModel.TakeContinuation`
  → `IsCutShort`, §5.8): it still says more rows exist, cannot page, and export refuses it.
- **`QueryResult.Notice`, not `Message`:** the server's warnings (headers and body, each cut at 500 chars) go to
  `Notice`; the App's status line appends every distinct notice of the run, in result order (a continuation
  page's is not shown). The `bearing` command carries each result's as `notice` (trimmed, absent when blank —
  `CellValue.NoticeOf`) and an export's distinct page notices, continuation pages included, as `notices` (user
  decision 2026-11-21, §1.11e). `Message` stays null on every result with columns — on a
  continuing result both hosts read it as the request-budget note. An ES|QL answer with `is_partial: true` leads
  its `Notice` with `PartialAnswerSentence`; SQL and PPL answers are not read for `is_partial`. An error leads
  with its language (`ES|QL: …`), its `line:col` is the position, and the server's root cause is appended when it
  differs from the reason.
- **Values:** integers → `long`, `unsigned_long` → `decimal`, floats → `double`, `boolean`, text-likes (`keyword`,
  `text`, `ip`, `version`, `date_nanos`, …) → text, `binary` → bytes, `date`/`datetime`/`timestamp` → `DateTime`
  Utc (`DateOnly` when the first page holds dates only), `time` → `TimeOnly`; objects, arrays, geo, unknown → JSON
  text. **The first page fixes each column** (a misfit there makes it text); a later misfit **fails that page
  naming the column**, its type and the kind of value, never the value (§1.9d) — nothing altered or dropped. `field_multi_value_leniency` is never sent (it would pick one
  value of an array silently); Elasticsearch SQL's own array refusal is shown as it is.
- **Metadata:** one database named after the host, one schema `""`. `GET` `_cat/indices` (open only — the `status`
  column is always asked for and a row not `open` is left out, which is the whole filter before 7.7), `_alias`,
  `_data_stream` (400/404/405 = none), then `/*/_mapping` (64 MB ceiling; a stream takes its newest backing
  index's mapping). Indices and streams are tables, an alias is a view (Show definition = comment lines naming
  its targets). Dot-named indices, hidden/system streams and hidden aliases are **never listed** (still queryable
  by name). Columns = mapped fields flattened to dotted names (multi-fields included), no keys; a mapping that
  still arrives typed fails the read, never "no columns" (`SearchMappings.Fields`). Ids derived as
  MySQL's (`StableId`). Sizes from `store.size` / `docs.count`; a missing size gives no entry.
- **Quoting (measured):** Elasticsearch quotes any name that is not a plain lower-case word, or is a keyword, **whole**
  (`"user.name"`, `"logs-2026.11.21"` — a bare dotted or dashed index is a parse error; never per segment).
  OpenSearch leaves a dotted path of plain words bare and backticks the rest.
- **Withheld, each answering "no":** grid editing, manual commit and transactions, count and offset paging, query
  plans, the Activity panel, session time zone, `:name` variables and `@set` (a run with parameters sends
  nothing), Format SQL, table DDL, attribute samples. The timeout is a client-side cancel of the request (§1.9a).
  SQL statements complete through a borrowed rule set (Postgres on Elasticsearch, MySQL on OpenSearch); nothing
  completes inside ES|QL or PPL (`CompletesAt`). Toggle-comment writes `--`, which ES|QL and PPL don't read
  (known limitation).
