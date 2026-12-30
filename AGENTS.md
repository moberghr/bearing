# Bearing: project rules for AI coding tools

> This file is the single source of project rules, for every AI coding tool. `CLAUDE.md` imports it.
> The details live in `.claude/rules/`, split by area. Claude Code loads each of those files by itself when you open
> matching code. Other tools must open them by hand: see [Where the detailed rules are](#where-the-detailed-rules-are).
> Sections marked `## Custom:` are preserved if regenerated.

## What this is

Bearing is a cross-platform **Avalonia 12.1 desktop** SQL query tool & script manager (.NET 10), plus the read-only
`bearing` command.

- **Database targets:** six engines — PostgreSQL, Microsoft SQL Server, MySQL/MariaDB, Amazon DynamoDB, Elasticsearch and OpenSearch — behind `IDbProvider` (connect/metadata/execute) + `ISqlDialect` (the SQL text). DynamoDB is read-focused (§5.1b, §1.9c); Elasticsearch and OpenSearch are query-only — no grid editing, transactions, plans or Activity panel (§5.1c, §1.9d).
- **Data layer:** raw ADO.NET — Npgsql (PostgreSQL targets), Microsoft.Data.SqlClient (SQL Server targets), MySqlConnector (MySQL + MariaDB targets, one provider), the AWS SDK for .NET (DynamoDB targets, PartiQL `ExecuteStatement`), plain `HttpClient` + JSON with no client package (Elasticsearch and OpenSearch targets, `Data/Search`, §5.1c), Microsoft.Data.Sqlite (local query log + workspace). **No ORM, no MediatR.**
- **SQL intelligence:** ANTLR4 grammars for PostgreSQL, T-SQL and MySQL behind one antlr4-c3 completion engine. The other three engines have no grammar and borrow or hand-write their scanning; `.claude/rules/completion.md` says how.
- **UI:** Avalonia + AvaloniaEdit (editor) + Avalonia DataGrid (results); MVVM via CommunityToolkit.Mvvm.
- **DI:** manual composition root in `src/Bearing.App/App.axaml.cs` (no container).
- **Layout:** `src/Bearing.{Core,Sql,Data,Persistence,Updates,Sessions,Results,Demo,App,Desktop,Cli}` — dependency-free `Core` ← `Sql`/`Data`/`Persistence`/`Updates` ← `Sessions` ← `App` ← `Desktop`. `Sessions` is the windowless connect/credential/refusal layer and `Results` the formatters and exporters, both shared by two hosts (§2.6, §2.7), and `Cli` is that second host — the `bearing` command: read-only access to exposed connections, and with no arguments it opens the app (the GUI apphost is `bearing-app`, §1.11). Full diagram: §2.2.
- **Distribution:** Velopack installers + delta auto-update on this repo's GitHub Releases. **Cutting a release is publishing a GitHub Release** — `.github/workflows/release.yml` tests, builds all three platforms (macOS on its own runner — Velopack cannot cross-build it) and verifies the assets landed; the version is the git tag via MinVer, so nothing in the tree is bumped (§9.6a). See `docs/RELEASING.md`. `build/release.sh` is the older archive path, kept.

## Build, test, run

- **Build:** `dotnet build`. The first build needs the network: `Antlr4BuildTasks` downloads a JRE and the ANTLR tool.
- **Test one project at a time:** `dotnet test tests/Bearing.Sql.Tests`, then `Data`, `Persistence`, `Updates`, `App`,
  `Cli`. A plain `dotnet test` runs the projects in parallel, and `Bearing.App.Tests` and `Bearing.Data.Tests` share one
  Postgres container, so a different test fails each time for no real reason (see the header of `.github/workflows/ci.yml`).
- **Live tests skip without their containers, and a skip is not a pass** (§4.2). Start the ones you touch, no environment
  variables needed:

  | Script | Starts |
  |---|---|
  | `./build/test-db.sh` | Postgres on 55434 |
  | `./build/test-db-mssql.sh` | SQL Server on 1433 |
  | `./build/test-db-mysql.sh` | MariaDB on 13306, MySQL on 13307 |
  | `./build/test-db-dynamodb.sh` | DynamoDB Local on 18000 |
  | `./build/test-db-search.sh` | Elasticsearch on 19200, 19202 (secured) and 19203 (6.8), OpenSearch on 19201 |
  | `./build/test-ssh.sh` | SSH bastion in front of the MariaDB container (start that one first) |

- **A green CI run does not cover everything.** CI does not run `Bearing.Cli.Tests`, and it starts no SQL Server, so those
  live tests skip there. Run both yourself when you touch them.
- **Run the app:** `dotnet run --project src/Bearing.Desktop`. Its launch settings use the `dev` profile, so it never touches
  the installed app's data. `src/Bearing.Cli` has no such setting: set `BEARING_PROFILE=dev` yourself, or it reads and logs to
  the real one.
- **Format:** `dotnet format --verbosity quiet --include <the files you changed>`. Without `--include` it also rewrites files
  you did not touch.

## Critical rules (always apply)

Highest-impact rules — most damaging when broken. Full standards live in `.claude/rules/`.

- **§0.1 — IMPORTANT: NEVER add a package or project reference to `Bearing.Core`.** It is dependency-free abstractions (interfaces + records) only; every other project depends on it, not the reverse. (§2.1)
- **§0.2 — IMPORTANT: NEVER claim UI or visual behavior is verified.** Headless UI tests exist now (`tests/Bearing.App.Tests/Ui/`, #62) and can assert a property, offset or measurement on a realized control — they cannot say it *looks right*. Report what was asserted; visual changes still need the user's eyeball QA. (§4.3, §4.5)
- **§0.3 — NEVER log passwords or weaken the secret-store / `WriteGuard` posture without explicit approval.** (§1.1)
- **§0.4 — WHEN adding UI code, DO NOT re-grow `MainWindow.*.cs`, `ResultView.*.cs` or `ShellViewModel*.cs`.** These three god objects were decomposed (2026-08-10) and are composition roots, but each has more than doubled since. Extract new behavior into a View/Control, a coordinator, or a pure helper under `Results/` or `Input/` rather than appending. (§9.1)
- **§0.5 — WHEN code touches a DB, connection, or SQL, DO NOT place it in a View or code-behind.** Logic belongs in a ViewModel or the `Core`/`Sql`/`Data` layers. (§2.2)

## Conventions

- **Style:** file-scoped namespaces, `var` for locals, early return over `else`, braces on all control flow, except an `if` that only leaves: `if (…) return;` on one line is fine, and so are `throw`, `continue` and `break`. Older one-line statements that do something else stay as they are until you change them. Full guide: `.claude/references/dotnet/coding-guidelines.md`.
- **Testing:** xUnit v2 only (no NUnit/MSTest). No mocking library and no EF InMemory — use hand-rolled fakes (`tests/**/Fakes.cs`). Live database tests use `Xunit.SkippableFact` + `BEARING_TEST_*`. Headless UI tests in `tests/Bearing.App.Tests/Ui/` on `Avalonia.Headless` (§4.5).
- **Input:** keyboard handling goes through the unified `src/Bearing.App/Input/` pipeline (keymap + command registry); register a command, don't hand-roll `OnKeyDown`.
- **Data:** propagate `CancellationToken` through async DB calls; keep DML parameterized; respect `SessionLease` on long reads.
- **Best effort:** a failed save, log write or cleanup must never crash the app; show it in the status bar (§5.2).
- **Git:** commits are opt-in (don't commit/push unless asked); short lowercase imperative messages.
- **`§` numbers:** code comments, tests and docs cite these rules by number. Never renumber one; a new rule gets a new number. `§3.x` in code means `docs/redesign/SPEC.md`.

## Where the detailed rules are

All in `.claude/rules/`. Read the file before you change that area.

| File | Rules | Read it when you touch |
|---|---|---|
| `security.md` | §1.1, §1.2, §1.8, and one line for each other §1.x | anything (always loaded in Claude Code) |
| `git-workflow.md` | §8.x | commits and branches (always loaded in Claude Code) |
| `architecture.md` | §2.x | any code under `src/`, project references |
| `testing.md` | §4.x | tests, test containers, CI's test job |
| `data-layer.md` | §5.2, §5.7, §5.8 | providers, SQLite storage, batches and paging |
| `connections.md` | §1.4, §1.9, §1.9a, §5.3, §9.4, §9.4a | connecting, TLS, read-only, timeouts, pools, sessions |
| `postgres.md` | §5.1, §5.5, §5.5a | the Postgres provider, dates and time zones |
| `mysql.md` | §1.9b, §5.1a | the MySQL / MariaDB provider and dialect |
| `dynamodb.md` | §1.9c, §5.1b | DynamoDB, PartiQL, scan confirmation |
| `search-engines.md` | §1.9d, §5.1c | Elasticsearch, OpenSearch, paging by cursor |
| `writes.md` | §1.5, §1.5a, §5.4, §5.4a, §5.4b | generated DML, inline edits, write confirmation |
| `transactions.md` | §1.10 | manual commit, closing tabs, dropping sessions |
| `query-log.md` | §1.3, §1.3a, §1.6 | the query log, redaction, audit export, `:name` and `@set` variables |
| `ssh-tunnel.md` | §1.12 | SSH tunnels and host keys |
| `aws-tunnel.md` | §1.13 | AWS Session Manager tunnels, `aws` CLI sign-in |
| `cli.md` | §1.11 to §1.11e | the `bearing` command, exposed connections |
| `releases.md` | §9.6, §9.6a, §1.11f | packaging, updates, versioning, the Windows installer |
| `completion.md` | §9.5, §9.11 | SQL completion, go to definition |
| `schema-tree.md` | §1.7, §5.6, §9.8, §9.9, §9.9a, §9.9b, §9.10b, §9.14 | the explorer tree, catalog reads |
| `project-specific.md` | §9.1, §9.2, §9.3 | any code in `Bearing.App` |
| `ui-chrome.md` | §9.3a, §9.12, §9.17 | tabs, connection bar, colours, window layout |
| `results-grid.md` | §9.10, §9.10a, §9.10c, §9.15, §9.16 | the results grid, sort and filter |
| `activity-panel.md` | §9.13, §9.13a | the Activity panel |
| `demo-mode.md` | §9.7 | demo mode |

## Reference docs (read on demand)

- `docs/seams.md` — extension points that already exist. Read it before you add a setting, an export format, a grid action or a shortcut.
- `tasks/lessons.md` — mistakes already made here and the rule each one left. Read it before inline-result, provider, search-cursor or headless-UI-test work.
- `.claude/references/architecture-principles.md` — layering + known debt
- `.claude/references/dotnet/coding-guidelines.md` — full C# style guide
- `.claude/references/security-checklist.md` — security checklist (shared)
- `.claude/references/pre-commit-review-list.md` — fast pre-commit checks
