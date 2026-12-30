---
paths:
  - "src/Bearing.Data/{Aws,DynamoDb}/**"
  - "src/Bearing.Sql/PartiQl*.cs"
  - "src/Bearing.Sessions/Scan*.cs"
  - "src/Bearing.App/Services/ScanConfirmation.cs"
  - "src/Bearing.App/Views/ConfirmScanDialog.cs"
  - "tests/**/{AwsConfigProfiles,ConfirmScan,DynamoDb,PartiQl,ScanConfirmation,ScanFacts,ScanGuard}*.cs"
  - "build/test-db-dynamodb.sh"
---

# DynamoDB (§1.9c, §5.1b)

## §1.9c — DynamoDB
- **No Bearing code reads, stores, prompts for or logs an AWS secret** (§1.1) — on DynamoDB and in the editor;
  OpenSearch's signer is the one exception (§1.9d). `CredentialKind.AwsProfile`: the
  resolver returns a credential with a null secret, nothing touches `ISecretStore`, the user is never prompted, and no
  Bearing code calls `GetCredentials`. **The AWS SDK does read the profile in Bearing's process**: a named profile when
  the factory builds the client (`CredentialProfileStoreChain` opens the config *and* credentials files, and a
  static-key profile's secret sits in the SDK's `AWSCredentials`); a blank profile's default chain on the first
  request. Never word this as "Bearing never touches the secret" or "never opens `~/.aws/credentials`" — say what the
  SDK does. Not found (`TryGetProfile`) and found-without-credentials are two sentences (`DynamoDbSignInProblem`).
  It is not `Integrated`, whose copy is about the OS identity. `IDbProvider.SupportsPasswordCredentials` false means
  the dialog offers no password box and neither password kind.
- Error text: a sign-in failure is classified `Authentication` and **built from the profile name alone** — it names
  `aws sso login --profile <name>`, never the SDK's own text — so no key, secret or token has a path into it. Every
  other SDK message is scrubbed of access-key ids and `secret=…` fragments (`DynamoDbErrors.Scrub`) before it is
  shown. `AccessDeniedException` is a privilege, not a sign-in failure.
- **Read-only is client-side only.** `EnforcesReadOnlyOnServer` is false: there is no DynamoDB session to make
  read-only (§1.9a's SQL Server case), so `WriteRefusal` is the whole of Bearing's guarantee and **an IAM policy
  without write actions is the boundary**; `ProviderTraits.WriteBoundary` says so in the editor. The write guard on
  PartiQL (`PartiQlDialect`, on the PostgreSQL lexer) treats `INSERT`/`UPDATE`/`DELETE` as writes and **every other
  lead verb except `SELECT` as risky**; a batch the lexer would read differently from DynamoDB is declined as a
  whole (unreadable / risky), never trusted. Widening only (§1.2).
- **The scan confirmation is accident prevention, not a boundary.** `ConnectionInfo.ConfirmFullScans` (default on,
  per connection, a typed field because it is a safety setting; client-side like `ManualCommit`, so not part of
  `SamePool`/`SameConnection`, and `ConnectionClipboard` round-trips it). A `SELECT` is `Keyed` (the `WHERE` pins the
  partition key of the table or index with `=`/`IN`), `FullScan`, or `Undetermined`; the lookup is bounded by
  `ScanGuard.Budget` (4 s) and **a missing fact is `Undetermined`, said as "could not check" — never as "this scans"**
  (§1.1). The prompt defaults to Cancel; Fetch all and Export ask again on a result confirmed as a scan. It is not
  cost control and not a guarantee — the boundary is an IAM policy (`dynamodb:FullTableScan` condition key).
- **An unfiltered scan's first page runs unasked** (user decision 2026-11-19): a `FullScan` of a readable target with
  **no `WHERE` at all** (`ScanTarget.HasWhere` false → `ScanVerdict.Unfiltered`, `ScanGuard.AsksBeforeRun` false)
  returns every item it evaluates, so one page reads about one page of items. Its result is still marked
  `IsFullScan`: Fetch all and Export ask. Any `WHERE` that misses the key, and every `Undetermined`, still asks (one
  page may evaluate 10 MB); a mixed batch asks naming only those. `HasWhere` defaults to true — a target nobody set
  never skips the prompt. The `bearing` command is unchanged: it still refuses an unfiltered scan.
- **The `bearing` command runs keyed reads only** (`SELECT` alone is in `ExternalReadVerbs`). Every `SELECT` is
  classified **whatever `ConfirmFullScans` says** — it is a question for the person at the keyboard and nobody is at
  this one. `FullScan` and `Undetermined` are refused (`ScanGuard.CliRefusal`), the refusal is logged (§1.11d), and a batch
  with more statements than scan targets fails closed as one that could not be checked. `query` returns the first page; `--out` follows the continuation
  (`--max-rows` caps it); `explain` is refused (`SupportsExplainPlan` false).
- **Plain HTTP is loopback-only.** `Options["Endpoint"]` accepts `https://` anywhere and `http://` only for
  `localhost`, `127.0.0.0/8` and `::1`: a signed request over plain HTTP elsewhere sends the signature and every item
  read. The rule lives in the factory, not the dialog, because `Options` travels in the shared `project.json` (§1.4).
  `SupportsTlsModes` is false — no TLS picker; never describe a DynamoDB connection as verified or unencrypted on
  the strength of a setting that is inert here.
- The paging token (`QueryResult.Continuation`) holds statement text and a server token: memory only, never logged,
  persisted or shown (§1.3, §5.1b).
- **The editor's profile list reads the AWS config file only — never the credentials file** (user decision
  2026-11-19). `AwsConfigProfiles` opens `AWS_CONFIG_FILE` or `~/.aws/config` (bounded at 1 MB, failures → empty
  list, contents never logged), parses it itself, and keeps **profile names and their `region`** — no other key's
  value. DO NOT switch to the SDK's listing APIs (`CredentialProfileStoreChain.ListProfiles`, `SharedCredentialsFile`,
  `NetSDKCredentialsFile`): they read `~/.aws/credentials` into Bearing's memory just to fill a list. (Connecting with
  a named profile does have the SDK read it — the line is the editor, not the process.) A profile only in the
  credentials file is not listed and stays typeable. Regions come from the SDK's built-in table (`AwsRegions`), no file or network.

## §5.1b — DynamoDB (`Bearing.Data/DynamoDb`)
Provider `dynamodb`, read through PartiQL `ExecuteStatement` over the AWS SDK for .NET — the one engine with no
connection, no password and no pool. Everything is behind `IDynamoDbApi` (the three calls Bearing makes:
`ExecuteStatement`, `ListTables`, `DescribeTable`), so the executor and reader are tested against a hand-rolled fake.
- Settings: region = `ConnectionInfo.Host` (required), AWS profile = `User` (blank = the SDK's default credential
  chain), `Options["Endpoint"]` for DynamoDB Local or a VPC endpoint. `https://` to any host; `http://` only for a
  loopback host (`localhost`, `127.0.0.0/8`, `::1`) — a refused setting fails the **connect** with its sentence, not
  the constructor. Loopback + blank profile signs with letters-only placeholder keys (DynamoDB Local rejects a hyphen
  in the key id); anything else is the SDK's. Secrets: §1.9c.
- Ids are derived, as MySQL's (§5.1a): a hash of the table name, re-hashed against the table list. One database,
  named after the region, with one schema named `""`; columns are the declared key attributes only (partition key
  ordinal 1, sort key 2; index-only keys follow, nullable), and `GetTableDetailsAsync` lists the indexes the
  snapshot's ordinals point at. `DescribeTable` is cached per session; a snapshot refresh forgets it.
- Attribute sample (`SampleAttributesAsync`, 2026-11-19): **only on a table's expand**, one `ExecuteStatement`
  with `Limit` 20 and no continuation, keys left out, rows marked `sampled` — a sample, never the schema. Refusals
  are typed (`AttributeSample.Refused`, scrubbed), only successes are cached until the next snapshot; it never feeds
  completion or the snapshot (the key ordinals drive the scan check). Other engines are **never asked**
  (`ProviderTraits.SamplesAttributes`, checked in the node and in `SchemaBrowser` before a reader is built — asking
  would connect, and a failure would hang "couldn't sample" under a table the catalog already described).
- **No `LIMIT`/`OFFSET`.** A read continues from DynamoDB's `NextToken`, carried opaquely in
  `QueryResult.Continuation` and handed back to `IQueryExecutor.ExecuteContinuationAsync`; `Truncated` means "a
  token remains", never a row count. The token holds statement text and a server token: **in memory only — never
  logged, persisted or shown** (§1.3), and decoding refuses anything but a token the class wrote.
- A page ends at the row cap, when DynamoDB sends no `NextToken`, or after 10 requests — whichever is first. A page
  cut short by the 10 says so in `Message`. Fetch all reads to the end with no request budget.
- **`Limit` only on a read without `WHERE`** (user decision 2026-11-19, PR #192 review; measured by
  `DynamoDbLiveTests.Limit_bounds_the_items_evaluated_not_the_items_returned`). `Limit` caps items *evaluated*, not
  returned. No `WHERE` (`PartiQlBatch.HasWhere` false): `Limit` = rows still wanted, the page is exact, and an
  unfiltered scan's first page reads about one page of items (§1.9c). Any `WHERE`: no `Limit`, each request evaluates
  up to 1 MB and returns every match, so a page can exceed the cap by one request's matches — **never drop them**,
  the token is past them. `ExecuteContinuationAsync` therefore promises *about* `maxRows`. Whoever must hold a cap
  trims and says truncated: `StreamRowsAsync` (exact), the `bearing` command's `--max-rows` (`BearingHost.Capped`,
  both export paths). The App shows the overshoot.
- Columns are fixed by the first page (§9.10): key attributes first, then the rest alphabetically — plus every name
  a plain projection lists (`PartiQlBatch.Projection`: one name per item, else null), so a filtered read whose first
  page is empty still gets its columns. `SELECT *` with an empty first page has nothing to name them from: key
  columns only, the rest in the overflow column (known limitation). A result that **continues** always ends with an
  `(other attributes)` JSON column — projections included — because a later page can bring an attribute the first
  did not show, or a value the first page's column type cannot hold; a result that fits one page never has it. A real
  attribute of that name pushes the overflow column to `(other attributes 2)` (`DynamoDbColumnLayout.OverflowName`).
- A continuation goes back only to the session that issued it: `ResultSetViewModel.SourceSession`, compared in
  `ContinuationPaging`; a set without one is never continued. Count is never offered on a token result
  (`ResultSetViewModel.CanCount`).
- Values: `S` text; `N` a decimal when every value in the column fits one exactly, else text; `BOOL`; `B` bytes;
  `M`, `L` and the sets as JSON text. A missing attribute and a DynamoDB `NULL` both read as null (a known
  limitation — keep them indistinguishable on purpose, never invent a difference).
- Never offered, and each answers "no" rather than an approximation: grid editing (`GridEditUnavailable`), manual
  commit and transactions (`SupportsManualCommit` false, `CreateTransactionScope` throws), counts and offset paging
  (`CountWrap`/`TryAppendPage` null), query plans, server activity, TLS modes, session time zone, `:name` variables,
  tunnels, SSH or AWS Session Manager (`SupportsTunnel` false: the Tunnel tab is hidden, and a tunnel a hand-edited project names is refused
  in `ConnectionFactoryBuilder.RouteAsync`, never routed).
  The timeout is a client-side cancel of the page read (the SQL Server arrangement, §1.9a).
