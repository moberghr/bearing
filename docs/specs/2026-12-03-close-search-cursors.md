# Close Elasticsearch / OpenSearch SQL cursors that will not be read on

Review fix for PR #205 (thread `discussion_r4785041499`), on `feat/add-elasticsearch-opensearch-support`.
Scope: `new-feature` (one new member on a Core interface; no existing behaviour removed). Spec mode: standard.

## Problem

An Elasticsearch or OpenSearch SQL result that has more rows comes back with a server cursor, carried in
`QueryResult.Continuation`. Nothing ever closes one. `SearchQueryExecutor`'s remarks say so: "a cursor left
unread is left to expire on the server". Elasticsearch is asked to keep a cursor for 5 minutes
(`SearchProtocol.PageTimeout`); OpenSearch keeps it for the cluster's `plugins.sql.cursor.keep_alive`.

So a server-side search context stays open after:

- every `bearing query` whose result has more rows (the command returns the first page and drops the cursor);
- every export or stream that stops at `--max-rows` / `MaxRows` with a cursor in hand;
- every result the app drops while it still holds a cursor (a re-run, a closed tab).

A script or agent calling `bearing query` in a loop on a large index can pile these up against the cluster's
open-context limit, which affects other clients of that cluster, not only Bearing.

Both servers close a cursor on request, measured by the existing `Measured_2` live test: `POST /_sql/close`
(Elasticsearch) and `POST /_plugins/_sql/close` (OpenSearch), body `{"cursor": "…"}`, answer HTTP 200.

## Design

### D1 — One new member on `IQueryExecutor` (Core)

```csharp
Task ReleaseContinuationAsync(string continuation, CancellationToken ct) => Task.CompletedTask;
```

"The rest of this read will not be asked for." Rules of the contract:

- **Best-effort and silent.** It never throws: not for a server error, a transport failure, a timeout, a
  cancel, a disposed connection, or a token it does not recognise. It reports nothing.
- **The default does nothing**, which is the right answer for an engine with no tokens and for a token that
  holds no server resource (DynamoDB's `NextToken`). A host therefore calls it for any engine without asking
  which one it is.
- **Whoever holds a continuation it will not continue releases it.** The executor releases only what never
  left it (D2, the stream).

### D2 — Data: `SearchProtocol`, `SearchQueryExecutor`

- `SearchProtocol` gains the close path per engine (`/_sql/close`, `/_plugins/_sql/close`). The body is the
  existing `ContinuationBody` (`{"cursor": …}`).
- `SearchQueryExecutor.ReleaseContinuationAsync`: decode the token (`SearchContinuation.Decode`); a token that
  is not this class's, or another engine's, sends nothing. Otherwise one `POST` through the one door
  (`SearchConnectionFactory.SendAsync`, so sign-in, SigV4 and the tunnel apply as to any request), bounded by
  its own short clock (`ReleaseTimeout`, 5 s) rather than the statement timeout. The answer's status is not
  read; every exception is swallowed. Nothing is logged and no message is built, so the cursor has no path
  into text (§1.3).
- `StreamRowsAsync`: a cursor still in hand when the stream ends for any reason — the cap was reached, a later
  request failed, the consumer stopped enumerating — is closed in a `finally`. The close does not use the
  caller's token (it may be the reason the stream ended); it has its own 5 s bound. A stream read to its end
  has no cursor and sends nothing.
- `ExecuteAsync`: when a batch ends by an exception (the caller cancelled a later statement), the results of
  the statements before it never reach the caller, so their cursors never left the executor either: they are
  closed the same way, on the executor's own clock. A batch that ends by returning — including one whose last
  result is an error — hands its continuations to the caller as before. (Added 2026-12-03 from the last review
  pass: the same rule as the stream, one more place it applies; no new file or contract.)

### D3 — `bearing` command: `BearingHost`

Every continuation the command ends up holding is released before its lease is disposed:

- plain `query`: the first page's continuation, for each result that has one;
- `Capped`: a continuation dropped because the rows were trimmed;
- `--out` (`FollowContinuationsAsync`): the token in hand when `--max-rows` stops the read, and the tokens of
  results not yet followed when a page fails;
- streamed CSV (`ContinuedRowsAsync`): the token in hand when the read stops early, for any reason.

The releases are **awaited** (a process that exits would abandon a fire-and-forget request), run together, and
each is bounded by the executor's 5 s. A cancelled command (Ctrl+C) releases nothing. The response is
unchanged — `truncated` stays true — and the close is not written to the query log: it is not a statement
(§1.11d logs statements and refusals).

### D4 — App: `Results/ContinuationReleases`

A result set is held in several places at once (the pane, its Back stack, `ReplacedByRun`, inline zones and
their Back stacks), and there is no single point through which sets leave a tab. So release is decided by
**reachability**, not by hooking each mutation:

- `Track(set)` when a set with a `SourceSession` and a `Continuation` is built, and again when a continuation
  page lands on it.
- `Sweep()`: collect every set still held by any tab in `WorkspaceContext.AllTabs` (parked tabs included) —
  the pane and its Back stack, every zone and its Back stack, and `ReplacedByRun` until it is taken. A tracked
  set that is no longer held and still has a token is released; a tracked set with no token is forgotten.
- Releasing: `ResultSetViewModel.TakeContinuation()` hands over the token and clears it, and the set becomes
  **cut short** (`IsCutShort`, §5.8): it still says more rows exist, can no longer page, and export refuses it.
  It never reads as complete. (Amended 2026-12-03 after implementation, approved by the user: the first
  wording, "no longer says it has more", would have let a released set that is still on screen pass as the
  whole answer.) If a **live** session exists for the set's
  `SourceSession` (`Sessions.TryGet`), a lease is taken and `ReleaseContinuationAsync` is started on its
  executor, not awaited; the lease is disposed when it ends. **No live session: nothing is sent.** Releasing
  never connects and never prompts.
- `Sweep()` runs: when a run finishes; when a continuation page lands (which also catches a page that lands
  on a tab closed meanwhile); when a tab is removed (close, script deleted); when a project is removed; after
  Back in the pane or a zone. Routes with no trigger of their own (a zone's ✕, a zone taking over the pane, a
  script reload, a tab moved to another project) are released at the next sweep. A tab in transit between
  projects (detached, not yet adopted) counts as held until the move ends; the mover ends it explicitly on
  every path (amended 2026-12-03 from review: `Workspace/ExternalScripts.cs` joins the manifest for that
  one call).
- Quit: `ShellViewModel.DisposeSessionsAsync` first starts a release for every tracked token, held or not,
  while the sessions are still live, and then disposes the sessions **at once, without waiting for the
  releases**. A close already on the wire still lands; one the disposal cuts off leaves its cursor to expire
  on the server. No engine's cleanup is delayed by a close. An attempt, not a guarantee. (Amended 2026-12-03
  after two review passes, approved by the user: the first wording awaited the releases before disposing,
  which put every engine's pool and tunnel disposal behind a best-effort close on a path quit does not wait
  for.)

Not a discard, so nothing is released: a project switch (tabs are parked with their results); disconnect,
eviction, a lost tunnel, a connection edit or delete (the result stays on screen, and today its token is
accepted again after a reconnect to the same connection and database).

`ContinuationReleases` is a coordinator under `Results/`, reached through `WorkspaceContext` like
`TabTransactions` (§0.4, §9.1: no growth of the composition roots beyond the calls).

### D5 — Words

`SearchQueryExecutor`'s remarks, `.claude/rules/data-layer.md` §5.1c, `.claude/rules/security.md` §1.9d,
`README.md` (paging row) and `docs/CLI.md` say that a cursor Bearing will not read on is closed best-effort,
name where it is not (no live session, process exit, a cancelled command), and keep "never logged, persisted
or shown".

## Security and compliance impact

`security_impact: none`. The close goes through the same authenticated door as every other request; no
credential, secret store, log or boundary changes. Two things to hold:

- The cursor stays memory-only (§1.3): the release path builds no message and logs nothing, including on
  failure.
- The `bearing` command sends a request the caller did not type. It is a Bearing-originated close of a cursor
  that connection itself opened, on a path that takes nothing but that cursor; the allow-list (§1.11a) governs
  statements and is unchanged.

## Success criteria

| Id | Criterion | Verified by |
|---|---|---|
| SC1 | The close path and body are right per engine | `SearchProtocolTests` |
| SC2 | `ReleaseContinuationAsync` sends exactly one close, with the cursor, to the issuing engine's close path; an unknown token or another engine's sends nothing; a server error, a transport failure, a timeout, a cancel and a disposed factory do not throw | `SearchQueryExecutorTests` |
| SC3 | `StreamRowsAsync` closes a cursor left by the cap, by a failing later request and by a consumer that stops early; a stream read to its end sends no close | `SearchQueryExecutorTests` |
| SC4 | Live, both engines: after a release the server no longer accepts the cursor; the default member (DynamoDB) sends nothing | `SearchLiveTests`, `DynamoDbQueryExecutorTests` |
| SC5 | `bearing query` releases the first page's token and answers as before; `--out` releases the token `--max-rows` left, and none when read to the end; the streamed CSV does the same; a release that fails does not fail the command; the query log holds the statement only | `SearchExposureTests` |
| SC6 | App: a re-run releases the replaced result's token once; a set a zone still holds is not released until the zone is gone; closing a tab releases; a project switch does not; with no live session nothing is sent and nothing connects; a page landing on a closed tab has its new token released | `ContinuationReleasesTests` |
| SC7 | A released set has no continuation and is cut short: it says more rows exist, cannot page, and is not exportable as complete (amended 2026-12-03) | `ContinuationReleasesTests` |
| SC8 | Rules and docs say what is closed and what is not | review |
| SC9 | Full suite green; live search suite with 0 skipped | test run |

## Change manifest

| Path | Action | Purpose |
|---|---|---|
| `src/Bearing.Core/Data/IDbProvider.cs` | modify | `IQueryExecutor.ReleaseContinuationAsync` default member |
| `src/Bearing.Data/Search/SearchProtocol.cs` | modify | close path per engine |
| `src/Bearing.Data/Search/SearchQueryExecutor.cs` | modify | release; close in `StreamRowsAsync`; remarks |
| `tests/Bearing.Data.Tests/SearchProtocolTests.cs` | modify | SC1 |
| `tests/Bearing.Data.Tests/SearchQueryExecutorTests.cs` | modify | SC2, SC3 |
| `tests/Bearing.Data.Tests/SearchLiveTests.cs` | modify | SC4 |
| `tests/Bearing.Data.Tests/DynamoDbQueryExecutorTests.cs` | modify | SC4 (default member) |
| `src/Bearing.Cli/Tools/BearingHost.cs` | modify | release what the command ends up holding |
| `tests/Bearing.Cli.Tests/SearchExposureTests.cs` | modify | SC5 (fake records releases) |
| `docs/CLI.md` | modify | D5 |
| `src/Bearing.App/Results/ContinuationReleases.cs` | create | the coordinator |
| `src/Bearing.App/Results/ContinuationPaging.cs` | modify | track + sweep when a page lands |
| `src/Bearing.App/ViewModels/ResultSetViewModel.cs` | modify | `TakeContinuation` |
| `src/Bearing.App/ViewModels/EditorTabViewModel.cs` | modify | every set the tab holds, as one enumeration |
| `src/Bearing.App/ViewModels/ExecutionViewModel.cs` | modify | track built sets; sweep when a run finishes |
| `src/Bearing.App/ViewModels/WorkspaceViewModel.cs` | modify | sweep when a tab is removed |
| `src/Bearing.App/ViewModels/ShellViewModel.cs` | modify | release all before disposing sessions; sweep entry for views |
| `src/Bearing.App/ViewModels/ShellViewModel.Projects.cs` | modify | sweep when a project is removed |
| `src/Bearing.App/Workspace/WorkspaceContext.cs` | modify | owns the coordinator |
| `src/Bearing.App/Views/ResultViewWiring.cs` | modify | sweep after Back |
| `src/Bearing.App/Workspace/ExternalScripts.cs` | modify | end a tab's transit on every path of a move (added in review) |
| `tests/Bearing.App.Tests/ContinuationReleasesTests.cs` | create | SC6, SC7 |
| `tests/Bearing.App.Tests/ContinuationPagingTests.cs` | modify | `TokenExecutor` records releases |
| `.claude/rules/data-layer.md` | modify | D5 (mechanical) |
| `.claude/rules/security.md` | modify | D5 (mechanical) |
| `README.md` | modify | D5 (mechanical) |
| `tasks/lessons.md` | modify | what this run learned (mechanical) |

## Implementation batches

1. **Contract and engine** — Core member, protocol, executor, their unit and live tests, executor remarks.
2. **`bearing` command** — `BearingHost`, `SearchExposureTests`, `docs/CLI.md`.
3. **App and words** — coordinator, view-model changes, triggers, tests; rules, README, lessons.

## Out of scope

- Shortening `page_timeout` (the reviewer's alternative; closing is the fix, and 5 minutes is spec Decision 5).
- Releasing on disconnect, eviction, a lost tunnel or a connection edit/delete: the result stays on screen.
- Connecting, or prompting, in order to release.
- A guarantee at process exit or after Ctrl+C.
- DynamoDB (its token holds nothing on the server).
- A per-result "close" command in the UI.
- A token sent to a different server after a connection's host was edited under the same key (pre-existing;
  the engine check in `SearchContinuation` is unchanged).
- `.claude/observability/` (untracked before this run; dirty-worktree, not touched).

## Assumptions

- [VERIFIED:tests/Bearing.Data.Tests/SearchLiveTests.cs] both servers answer 200 to a close with a live cursor
  (`Measured_2_closed_and_unknown_cursor_errors`), and a closed cursor is then rejected.
- [VERIFIED:src/Bearing.Data/TransactionTracking.cs] the executor decorators (`TrackedExecutor`, the demo's)
  never wrap a token engine, so the default member is what they should answer.
- [VERIFIED:src/Bearing.App/Results/ResultSetBuilder.cs] sets are constructed in one place, and only the
  single-statement run and FK navigation pass a `SourceSession`.
- [VERIFIED:src/Bearing.App/Workspace/WorkspaceContext.cs] `AllTabs` includes parked tabs.
- [VERIFIED:src/Bearing.App/ViewModels/ShellViewModel.cs] `DisposeSessionsAsync` is called fire-and-forget on
  quit.

## Risks

- **A release racing a read on the same set.** A tab closed during Load more: the sweep takes the old token
  while the page request is in flight. The server either fails that request (closed cursor) or answers with a
  new cursor, which the page-landed sweep then releases. Covered by SC6.
- **`ReplacedByRun` re-push.** Frames with late edits are pushed back after a run; the sweep counts
  `ReplacedByRun` as held, so nothing is released before `TakeReplacedByRun` has decided.
- **Up to 5 s added to a `bearing query`** when the server does not answer the close. Bounded, and only on a
  result that has more rows.
- **A `finally` in the stream** must not mask the stream's own failure: the close swallows everything.
- **Routes without their own trigger** (zone ✕, script reload) release late, at the next sweep. Stated, not
  hidden; before the next sweep the cursor is where it is today.

## Prior work check

No release, close-cursor or clear-scroll code exists in `src/` (searched: `ReleaseContinuation`, `_sql/close`,
`ClearScroll`, `point_in_time`). The only close is the test fixture's `SearchFixtures.CloseSqlCursorAsync`
(raw HTTP, test plumbing, not reachable from `src/`). `PendingEditsGuard` computes "sets nothing else on the
tab holds" for pending edits; its rules are tuned for edits (zones count only while shown), so D4 follows its
model without reusing it. Verdict: not blocked.

Ambiguity gate skipped: the request names the behaviour and the three places; the one open design (how the
app knows a set is gone) has one design that fits a set held in several places with no choke point.
