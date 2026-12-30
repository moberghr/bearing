# Security Rules (§1.x)

Local desktop tool that stores DB credentials and runs user SQL against real servers.
Shared checklist: `.claude/references/security-checklist.md`.

**Recurring principle (§1.1's rule):** never assert a cause, guarantee or arrangement nobody checked — in
code, UI text, docs or refusal messages. "Not visible", "refused" and "none" are different answers; keep
absences typed.

This file is always loaded. It holds the rules that apply everywhere, and the one line of each other §1.x rule that
must not be broken from any file. Before you change one of those areas, read the rule file named beside it.

## §1.1 — Secrets
- NEVER log, print, or write passwords to disk outside `ISecretStore`. Only the three OS stores store
  anything (`SecretToolSecretStore`, `WindowsCredentialSecretStore`, `MacKeychainSecretStore`).
- No keychain → `NoSecretStore`: `SetPasswordAsync` throws `SecretStorageRefusedException`, reads return
  null, the password is held in memory for the session. **No on-disk fallback, and DO NOT add one.**
- Surface the posture (`SecretStorageSecure` in the status bar, the dialog's amber block). The warning says
  the keychain **couldn't be reached** and shows `ISecretStore.UnavailableReason` — never a guessed cause.

## §1.2 — Write guard
- `Bearing.Sql.WriteGuard` flags DML/DDL and data-modifying CTEs on `RequireWriteConfirmation` connections.
- Lexer-based and conservative. Widening is allowed; narrowing what counts as risky needs a test and an
  argument.

## §1.8 — Never select credential-bearing catalog columns
`pg_authid.rolpassword`, `pg_subscription.subconninfo`, `pg_foreign_server.srvoptions`,
`pg_user_mappings.umoptions` (user mappings are not read at all). WHEN adding a catalog read, check what it
holds before selecting `*` or an options bag.

## The other §1.x rules, in one line each

| Rule | Never break this | Read first |
|---|---|---|
| §1.3, §1.3a, §1.6 | Query log redaction is opt-in and off by default: never assume a log is sanitized. Variable values are driver parameters, never spliced into the SQL. | `query-log.md` |
| §1.4 | Never hardcode credentials or disable certificate validation. `Require` encrypts but accepts any certificate: never call it verified. | `connections.md` |
| §1.5, §1.5a | The row count in a write confirmation never connects, never blocks and never guesses. | `writes.md` |
| §1.7 | Role grants are read-only: never generate `GRANT`/`REVOKE`. "Refused" and "none" are different answers. | `schema-tree.md` |
| §1.9, §1.9a | Read-only connections refuse writes, but read-only is not a privilege boundary: never describe it as one. | `connections.md` |
| §1.9b, §1.9c, §1.9d | How each engine enforces read-only and keeps secrets out of logs and messages. | `mysql.md`, `dynamodb.md`, `search-engines.md` |
| §1.10 | Every route that closes a tab or drops a session decides what happens to an open transaction. | `transactions.md` |
| §1.11 to §1.11e | The `bearing` command reads only, and only exposed connections. Exposure is not a sandbox: never describe it as one. | `cli.md` |
| §1.11f | A release that renames something the installer wrote must handle the copies already installed. | `releases.md` |
| §1.12 | A changed SSH host key is refused. No "trust anyway" path. | `ssh-tunnel.md` |
| §1.13 | The AWS tunnel runs the user's `aws` CLI: no Bearing code reads, stores or logs an AWS secret there. Never both tunnels on one connection. | `aws-tunnel.md` |
