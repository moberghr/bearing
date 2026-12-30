---
paths:
  - "tests/**"
  - "build/test-*.sh"
  - ".github/workflows/ci.yml"
---

# Testing Rules (§4.x)

xUnit across `tests/Bearing.{App,Cli,Data,Persistence,Sql,Updates}.Tests` (+ `tests/Shared`).
Supplement: `.claude/references/dotnet/testing-supplement.md`.

## §4.1 — Framework & doubles
- **xUnit v2** (2.9.3) only. No NUnit/MSTest, and no package depending on `xunit.v3.*` (CS0433
  ambiguity — why `Avalonia.Headless.XUnit` isn't used). A v3 migration also means replacing
  `Xunit.SkippableFact`; it is deliberate, never a side effect.
- No mocking library — hand-rolled fakes in each project's `Fakes.cs`. No EF / InMemory.

## §4.2 — Live database tests skip, and a skip is not a pass
- Postgres: `SkippableFact` + `await PgTestServer.RequireAsync(factory)` (`tests/Shared/PgTestServer.cs`,
  defaults to `squirrel-pg-test` on 55434, override via `BEARING_TEST_PG_*`). SQL Server:
  `MsSqlTestServer` / `BEARING_TEST_MSSQL_*`, `bearing-mssql-test` on 1433. MySQL provider: `MySqlTestServer`
  / `BEARING_TEST_{MARIADB,MYSQL}_*`, `bearing-mariadb-test` on 13306 and `bearing-mysql-test` on 13307 — every
  live test is a theory over **both** engines.
- DynamoDB: `DynamoDbTestServer` (`tests/Shared/DynamoDbTestServer.cs`) / `BEARING_TEST_DYNAMODB_ENDPOINT` (default
  `http://localhost:18000`), `bearing-dynamodb-test` from `amazon/dynamodb-local` on 18000 (image override
  `BEARING_TEST_DYNAMODB_IMAGE`). In memory, and no credential to set: a loopback endpoint with a blank profile signs
  with placeholder keys. Fixture tables are made through the SDK's own client, not the provider under test, each with a
  unique name and dropped when the test is done (§4.7).
- Elasticsearch / OpenSearch: `SearchTestServer` (`tests/Shared/SearchTestServer.cs`), four containers from
  `./build/test-db-search.sh` — `bearing-elasticsearch-test` on 19200 and `bearing-opensearch-test` on 19201
  (security off, plain HTTP), `bearing-elasticsearch-secure-test` on 19202 (HTTPS with a certificate from its own
  CA, user `elastic`: TLS mode Require; Verify Full refuses it), `bearing-elasticsearch6-test` on 19203
  (Elasticsearch 6.8.23, the floor, `SearchLegacyLiveTests`; its fixtures are `LegacyFixtures()`, which create
  indices typeless and bulk through `_doc`). Overrides `BEARING_TEST_ELASTICSEARCH_ENDPOINT`,
  `BEARING_TEST_OPENSEARCH_ENDPOINT`, `BEARING_TEST_ELASTICSEARCH6_ENDPOINT`,
  `BEARING_TEST_ELASTICSEARCH_SECURE_ENDPOINT` / `_SECURE_PASSWORD`; images
  `BEARING_TEST_{ELASTICSEARCH,OPENSEARCH}_IMAGE`. None on 9200 (a developer's own cluster may be there). Every
  live test is a theory over **both** engines where both have the behaviour; fixtures (indices, aliases, streams,
  API keys) are uniquely named and removed when the test is done (`SearchFixtures`).
- Never a plain `[Fact]` that fails without a DB; never a `catch { return false; }` probe.
- Containers: `./build/test-db.sh`, `./build/test-db-mssql.sh`, `./build/test-db-mysql.sh` (starts both), `./build/test-db-dynamodb.sh`, `./build/test-db-search.sh` (starts all four). WHEN a change touches a provider, run its
  container before reporting a result.

## §4.3 — UI: headless tests assert, eyeball QA confirms
- NEVER report a UI change as visually verified. Say what was asserted; the user must eyeball-QA.
- Headless tests (`tests/Bearing.App.Tests/Ui/`) are for claims only a realized visual holds (a brush on a
  live cell, a scroll offset, a measured width, what input does to a real control). Logic that can be a pure
  helper goes in a helper first (§2.5).

## §4.4 — Assertions
Assert observable behaviour, not "does not throw". Match the target project's naming and fixtures.

## §4.5 — Headless UI harness (`Avalonia.Headless` 12.1)
- No `[AvaloniaFact]`: write `public Task Name() => _ui.Run(() => { … });` with `UiTestSession` injected,
  and `[Collection(UiTestCollection.Name)]` (no parallelism). Fresh `Application` per test, the real `App`
  via `AppBuilderFactory.Configure()`, Skia rendering (`UseHeadlessDrawing = false`).
- Use the real composition root (`ResultsHarness.Show`, `ShellHarness`). Never re-assemble a DataGrid.
- Grid virtualizes: give the window size, call `ResultsHarness.Pump`, keep fixtures small. Find cells via
  `ResultsHarness.Cell` (the `(row, column)` tag) — no test-only hooks in production visuals.
- Input only works on something genuinely focused (use `ShellHarness`, assert `IsFocused`). Assert the
  handler ran before asserting its effect.
- Setting `TextBox.Text` raises no `TextChanged` — type via `KeyTextInput` (`ConnectionEditorProbe.Type`).
  `ComboBox.SelectedIndex` does raise `SelectionChanged`.
- Synthetic drags need `RawInputModifiers.LeftMouseButton` on every move. Press a tab at its label (~20%
  across), not its centre.
- `async void` completion isn't reliably observable — assert the synchronous half, or test on the VM.
- Syntax colouring is not reliably assertable; verify by eye.
- Shared brushes must be immutable (`IImmutableBrush`); per-`Application` caches (`AtAlphaCached`). Don't
  disable collection parallelism to hide such bugs.

## §4.6 — Demo fixtures (`tests/Bearing.App.Tests/Demo/`)
- Prefer the demo data (`DemoCatalog` / `DemoProvider` in `src/Bearing.Demo`) for UI data; let FK/PK/editability come from resolution, not set on the VM.
- **Never test FK/PK/editability resolution here** — that belongs in `Bearing.Data.Tests` against live
  pagila.
- Keep fixtures deterministic (no clocks, GUIDs). Fakes must follow the real executor loops.

## §4.7 — Live tests assert the server, not our assumptions
- When a live assertion fails, establish which side is wrong first:
  `docker exec squirrel-pg-test psql -U postgres -d pagila -Atc "…"`. Look up fixture contents; never
  assume (pagila sequences have no `OWNED BY`; `payment` is partitioned; sequences are `bigint`).
- Objects a test creates go in their own schema, dropped in `finally`. Cluster-wide teardown: one statement
  per call.
