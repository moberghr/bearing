# Spec — Connect through AWS Session Manager (bastion port forward)

Date: 2026-12-20 · Workflow: `wf-20261220T122513Z-a84750` · Scope: **new-feature** (Core record + Persistence
store + Sessions tunnel + App dialog + CLI wiring), **no new dependencies** (no NuGet package) ·
Spec mode: extended (rigor MAX) · Security impact: **new-auth-path** · Status: amended after the Step 0
probe (D8, D9 — `docs/plans/2026-12-20-aws-ssm-tunnel-probe.md`), awaiting approval of the amendment

Brainstorm and source reading: `docs/specs/2026-12-20-aws-ssm-tunnel-brainstorm.md`. Prior spec for the same
seam: `docs/specs/2026-11-13-ssh-tunnel.md`.

## Summary

A connection can reach its server through an AWS bastion without SSH: Bearing finds the bastion EC2 instance by
its tags, runs `aws ssm start-session` with the document `AWS-StartPortForwardingSessionToRemoteHost`, and the
driver dials the loopback port the Session Manager plugin opens. It is a second kind of tunnel in the one
connect recipe (§2.6), so it works for every engine a TCP forward can carry (PostgreSQL, SQL Server,
MySQL/MariaDB, Elasticsearch, OpenSearch — not DynamoDB) and in both hosts (the app and the `bearing` command).
The logic is written in C# inside Bearing: it calls, bundles and requires no separate tunnelling tool — only
the `aws` CLI and the Session Manager plugin.

## Decisions (user)

| # | Decision | When |
|---|---|---|
| D1 | Bearing implements the tunnel itself; it depends on no separate tunnelling tool. | 2026-12-20 |
| D2 | Engine: the `aws` CLI (v2) + Session Manager plugin, both installed by the user. No new package. | 2026-12-20 |
| D3 | An expired AWS login is renewed automatically: Bearing runs `aws sso login --profile <name>` (the CLI opens the browser) and retries. **Both hosts**, the `bearing` command included. | 2026-12-20 |
| D4 | The bastion is named by its `Name` and `Environment` tags; instance state `running`. | 2026-12-20 |
| D5 | Scope is Bearing's own connections. Not adopted: fixed local ports for other tools, the tray app, exporting SSO credentials into `~/.aws/credentials`. | 2026-12-20 |
| D6 | The "no automatic login for 5 minutes after a failed login" cooldown is **persisted**, so a script looping `bearing` does not open a browser tab per run. Both hosts honour it. | 2026-12-20 (this session) |
| D7 | A Session Manager session that ends on its own is handled on demand: pool evicted, connection shows **Disconnected, not Failed**, the next query opens a new session. No keep-alive, no background restart. | 2026-12-20 (this session) |
| D8 | A session is ready only when it is still running 750 ms after its ready line. One that exits before the line or inside that window is a failed start, whatever its exit code, and the sentence carries its cause (measured: an unresolvable host prints the ready line, then the cause on stdout, and exits 0). | 2026-12-20 (after the probe) |
| D9 | Stored-key profiles and SSO profiles are both supported. A profile with no SSO settings is never sent to `aws sso login`: a refused identity is its own sentence — no notice, no login, no cooldown stamp. | 2026-12-20 (after the probe) |
| D10 | M6 stands: no `terminate-session`, although killed sessions stay listed as `Connected` on the service (measured: at least 2.5 minutes; the end was not measured). | 2026-12-20 (after the probe) |

## Decisions (mine — say no at the gate to any of these)

- **M1 Region.** `AwsTunnel.Region` is optional. Blank = no `--region` is passed and the CLI resolves it (the
  profile's `region`, `AWS_REGION`). The dialog fills the box from `AwsConfigProfiles` when a profile is picked
  and the box is blank. The CLI's "you must specify a region" failure gets its own sentence.
- **M2 Environment tag is optional.** `BastionName` is required; a blank `BastionEnvironment` leaves that filter
  out. Placeholder text only (`prod`), nothing suggested.
- **M3 Several instances match the tags:** the one with the lowest instance id is used (taking the
  first returned is not a stable choice; the lowest id is, so the shared session key is too). None matched and "the
  lookup failed" stay two different sentences.
- **M4 What counts as the user asking:** the dialog's Test and the existing
  explicit connect (`ConnectForUserAsync` — Connect / Reconnect). Those may open the browser even inside the
  cooldown, and a success clears it. Every other connect (a query run, a tree expand, a background warm-up, the
  `bearing` command) is automatic and honours it.
- **M5 Cooldown is keyed by profile name** (Bearing cannot tell which profiles share an
  SSO session without reading more of the config file than §1.9c allows).
- **M6 Ending a session = killing the process tree.** Bearing never calls `ssm terminate-session`; what the
  service does with a session whose plugin was killed is measured in batch 0 and written down as measured
  (lesson 2026-12-03: a server-side handle gets a release path decided in its spec).
- **M7 One flag for both tunnel kinds:** `IDbProvider.SupportsSshTunnel` is renamed `SupportsTunnel` ("a TCP
  forward to this engine's host and port means something") — mechanical, seven files.
- **M8 The `bearing` command forwards `aws sso login`'s own output lines to stderr** (the fallback URL and
  code when no browser can open); the app shows only its own notice in the status line.
- **M9 Timeouts:** bastion lookup and identity check 30 s each; session ready 30 s (marker, then port probing
  after 5 s); `aws sso login` 5 minutes. All cancellable by the connect's own cancel.

## Behaviour

1. **Model (Core).** `ConnectionInfo.AwsTunnel : AwsTunnel?`, null = none (every existing project unchanged).
   `AwsTunnel { Profile, Region?, BastionName, BastionEnvironment? }` — no secret in it. `AwsTunnel.SameRoute`
   compares all four (trimmed). `ConnectionInfo.Host`/`Port` mean "the server as the bastion sees it", as with
   SSH. Travels in `project.json` and in `ConnectionClipboard`.
2. **Never both.** A connection naming an SSH tunnel **and** an AWS tunnel (a hand-edited project) is refused at
   connect with a sentence saying so — never one silently ignored. The dialog cannot produce it.
3. **Engines.** `IDbProvider.SupportsTunnel` false (DynamoDB) → the Tunnel tab is hidden and a connect naming
   either tunnel is refused, as today. Elasticsearch/OpenSearch keep the real host for certificate, SNI, `Host`
   and SigV4 and dial the loopback port (§1.9d) — unchanged code path, the handle only supplies `Endpoint`.
   A SQL Server named instance is refused as it is for SSH (`ForwardTarget`).
4. **Connect recipe** (`ConnectionFactoryBuilder.RouteAsync`, the only place): for an AWS tunnel —
   a. bastion instance id: cached per (profile, region, name, environment) for the process, else
      `aws ec2 describe-instances --filters Name=tag:Name,Values=… [Name=tag:Environment,Values=…]
      Name=instance-state-name,Values=running --query Reservations[].Instances[].InstanceId --output text
      --profile … [--region …]`;
   b. a free loopback port, then `aws ssm start-session --target <id> --document-name
      AWS-StartPortForwardingSessionToRemoteHost --parameters {"host":[…],"portNumber":[…],
      "localPortNumber":[…]} --profile … [--region …]`, started with no window and a closed stdin;
   c. ready when stdout prints `Waiting for connections` **and the process is still running 750 ms later**
      (D8), or — from 5 s on — when the port accepts a connection. An exit before the ready line, or inside
      those 750 ms, is a failed start **whatever the exit code** (measured: 0 for a host the bastion cannot
      resolve). Its cause is the last stderr line starting `aws: [ERROR]:`; else the last non-blank stdout
      line with its `SessionId: <id> :` prefix removed; else the last non-blank stderr line that is not the
      plugin's version warning. A line that still holds a session id is never shown (14).
   d. **A failed first attempt** forgets the cached bastion id and asks `aws sts get-caller-identity`. Identity
      fine → retry once with a fresh lookup; a second failure is reported as it is. Identity refused → the
      profile is asked for its SSO settings (D9): it has some → login (5), then retry once; it has none (a
      stored-key profile) → the connect fails with its own sentence — no notice, no login, no stamp, no retry.
      A question that could not be answered counts as "has some" (the login is tried, as before D9).
5. **Login (D3, D6, M4, M5) — SSO profiles only (D9).** A profile has SSO settings when `aws configure get
   sso_session --profile x` or `aws configure get sso_start_url --profile x` prints a value; Bearing looks only
   at whether one was printed and keeps neither. One login at a time in the process. Outside the cooldown, or when the user asked
   (Test): a notice ("AWS login needed for profile 'x' — continue in the browser tab that just opened."), then
   `aws sso login --profile x`. Success clears the profile's cooldown stamp. A non-zero exit or the 5-minute
   bound stamps it (profile name + UTC time, nothing else) and fails the connect. Inside the cooldown an
   automatic connect runs no login and fails with a sentence naming the profile, when the browser will be tried
   again, and `aws sso login --profile x`. A connect cancelled in Bearing stops the login process (the `aws`
   process alone, not its descendants — the browser it opened must survive) and stamps nothing; it travels the
   existing cancel path (an `OperationCanceledException`, which the manager does not record as a failure for
   the caller that cancelled). The login runs under the connect task's token, as every connect step does
   today: callers that joined that connect are cancelled with it — existing manager behaviour, not changed here.
   A profile the CLI says it cannot find is its own sentence: no login, no stamp.
6. **Sharing.** One `aws ssm start-session` process tree per (connection id, `AwsTunnel` route, target host,
   target port), counted like `SharedSshClient`: every pool of that connection (one per database) and its schema
   reader lease the same loopback port; the last lease released kills the tree. First opens for the same key
   queue, so one lookup, one login and one session serve them all. A session leaves the registry when it is
   lost and when it is ended, so a dead one is never reused; ending it ourselves does not run `WhenLost`. The
   dialog's Test always opens a session of its own — never the shared one, even for a saved connection with an
   unchanged route — and ends it when the test is over.
7. **Process ownership.** `aws` starts `session-manager-plugin` as its own child, so the tree is what gets
   ended, on every path:
   - **Dispose kills first.** A handle's last-lease release kills the tree synchronously, before any await.
   - **Exit hook.** Every live tree is registered; a `ProcessExit` handler (normal exit, and SIGTERM, which
     .NET turns into it) kills them all synchronously. Quit is fire-and-forget in the app and a session's
     disposal awaits its pool before its tunnel, so without the hook a normal quit would leave sessions running.
   - **Windows:** a job object with kill-on-close also covers a crash or a hard kill of Bearing.
   - **macOS/Linux:** `Process.Kill(entireProcessTree: true)` from the root, **plus** the descendant process
     ids recorded when the session became ready (each checked against its start time, so a reused pid is never
     signalled) — a plugin whose parent `aws` already died is still ended. A crash or `SIGKILL` of Bearing
     itself leaves the session running until Session Manager's own timeout; stated.
8. **Finding `aws`.** Windows: `aws.exe` on PATH, started directly (arguments via `ArgumentList`, no `cmd.exe`).
   macOS/Linux: PATH plus `/opt/homebrew/bin`, `/usr/local/bin`, `/usr/bin` (an app started from Finder gets
   launchd's short PATH, #167), and the same directories are added to the child's PATH so `aws` finds the plugin.
9. **A session that ends on its own (D7).** The handle reports not alive and runs `WhenLost`; the pool is evicted
   and never handed out again; `LastConnectFailed` is **not** set (the SSH tunnel still sets it). The app's
   status line says the AWS session ended and the next query reconnects — no cause is named (§1.1). A
   transaction held on that pool is rolled back and reported (§1.10 guard table, the SSH row's behaviour).
10. **Pool identity.** `AwsTunnel.SameRoute` joins `SameConnection` (Sessions) and `SameNetwork` (App): another
    profile, region or bastion is another way to the server.
11. **Display.** `ConnectionEndpoint` appends ` via aws <BastionName>`; a loopback target is the bastion itself,
    so it reads `<BastionName>:port via aws` (the SSH rule). The tree row's host and port stay the database's.
    Connect failures name the leg ("AWS Session Manager for '<connection>': …"). The existing SSH sentences
    (unsupported engine, named instance, no port) keep their words; the AWS tunnel gets its own.
12. **Dialog.** The SSH tab becomes **Tunnel**: a picker `None | SSH | AWS Session Manager`. SSH shows today's
    fields unchanged. AWS shows Profile (editable, suggestions from `AwsConfigProfiles` — config file only,
    §1.9c), Region (optional, suggestions from `AwsRegions`), Bastion Name tag, Environment tag (optional), and
    a note: host and port on the Connection tab are the server as the bastion sees it; needs AWS CLI v2 and the
    Session Manager plugin; Bearing opens the browser for `aws sso login` when the login has expired; Verify
    Full through a tunnel checks `127.0.0.1` on PostgreSQL, SQL Server and MySQL (§1.12). The AWS fields live in
    their own control (`Controls/AwsTunnelFields`) and a pure helper (`AwsTunnelForm`), not in the dialog's
    code-behind (§0.4 spirit, §2.5).
13. **`bearing` command.** Works through `Sessions` unchanged: lookup, session, login and cooldown included. The
    notice and `aws sso login`'s lines go to **stderr**; stdout stays the answer. The tunnel lives for the
    invocation and its process tree is ended when the sessions are disposed, before exit.
    `ExternalAccessPolicy` is unchanged (a tunnel is not a credential kind).
14. **Secrets and text (§1.1, §1.9c).** Bearing reads, stores and logs no AWS secret here: the `aws` process
    resolves the profile itself. Sign-in sentences are built from the profile name alone. Any other CLI text
    shown — a failure's last stderr line, and the `aws sso login` lines the command forwards (M8) — is scrubbed
    (`AwsErrorText.Scrub` — the DynamoDB scrub, moved to `Data/Aws` so both use one copy). The session id the plugin prints is never shown, logged or stored. Nothing about the
    tunnel reaches the query log. Demo mode keeps its cooldown file in the demo directory (§9.7).

### Failure sentences (each its own; none guesses a cause)

| Condition (how it is known) | Sentence says |
|---|---|
| `aws` cannot be started | AWS CLI not found; install AWS CLI v2 |
| stderr names `SessionManagerPlugin is not found` | the Session Manager plugin is not installed |
| lookup exit 0, no id | no running instance has tag Name=… [and Environment=…] |
| lookup non-zero, identity fine | the lookup failed + scrubbed stderr line |
| CLI says a region is required | profile has no region; set Region on the Tunnel tab |
| CLI says the config profile could not be found | no AWS profile named 'x'; no login is started |
| SQL Server named instance behind an AWS tunnel | refused at Save and at connect, in the AWS tunnel's own words |
| identity refused, inside cooldown, automatic | login needed; when Bearing will try again; the command to run |
| `aws sso login` failed or timed out | AWS login for profile 'x' did not complete; the command to run |
| session exits before the ready line or within 750 ms after it, identity fine | session did not start + its cause line (4c), scrubbed, session id removed |
| identity refused, profile has no SSO settings | AWS refused the credentials of profile 'x'; it has no SSO settings, so Bearing cannot renew it by signing in; no login is started |
| not ready within 30 s | the session did not come up within 30 s |
| both tunnels set / engine cannot be tunnelled | refused, naming the setting to remove |

## Requirements

- The system shall treat a connection whose `AwsTunnel` is null exactly as it did before this change.
- When a connection has an `AwsTunnel`, the system shall open the connection through a Session Manager port-forwarding session to the bastion and hand the provider the session's loopback port.
- If a connection has both an `SshTunnel` and an `AwsTunnel`, then the system shall refuse the connect with a sentence naming both settings.
- If a connection has an `AwsTunnel` and its provider answers `SupportsTunnel` false, then the system shall refuse the connect.
- When the bastion is looked up, the system shall filter on the `Name` tag, on the `Environment` tag only when one is set, and on instance state `running`.
- When more than one instance matches, the system shall use the instance with the lowest instance id.
- If no instance matches, then the system shall fail the connect with a sentence naming the tag values and shall not start a login.
- When a first session attempt fails and `aws sts get-caller-identity` succeeds, the system shall retry exactly once with a fresh bastion lookup.
- When a first session attempt fails, `aws sts get-caller-identity` is refused and the profile has SSO settings, the system shall run `aws sso login` for the tunnel's profile at most once and then retry exactly once.
- If `aws sts get-caller-identity` is refused and the profile has no SSO settings, then the system shall fail the connect with a sentence naming the profile and shall not show the login notice, start a login or record a cooldown stamp.
- If the session process exits before its ready line or within 750 ms after it, then the system shall fail the connect with the session's cause line and shall not hand the provider the session's port.
- The system shall not show a session output line that contains a session id.
- While a login for a profile is running, the system shall not start a second login in the same process.
- If `aws sso login` exits non-zero or does not finish within 5 minutes, then the system shall record the profile name and the current UTC time as a cooldown stamp and fail the connect.
- While a profile's cooldown stamp is younger than 5 minutes, the system shall not run `aws sso login` for a connect the user did not ask for with the dialog's Test or an explicit Connect.
- If a profile's cooldown stamp lies in the future, then the system shall treat it as expired.
- When a login succeeds, the system shall remove that profile's cooldown stamp.
- If the user cancels a connect while a login is running, then the system shall stop the login process and shall not record a cooldown stamp.
- The system shall share one session process among the pools and schema readers of one connection that have the same tunnel route and target host and port.
- When the last lease on a shared session is released, the system shall end the `aws` process and every process it started before awaiting anything else.
- When the Bearing process exits normally or receives SIGTERM, the system shall end every live session process tree.
- If the `aws` CLI reports that the profile does not exist, then the system shall fail the connect with a sentence naming the profile and shall not start a login or record a cooldown stamp.
- When the dialog's Test runs for a connection with an `AwsTunnel`, the system shall open a session that is not shared with any pool and end it when the test finishes.
- When a session process exits while leases are held, the system shall evict the pool built on it and shall not record the connection as failed.
- When a session process exits under a pool that holds an open transaction, the system shall roll the transaction back and report it.
- The system shall build sign-in failure sentences from the profile name alone and shall not include `aws` output in them.
- The system shall not write the session id, an AWS access key, a secret key or a session token to a log, a message or disk.
- The system shall not write anything about a tunnel to the query log.
- When the `bearing` command needs a login, the system shall write the notice to stderr and shall not write it to stdout.
- The system shall compare `AwsTunnel` routes in `SameConnection` and `SameNetwork`.
- While demo mode is active, the system shall keep the cooldown file inside the demo directory.

## Success criteria

| Id | Criterion | Evidence |
|---|---|---|
| SC1 | `AwsTunnel` round-trips through `project.json` and the clipboard; a project without it loads with null | test-run |
| SC2 | A connect with an AWS tunnel issues the lookup and `start-session` with exactly the arguments in Behaviour 4 (region only when set, Environment filter only when set) and hands the provider `127.0.0.1:<port>` | test-run |
| SC3 | Two pools and a schema reader of one connection share one session process; disposing the last ends it | test-run |
| SC4 | Each row of the failure table produces its own sentence; sign-in sentences contain no CLI stderr text; scrubbed text contains no access-key id or labelled secret | test-run |
| SC5 | Identity refused → exactly one notice and one `aws sso login`, then one retry that connects; two concurrent connects → one login | test-run |
| SC6 | A failed login stamps the cooldown; an automatic connect inside it runs no login; Test runs one; a success clears it; a new store instance over the same file still sees the stamp | test-run |
| SC7 | A session that ends on its own: handle not alive, pool evicted, `LastConnectFailed` false, `TunnelLost` raised; the same loss on an SSH handle still sets `LastConnectFailed` | test-run |
| SC8 | Ending a process tree ends a grandchild process — by dispose (killed before the first await), by the exit hook, and when the root process has already died | test-run |
| SC9 | In the `bearing` command the login notice and forwarded login lines are written to the stderr writer it was given and to nothing else (the sink holds no stdout) | test-run |
| SC10 | The Tunnel tab's picker shows the matching fields; AWS fields build the record; a missing Profile or Name is a shown problem and Save is refused; existing SSH dialog tests pass | test-run |
| SC11 | Changing any `AwsTunnel` field fails `SameConnection` and `SameNetwork`; both tunnels set is refused | test-run |
| SC12 | Against a real bastion (values supplied by the user): a session opens, a TCP connection through the loopback port reaches the target, and the tree is gone after dispose | test-run (`LiveAwsTunnelTests`, skips without `BEARING_TEST_AWS_TUNNEL_*`) |
| SC13 | `dotnet build` clean, full `dotnet test` green against the baseline, `Directory.Packages.props` unchanged | build-output |
| SC14 | A session that prints its ready line and exits within 750 ms is a failed start: the provider is never handed the port, the sentence carries the cause from stdout without the session id, and the plugin's version warning is never taken for the cause | test-run |
| SC15 | Identity refused for a profile with no SSO settings: no notice, no `aws sso login`, no cooldown stamp, its own sentence; the same refusal for a profile with SSO settings still logs in once | test-run |

SC12 cannot run on a container: it needs your AWS profile and bastion. Unrun, it is reported as **not verified**,
never as passed (§4.2). Dialog appearance is asserted, not seen — it needs your eyeball QA (§0.2).

## Architecture and design

- **Core** (no reference added, §0.1): `Data/AwsTunnel.cs`; `ConnectionInfo.AwsTunnel`;
  `Workspace/IAwsLoginCooldown.cs` (`FailedAt(profile)`, `MarkFailed(profile, at)`, `Clear(profile)`);
  `IDbProvider.SupportsTunnel` (rename).
- **Persistence:** `FileAwsLoginCooldown` — `aws-login-cooldown.json` in the data directory, profile name → UTC
  time, best-effort (§5.2): unreadable = no stamp, a failed write is swallowed. **Two processes share it** (the
  app and any number of `bearing` runs), so unlike `FileVerifiedLogins` it re-reads the file on every
  `FailedAt`, and a write re-reads and changes only its own profile's entry before writing — a cached map
  would hide the other host's stamp and could resurrect one it cleared. A stamp in the future is expired.
- **Data:** `Aws/AwsErrorText.Scrub` (public; `DynamoDbErrors.Scrub` delegates to it).
- **Sessions** (§2.6 — whether and how a connection is reached):
  - `ITunnelHandle : IAsyncDisposable` — `Endpoint`, `IsAlive`, `WhenLost`, `LossIsFailure`. `SshTunnelHandle`
    implements it (`LossIsFailure` true); `ConnectionFactoryBuilder`, `ConnectionSession`,
    `ConnectionSessionManager` and `SchemaBrowser` hold the interface instead of the SSH class.
  - `CliProcess` — the run-to-completion plumbing now inside `AzCli.RunAsync` (no window, both streams, timeout,
    tree kill), extracted so `AzCli` and `AwsCli` share it; `AzCli`'s surface and behaviour unchanged.
  - `IAwsCli` + `AwsCli` — the five calls (lookup, identity, SSO settings, login, start session), the
    session's cause line (4c) and pure argument builders;
    tests use a hand-rolled fake (§4.1).
  - `ProcessTree` — Windows job object (P/Invoke, the first native code in Sessions) / tree kill elsewhere.
  - `AwsTunnels` beside `SshTunnels`, owned by `CredentialResolver` as `Aws`: bastion cache, shared counted
    sessions, the retry and login flow, the cooldown. `Cooldown` (the store) and `Notice` (where the login
    notice goes) are properties each host sets, as `SshTunnels.HostKeyPinned` is; with no store set the stamp
    is held in memory (tests, headless construction). `AwsTunnelHandle` (`LossIsFailure` false).
    **Test seam:** `AwsTunnels` takes its `IAwsCli` through an internal constructor, and `CredentialResolver`
    an internal one that hands it over, so manager-level tests run on the fake (Sessions already exposes
    internals to `Bearing.App.Tests`).
  - The manager marks a lost tunnel Failed **unless** the handle says `LossIsFailure` false — a session with no
    handle keeps today's answer (`ConnectionSessionManagerTests` pins it). `ConnectForUserAsync` carries
    "the user asked" down to the builder (M4).
- **App:** `Connections/AwsTunnelForm` (pure), `Controls/AwsTunnelFields` (the AWS fields), the dialog's Tunnel
  tab, `ConnectionClipboard`, `ConnectionsViewModel` (`SameNetwork`, the lost-tunnel sentence by kind),
  `App.axaml.cs` (constructs the cooldown store and sets `Cooldown` and `Notice` → status line through
  `ShellViewModel.Context`, which already exists — `ShellViewModel` and `WorkspaceContext` are not edited),
  `DemoWorkspace` (the demo's own cooldown file).
  `AwsTunnelFields` is handed its profile and region suggestions (the dialog passes `AwsConfigProfiles` /
  `AwsRegions`), so a headless test never reads the real `~/.aws/config`. `AwsTunnelForm.Problem` also refuses
  a SQL Server named instance, as `SshTunnelForm.Problem` does.
- **Cli:** `Program.Credentials` takes the cooldown store and the stderr writer as parameters (so its test
  touches neither the real data directory nor the console) and sets `Cooldown` and `Notice` from them.

### Rejected alternatives

- AWS SDK `StartSession` + starting the plugin ourselves — the plugin is still needed and its command line is
  undocumented. A native .NET implementation of the Session Manager protocol — largest, undocumented.
- A keep-alive statement through idle pools — defeats an idle timeout the account's administrator set (D7).
- Background restart of a dropped session (an always-on mode) — holds sessions open around the clock (D7).
- Bearing's own listener in front of the plugin's port (a local relay) — only needed to keep a fixed
  port for other tools (D5); Bearing's pools dial the plugin's port and are rebuilt when it goes.
- Leaving `AzCli` untouched and writing a second process runner — two copies of the timeout and tree-kill
  rules.
- `ssm terminate-session` on dispose — another CLI call on the shutdown path for something the service does by
  itself (M6; revisit only if batch 0 shows sessions lingering in a way that matters).

## Security and compliance impact — `new-auth-path`

- Bearing starts `aws sso login` (a browser sign-in) on the user's behalf, in both hosts, including an
  unattended `bearing` run. Bounded by: one login at a time, the persisted 5-minute cooldown, the notice, and a
  5-minute limit. Nothing is typed into or read from that sign-in by Bearing.
- New child processes run with the user's AWS profile. Arguments are Bearing's own plus four user-entered
  values (profile, region, two tag values) and the connection's host and port, passed as separate arguments
  (`ArgumentList`) — never through a shell.
- The loopback port is the plugin's. **Which address it binds is measured in batch 0**; anything but loopback
  is a stop-and-report, not something to ship (§1.12's rule for the SSH forward).
- §1.9c holds: no Bearing code reads an AWS secret; the profile list still reads the config file only. The SSO
  question (D9) is put to the `aws` process (`aws configure get sso_session` / `sso_start_url`): what comes
  back is a session name or a start URL, not a secret, and Bearing keeps neither — only whether one was printed.
  Read-only, the write guard and external access are untouched. `security.md` gains §1.13.

## Constitution Check

| Rule | How the design satisfies it |
|---|---|
| §0.1 / §2.1 | Core gains one record, one field, one interface and a renamed member; no package or project reference |
| §0.2 / §4.3 | The Tunnel tab is asserted headlessly; its appearance is left to your eyeball QA |
| §0.3 / §1.1 | No secret is read, stored or logged; the cooldown file holds a profile name and a time. The new sign-in path is this spec's decision D3, approved by you |
| §0.4 / §9.1 | `MainWindow`, `ResultView` and `ShellViewModel` are not touched; the AWS fields are their own control and a pure helper |
| §0.5 / §2.2, §2.3 | Processes, the retry and the login live in `Sessions`; the dialog builds a record and shows a problem string |
| §1.9c | No Bearing code reads an AWS secret or the credentials file; the `aws` process resolves the profile; the profile list stays config-file-only |
| §1.10 | A lost session rolls back what was held on it (the guard table's tunnel-lost row, now for both kinds) |
| §1.11 | `ExternalAccessPolicy.ForExternalHost` and the allow-list are untouched; the command gains a login, not a capability |
| §1.12 | SSH behaviour is unchanged (its handle keeps `LossIsFailure` true); loopback-only is measured for the plugin before shipping |
| §2.6 | Whether and how a connection is reached stays in `Sessions`, one recipe for both hosts |
| §4.1 / §4.2 | Hand-rolled fake `IAwsCli`; the live test skips without your values and a skip is reported as not verified |
| §5.2 | The cooldown file is best-effort: unreadable reads as no stamp, a failed write is swallowed |
| §9.4 | A user cancel travels the existing cancel path (no Failed mark for the caller that cancelled); a lost AWS session is not a failure (D7) |
| §9.7 | Demo mode gets its own cooldown file in the demo directory |

## Change manifest

| Path | Action | Purpose |
|---|---|---|
| `src/Bearing.Core/Data/AwsTunnel.cs` | create | the record and `SameRoute` |
| `src/Bearing.Core/Data/ConnectionInfo.cs` | modify | `AwsTunnel` field |
| `src/Bearing.Core/Data/IDbProvider.cs` | modify | rename to `SupportsTunnel`, reworded |
| `src/Bearing.Core/Workspace/IAwsLoginCooldown.cs` | create | the cooldown contract |
| `src/Bearing.Persistence/FileAwsLoginCooldown.cs` | create | the cooldown file |
| `src/Bearing.Data/Aws/AwsErrorText.cs` | create | the one AWS key-material scrub |
| `src/Bearing.Data/DynamoDb/DynamoDbErrors.cs` | modify | `Scrub` delegates |
| `src/Bearing.Data/DynamoDb/DynamoDbProvider.cs` | modify (mechanical) | rename |
| `src/Bearing.Data/Search/SearchProvider.cs` | modify (mechanical) | rename |
| `src/Bearing.Sessions/ITunnelHandle.cs` | create | the common tunnel shape |
| `src/Bearing.Sessions/SshTunnels.cs` | modify | `SshTunnelHandle : ITunnelHandle` |
| `src/Bearing.Sessions/CliProcess.cs` | create | shared process runner |
| `src/Bearing.Sessions/AzCli.cs` | modify | use `CliProcess` |
| `src/Bearing.Sessions/AwsCli.cs` | create | `IAwsCli`, the real CLI, argument builders |
| `src/Bearing.Sessions/ProcessTree.cs` | create | job object / tree kill |
| `src/Bearing.Sessions/AwsTunnels.cs` | create | orchestration, `AwsTunnelHandle` |
| `src/Bearing.Sessions/ConnectionFactoryBuilder.cs` | modify | route either tunnel, refuse both |
| `src/Bearing.Sessions/CredentialResolver.cs` | modify | owns `Aws` (`AwsTunnels`) |
| `src/Bearing.Sessions/ConnectionSession.cs` | modify | `ITunnelHandle` |
| `src/Bearing.Sessions/ConnectionSessionManager.cs` | modify | `ITunnelHandle`, `SameConnection`, loss without the Failed mark |
| `src/Bearing.Sessions/SchemaBrowser.cs` | modify | `ITunnelHandle` |
| `src/Bearing.Sessions/ConnectionEndpoint.cs` | modify | ` via aws …` |
| `src/Bearing.App/Connections/AwsTunnelForm.cs` | create | pure form logic |
| `src/Bearing.App/Controls/AwsTunnelFields.axaml` | create | the AWS fields |
| `src/Bearing.App/Controls/AwsTunnelFields.axaml.cs` | create | its code-behind |
| `src/Bearing.App/Views/ConnectionDialog.axaml` | modify | Tunnel tab, kind picker |
| `src/Bearing.App/Views/ConnectionDialog.axaml.cs` | modify | picker wiring, build/save/test with either tunnel |
| `src/Bearing.App/Connections/ConnectionClipboard.cs` | modify | carry `AwsTunnel` |
| `src/Bearing.App/Connections/ConnectionFieldModel.cs` | modify (mechanical) | rename |
| `src/Bearing.App/ViewModels/ConnectionsViewModel.cs` | modify | `SameNetwork`, lost-tunnel sentence by kind |
| `src/Bearing.App/App.axaml.cs` | modify | construct the cooldown store; set `Cooldown` and `Notice` |
| `src/Bearing.App/Demo/DemoWorkspace.cs` | modify | demo-directory cooldown file |
| `src/Bearing.Cli/Program.cs` | modify | cooldown store, `Notice` → stderr |
| `.claude/rules/security.md` | modify | §1.13; §1.9d's handle sentence and §1.10's tunnel-lost row reworded for both kinds |
| `.claude/rules/data-layer.md` | modify (words) | §5.1b names `SupportsSshTunnel` → `SupportsTunnel` |
| `docs/CLI.md` | modify (words) | the command may open the browser for an AWS login; the notice is on stderr |

## Test manifest

| Path | Action | Covers |
|---|---|---|
| `tests/Bearing.App.Tests/AwsTunnelTests.cs` | create | SC2 SC3 SC4 SC5 SC6 SC11 SC14 SC15 |
| `tests/Bearing.App.Tests/AwsCliTests.cs` | create | SC2 SC4 SC14 (arguments, ready detection on real child processes — the exit inside the 750 ms window included — the cause line, stderr classification, PATH resolution) |
| `tests/Bearing.App.Tests/ProcessTreeTests.cs` | create | SC8 |
| `tests/Bearing.App.Tests/AwsTunnelSessionTests.cs` | create | SC7 SC11 |
| `tests/Bearing.App.Tests/AwsTunnelFormTests.cs` | create | SC10 |
| `tests/Bearing.App.Tests/AwsTunnelAppTests.cs` | create | SC7 (the status sentence by tunnel kind), SC11 (`SameNetwork`), demo cooldown file inside the demo directory |
| `tests/Bearing.App.Tests/ConnectionManagementTests.cs` | modify | SC1 (its reflection round trip passes vacuously while the fixture's `AwsTunnel` is null) |
| `tests/Bearing.App.Tests/LiveAwsTunnelTests.cs` | create | SC12 |
| `tests/Bearing.App.Tests/ConnectionEndpointTests.cs` | modify | Behaviour 11 |
| `tests/Bearing.App.Tests/ConnectionExportTests.cs` | modify | SC1 (clipboard) |
| `tests/Bearing.App.Tests/Ui/ConnectionEditorTests.cs` | modify | SC10 |
| `tests/Bearing.Persistence.Tests/AwsLoginCooldownStoreTests.cs` | create | SC6 |
| `tests/Bearing.Persistence.Tests/WorkspacePersistenceTests.cs` | modify | SC1 (`project.json` round trip) |
| `tests/Bearing.Cli.Tests/CredentialWiringTests.cs` | modify | SC9 |
| `tests/Bearing.Data.Tests/SearchProviderTests.cs` | modify (mechanical) | rename |

Test rules carried from lessons: a fail-closed branch (cooldown, "both tunnels", the Failed-mark exemption) is
deleted once to watch its test go red; "one login at a time" is proven with a fake that holds a gate and an
assertion of "not complete" before it opens; fakes follow the real loop.

## Implementation batches

0. **Probe — done 2026-12-20, results in `docs/plans/2026-12-20-aws-ssm-tunnel-probe.md`; D8–D10 come from
   it.** As planned: (no source edits; needs your profile and bastion.) On this machine (`aws` 2.36.37 and plugin
   1.2.650.0 are installed): the ready line as printed; the address the plugin's listener binds; the exit code
   and last stderr line for a wrong tag, a missing region and a logged-out SSO session; several TCP connections
   through one session; what `describe-sessions` shows after the tree is killed. Results are written into the
   plan. A result that contradicts this spec stops the run and comes back to you before batch 1.
1. **Core + Persistence.** `AwsTunnel`, the `ConnectionInfo` field, the `SupportsTunnel` rename, the cooldown
   contract and file. Tests: round trips, cooldown store.
2. **Processes.** `CliProcess` (and `AzCli` on it), `AwsCli`, `ProcessTree`, `AwsErrorText`. Tests: arguments,
   ready detection, classification, tree kill.
3. **Sessions.** `ITunnelHandle`, `AwsTunnels`, the builder / session / manager / browser changes, pool
   identity, loss handling, endpoint text. Tests with the fake CLI.
4. **App.** Form helper, control, Tunnel tab, clipboard, view model, composition, demo. Headless UI tests.
5. **Command, rules, live.** `Program.cs` wiring and its test, `security.md` §1.13, `LiveAwsTunnelTests` (run
   with your values, or reported not verified).

## Risks and assumptions

- `[VERIFIED:docs/plans/2026-12-20-aws-ssm-tunnel-probe.md]` The plugin prints `Waiting for connections...`
  when its listener is up and binds `127.0.0.1` only (Windows, plugin 1.2.650.0). **Not** as first assumed: a
  failed start can come after that line, with exit code 0 and the cause on stdout, and stderr ends with the
  plugin's version warning — hence D8 and Behaviour 4c.
- `[VERIFIED:docs/plans/2026-12-20-aws-ssm-tunnel-probe.md]` One port-forwarding session carried two TCP
  connections at once.
- A start that fails later than 750 ms after its ready line is not caught by D8: the driver's own error is
  shown, then the lost-session path (Behaviour 9). A closed target port is never seen at start (measured) — the
  driver reports it. Every tunnel open takes 750 ms longer.
- Killed sessions stay listed as `Connected` on the service for at least 2.5 minutes (measured; the end was
  not); each closed tunnel, and each `bearing` run, leaves one behind for that time (D10).
- `[ASSUMED]` `aws sts get-caller-identity` failing for a profile with SSO settings means the SSO session
  expired. It can also mean no network; `aws sso login` then fails and the sentence says the login did not
  complete — it does not say why. Not measured: no SSO profile was logged out, and the probe's profile is a
  stored-key one.
- `[ASSUMED]` A profile that reaches SSO only through `source_profile` / `role_arn` prints no SSO setting of
  its own and is treated as having none (D9): its refused identity gets the stored-key sentence, no login.
- `[ASSUMED]` `aws configure get <key> --profile x` prints nothing for a key the profile does not have
  (measured for a stored-key profile) and the value for one it has (not measured — no SSO profile at hand).
- `[ASSUMED]` On Windows AWS CLI v2 is `aws.exe` (true here). An `aws.cmd` shim (a pip install of v1) is not
  supported and reads as "AWS CLI not found".
- `[VERIFIED:src/Bearing.Sessions/ConnectionSessionManager.cs]` Bearing's idle sweep is 30 minutes, above Session
  Manager's default 20 — an idle AWS-tunnelled pool will routinely be evicted by D7's path.
- `[VERIFIED:src/Bearing.Data/DynamoDb/AwsConfigProfiles.cs]` The profile list (names and regions, config file
  only) already exists and is reused unchanged.
- Each `bearing` invocation pays for a lookup and a session start (seconds). Not cached across invocations.
- A free port is picked and then handed to the plugin; another process can take it in between. The session then
  exits and the one retry picks a new port.
- The job-object assignment happens after `aws` starts; a child it spawned earlier would escape. Dispose also
  kills the tree by process id.
- **Rollback.** A Bearing older than this change ignores the unknown `AwsTunnel` property and would connect
  **directly** to the saved host — with a host of `127.0.0.1` that is whatever listens locally. This is the
  silent-direct case the connect recipe refuses today; an old build cannot refuse what it does not read.
  Mitigation is words only (release notes): do not open a project using AWS tunnels with an older Bearing.
- "One login at a time" holds inside one process. Several `bearing` runs started together while the login has
  expired each open a browser tab once (the stamp is written only when a login fails). Not solved here.
- Each AWS-tunnelled pool idle past Session Manager's timeout produces one status line when its session ends
  (D7) — several databases on one connection, several lines.
- `.claude/rules/project-specific.md` §9.4 (dirty, out of scope) says a dropped SSH tunnel sets
  `LastConnectFailed`; that stays true, and the AWS exception is written in `security.md` §1.13 instead.
- `dirty-worktree`: `.claude/rules/project-specific.md`, `bash.exe.stackdump`, `build/velopack.sh`,
  `docs/RELEASING.md` were modified before this run and are out of scope — no batch touches them.
- Not verified against Session Manager on GovCloud, a custom KMS-encrypted session preference, or an account
  that requires a session document other than the AWS-managed one.

## Out of scope

Fixed local ports for other tools; the tray app; exporting credentials to `~/.aws/credentials`; keep-alive;
background restart; `terminate-session`; bastion lookup by anything but the two tags (an instance id typed in);
caching the bastion id across processes; a per-connection choice to never open the browser; DynamoDB; ECS or
EKS targets; SSM over an SSH tunnel (or the reverse).

## INVEST+C

+C score 15/16: #15 (rollback) is one line — nothing is migrated and the field is additive, so removing the
feature leaves a `project.json` an older Bearing reads by ignoring the unknown `AwsTunnel` property (to be
confirmed by the SC1 test of a project without it; an older build reading a project *with* it is not tested).
INVEST: not Small (6 batches) — accepted, the feature was asked for whole; batches 1–3 are verifiable without
a UI or an AWS account.

## Prior Work Check

Verdict: **PROCEED_WITH_CHANGES** (extend what exists; nothing is duplicated).

- `src/Bearing.Sessions/AzCli.cs:39` — runs the Azure CLI to completion (no window, both streams, timeout, tree
  kill). **Extended, not copied:** its runner becomes `CliProcess`, shared with `AwsCli`. Its `cmd.exe` wrapping
  stays `az`-only (`az` is a batch file; `aws` v2 is an exe).
- `src/Bearing.Persistence/CliRunner.cs:20` — a second run-to-completion helper, for the keychain CLIs. Not
  reachable: Sessions may not reference Persistence (§2.6). Genuinely separate.
- `src/Bearing.Sessions/SshTunnels.cs:453` (`SharedSshClient`) — counted sharing and lost-session signalling.
  **Pattern reused**, code not: it wraps an SSH.NET client; the AWS counterpart wraps a process.
- `src/Bearing.Data/DynamoDb/DynamoDbErrors.cs:281` (`Scrub`) — **reused** by moving its body to
  `Data/Aws/AwsErrorText` (it is `internal` to Data today).
- `src/Bearing.Data/DynamoDb/AwsConfigProfiles.cs:27`, `AwsRegions.cs:19` — **reused unchanged** for the
  dialog's suggestions.
- `src/Bearing.Persistence/FileVerifiedLogins.cs` — **pattern reused** for the cooldown file.
- `src/Bearing.Data/DynamoDb/DynamoDbErrors.cs:159-174`, `src/Bearing.Data/Search/SearchErrors.cs:137-248` —
  sign-in sentences naming `aws sso login` for the SDK's failures. Different failure source (the SDK in process,
  not the CLI); wording kept consistent with them.
- No match for: a Session Manager session, a Windows job object, a persisted login cooldown, an EC2 lookup
  (searched: `ssm`, `start-session`, `JobObject`, `job object`, `cooldown`, `describe-instances`,
  `get-caller-identity`, `entireProcessTree`, `Process.Start`).

## Plan-gap review (2026-12-20)

An independent review of the first draft returned BLOCKED on one finding and 20 advisories.

- **Blocking, resolved in this revision:** nothing guaranteed the `aws` process tree ended on quit, and the
  non-Windows kill missed a plugin whose parent had died → Behaviour 7 (kill before any await, exit hook,
  recorded descendants), SC8 widened.
- **Folded in:** cooldown file shared by two processes (re-read, merge, future stamps); explicit Connect counts
  as the user asking (M4); profile-not-found row; Test never shares a session; login cancel kills `aws` only;
  own kill does not run `WhenLost`; loopback display; SSH sentences kept; named instance refused at Save;
  suggestions injected into the control; test seams; `ConnectionManagementTests` fixture; stale rule text;
  the rollback risk.
- **Left for your decision at the gate (advisory):**
  1. The app shows no URL or device code from `aws sso login` — where no browser can open, the user waits
     out the 5 minutes and then reads the sentence naming the command (M8). The command does forward them.
  2. Parallel `bearing` runs can each open a tab once (risks).
  3. One status line per idle pool when sessions end (risks).

## Open questions

None open. The probe's values were supplied (2026-12-20) and are used for SC12; the SSO login path (D3) stays
unverified live — the supplied profile is a stored-key one.
