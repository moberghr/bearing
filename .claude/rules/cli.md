---
paths:
  - "src/Bearing.Cli/**"
  - "src/Bearing.Core/Data/ExternalAccess*.cs"
  - "src/Bearing.Sql/{ExternalSqlPolicy,SqlNameScan}.cs"
  - "src/Bearing.App/Connections/{ConnectionClipboard,ConnectionExportFile}.cs"
  - "tests/Bearing.Cli.Tests/**"
  - "tests/**/External{Access,SqlPolicy}*.cs"
  - "docs/CLI.md"
---

# External Access: the `bearing` CLI (§1.11)

The Windows installer half, §1.11f, is in `releases.md`.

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
