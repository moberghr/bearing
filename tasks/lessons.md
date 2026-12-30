# Lessons

Reusable corrections and gotchas captured during work.

## 2026-11-06 — inline results (AvaloniaEdit inline objects)

- **What happened:** A `Dispatcher.UIThread.Post` with no priority never ran in headless tests. **Rule:** pass
  `DispatcherPriority.Normal` (or higher) when the work must follow promptly. **Why:** `Default` is the lowest
  foreground priority, below `Loaded`, which is all `ShellHarness.Pump` drains — the app would run it late, the
  test never. **When:** any post whose effect a UI test asserts.
- **What happened:** Reading `Caret.VisualColumn` inside `Caret.PositionChanged` re-raised the event from inside
  itself (revalidation), and the nested call recorded the wrong "from" line. A passing run only appeared when
  debug output happened to read the column earlier. **Rule:** guard caret handlers against re-entrancy and
  capture "before" state before touching caret properties. **Why:** AvaloniaEdit caret getters have side
  effects. **When:** any `PositionChanged` handler that reads `VisualColumn`/`Position`.
- **What happened:** An inline-object row (TextEndOfLine + InlineObjectRun) is part of its line's visual line
  and has no caret stops, so Down snapped back to the line end forever. **Rule:** step over such rows using
  `Caret.DesiredXPos` (set only by Up/Down, assigned after the position — check it in a posted callback).
  **When:** any widget embedded between editor lines.
- **What happened:** The PostgreSQL split keeps an own-line comment followed by a blank line with the statement
  above, so `StatementSpan.TrimmedEnd` can sit on a comment line. **Rule:** for "where does this statement end
  on screen", ask `ISqlDialect.CodeEnd`. **When:** placing anything relative to a statement's end.
- **What happened:** "The buffer was replaced" was first inferred in the view (same tab, different text) and
  missed background-tab reloads. **Rule:** react where the replacement happens (`ScriptFileSync.Reload`,
  `LoadScriptIntoSelectedAsync`), not by diffing in `MainWindow`. **When:** per-tab state tied to buffer offsets.

## 2026-11-19 — DynamoDB provider (fourth engine)

- **What happened:** `dotnet build` failed NU1301 on a missing Visual Studio fallback package folder from the machine's
  global NuGet config; the repo's `nuget.config` clears sources but not fallback folders. **Rule:** on such a host pass
  `-p:RestoreConfigFile=<a config that clears <fallbackPackageFolders>>`; don't edit machine config. **When:** a red
  baseline that names a "local source" that doesn't exist.
- **What happened:** DynamoDB Local 3.1 rejected the placeholder access key `bearing-local` (hyphen) with "access key
  ID or security token is invalid"; unit tests only inspected the signed request and missed it. **Rule:** placeholder
  AWS keys are letters/digits only, and a sign-in path is proven by a live round trip, not a header assertion.
- **What happened:** an engine whose server identity lives in an `Options` entry (DynamoDB `Endpoint`) was invisible to
  `SameNetwork` / `SamePool`, so an endpoint-only edit kept the old schema and pool. **Rule:** any option that decides
  which server is reached belongs in both comparisons. **When:** adding a connection field outside Host/Port/Database/User.
- **What happened:** `ProviderTraits.For` falls back to Postgres for an unknown id, so registering a provider before its
  traits arm would silently pair it with the Postgres dialect. **Rule:** register a provider in the same commit as its
  traits arm.
- **What happened:** the App and the CLI each gathered scan facts; the copies drifted within a day (only one padded a
  SELECT the reduction skipped, so the App ran it unasked). **Rule:** a run/refuse decision both hosts need lives once
  in Sessions (§2.6), including its fail-closed padding.
- **What happened:** the spec assumed the PostgreSQL lexer reads PartiQL identically; seven divergent forms were found.
  **Rule:** decline divergent batches individually (widening only) rather than turning the guard off for the engine,
  which would empty the CLI allow-list.

## 2026-11-21 — Elasticsearch and OpenSearch engines (fifth and sixth)

- **What happened:** the spec was written from vendor docs, and the live containers contradicted it in five places
  (a bare index name with a dot does not parse on Elasticsearch SQL; OpenSearch answers anything it cannot page
  through a legacy engine that mislabels column types; an ES|QL answer can be HTTP 200 and partial; ES|QL block
  comments nest; PPL names integer types `int` / `bigint`). Eight batches were built on the cited behaviour before
  the live batch ran. **Rule:** for an engine reached over a wire protocol, stand the container up and measure the
  assumptions FIRST (a short probe batch), then write the protocol and dialect batches. **When:** any spec whose
  assumptions list cites docs for server behaviour.
- **What happened:** an error built by Bearing quoted the cell value that did not fit its column; through
  `bearing --out` that text reached the query log, where literal redaction does not apply. **Rule:** a message
  Bearing composes names the column, the type and the kind of value — never row data, a cursor or a credential.
  Server-authored error text is scrubbed and passed on; text we build must not need scrubbing. **When:** any new
  exception or `QueryError` in a provider.
- **What happened:** the test for "fall back to plain http only on a TLS handshake failure" passed with the filter
  removed (a closed port fails both attempts the same way). **Rule:** for a fail-closed branch, delete the branch
  once and watch the test go red before trusting it. **When:** tests of fallbacks, filters and refusals.
- **What happened:** the CLI was specified not to repeat server notices; a later decision put "this answer is
  partial" into the same notice, and the unattended host silently lost it (three reviewers raised it). **Rule:**
  when a field gains a meaning that marks an answer incomplete, re-check every host that drops the field.
  **When:** adding a case to `QueryResult.Notice` / `Message` / `Truncated`.
- **What happened:** `SamePool` (App) and `SameConnection` (Sessions) disagreed about options that decide sign-in,
  so a saved change kept the old sign-in on lease-based reads. **Rule:** an option that decides how a pool signs in
  goes in `ProviderTraits.PoolOptions`; one that decides which server is reached goes in `NetworkOptions`.
  **When:** adding a connection option to any engine.
- **What happened:** the SSH test bastion stopped answering after back-to-back full runs, and 8 live tunnel tests
  failed in `SshTunnels.ConnectAsync` with no SSH banner. **Rule:** `docker restart bearing-ssh-test`, then re-run
  `LiveSshTunnelTests`, before reading it as a code failure. **When:** a red full suite whose only failures are
  that class.

## 2026-12-03 — closing search cursors (PR #205 review)

- **What happened:** the search engines were built handing every paged SQL result a server cursor that nothing
  closed; a PR reviewer found it, and the fix then needed a Core contract member, the engine, the command and the App. **Rule:**
  a server-side handle a client receives (cursor, scroll, point-in-time, lease) gets an owner and a release path
  designed with it, in the same spec — "it expires on the server" is a decision to write down, not a default.
  **When:** any engine or protocol that hands back a token holding something on the server.
- **What happened:** in the App one result set is held by the pane, its Back stack, a run's replaced frames and
  inline zones at once, with no single point through which sets leave a tab; hooking each mutation would have
  released sets a zone still showed. **Rule:** release by reachability — track what holds the resource, and on a
  few named triggers release what no live owner reaches (parked owners count) — and keep the decision a pure
  function so "still held" is tested without a UI. **When:** freeing anything tied to a view-model object that
  several collections share.
- **What happened:** the obvious "run finished" sweep point inside `ExecutionViewModel` ran before the inline
  coordinator (which awaits the run) had taken the replaced frames and replaced the zones, so it would have released
  nothing. **Rule:** when a step must follow work the caller does after awaiting you, post it behind that work
  (here `DispatcherPriority.ContextIdle`) rather than run it at your own end; off the UI thread, run it at once so
  view-model tests still see it. **When:** any "after the run" hook in a method the inline coordinator wraps.
- **What happened:** review found quit awaiting the best-effort cursor closes (up to 5 s) before the mandatory
  session disposal, and the command's `--out` paths closing inside the timed span the query log records. A 2 s
  budget was the first fix; the second review removed it — quit is fire-and-forget, so any wait before the disposal
  let process exit drop every engine's pools and tunnels undisposed. Now the closes are started (they need the
  sessions live) and the disposal follows in the same synchronous stretch, the starting step wrapped so it cannot
  throw past it. **Rule:** best-effort cleanup never stands in front of mandatory cleanup — not even for a short
  budget: start it first if it needs what the mandatory step tears down, then do the mandatory step at once. Work
  outside the thing being measured runs after the clock stops — hand its inputs out rather than doing it where they
  arise. **When:** adding cleanup to a shutdown, dispose or logged path.
- **What happened:** a tab moved to another project is in no tab list between `Detach` and `Adopt`, and one path of
  the move drops it instead. The first fix held tabs in transit by weak reference so a dropped one would stop
  counting once collected — which made "are its cursors released" depend on when the garbage collector ran, pinned
  only by a test calling `GC.Collect`. **Rule:** a lifetime the code that starts it knows exactly is ended by that
  code, on every path (`try`/`finally`), and held strongly meanwhile — never inferred from garbage collection.
  **When:** any "between two steps" state another component reads.
- **What happened:** the approved spec said a released result "no longer says it has more"; §5.8 already said a cut
  set never looks complete, and a released result that is still on screen would have read as the whole answer and
  exported as one. It was caught after implementation and cost a gate re-open. **Rule:** when a spec gives a result
  set a new state, check it against the standing result-set invariants (§5.8: `HasMore`, `IsCutShort`, export
  refusal) while writing the spec, and write the state in those terms. **When:** any spec that changes what a
  `ResultSetViewModel` can be.
- **What happened:** a test of "awaited, not fire-and-forget" passed against a fire-and-forget implementation,
  because the fake answered with a completed task. **Rule:** a fake that proves waiting holds a gate, and the test
  asserts "not complete" before opening it. **When:** any test whose claim is that something is awaited.

## 2026-12-20 — AWS Session Manager tunnel (second tunnel kind)

- **What happened:** the spec assumed, from another tool's source, that a failed `aws ssm start-session` exits
  non-zero before its ready line with the cause on stderr. The probe run before any code showed a host the bastion
  cannot resolve prints the ready line first, then the cause on **stdout**, and exits **0** — and that stderr always
  ends with a plugin version warning. It cost one gate re-open and no rework, because nothing was built yet.
  **Rule:** when a feature drives an external CLI, probe its *failure* shapes before the spec is sealed — which
  stream, which exit code, before or after the "ready" line — not only the happy path; a ready marker is a line the
  tool printed, not proof it is ready. **When:** any spec whose readiness or error handling rests on another
  program's output.
- **What happened:** the plan told the probe to write its results into the plan file, and the plan was sealed at
  approval; writing them there would have made the approval stale. **Rule:** measured results go in a sibling file
  the plan points to, never into a sealed spec or plan. **When:** a plan with a measure-first step.
- **What happened:** the checkpoint note recorded the user's real AWS profile and bastion names for the live test,
  and an implementer agent that read it used them as fixture values in five test files; a reviewer caught it before
  anything was committed. **Rule:** values a user gives for a live run stay in environment variables and the
  scratchpad — not in checkpoint notes — and every implementer brief says to use neutral fixture names.
  **When:** a run that mixes live values with delegated implementation.
- **What happened:** on this Windows host `./build/test-ssh.sh` failed under Git Bash: `docker exec … /config/…`
  was rewritten to a Windows path, the bastion stayed unconfigured and three live SSH tests were red at the
  baseline. **Rule:** run the `build/test-*.sh` container scripts with `MSYS_NO_PATHCONV=1` on Windows, and read a
  red live test at the baseline as an environment question first. **When:** starting test containers from Git Bash.
- **What happened:** an identity check that timed out was read as "AWS refused the identity", which would have
  opened a browser login and started a cooldown for someone who was merely offline; and "CLI not found" was said for
  a CLI that exists but would not start. Both passed every test and were found by the silent-failure review.
  **Rule:** when a typed result has a "could not tell" member (timed out, could not run), every consumer decides
  that member explicitly — it never falls into the branch for a real answer — and a sentence names only what was
  checked. **When:** mapping an external call's outcomes onto a decision.

## 2026-12-20 — Elasticsearch 6.8 and the challenge-less 401 (#209)

- **What happened:** the issue's two failures and three more (typed mappings, `/_xpack/sql`, ES|QL's 405) were all
  found by a 20-minute probe against 6.8.23 / 6.8.23-oss / 7.6.2 containers before any code; the live 6.8 suite then
  reproduced the reported errors exactly when the version decisions were switched off. **Rule:** for a version or
  flavour report, probe the old release's container over raw HTTP first and keep the table in the spec. **When:** any
  "doesn't work on version X" issue against an engine reached over a wire protocol.
- **What happened:** the first cut cached "version unknown" for every non-2xx root answer; three reviewers found that
  a transient answer (5xx, a gateway's 401) would then pin the wrong paths for the pool's life, or skip the floor.
  **Rule:** cache an "unknown" only for an answer that describes the server (403/404/405); a transient one is unknown
  for that call, and one that says nothing at all (5xx/429) fails naming the request rather than guessing. **When:**
  any lazily read server fact that later requests depend on.
- **What happened:** `dotnet format` (whole solution) rewrote 13 files outside the change (pre-existing drift, e.g.
  stacked `lock`s). **Rule:** run `dotnet format --include <changed files>` and restore anything else it touched.
  **When:** every pre-commit format step on this repo until the drift is fixed.

## 2026-12-21 — AWS tunnel: Host as an EC2 Name tag

- **What happened:** a new parser test row used the private address the live lookup had just printed, one day
  after the lesson about live values in fixtures; two reviewers flagged it before it was pushed. **Rule:** a value
  seen in a probe or a live run is never typed into a test — write the fixture value first (`10.0.0.5`,
  `db-server`), and grep the diff for the live values before committing. **When:** writing parser or sentence tests
  right after probing a real system.
- **What happened:** the spec's last criterion said "both format checks exit 0", but `dotnet format whitespace
  --verify-no-changes` already fails at the base commit on 15 files this change never touched, so the criterion
  could not be met as worded. **Rule:** capture the format checks in the baseline with the build and tests, and
  word the criterion as "no format finding in a changed file". **When:** writing a build-and-format success
  criterion.
- **What happened:** a headless dialog test assumed a new connection's Host is blank; the provider declares
  `localhost` as the field's default, so the "Host is required" line never showed and the test failed for a reason
  unrelated to the code. **Rule:** read a dialog's starting state from the provider's `ConnectionFields` defaults
  before asserting on an "empty" form; start from a saved connection when a blank value is the case under test.
  **When:** writing `ConnectionEditorTests` that depend on an initial field value.
