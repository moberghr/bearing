---
paths:
  - "src/Bearing.Sql/{DmlGenerator,EditExpression,MySqlEditExpression,TSqlEditExpression,UpdateDeleteTarget}.cs"
  - "src/Bearing.Sql/{ISqlDialect,MySqlDialect,SqlServerDialect}.cs"
  - "src/Bearing.Sql/{MySqlWriteGuard,TSqlWriteGuard,WriteGuard}.cs"
  - "src/Bearing.Core/Data/SqlWriteCommand.cs"
  - "src/Bearing.Data/{MySql,Postgres,SqlServer}/*QueryExecutor.cs"
  - "src/Bearing.App/Results/{GridPaste,ResultEditModel}.cs"
  - "src/Bearing.App/Services/WriteConfirmation.cs"
  - "src/Bearing.App/ViewModels/ExecutionViewModel.cs"
  - "src/Bearing.App/Views/{ConfirmWriteDialog,PendingEditsSqlWindow}.cs"
  - "tests/**/{CommitScript,DmlGenerator,EditExpression,GridPaste,PendingEdit,PostgresWrite,RowImpact,SqlServerWrite,TSqlEditExpression,UpdateDeleteTarget,WriteConfirmation}*.cs"
---

# Writes and Inline Edits (§1.5, §5.4)

The write guard itself is §1.2, in `security.md`.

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

## §5.4 — Writes
Inline edits generate **parameterized** DML (`ResultEditModel`) run as one transaction via
`ExecuteWriteAsync`. SQL-preview inlining is display-only.

### §5.4a — Server expressions in cells (#149)
The one non-parameter value: `Core.Data.SqlExpression` (`now()`, `default`, …).
- `ResultEditModel.ExpressionFor` says yes only for a non-`string` column **and** after `Coerce` failed.
- Emit the dialect's canonical spelling, never the user's text. Per-engine tables via
  `ISqlDialect.TryEditExpression` (`EditExpression` / `TSqlEditExpression`) — no translation (`now()` on
  SQL Server stays refused). Pass the dialect everywhere; never default one.
- `DmlGenerator.BuildWhere` throws on an expression in a key predicate.
- Menu (`OfferedEditExpressions`) is a subset of what's accepted, indexing the same table; it calls
  `SetCell` like typing does. Text columns refuse it.
- Argument-less expressions only.

### §5.4b — UPDATE reads back the shown columns
- `returning` / `output inserted.…` lists named base columns, never `*`. Placement is
  `ISqlDialect.UpdateStatement`'s call.
- `ApplyReturnedRow` matches base name, then display name, keeps local values for anything not returned.
- SQL Server Msg 334 (trigger + `OUTPUT`): `SqlWithoutReturning` is filled whenever a clause was added; lose
  the refill, never the save.
