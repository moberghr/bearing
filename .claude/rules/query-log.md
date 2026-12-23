---
paths:
  - "src/Bearing.Core/Logging/**"
  - "src/Bearing.Core/Data/QueryParameter.cs"
  - "src/Bearing.Persistence/{SqliteQueryLog,LocalFilePermissions}.cs"
  - "src/Bearing.Sql/{SqlRedactor,MySqlLiterals,TSqlLiterals,SqlStringLiterals,PostgresDialect,PartiQlDialect,ScriptDirectives,SqlVariables,VariableRun,StatementSplitter}.cs"
  - "src/Bearing.App/Results/QueryLogReport.cs"
  - "src/Bearing.App/ViewModels/{HistoryPanelViewModel,ExecutionViewModel}.cs"
  - "src/Bearing.App/Connections/TabTransactions.cs"
  - "src/Bearing.App/App.axaml.cs"
  - "src/Bearing.App/Views/{AuditExportDialog,VariablesDialog}.cs"
  - "src/Bearing.Cli/{Program,Tools/BearingHost}.cs"
  - "tests/**/{QueryLog,AuditReport,HistoryPanel,SqlRedactor,TSqlLiteral,ScriptDirectives,ScriptVariables,SqlVariables,VariableRun,VariableBinding}*.cs"
---

# Query Log and Script Variables (§1.3, §1.3a, §1.6)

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
