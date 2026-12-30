# Security Rules (§1.x)

Local desktop tool that stores DB credentials and runs user SQL against real servers.
Shared checklist: `.claude/references/security-checklist.md`.

**Recurring principle (§1.1's rule):** never assert a cause, guarantee or arrangement nobody checked — in
code, UI text, docs or refusal messages. "Not visible", "refused" and "none" are different answers; keep
absences typed.

## §1.1 — Secrets
- NEVER log, print, or write passwords to disk outside `ISecretStore`. Only the three OS stores store
  anything (`SecretToolSecretStore`, `WindowsCredentialSecretStore`, `MacKeychainSecretStore`).
- No keychain → `NoSecretStore`: `SetPasswordAsync` throws `SecretStorageRefusedException`, reads return
  null, the password is held in memory for the session. **No on-disk fallback, and DO NOT add one.**
- Surface the posture (`SecretStorageSecure` in the status bar, the dialog's amber block). The warning says
  the keychain **couldn't be reached** and shows `ISecretStore.UnavailableReason` — never a guessed cause.

## §1.2 — Write guard
- `Bearing.Sql.WriteGuard` flags DML/DDL and data-modifying CTEs on `RequireWriteConfirmation` connections.
- Lexer-based and conservative. Widening is allowed; narrowing what counts as risky needs a test and an
  argument.

## §1.3 — Query log
- `SqliteQueryLog`, retention `QueryLogRetentionDays` (default 180, ≤0 = forever). No PII beyond the SQL.
- Starred entries (#111) are exempt from the prune. Stars live in `query_log_star` (v6), never as a column on
  `query_log` — logged rows stay append-only. A star the store refused is taken back on screen, never left.
- Literal redaction (`QueryLogRedactLiterals`, `SqlRedactor`) is **opt-in, default off** — never assume a
  log is sanitized. It runs in `Append`; a redactor that throws stores `(redaction failed)`, never the
  verbatim SQL. It reaches the store as `Func<string,string,string>` — (provider id, SQL), so each engine's
  SQL is redacted by its own lexer (`Persistence` may not reference `Sql`).
- MySQL redaction (`MySqlLiterals.RedactLiterals`) reads a statement holding a backslash twice — default and
  `NO_BACKSLASH_ESCAPES` — and redacts every span either reading calls a literal (merged; shape gives way).
- Files (incl. `-wal`/`-shm`) are narrowed to the owner on start (`LocalFilePermissions.HardenDatabase`),
  best-effort. No encryption at rest (it would need a user-supplied key — a new design, see §1.1).

### §1.3a — `:name` variables are bound, and their values follow redaction (#103)
- Values are **driver parameters** (`@bearing_<name>`, `SqlVariables.Parameterize`), never spliced into the
  text. DO NOT reintroduce substitution: a value must never change what the statement says.
- `@set name = value` lines (`ScriptDirectives`) are client-side, found by each dialect's lexer, and removed
  before sending. A `@set` governs only references **below** it: nearest line in the run, else the last one above
  the run (`RunScope.Preamble`), else the prompt. One name can bind several values in a run, one slot and
  placeholder each (`VariableRun.Plan`, `@bearing_id__2`).
- Every run with variables shows all its values (`VariablesDialog`); `@set` ones are prefilled and marked, and an
  edit overrides for that run only.
- A blank value is **missing**, never empty text: nothing runs (`ScriptDirectives.IsGiven`,
  `VariableRun.FirstMissing`). `''` is empty text, `null` is NULL. `@set x =` is removed but governs nothing.
- `StatementSplitter.Split(dialect, …)` blanks `@set` lines first, so they belong to no statement.
- The log stores the SQL **with placeholders**, its own `@set` lines rewritten to the values used, and the values
  from outside the run in `parameters` (v5). With redaction on, the log drops `parameters` at its boundary like
  literals (`SqliteQueryLog.Redacted`) — keep the two together.
- Every later trip for a result (page, count, fetch-all, export) re-sends `ResultSetViewModel.SourceParameters`.

## §1.4 — Connections / TLS
- Transport security is `ConnectionInfo.Tls` (`TlsMode`); `sslmode` is **reserved** in
  `PostgresConnectionString` so the options bag can't outrank the field. `TlsPolicy` resolves it (legacy bag
  value only while the field is untouched); new non-loopback connections default to requiring encryption.
- `Require` encrypts but accepts any certificate — never describe it as verified; don't collapse modes to a
  bool. Never hardcode credentials or disable cert validation.

## §1.5 — Write confirmation row counts
`UpdateDeleteTarget.TryReduce` + `ExecutionViewModel.CountRowImpactsAsync`. Three refusals, each a bug if
removed:
- Never **connects** — only `Sessions.TryGet`. No live session → no numbers.
- Never **blocks** — `CountTimeout` 2 s / `CountBudget` 4 s via linked CTS; a miss is `RowImpact.Uncounted`.
- Never **guesses** — declines multi-table forms, data-modifying CTEs, placeholders, anything it can't
  flatten.
- Three distinguishable states: a number, **every row** (no `WHERE`), *could not count*. Multi-write batches
  carry `ImpactCaveat`.
- The count query is `select * from <target>` (with alias) wrapped by `CountAsync` — not `count(*)`.

## §1.5a
`TryReduce` declines a `WHERE` with nothing after it — `delete from t where` is not "every row".

## §1.6 — Query log schema and audit export (#113)
- Migrations are **stepwise and additive** (`MigrateToN`), never rebuild. Each runs under
  `BEGIN IMMEDIATE` and is idempotent per column (`HasColumn` before each `ALTER`). Current: v6 (`query_log_star`, #111; v5 is §1.3a).
- `connection_id` is null on pre-v2 rows — reports say how many, never imply an id match. `environment` is
  stored at write time, never resolved later; `ResolveEnvironment` prefers recorded value, then id, never
  name.
- Writes-only filter re-lexes with `WriteGuard.HasRisk` at report time (in `App`, §2.2).
- Report notes travel with the file: xlsx "About" sheet; CSV sibling `<name>.about.txt`. **Never `#` lines
  in a CSV** — header stays on row 1.
- Connection filter matches recorded name OR id → current name.
- Day bounds use the local zone's offset for the picked day (`ReportPeriod`); inverted ranges are swapped.
- Everything that can fail in `ExportHistoryAsync` is inside its `try` (async void caller, §5.2).

## §1.7 — Roles (#120)
- Read `pg_roles`, never `pg_authid`; `RoleInfo` has no hash field.
- Grants are read-only — never generate `GRANT`/`REVOKE`. Render privileges as words, not `arwd`.
- `RoleGrants.Visible` distinguishes "refused" from "none". `ConnectionLimit == -1` is *unlimited*,
  `ValidUntil == null` is *no expiry*.

## §1.8 — Never select credential-bearing catalog columns
`pg_authid.rolpassword`, `pg_subscription.subconninfo`, `pg_foreign_server.srvoptions`,
`pg_user_mappings.umoptions` (user mappings are not read at all). WHEN adding a catalog read, check what it
holds before selecting `*` or an options bag.

## §1.9 — Read-only and statement timeout ride the startup packet (#99 / #105)
- `ConnectionInfo.ReadOnly` / `StatementTimeoutSeconds` are fields; `options` is **reserved** in
  `PostgresConnectionString`. `StartupOptionsFor` composes `-c default_transaction_read_only=on -c
  statement_timeout=<ms>`. **DO NOT replace with a `SET`** — it reaches one pooled socket, not all
  (`SessionPolicyTests` pins this).
- Read-only is **not a privilege boundary** (user can `SET` it off) — never describe it as one.
- Read-only connections **refuse** writes (`WriteRefusal`, before the guard prompt); the guard is not
  narrowed. Client refusal is the early half; the server is the enforcement.
- Grid editing: `EditabilityResolver.ResolveWithReason` reports read-only first. Read-only never touches the
  beacon (§9.3a) — show it in the connection picker's tooltip (`PickerTip`), the tab hover card
  (`ConnectionDetail`) and the status bar's safety note (`SafetyNote`).
- These settings define a pool: `SameConnection` and `SamePool` compare them. `SameNetwork` must NOT (it
  governs tree/snapshot/import identity).
- Timeout clamped to `SessionPolicy.MaxTimeoutSeconds`.
- `57014` attribution (own Esc / our timeout / external cancel) lives in `Results/QueryErrorText`; `25006`
  names our setting only when it's ours. Every route carrying a result must carry its `ConnectionInfo`.
- `ConnectionClipboard` reflects over `ConnectionInfo` — new fields must round-trip.

### §1.9a — SQL Server has only half
- Timeout = `SqlConnectionStringBuilder.CommandTimeout`, applied after the options bag (client-side cancel).
- No server read-only exists; `WriteRefusal` is the whole guarantee. `IDbProvider.EnforcesReadOnlyOnServer`
  picks the dialog wording. A new engine must answer this flag (default `true`) before shipping.

### §1.9b — MySQL / MariaDB
- Read-only = `set session transaction read only` in a MySqlConnector **connection-opened callback**, which runs on
  every new *and every reset* pooled connection (§1.9's "not a `SET`" rule, met another way). Server refuses with
  1792. Timeout = `DefaultCommandTimeout` (MySqlConnector issues `KILL QUERY`), applied after the options bag.
- DDL, `LOCK TABLES` etc. **commit implicitly**: `MySqlDialect.TransactionControl` names them
  ("CREATE (commits implicitly)") so manual-commit refuses them while a transaction is held or would open (§1.10).
  Temporary tables excepted.
- `sql_mode` is unknown to the lexer: `MySqlWriteGuard.Describe` reads a batch with a backslash under the default
  **and** the `NO_BACKSLASH_ESCAPES`/`ANSI_QUOTES` readings, appending any statement only another reading sees
  (widening only). `StatementRisk.CommitsImplicitly` (from `ISqlDialect.CommitsImplicitly`, never the label)
  marks implicit commits: manual-commit refuses them like explicit control, the external policy as "not a read".
- Scanner lexes `/*! … */` as code (the server runs it); `RevealExecutableComments` does the same for the external
  name scan. `SqlLiteralStyle.MySql` escapes backslashes.

### §1.9c — DynamoDB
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

### §1.9d — Elasticsearch / OpenSearch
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

## §1.10 — Manual commit (#131)
`ConnectionInfo.ManualCommit`: a **write** opens a transaction held until Commit/Rollback. `CommitPolicy`;
not part of `SamePool`/`SameConnection`.
- Opens on `StatementRisk.NamesAWrite`, **not** `IsRisky`. Once open, everything in that tab joins it. A
  dialect the guard can't read counts as a write. The write guard still confirms.
- Seam: `IDbProvider.CreateTransactionScope` → `ITransactionScope` with a pinned `IQueryExecutor`.
  `ExecuteWriteAsync` commits only what it opened. `ExecutorFor(tab, session)` is the only chooser — every
  user-SQL call site goes through it.
- EXPLAIN ANALYZE refused while a transaction is held; plan-only EXPLAIN runs on it. Metadata, schema and
  activity reads stay pooled.
- `CountAsync` is savepoint-protected and exempt from the abort rule / statement count; every failure
  unwinds using `CancellationToken.None`. Batch retries (Msg 334) unwind to `bearing_write_batch` first.
- Any failure marks the transaction `Aborted`; Commit refused (conservative on SQL Server — don't probe
  `XACT_STATE()` without re-deciding).
- Typed `BEGIN`/`COMMIT`/`ROLLBACK` refused on manual-commit connections only, via per-dialect
  `ISqlDialect.TransactionControl` (T-SQL `BEGIN`/`END` are blocks).
- Implicit commits (`StatementRisk.CommitsImplicitly`, MySQL DDL / `LOCK` …) are refused only while a transaction
  is held or another write in the batch would open one — own sentence, never the typed-`COMMIT` one — and never
  open a transaction themselves (`WriteRefusal.OpensTransaction`).
- Commit/Rollback refused while `tab.IsRunning`. Forced rollbacks cancel the statement first. Idle sweep
  skips running tabs, is not re-entrant, and activity is stamped at statement start and finish.
- Per tab (`TabTransactions`), each holding a `SessionLease`; capped at `CommitPolicy.MaxOpenPerPool`.
- Guard table:

  | Path | Behaviour |
  |---|---|
  | Switch tab connection/database | Refuse |
  | Disconnect, refresh server metadata | Ask and act (`TransactionGuard.ConfirmAsync`) |
  | Quit, close tab | Ask now, roll back later (`AskAsync` … `RollbackAsync`) — other prompts may still cancel |
  | Pool-rebuilding edit, manual commit turned off, connection/project/script deleted | Roll back and report |
  | Idle sweep | Roll back past threshold |
  | Tunnel lost — SSH or AWS Session Manager (`IConnectionSessionManager.TunnelLost`) | Roll back that pool's transactions and report |

  Every route that removes a tab or disposes/retires/re-keys a session must decide what happens to an open
  transaction (`RollbackForTabsAsync`). A project *switch* parks tabs and is safe.
- Commit-mode dropdown (connection bar, Manual / Auto) / `transaction.toggleMode`: session-only override in
  `CommitModes`, never written to `project.json`; applied only in `WorkspaceContext.EffectiveConnection`. `CommitModes` takes an id except
  `IsManualCommit`. Saving the connection clears the override. Switching to auto refused while any tab on
  that connection holds a transaction. Override marked with a dot, not italics.
- Clocks: `IdleTransactionWarnMinutes` (5, amber chip), `IdleTransactionRollbackMinutes` (15, toast); 0
  disables. The chip sits in the connection bar beside Roll back / Commit, never on the beacon. Commit carries a
  pending-count badge (`!` when aborted). Commit/Rollback have no default binding.
  `ConfirmDiscardTransactionDialog`'s "Keep it open" is both `IsCancel` and `IsDefault`.
- Query log v3: `transaction_id` on each statement; commit/rollback logged as entries from `TabTransactions`
  (in `finally`, failures included).

## §1.11 — External access (`bearing` CLI)
`ConnectionInfo.ExternalAccess` (default `None`) gates **discovery**, not access, and only for reads. The
boundary is "anything running as you" — never describe it as a sandbox.
- `ExternalAccessPolicy.ForExternalHost` is the only route to an exposed connection and forces three
  settings: `ReadOnly` on, `ManualCommit` off, a missing timeout filled with
  `SessionPolicy.PresetTimeoutSeconds` (a set one is kept). Everything else untouched;
  `ExternalAccessTests.Nothing_but_the_three_forced_settings…` pins the list.
- Exposure is shown on the row (`ServerNodeViewModel.Detail` "· bearing"). It travels in `project.json` but
  `ConnectionClipboard` **drops it**.
- No `ReadWrite` level — there is nobody to confirm a write to.
- `bearing` is the console exe; the GUI apphost is `bearing-app`. DO NOT rename back. Scripts naming the
  binary (`build/release.sh` uses `APP_EXE`) must follow.
- CLI is the front end; an MCP server, if wanted again, is another skin over `IBearingHost`.
- An external host inside the app must get its own `ConnectionSessionManager` (or `SessionKey` a principal).
- `BearingHost` reuses `WriteRefusal`'s verdict but writes its own sentence ("exposed for reads only…").
- `ExternalAccessPolicy.UnavailableReason` reports only what `CredentialKind` settles, never runtime state.

### §1.11a — Allow-list, not deny-list
`ExternalSqlPolicy.Refuse` runs a statement only if its leading keyword is in the engine's
`ISqlDialect.ExternalReadVerbs` (`WriteGuard` still runs first). Needed because `begin read write` / `set
transaction read write` lift server read-only (pinned by `LiveExposureTests`). Tables are per engine, not
translated; T-SQL omits `DECLARE` and `VALUES`. An untrusted scanner gets an empty allow-list.

### §1.11a-bis — T-SQL needs no separator
One T-SQL span can hold several statements, so `TSqlWriteGuard.Describe` counts a risky verb anywhere in the
top-level words (`TSqlToken.Depth`). Column names like `copy` false-positive — acceptable; `[copy]` escapes.
Refusal sentences use `NamesAWrite`, not `IsRisky`.

### §1.11b — Read-only doesn't bound reads or signals
`ISqlDialect.ExternalDeniedFunctions` (session signals, server filesystem, large-object I/O, `set_config`)
and `ExternalDeniedRelations` (`pg_authid`, `pg_subscription`, `pg_user_mappings`; T-SQL qualified `sys.*`
plus bare legacy views). Stops accidents, not a determined caller — the real answer is a role.
- Scan **tokens** (`SqlNameScan`), not text, so quoting/comments don't evade and string literals don't
  match. Text fallback only when the lexer fails (`Scan` returns null vs empty set — keep them distinct).

### §1.11c — Concurrency
One invocation = one connection. Concurrency across invocations is bounded server-side (`CONNECTION
LIMIT`), not client-side.

### §1.11d — Query log v4: `origin`
Null = Bearing, `QueryOrigin.Cli` = the command. Refusals are logged (`Success = false`, verbatim SQL).
CLI honours the user's retention/redaction settings. `tables`/`describe` not logged. Audit export has an
`origin` column (Bearing rows read `bearing`). The command disposes the log before exit. Nothing on the way
to finding a project (e.g. a corrupt `recent.json`) may end the command.

### §1.11e — CLI output and flags
- Responses are `ICliResponse` records serialised by **runtime type** (`CliRunner.Serialize`). `--table`
  switches on response type; `--tsv` is the same layout, COPY-text escaped (`\N` null), rows never trimmed.
- `connections` names the project and unexposed connections (by name only).
- A server's notice (`QueryResult.Notice`, Elasticsearch/OpenSearch only) is carried, never dropped (user decision
  2026-11-21: a partial ES|QL answer is not `truncated`, so it is the only mark): `ResultSet.Notice` (`notice`, last
  field, absent when blank), a `notice: …` line before the row summary under `--table`/`--tsv` (escaped under
  `--tsv`), and `ExportResponse.Notices` (`notices`, distinct, in result then page order, continuation pages
  included; absent when none). The exported file never carries it (§1.6). Additive only: a result without a notice
  serialises as before (pinned by `CliTests.…_serialises_exactly_as_before`). It is exactly the server's warning
  text the executor put in `Notice` (plus `PartialAnswerSentence`): the host adds no row, cursor or credential, and
  it is not logged. Never describe it as free of data — the server words its warnings, not Bearing.
- Export: unlimited by default, explicit `--max-rows` honoured. xlsx = sheet per result; CSV refuses
  multiple result sets.
- `--timeout` may only lower, and must be > 0 (enforced in `WithTimeout`).
- Options irrelevant to a command are refused by name. Blank option values are missing values.
- `CellValue.For` / `TextTable.Cell`: every driver CLR type needs an arm (arrays → JSON arrays, hstore →
  object, `byte[]` base64 first). WHEN changing a converter's output shape, check every consumer.
- `Bearing.Cli` must not set `InvariantGlobalization` (breaks IANA zones on Windows).
- File-write failures are `ExportWriteException` → "Could not write …", and are **not** logged.
- `explain` gated by `ISqlDialect.SupportsExplainPlan` in both hosts; it validates the caller's statement
  and sends the wrapped one.

### §1.11f — Windows installer PATH / shortcut
Velopack hooks add/remove the install dir in the per-user PATH (`WindowsPath` / `WindowsPathEntry`).
- Read with `DoNotExpandEnvironmentNames`, write back the existing `RegistryValueKind`; read the value
  before `GetValueKind` (it throws on missing); create missing as `ExpandString`. Append, don't prepend.
- `WindowsShortcut` repairs 1.0.x shortcuts that point at the renamed exe — only when the target is in the
  install dir, has the stale name, and the fix differs.
- WHEN a release renames anything the installer wrote, decide what happens to existing copies. Best-effort
  (§5.2).

## §1.12 — SSH tunnel (`ConnectionInfo.SshTunnel`)
SSH.NET in-process, opened in the connect recipe (`ConnectionFactoryBuilder.RouteAsync`); only the factory sees
`127.0.0.1:<forwarded port>` — sessions, messages and pool identity keep the real host. One forward per factory,
disposed after it (`ConnectionSession.Tunnel`, `SchemaBrowser.Reader`), all on **one SSH session per connection +
route** (`SharedSshClient`, counted; last forward disconnects). First opens queue per connection, so one prompt and
one handshake serve every pool. The dialog's Test goes through `IConnectionSessionManager.TestAsync` (no recipe in
a host) and logs in on a session of its own with the typed secret.
- Forward target = the database host/port as the bastion sees it; port 0 = the provider's declared default; a SQL
  Server named instance is refused (`ConnectionFactoryBuilder.ForwardTarget`, and the dialog's Save).
- Host key is **accept-new**: first key pinned into the connection via `SshTunnels.HostKeyPinned`; a different
  key is refused, never trusted from the failure. No callback (CLI) → an unpinned key is refused. DO NOT add a
  "trust anyway" path or disable the check.
  Every tunnel is held to the pin **saved now** (`SshTunnels.SavedTunnel` lookup, same host+port), never the
  caller's copy — explorer nodes keep the record they were built from. The saved record wins both ways: a pin saved
  since binds an unpinned copy, a pin forgotten since frees a pinned one. A shared session is reused only if the key
  it met is the one pinned now. The pin is written by
  `ConnectionsViewModel.PinHostKeyAsync` on its own path (not a dialog save: no commit-mode reset, no rollback);
  a save that fails is said (pinned for the session only). A key differing from a pin saved meanwhile
  disconnects the connection and says so. Saving a connection keeps the current saved pin
  (`SshTunnelForm.WithSavedPin`) unless the route changed or Forget host key was pressed.
- SSH password / key passphrase: `ISecretStore` under `SshSecretId.For(connectionId)`, prompted when missing or
  refused, saved only after it worked; deleted with the connection. Never in a message or log. A connection whose
  password is `CredentialKind.Prompt` keeps its SSH secret in memory only (`SshTunnels.KeepsSecretInMemoryOnly`):
  never read from or written to the keychain (the dialog doesn't read it either), and Save removes one stored
  before the switch. Save writes each secret on its own: a refused database password never drops the SSH secret.
- A dropped SSH session (`SshTunnelHandle.WhenLost` / `IsAlive`) evicts its pool and schema reader; a dead tunnel
  is never handed out. `TunnelLost` fires only when that session was the one evicted, never against a replacement. Live test kills the bastion's `sshd-session`s.
- Forward binds `127.0.0.1` only. Pin is not part of `SameRoute` / `SameConnection` / `SameNetwork`.
- Not supported (stated in the dialog): ssh-agent, `~/.ssh/config`, ProxyJump. Verify Full TLS through a tunnel
  checks `127.0.0.1` on the engines that receive the rewritten host; Elasticsearch and OpenSearch keep the real
  host and check it (§1.9d). Live tests: `./build/test-ssh.sh` (bastion → MariaDB, image pinned, run in CI's
  ubuntu leg), `LiveSshTunnelTests`.

## §1.13 — AWS Session Manager tunnel (`ConnectionInfo.AwsTunnel`)
A second tunnel kind in the one connect recipe (`ConnectionFactoryBuilder.RouteAsync` → `AwsTunnels`, owned by
`CredentialResolver.Aws`): Bearing runs the **user's installed `aws` CLI** — `ec2 describe-instances` (bastion by
`Name` / optional `Environment` tag, state `running`, lowest instance id), `ssm start-session` with
`AWS-StartPortForwardingSessionToRemoteHost`, `sts get-caller-identity`, `configure get sso_session` /
`sso_start_url`, `sso login` — and the driver dials the loopback port the Session Manager plugin opens. No package,
no SDK call, no other tunnelling tool. Handles are `ITunnelHandle` (shared with SSH); only the factory sees the loopback end.
- **No Bearing code reads, stores or logs an AWS secret here** (§1.1, §1.9c): the `aws` process resolves the profile.
  Arguments are Bearing's own plus the profile, region, two tag values and the target host and port, each a separate
  `ArgumentList` entry — never a shell. `aws.exe` is started directly on Windows (an `aws.cmd` shim reads as "not
  found"). The SSO question keeps neither value it is answered with — only whether one was printed.
- **Never both tunnels.** A connection naming an SSH tunnel and an AWS tunnel is refused at connect; an engine with
  `SupportsTunnel` false refuses either. DO NOT pick one silently.
- **Host as an EC2 Name tag** (`AwsTunnel.HostIsNameTag`, user decision 2026-12-21): Host is then the server
  instance's `Name` tag, and **every session start** — first attempt, retry, the dialog's Test, a new session after
  the last lease ended — runs one more `ec2 describe-instances` (tag `Name`, state `running`, the tunnel's profile
  and region; **not** the bastion's `Environment` tag) and forwards to that instance's **private IPv4 address**.
  **Never cached**: a stale address is not seen at session start. The session is still shared by the tag, so a
  server replaced while one is live is reached again only after that session ends (Reconnect) — never describe the
  tunnel as following the instance. Four answers stay four (`ServerLookup`): none; **several — refused with the
  count, never the lowest id**; one without a private IPv4 address; a failed call. The first three are settled (no
  identity check, no login, no stamp); a failed call goes the bastion lookup's way. Only a dotted-quad IPv4 address
  reaches `start-session` (`AwsCli.ReadServerLookup`); the instance id is counted and dropped. Refused before any
  CLI call (`ConnectionFactoryBuilder.RequireUsableNameTag`, and shown in the dialog): a blank Host, a comma (the
  filter syntax reads it as "or" — measured), and an engine that still uses Host as a name through a tunnel
  (`IDbProvider.TunnelUsesHostName` — Elasticsearch, OpenSearch, §1.9d; the box is hidden there and saved off).
  The named-instance refusal is not applied to a tag. EC2 instances only — a managed database (RDS) is not found.
  `*` / `?` are passed as written (EC2 filter wildcards by AWS's documentation, **not measured**); of the filter
  syntax's special characters only the comma was measured. Probe:
  `docs/plans/2026-12-21-aws-tunnel-host-lookup-probe.md`. Live (`LiveAwsTunnelTests`, Windows, a stored-key
  profile): one match forwards and a SQL Server answers through it; an unknown tag is "none". Several matches, an
  instance without an address and a failed lookup call are tested against the fake CLI only.
- **Ready is the marker and 750 ms** (user decision 2026-12-20, measured): the plugin prints `Waiting for
  connections...` and can still fail 60 ms later **with exit code 0 and the cause on stdout** (a host the bastion
  cannot resolve). An exit before the marker or inside the window is a failed start, never a port handed to the
  driver. The cause (`AwsCli.CauseLine`) is the `aws: [ERROR]:` line, else the last stdout line — never the plugin's
  version warning, never the ready line, and **never a line holding a session id**; it is scrubbed
  (`AwsErrorText.Scrub`, the one copy DynamoDB uses too). A failure later than the window is the driver's error,
  then the lost-session path; a closed target port is never seen at start.
- **Sign-in sentences are built from the profile name alone** — never CLI text. A failed first attempt asks for the
  identity: fine → one retry with a fresh lookup; refused → a profile **with SSO settings** gets one `aws sso login`
  (the CLI opens the browser) and one retry, a profile **without** (stored keys) gets its own sentence and no login
  (user decision 2026-12-20). CLI missing, plugin missing, profile not found, no region and "no instance matched"
  are settled: no identity check, no login, no stamp.
- **Login bounds:** one at a time per process; a notice first (`AwsTunnels.Notice` — status line in the app, stderr in
  the command, which also gets `aws sso login`'s own lines through `LoginOutput`, scrubbed); 5 minutes; a cancel
  kills the `aws` process **only** (the browser survives) and stamps nothing. A failed login stamps profile name +
  UTC time in `aws-login-cooldown.json` (`IAwsLoginCooldown`, `FileAwsLoginCooldown` — re-read on every question,
  merged on write, because the app and every `bearing` run share it). For 5 minutes an automatic connect runs no
  login; **the user asking** (the dialog's Test, `ConnectForUserAsync`) does, and a success clears the stamp. A stamp
  in the future is expired. Demo mode keeps its own file (§9.7). Not solved: `bearing` runs started together can
  each open a tab once.
- **Process ownership.** One `aws` → `session-manager-plugin` tree per (connection, route, target host, port), counted;
  the dialog's Test always gets its own. The last lease's dispose kills the tree **synchronously, before any await**
  (`AwsTunnelHandle.DisposeAsync`); every live tree is registered and killed on `ProcessExit` (`ProcessTree.KillAll`)
  because quit does not wait for disposal; on Windows a kill-on-close job object also covers a crash of Bearing —
  **when the job could be created and the process assigned** (`ProcessTree.KillsOnCrash`; a failure there is silent
  and leaves the tree kill and the exit hook). On macOS/Linux a crash or `SIGKILL` of Bearing leaves the session until
  Session Manager's own timeout — say so, never claim otherwise. Ending a session ourselves never runs `WhenLost`.
- **An identity check that got no answer is not a refusal:** a timeout, a missing CLI, an unknown profile or a
  missing region is its own sentence — no notice, no login, no stamp. Only an answered refusal leads to a login.
  (An answered refusal can still be "no network" answered quickly — Bearing cannot tell. An SSO profile then gets a
  login attempt and, when that fails, "the login did not complete"; a stored-key profile gets "AWS refused the
  credentials". Neither sentence says why, and neither was measured with the network down.)
- **No `terminate-session`** (user decision 2026-12-20): the tree is killed and the service keeps listing the session
  as `Connected` for a while (measured: still listed 2.5 minutes later; the end was not measured). Never describe a
  closed tunnel as gone from AWS.
- **A session that ends on its own is not a failure** (user decision 2026-12-20): `ITunnelHandle.LossIsFailure` false
  → pool evicted, `TunnelLost` raised, transactions on it rolled back and reported (§1.10), `LastConnectFailed`
  **not** set — the connection reads Disconnected and the next query opens a session. The status line says the AWS
  session ended, never why. An SSH tunnel still sets the mark (§9.4). No keep-alive, no background restart.
- `AwsTunnel.SameRoute` (all four values, trimmed, and `HostIsNameTag`) is part of `SameConnection` and `SameNetwork`. `ExternalAccessPolicy`
  is untouched: a tunnel is not a credential kind, and the `bearing` command gains a login, not a capability.
- The plugin's listener is loopback-only as measured (`127.0.0.1`, Windows, plugin 1.2.650.0) — Bearing does not
  choose that address. **Not verified:** the SSO login path live (the probe's profile had stored keys), the
  plugin-missing line as printed, anything on macOS/Linux, GovCloud, a KMS-encrypted session preference. Probe:
  `docs/plans/2026-12-20-aws-ssm-tunnel-probe.md`. Live tests: `LiveAwsTunnelTests` (skip without
  `BEARING_TEST_AWS_TUNNEL_*`; a skip is not a pass).
