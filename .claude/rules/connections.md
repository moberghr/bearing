---
paths:
  - "src/Bearing.Sessions/**"
  - "src/Bearing.Core/Data/{ConnectionInfo,CredentialKind,ExternalAccessPolicy,IDbProvider,SessionPolicy,TlsMode,TlsPolicy}.cs"
  - "src/Bearing.Cli/Tools/BearingHost.cs"
  - "src/Bearing.Data/**/*{ConnectionFactory,ConnectionString,Provider}.cs"
  - "src/Bearing.App/Connections/**"
  - "src/Bearing.App/ViewModels/ConnectionsViewModel.cs"
  - "src/Bearing.App/Views/{ConnectionDialog*,DialogCredentialPrompt.cs,MainWindow.ConnectionCommands.cs}"
  - "src/Bearing.App/Results/QueryErrorText.cs"
  - "tests/**/{Connection,ConnectFailure,Credential,SessionPolicy,SqlServerConnection,Tls,WriteRefusal}*.cs"
---

# Connections, Sessions and Pools (§1.4, §1.9, §5.3, §9.4)

Engine-specific halves of these rules: §1.9b in `mysql.md`, §1.9c in `dynamodb.md`, §1.9d in `search-engines.md`.
Session time zone (§5.5a) is in `postgres.md`, tunnels (§1.12) in `ssh-tunnel.md`.

## §1.4 — Connections / TLS
- Transport security is `ConnectionInfo.Tls` (`TlsMode`); `sslmode` is **reserved** in
  `PostgresConnectionString` so the options bag can't outrank the field. `TlsPolicy` resolves it (legacy bag
  value only while the field is untouched); new non-loopback connections default to requiring encryption.
- `Require` encrypts but accepts any certificate — never describe it as verified; don't collapse modes to a
  bool. Never hardcode credentials or disable cert validation.

## §1.9 — Read-only and statement timeout ride the startup packet (#99 / #105)
- `ConnectionInfo.ReadOnly` / `StatementTimeoutSeconds` are fields; `options` is **reserved** in
  `PostgresConnectionString`. `StartupOptionsFor` composes `-c default_transaction_read_only=on -c
  statement_timeout=<ms>`. **DO NOT replace with a `SET`** — it reaches one pooled socket, not all
  (`SessionPolicyTests` pins this).
- Read-only is **not a privilege boundary** (user can `SET` it off) — never describe it as one.
- Read-only connections **refuse** writes (`WriteRefusal`, before the guard prompt); the guard is not
  narrowed. Client refusal is the early half; the server is the enforcement.
- Grid editing: `EditabilityResolver.ResolveWithReason` reports read-only first. Read-only never touches the
  beacon (§9.3a) — show it in the connection picker's tooltip (`PickerTip`), the tab hover card
  (`ConnectionDetail`) and the status bar's safety note (`SafetyNote`).
- These settings define a pool: `SameConnection` and `SamePool` compare them. `SameNetwork` must NOT (it
  governs tree/snapshot/import identity).
- Timeout clamped to `SessionPolicy.MaxTimeoutSeconds`.
- `57014` attribution (own Esc / our timeout / external cancel) lives in `Results/QueryErrorText`; `25006`
  names our setting only when it's ours. Every route carrying a result must carry its `ConnectionInfo`.
- `ConnectionClipboard` reflects over `ConnectionInfo` — new fields must round-trip.

### §1.9a — SQL Server has only half
- Timeout = `SqlConnectionStringBuilder.CommandTimeout`, applied after the options bag (client-side cancel).
- No server read-only exists; `WriteRefusal` is the whole guarantee. `IDbProvider.EnforcesReadOnlyOnServer`
  picks the dialog wording. A new engine must answer this flag (default `true`) before shipping.

## §5.3 — Connection lifecycle
Pooled by `ConnectionSessionManager` (`SessionKey`, §9.4a) and `SchemaBrowser`. Long-running reads take a
`SessionLease`. `MaxPoolSize` is 10 per pool by default; a connection can raise it through
`ConnectionInfo.Options`.

## §9.4 — Server link vs per-database pool
- Pools are per (connection, database); "connected" is per connection. Every user-visible connected
  indicator reads `ConnectionSessionManager.IsLinked(Guid)`, never `TryGet`/`IsAnyLive`; "failed" reads
  `LastConnectFailed(Guid)`. Both meet in one derivation, `ConnectionsViewModel.ServerState`.
- `LastConnectFailed`: set when an attempt throws with nothing else live on the server, or an SSH tunnel drops.
  **Not** set by a cancel or a dismissed password prompt (`ConnectionFailedException.Declined` — typed, never
  read from the message). Cleared by a success and by `EvictConnectionAsync` (disconnect, edit). Changes raise
  `LinkChanged`.
- Link set by a successful `BuildAsync` on any database. Cleared by `EvictConnectionAsync`, last-session
  `EvictAsync` (including a lost SSH tunnel's), failed connect with nothing live, credential near expiry,
  `CloseAllAsync`. **Not** by the idle sweep.
- `SetTabDatabase` warms the new pool in the background only when already linked (never prompts).

## §9.4a — Sessions keyed by `SessionKey` (connection id + database)
- Switching database must not rebuild a pool; only real settings changes do (`SameConnection`).
- `EvictAsync(SessionKey)` for one database; `EvictConnectionAsync(Guid)` for server-level actions
  (Disconnect, edit, delete, refresh, project close).
- `LiveChanged` carries the `SessionKey`. `MaxPoolSize` defaults to 10 per pool (§5.3).
