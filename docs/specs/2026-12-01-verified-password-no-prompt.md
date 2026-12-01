# Verified saved password: a refused login never re-prompts as if the password were missing

Date: 2026-12-01 · Scope: behavior change (multi-file) · Security impact: credential-handling

## Problem

`AuthRetry.OnceAsync` asks for the password on any `DbErrorKind.Authentication`. Two things make that wrong:

1. Providers call refusals a password cannot fix "Authentication": SQL Server 4060, 18452, 18470, 18486,
   18487, 18488; MySQL 1044, 1820, 1862; PostgreSQL every class-28 SQLSTATE but 28P01 (28000: pg_hba,
   `NOLOGIN` role). The user is asked for a password, types the right one, and is refused again.
2. Nothing remembers that a saved password once worked, so a later refusal (server down for maintenance
   with a login trigger, password rotated on the server, account locked) pops the same prompt a connection
   with nothing saved gets. And the prompt never says why it is asking (`RequestPasswordAsync(info, null, …)`).

## Design (approved by the user via the coordinating session; UI surface chosen 2026-12-01)

### D1 — Split classification: `DbErrorKind.LoginBlocked`
New kind: the server was reached and refused the login for a reason a different password cannot change.
Never retried, never prompts, verified or not.

| Engine | LoginBlocked | Stays Authentication (prompts when unverified) |
|---|---|---|
| PostgreSQL | class 28 except 28P01 (typed SQLSTATE), and the message scan for `28000` — peer, ident, GSSAPI, SSPI, cert, pg_hba, NOLOGIN | 28P01, Npgsql "No password has been provided", message `28P01` / "authentication failed"; **28000 whose sentence names LDAP, PAM, RADIUS or BSD** ("LDAP authentication failed for user …") |
| SQL Server | 4060, 18470, 18486, 18487, 18488 | 18456, **18452**, message "18456" / "Login failed" |
| MySQL/MariaDB | 1044 (connect path only, as today), 1820, 1862 | 1045, 1698, message "Access denied for user" |

Every provider reads the typed driver exception anywhere in the chain first, and scans messages only when there
is none (the connect recipe's wrapper quotes the server's sentence, and "Login failed" is in every SQL Server
refusal). In the message scans a LoginBlocked sentence wins over the generic one.

18470 (login disabled) is **reclassified from Authentication**: a disabled login is not fixed by a password.
18452 stays Authentication (review iteration 3): a wrong NTLM domain password can surface as 18452 as well as
18456 (#198), so moving it would stop a domain account from ever being asked again.
1698 stays Authentication: MariaDB's `unix_socket OR mysql_native_password` accepts a password.
PostgreSQL reports only password/md5/scram failures as 28P01; LDAP, PAM, RADIUS and BSD refuse a wrong
password with 28000, so those (read from the server's sentence) stay Authentication.
`Classify(QueryError)` follows the same table (MySQL keeps 1044 → Unknown there, unchanged).

### D2 — The verified marker
- Core interface `Bearing.Core.Workspace.IVerifiedLogins`: `IsVerified(Guid)`, `MarkVerified(Guid)`,
  `Forget(Guid)`. Synchronous, in-memory first, persistence best-effort (§5.2); a failed write is reported
  through an `Action<string>? WriteFailed` hook, never thrown.
- `Bearing.Persistence.FileVerifiedLogins`: `BearingPaths.DataDir/verified-logins.json`, a map of connection
  id → the UTC date it was first verified (`yyyy-MM-dd`). **Never the password or a hash of it.** Not in
  `project.json`, not exported, not on the clipboard. Unreadable/malformed file → empty set. File narrowed to
  the owner (`LocalFilePermissions`) on write, best-effort.
- Demo (§9.7): the demo workspace gets its own `FileVerifiedLogins` inside its temp directory.
- CLI: none (it has no prompt; `CanRefresh` is already false there with a keychain).

**Set** — `CredentialResolver.SaveIfWorkedAsync` (the one "a connect with this worked" hook): when the
connection is `StoredPassword`/`DomainPassword`, the engine takes passwords, the credential carried a secret,
and the secret store can keep secrets (`CanStore`). Without a keychain nothing is saved, so nothing is
"a saved password that worked".

**Cleared** —
- the user types a password at the prompt (re-entry after a refusal, or first entry) — resolver, on answer;
- the dialog saves a password (or empties it) — `ConnectionsViewModel.AddOrUpdateConnectionAsync`;
- host, port, user or engine changes — same method;
- the connection is deleted — `DeleteConnectionAsync`;
- passwords copied in by the installed-profile import — `CarryPasswordsAsync` (untested passwords);
- the keychain answers "nothing stored" for a marked connection (the entry was removed outside Bearing)
  — resolver, before the passwordless attempt, so that attempt's refusal prompts normally.
- Connection move/duplicate keeps/gets a fresh id: a new id has no marker; nothing to clear.

### D3 — A verified connection that is refused
`CredentialResolver.CanRefresh` returns false for a password kind whose marker is set — and the marker counts
only while the keychain can store secrets (`CanStore`); with none reachable the attempt went out without the
saved password, so the refusal asks as if unverified. So:
- `AuthRetry.OnceAsync` (Connect button, tree expand) does not retry and does not prompt. It rethrows a
  `ConnectionFailedException` carrying the server's sentence, marked **`VerifiedRefusal = true`** (typed,
  like `Declined`, never read from the message).
- The wording is the App's (`Bearing.App.Connections.PasswordReentryText.Hint`): "The saved password has
  worked here before, so Bearing did not ask for it again — if it has changed, choose Re-enter password… on
  the connection's menu." Only the App has that menu item; the CLI never verifies anything.
- The query run (`ExecutionViewModel`) computes `final` from `CanRefresh`, so the failure is shown on the
  first pass; its connect-failure status and a refused login that comes back in a result get the hint.
- The Connect button's status and the tree's ⚠ row show the server's message with the hint. A LoginBlocked
  refusal from the Connect button shows the server's sentence rather than the bare "Could not connect to X."
- **Re-enter password…** — new item on the sidebar server row's context menu, visible when
  `CredentialResolver.KeepsSavedPassword` (a stored/domain password on an engine that takes one). It confirms
  open transactions (`TransactionGuard.ConfirmForConnectionAsync`), evicts the connection's pools, starts the
  re-entry in Sessions (`CredentialResolver.BeginReentry`: marker forgotten, next resolve asks with "You chose
  to re-enter the password."), runs a user-initiated connect (`ConnectForUserAsync`) — which asks — and ends it
  with `EndReentry`, which takes back a refresh that connect never consumed only if no later refusal asked for
  one of its own. Then it refreshes the server's tree node. The
  typed password is saved to the keychain only once it works (existing `SaveIfWorkedAsync`).

### D4 — The prompt says why
`CredentialResolver.InvalidateIfUnchanged(id, generation, reason)` / `Invalidate(id, reason)` carry a
reason; `AuthRetry.Refresh` passes the failure's text (`SafeErrorText`-scrubbed, trimmed to 300 chars). The
resolver's password prompt message becomes `"<reason>\n\nPassword for <endpoint>  ·  <name>"`. A domain
account asked at once (nothing saved) gets "No password is saved for this connection on this machine."
The reason never holds a secret: it is the server/driver sentence after `SafeErrorText.Redact`.

### Invariants kept
- One prompt per failure: generation check and shared in-flight prompt unchanged.
- Background work never prompts: only `*ForUserAsync` and the run's retry refresh; the Re-enter action is
  user-initiated and consumes the refresh flag itself via `ConnectForUserAsync`.
- §1.1: no password logged or written outside `ISecretStore`; the marker file holds ids and dates only.

## Success criteria
- SC1 Each engine's classifier maps the D1 table (unit, `ProviderClassificationTests`).
- SC2 Live: a password-unfixable refusal reads `LoginBlocked` and a wrong password `Authentication` on
  PostgreSQL (NOLOGIN role → 28000), SQL Server (missing database → 4060, disabled login → 18470) and
  MariaDB + MySQL (no privilege on the database → 1044) (`LoginClassificationLiveTests`, containers up).
- SC3 `FileVerifiedLogins`: round trip across instances, forget, malformed file → empty, unwritable path →
  `WriteFailed` raised and in-memory state kept, file holds no password (`VerifiedLoginsStoreTests`).
- SC4 Resolver/AuthRetry (fakes): verified + refused → no prompt, error carries the hint; unverified +
  refused → one prompt carrying the server's reason; `LoginBlocked` → no prompt either way; success with a
  keychain password marks; typed answer forgets then re-marks on success; no keychain → never marks;
  keychain empty → marker cleared and the passwordless refusal prompts; Prompt/Integrated/Entra never mark;
  two concurrent failures still one prompt (`VerifiedPasswordTests`).
- SC5 App: dialog password save, host/port/user change and delete forget the marker; an unrelated edit
  (name) keeps it; Re-enter password forgets, asks once with the reason and connects; a verified refusal
  from the Connect button shows the hint in the status (`VerifiedPasswordAppTests`).
- SC6 `dotnet build`, `dotnet test` green with Postgres, SQL Server and MariaDB/MySQL containers up;
  `dotnet format --verify-no-changes` clean.

## Out of scope
- DynamoDB (no password; unchanged). The CLI's behaviour. A modal error dialog (user chose the menu item).
- Changing how `ConnectionProjectMove` / Duplicate copy secrets.
- Showing the verified date anywhere in the UI.

## Assumptions
- [VERIFIED:src/Bearing.Sessions/CredentialResolver.cs] `SaveIfWorkedAsync` runs after every proven login
  (ConnectionSessionManager.BuildAsync, SchemaBrowser.ProvenAsync) and receives the credential used.
- [VERIFIED:src/Bearing.App/ViewModels/SchemaNodes.cs] tree load failures show `SafeErrorText.Of(ex)`, so a
  message carrying the hint reaches the tree row.
- [VERIFIED:src/Bearing.App/Views/DialogCredentialPrompt.cs] a non-null message replaces the prompt's header
  text verbatim (wrapping on).
- [ASSUMED] SQL Server reports 4060 first (`SqlException.Number`) when a login names a missing database —
  pinned by the live test.

## Risks
- A PostgreSQL server whose `lc_messages` is not English: an LDAP/PAM/RADIUS/BSD wrong password reads as
  LoginBlocked (the method is read from the sentence) — no prompt; the user re-enters from the menu.
- "Worked" means the login succeeded with the password sent: under trust, peer or unix_socket auth a server
  may accept any password, so such a login is recorded as verified.
- Known edge: a keychain entry deleted *outside* Bearing on a verified connection — the query run decided
  `final` before the resolve that clears the marker, so its first run shows the error; the next run, the
  Connect button and the tree prompt. Accepted and documented in code.
- `ConnectionsViewModel` is large (1,744 lines); the Re-enter action is one method + helpers, not new
  coordination state.
- Visual: the new menu item and the prompt's reason text need eyeball QA (§0.2).
