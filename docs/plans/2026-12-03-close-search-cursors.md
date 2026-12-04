# Plan — close Elasticsearch / OpenSearch SQL cursors that will not be read on

Spec: docs/specs/2026-12-03-close-search-cursors.md

Build on this host needs `-p:RestoreConfigFile=<a config clearing fallbackPackageFolders>` (lesson 2026-11-19).
The search containers must be running for the live tests (`./build/test-db-search.sh`).

## Batch 1 — Contract and engine
Files: `src/Bearing.Core/Data/IDbProvider.cs`, `src/Bearing.Data/Search/SearchProtocol.cs`,
`src/Bearing.Data/Search/SearchQueryExecutor.cs`, `tests/Bearing.Data.Tests/SearchProtocolTests.cs`,
`tests/Bearing.Data.Tests/SearchQueryExecutorTests.cs`, `tests/Bearing.Data.Tests/SearchLiveTests.cs`,
`tests/Bearing.Data.Tests/DynamoDbQueryExecutorTests.cs`.
- Core: `Task ReleaseContinuationAsync(string continuation, CancellationToken ct) => Task.CompletedTask;` on
  `IQueryExecutor`, beside `ExecuteContinuationAsync`, with the contract of spec D1 in its doc comment. No
  package or project reference (§0.1).
- Protocol: the close path per engine — `/_sql/close`, `/_plugins/_sql/close`. Body is `ContinuationBody`.
- Executor: `ReleaseContinuationAsync` — decode; not ours or another engine's → return; one POST through
  `_factory.SendAsync` with a small response limit, bounded by `ReleaseTimeout` (5 s) linked to `ct`; status
  not read; `catch (Exception)` swallows everything; no message built, nothing logged.
- Executor: `StreamRowsAsync` — a `try`/`finally` around the read loop; in `finally`, a cursor still in hand
  is closed with its own 5 s bound (not the caller's token). The tail batch and `Truncated` are unchanged.
- Remarks: replace "a cursor left unread is left to expire" with what is now true (class and
  `StreamRowsAsync` summaries).
- Tests first. Unit (the existing `FakeSearchApi`): SC1, SC2 (one close, right path, cursor in the body;
  nothing sent for garbage / a DynamoDB-shaped token / the other engine's; 500, a thrown transport exception,
  a cancelled token, a disposed factory → no throw), SC3 (cap; failure of a later page; `break` out of the
  enumeration; read to the end → no close). Live (both engines): run a paged select, release its
  continuation, then `ExecuteContinuationAsync` with the same token fails with the cursor sentence. DynamoDB:
  the default member makes no API call.
- Mutation check (lesson 2026-11-21): remove the close once and watch SC2/SC3 go red.
Acceptance: SC1–SC4. Boundary: no Cli or App change; no change to what any existing call returns.

## Batch 2 — `bearing` command
Files: `src/Bearing.Cli/Tools/BearingHost.cs`, `tests/Bearing.Cli.Tests/SearchExposureTests.cs`, `docs/CLI.md`.
- One private helper that releases a set of tokens on an executor: started together, awaited, each bounded by
  the executor; skipped when the command's token is cancelled.
- Call it for: the first page's continuations on a plain `query`; a continuation `Capped` is about to drop;
  the token in hand when `FollowContinuationsAsync` stops at the cap, and the tokens of results not yet
  followed when a page fails; the token in hand when `ContinuedRowsAsync` ends early (a `finally`).
- Responses, exit codes and the query-log entry are unchanged. The close is not logged.
- `FakeSearchExecutor` records `ReleaseContinuationAsync` calls; add a variant whose release throws, to prove
  the command still succeeds (the real executor never throws; the host must not depend on that).
- `docs/CLI.md`: one paragraph under the search paging section.
Acceptance: SC5. Boundary: no App change; `DynamoDbExposureTests` stay green untouched.

## Batch 3 — App and words
Files: `src/Bearing.App/Results/ContinuationReleases.cs` (new), `src/Bearing.App/Results/ContinuationPaging.cs`,
`src/Bearing.App/ViewModels/ResultSetViewModel.cs`, `src/Bearing.App/ViewModels/EditorTabViewModel.cs`,
`src/Bearing.App/ViewModels/ExecutionViewModel.cs`, `src/Bearing.App/ViewModels/WorkspaceViewModel.cs`,
`src/Bearing.App/ViewModels/ShellViewModel.cs`, `src/Bearing.App/ViewModels/ShellViewModel.Projects.cs`,
`src/Bearing.App/Workspace/WorkspaceContext.cs`, `src/Bearing.App/Views/ResultViewWiring.cs`,
`tests/Bearing.App.Tests/ContinuationReleasesTests.cs` (new), `tests/Bearing.App.Tests/ContinuationPagingTests.cs`,
`.claude/rules/data-layer.md`, `.claude/rules/security.md`, `README.md`, `tasks/lessons.md`.
- `ResultSetViewModel.TakeContinuation()`: returns the token and clears it; the set becomes cut short
  (`IsCutShort`), never complete (spec SC7 as amended).
- `EditorTabViewModel`: one enumeration of every set the tab holds — pane + Back stack, every zone's
  `AllSets`, and the frames in `ReplacedByRun`.
- `ContinuationReleases` (in `Results/`, owned by `WorkspaceContext` like `Transactions`): `Track`, `Sweep`,
  `StartReleasingAll`, as spec D4. It asks `Sessions.TryGet` only — never connects. Reachability is reference
  identity, over `AllTabs` plus tabs in transit between projects. State is touched on the UI thread (quit may
  read it from another, under a lock); the release task itself is not awaited by `Sweep`.
- Triggers: `ExecutionViewModel` tracks sets it builds with a source session and asks for a sweep when a run
  finishes — posted behind the caller's settling of the tab (`SweepWhenSettled`), because the inline-results
  coordinator takes `ReplacedByRun` after the run returns; `ContinuationPaging` tracks + sweeps after
  `AppendContinuationPage`; `WorkspaceViewModel.Remove` sweeps; `ShellViewModel.Projects` sweeps after a
  project is removed; `ResultViewWiring.GoBackAsync` sweeps through the shell after `GoBack`;
  `ExternalScripts.MoveToProjectAsync` ends a moved tab's transit on every path and sweeps where it drops the
  tab; `ShellViewModel.DisposeSessionsAsync` starts every release and then disposes the sessions at once,
  without waiting (spec D4 as amended).
- Tests on the view models with `TokenExecutor` (now recording releases), no UI harness needed: every case of
  SC6 and SC7, including the zone-still-holds case, the parked-project case, the no-live-session case (assert
  the fake provider saw no connect), and the page-on-a-closed-tab case.
- Words: §5.1c (paging bullet), §1.9d (continuation bullet), README paging row; lessons.
Acceptance: SC6–SC8. Boundary: no new behaviour for Postgres / SQL Server / MySQL results (they are never
tracked: no `Continuation`); no change to Load more / Fetch all outcomes.

## Gate sequence
3 batches (build + affected tests after each) → full `dotnet test` with the search containers →
`dotnet format --verify-no-changes` → Phase 3.5 drift check → Stage 1 compliance-reviewer → Stage 2
[test-reviewer, context-miner, architecture-reviewer, silent-failure-hunter] → cleanup → lessons → reply on
the PR thread.
