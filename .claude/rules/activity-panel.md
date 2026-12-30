---
paths:
  - "src/Bearing.Core/Data/IServerActivity.cs"
  - "src/Bearing.Data/**/*ServerActivity.cs"
  - "src/Bearing.App/Controls/ActivityPanel*"
  - "src/Bearing.App/ViewModels/ActivityPanelViewModel.cs"
  - "src/Bearing.App/Services/BackendAction.cs"
  - "src/Bearing.App/Views/ConfirmBackendActionDialog.cs"
  - "tests/**/{Activity,BackendAction,MySqlGrants,ServerActivity}*.cs"
---

# Activity Panel (§9.13)

## §9.13 — Activity panel (#101)
`pg_stat_activity` every 2.5 s while visible; Cancel/Terminate on a row.
- Behind `IServerActivity`, not `IMetadataReader` (which stays read-only).
- Every action confirms; `IsCancel` button is also `IsDefault`; `ConfirmBackendActionAsync` defaults false.
- Terminate refused on read-only (`WriteRefusal.ReasonForTerminate`); Cancel allowed.
- Polling driven by `ShellViewModel.SyncPanelActivity` from both `OnActivePanelChanged` and
  `OnSidePaneOpenChanged`.
- Reads: `Sessions.TryGet` only, a lease per read, per-read deadline, skip overlapping ticks. Actions
  re-resolve the session after confirmation. A failed read keeps old rows. Row identity = pid +
  `backend_start`.
- Default scope: own database, non-idle (`state is distinct from 'idle'`); status line names the scope.
  Append predicates, not `$1 is null or …`.
- Neither the poll nor the actions are logged. Own control (`Controls/ActivityPanelView`).
- `ActivityFilter.RecheckVisibility`: visibility (`SeesAllSessions`) is re-read on polling start, refresh, filter
  change and after an action — not on timer ticks (MySQL pieces it from `SHOW GRANTS`, cached per session).

### §9.13a — Restricted roles don't see other sessions at all
Ask `ServerActivity.SeesAllSessions` separately and say so in the status line. WHEN a read depends on role
privileges, measure what the server withholds before designing around it.
