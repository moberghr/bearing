---
paths:
  - "src/Bearing.Data/MySql/**"
  - "src/Bearing.Sql/MySql*.cs"
  - "tests/**/MySql*.cs"
  - "build/test-db-mysql.sh"
---

# MySQL / MariaDB (§1.9b, §5.1a)

## §1.9b — MySQL / MariaDB
- Read-only = `set session transaction read only` in a MySqlConnector **connection-opened callback**, which runs on
  every new *and every reset* pooled connection (§1.9's "not a `SET`" rule, met another way). Server refuses with
  1792. Timeout = `DefaultCommandTimeout` (MySqlConnector issues `KILL QUERY`), applied after the options bag.
- DDL, `LOCK TABLES` etc. **commit implicitly**: `MySqlDialect.TransactionControl` names them
  ("CREATE (commits implicitly)") so manual-commit refuses them while a transaction is held or would open (§1.10).
  Temporary tables excepted.
- `sql_mode` is unknown to the lexer: `MySqlWriteGuard.Describe` reads a batch with a backslash under the default
  **and** the `NO_BACKSLASH_ESCAPES`/`ANSI_QUOTES` readings, appending any statement only another reading sees
  (widening only). `StatementRisk.CommitsImplicitly` (from `ISqlDialect.CommitsImplicitly`, never the label)
  marks implicit commits: manual-commit refuses them like explicit control, the external policy as "not a read".
- Scanner lexes `/*! … */` as code (the server runs it); `RevealExecutableComments` does the same for the external
  name scan. `SqlLiteralStyle.MySql` escapes backslashes.

## §5.1a — MySQL / MariaDB (`Bearing.Data/MySql`)
One provider (`mysql`) and one dialect for both engines. Differences are server facts, read from the handshake
version (`MySqlServerFlavor`) where they matter — never a user setting.
- `INSERT … RETURNING` only on MariaDB 10.5+; the executor picks `SqlWithoutReturning` up front elsewhere. No
  engine reads back an UPDATE.
- Ids are derived (`MySqlMetadataReader.StableId`, FNV over schema+name) and resolved back by re-hashing the
  table list. A database is the snapshot's one schema; column origin is by name with the database as catalog.
- A run of non-row statements comes back as one result with the batch total (measured; like SqlClient).
- A killed `SLEEP()`/`BENCHMARK()` *returns* (1 / 0) instead of failing — use a real query in timeout tests.
- `AllowUserVariables` on, `ConvertZeroDateTime` on, `AllowLoadLocalInfile`/`AllowPublicKeyRetrieval` reserved.
- `ExecuteWriteAsync` **prepares** each parameterized command (binary binding): the driver inlines unprepared
  values with escaping that ignores the server's `NO_BACKSLASH_ESCAPES`. `NoBackslashEscapes`/`IgnorePrepare` reserved.
- Reads are lossless: `TreatTinyAsBoolean` **off** (`tinyint(1)` holding 2 reads 2, not True) and `GuidFormat=None`
  (`char(36)` is text — a non-GUID value would fail the whole result). Both stay settable from the options bag.
- Session time zone is **not** supported (named zones need the server's tz tables).
