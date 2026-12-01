# Plan — verified saved password never re-prompts as if missing

Spec: docs/specs/2026-12-01-verified-password-no-prompt.md

## Batch 1 — Classification split
Files: DbErrorKind.cs, PostgresProvider.cs, SqlServerProvider.cs, MySqlProvider.cs,
ProviderClassificationTests.cs, LoginClassificationLiveTests.cs.
- Add `DbErrorKind.LoginBlocked` (appended — enum values are not persisted, but append anyway).
- Postgres: `FromSqlState` 28P01 → Authentication, other `28*` → LoginBlocked; message scan `28000` → LoginBlocked
  (checked after 28P01 / "authentication failed").
- SQL Server: 18456 → Authentication; 4060, 18452, 18470, 18486, 18487, 18488 → LoginBlocked.
- MySQL: 1045, 1698 → Authentication; 1044, 1820, 1862 → LoginBlocked (QueryError path keeps 1044 → Unknown).
- Tests first: unit table per engine; live: PG NOLOGIN role (28000), MSSQL missing db (4060) + disabled login
  (18470), MariaDB/MySQL user without privilege on a database (1044). Objects created and dropped in finally.
Acceptance: SC1, SC2. Boundary: no Sessions/App change.

## Batch 2 — Verified store
Files: IVerifiedLogins.cs (Core), FileVerifiedLogins.cs (Persistence), VerifiedLoginsStoreTests.cs.
Acceptance: SC3. Boundary: Core gets an interface only, no reference.

## Batch 3 — Sessions
Files: CredentialResolver.cs, AuthRetry.cs, Fakes.cs (FakeVerifiedLogins, prompt message capture),
VerifiedPasswordTests.cs.
Acceptance: SC4, and existing CredentialResolverTests / PromptedPasswordSaveTests stay green.

## Batch 4 — App
Files: WorkspaceContext.cs, ShellViewModel.cs, App.axaml.cs, DemoWorkspace.cs, ConnectionsViewModel.cs,
ExecutionViewModel.cs, SchemaNodes.cs, SidebarView.axaml(.cs), VerifiedPasswordAppTests.cs.
Acceptance: SC5, SC6.

## Gate sequence
batch checkpoint (build + affected tests) after each batch → full `dotnet test` with PG/MSSQL/MySQL
containers → `dotnet format --verify-no-changes` → drift check → review lanes → report via `work report`.
