---
paths:
  - "src/Bearing.Core/Data/CommitPolicy.cs"
  - "src/Bearing.Data/**/*{TransactionScope,TransactionTracking}.cs"
  - "src/Bearing.App/Connections/{CommitModes,ConnectionProjectMove,TabTransactions}.cs"
  - "src/Bearing.App/Services/TransactionGuard.cs"
  - "src/Bearing.App/ViewModels/{ConnectionsViewModel,ExecutionViewModel,ShellViewModel*,WorkspaceViewModel}.cs"
  - "src/Bearing.App/Views/{ConfirmDiscardTransactionDialog,QuitGuard}.cs"
  - "src/Bearing.App/Workspace/{ExternalScripts,WorkspaceContext}.cs"
  - "src/Bearing.App/Controls/ConnectionBar*"
  - "tests/**/{CommitPolicy,ManualCommit,TransactionControl}*.cs"
---

# Manual Commit and Transactions (§1.10)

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
