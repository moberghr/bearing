---
paths:
  - "src/Bearing.Core/Data/{AwsTunnel,TunnelEndpoint}.cs"
  - "src/Bearing.Core/Workspace/IAwsLoginCooldown.cs"
  - "src/Bearing.Data/Aws/AwsErrorText.cs"
  - "src/Bearing.Persistence/FileAwsLoginCooldown.cs"
  - "src/Bearing.Sessions/{AwsCli,AwsTunnels,CliProcess,ConnectionFactoryBuilder,ConnectionSessionManager,ITunnelHandle,ProcessTree}.cs"
  - "src/Bearing.App/Connections/AwsTunnelForm.cs"
  - "src/Bearing.App/Controls/AwsTunnelFields*"
  - "src/Bearing.App/ViewModels/ConnectionsViewModel.cs"
  - "src/Bearing.App/Views/ConnectionDialog*"
  - "tests/**/{AwsCli,AwsLoginCooldown,AwsTunnel,LiveAwsTunnel,ProcessTree}*.cs"
---

# AWS Session Manager Tunnels (§1.13)

## §1.13 — AWS Session Manager tunnel (`ConnectionInfo.AwsTunnel`)
A second tunnel kind in the one connect recipe (`ConnectionFactoryBuilder.RouteAsync` → `AwsTunnels`, owned by
`CredentialResolver.Aws`): Bearing runs the **user's installed `aws` CLI** — `ec2 describe-instances` (bastion by
`Name` / optional `Environment` tag, state `running`, lowest instance id), `ssm start-session` with
`AWS-StartPortForwardingSessionToRemoteHost`, `sts get-caller-identity`, `configure get sso_session` /
`sso_start_url`, `sso login` — and the driver dials the loopback port the Session Manager plugin opens. No package,
no SDK call, no other tunnelling tool. Handles are `ITunnelHandle` (shared with SSH); only the factory sees the loopback end.
- **No Bearing code reads, stores or logs an AWS secret here** (§1.1, §1.9c): the `aws` process resolves the profile.
  Arguments are Bearing's own plus the profile, region, two tag values and the target host and port, each a separate
  `ArgumentList` entry — never a shell. `aws.exe` is started directly on Windows (an `aws.cmd` shim reads as "not
  found"). The SSO question keeps neither value it is answered with — only whether one was printed.
- **Never both tunnels.** A connection naming an SSH tunnel and an AWS tunnel is refused at connect; an engine with
  `SupportsTunnel` false refuses either. DO NOT pick one silently.
- **Host as an EC2 Name tag** (`AwsTunnel.HostIsNameTag`, user decision 2026-12-21): Host is then the server
  instance's `Name` tag, and **every session start** — first attempt, retry, the dialog's Test, a new session after
  the last lease ended — runs one more `ec2 describe-instances` (tag `Name`, state `running`, the tunnel's profile
  and region; **not** the bastion's `Environment` tag) and forwards to that instance's **private IPv4 address**.
  **Never cached**: a stale address is not seen at session start. The session is still shared by the tag, so a
  server replaced while one is live is reached again only after that session ends (Reconnect) — never describe the
  tunnel as following the instance. Four answers stay four (`ServerLookup`): none; **several — refused with the
  count, never the lowest id**; one without a private IPv4 address; a failed call. The first three are settled (no
  identity check, no login, no stamp); a failed call goes the bastion lookup's way. Only a dotted-quad IPv4 address
  reaches `start-session` (`AwsCli.ReadServerLookup`); the instance id is counted and dropped. Refused before any
  CLI call (`ConnectionFactoryBuilder.RequireUsableNameTag`, and shown in the dialog): a blank Host, a comma (the
  filter syntax reads it as "or" — measured), and an engine that still uses Host as a name through a tunnel
  (`IDbProvider.TunnelUsesHostName` — Elasticsearch, OpenSearch, §1.9d; the box is hidden there and saved off).
  The named-instance refusal is not applied to a tag. EC2 instances only — a managed database (RDS) is not found.
  `*` / `?` are passed as written (EC2 filter wildcards by AWS's documentation, **not measured**); of the filter
  syntax's special characters only the comma was measured. Probe:
  `docs/plans/2026-12-21-aws-tunnel-host-lookup-probe.md`. Live (`LiveAwsTunnelTests`, Windows, a stored-key
  profile): one match forwards and a SQL Server answers through it; an unknown tag is "none". Several matches, an
  instance without an address and a failed lookup call are tested against the fake CLI only.
- **Ready is the marker and 750 ms** (user decision 2026-12-20, measured): the plugin prints `Waiting for
  connections...` and can still fail 60 ms later **with exit code 0 and the cause on stdout** (a host the bastion
  cannot resolve). An exit before the marker or inside the window is a failed start, never a port handed to the
  driver. The cause (`AwsCli.CauseLine`) is the `aws: [ERROR]:` line, else the last stdout line — never the plugin's
  version warning, never the ready line, and **never a line holding a session id**; it is scrubbed
  (`AwsErrorText.Scrub`, the one copy DynamoDB uses too). A failure later than the window is the driver's error,
  then the lost-session path; a closed target port is never seen at start.
- **Sign-in sentences are built from the profile name alone** — never CLI text. A failed first attempt asks for the
  identity: fine → one retry with a fresh lookup; refused → a profile **with SSO settings** gets one `aws sso login`
  (the CLI opens the browser) and one retry, a profile **without** (stored keys) gets its own sentence and no login
  (user decision 2026-12-20). CLI missing, plugin missing, profile not found, no region and "no instance matched"
  are settled: no identity check, no login, no stamp.
- **Login bounds:** one at a time per process; a notice first (`AwsTunnels.Notice` — status line in the app, stderr in
  the command, which also gets `aws sso login`'s own lines through `LoginOutput`, scrubbed); 5 minutes; a cancel
  kills the `aws` process **only** (the browser survives) and stamps nothing. A failed login stamps profile name +
  UTC time in `aws-login-cooldown.json` (`IAwsLoginCooldown`, `FileAwsLoginCooldown` — re-read on every question,
  merged on write, because the app and every `bearing` run share it). For 5 minutes an automatic connect runs no
  login; **the user asking** (the dialog's Test, `ConnectForUserAsync`) does, and a success clears the stamp. A stamp
  in the future is expired. Demo mode keeps its own file (§9.7). Not solved: `bearing` runs started together can
  each open a tab once.
- **Process ownership.** One `aws` → `session-manager-plugin` tree per (connection, route, target host, port), counted;
  the dialog's Test always gets its own. The last lease's dispose kills the tree **synchronously, before any await**
  (`AwsTunnelHandle.DisposeAsync`); every live tree is registered and killed on `ProcessExit` (`ProcessTree.KillAll`)
  because quit does not wait for disposal; on Windows a kill-on-close job object also covers a crash of Bearing —
  **when the job could be created and the process assigned** (`ProcessTree.KillsOnCrash`; a failure there is silent
  and leaves the tree kill and the exit hook). On macOS/Linux a crash or `SIGKILL` of Bearing leaves the session until
  Session Manager's own timeout — say so, never claim otherwise. Ending a session ourselves never runs `WhenLost`.
- **An identity check that got no answer is not a refusal:** a timeout, a missing CLI, an unknown profile or a
  missing region is its own sentence — no notice, no login, no stamp. Only an answered refusal leads to a login.
  (An answered refusal can still be "no network" answered quickly — Bearing cannot tell. An SSO profile then gets a
  login attempt and, when that fails, "the login did not complete"; a stored-key profile gets "AWS refused the
  credentials". Neither sentence says why, and neither was measured with the network down.)
- **No `terminate-session`** (user decision 2026-12-20): the tree is killed and the service keeps listing the session
  as `Connected` for a while (measured: still listed 2.5 minutes later; the end was not measured). Never describe a
  closed tunnel as gone from AWS.
- **A session that ends on its own is not a failure** (user decision 2026-12-20): `ITunnelHandle.LossIsFailure` false
  → pool evicted, `TunnelLost` raised, transactions on it rolled back and reported (§1.10), `LastConnectFailed`
  **not** set — the connection reads Disconnected and the next query opens a session. The status line says the AWS
  session ended, never why. An SSH tunnel still sets the mark (§9.4). No keep-alive, no background restart.
- `AwsTunnel.SameRoute` (all four values, trimmed, and `HostIsNameTag`) is part of `SameConnection` and `SameNetwork`. `ExternalAccessPolicy`
  is untouched: a tunnel is not a credential kind, and the `bearing` command gains a login, not a capability.
- The plugin's listener is loopback-only as measured (`127.0.0.1`, Windows, plugin 1.2.650.0) — Bearing does not
  choose that address. **Not verified:** the SSO login path live (the probe's profile had stored keys), the
  plugin-missing line as printed, anything on macOS/Linux, GovCloud, a KMS-encrypted session preference. Probe:
  `docs/plans/2026-12-20-aws-ssm-tunnel-probe.md`. Live tests: `LiveAwsTunnelTests` (skip without
  `BEARING_TEST_AWS_TUNNEL_*`; a skip is not a pass).
