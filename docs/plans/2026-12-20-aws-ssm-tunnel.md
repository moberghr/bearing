# Plan — connect through AWS Session Manager (bastion port forward)

Spec: docs/specs/2026-12-20-aws-ssm-tunnel.md · Sidecar: docs/specs/2026-12-20-aws-ssm-tunnel.json

Build on this host needs `-p:RestoreConfigFile=<a config clearing fallbackPackageFolders>` (lesson 2026-11-19).
The solution is `Bearing.slnx`. Commands are quoted from `tech-stack-dotnet` → *Build & Test Commands*:
compile `dotnet build --nologo -v q`; batch tests `dotnet test --nologo -v q --no-build --filter <project>`;
full `dotnet test --nologo -v q --no-build`; format `dotnet format whitespace --verbosity quiet && dotnet format
style --verbosity quiet`. A class-level filter (`--filter "FullyQualifiedName~<Class>"`) is `[UNVERIFIED]` for
this runner — if it is rejected, run the project's tests whole.

Wave schedule: `W0: B1 · W1: B2 · W2: B3 · W3: B4 B5` (run inline, in order).

## Step 0 — Probe (no source edits; needs the user's profile and bastion)

Not a code batch. On this machine (`aws` 2.36.37, plugin 1.2.650.0), with values the user supplies:
1. `aws ec2 describe-instances` with the three filters — output for a match, for a wrong tag (exit code, stdout).
2. `aws ssm start-session … AWS-StartPortForwardingSessionToRemoteHost` — the lines printed and when; which
   address the listener binds (`netstat -ano`); two TCP connections at once through the one session.
3. Kill the tree; `aws ssm describe-sessions --state Active` straight after and a minute later.
4. Without a region (a profile that has none, or `AWS_REGION` unset): the exit code and last stderr line.
5. Logged-out SSO: **only if the user logs out themselves or says to** — it signs their other tools out too.
   Otherwise the expired-login path stays `[ASSUMED]` and is said so in the final report.
Write the results under "Probe results" at the end of this file. A listener bound to anything but loopback, or
a session that carries only one connection, stops the run and goes back to the user (spec: risks).
Every command here is read-only on AWS except starting and ending the one session.

## Batch 1 — Core and Persistence
Files: `src/Bearing.Core/Data/AwsTunnel.cs` (new), `src/Bearing.Core/Data/ConnectionInfo.cs`,
`src/Bearing.Core/Data/IDbProvider.cs`, `src/Bearing.Core/Workspace/IAwsLoginCooldown.cs` (new),
`src/Bearing.Persistence/FileAwsLoginCooldown.cs` (new), `src/Bearing.Data/DynamoDb/DynamoDbProvider.cs`,
`src/Bearing.Data/Search/SearchProvider.cs`, `src/Bearing.App/Connections/ConnectionFieldModel.cs`,
`src/Bearing.Sessions/ConnectionFactoryBuilder.cs` (rename use only), `src/Bearing.App/Views/ConnectionDialog.axaml.cs`
(rename use only), `tests/Bearing.Data.Tests/SearchProviderTests.cs`,
`tests/Bearing.Persistence.Tests/AwsLoginCooldownStoreTests.cs` (new),
`tests/Bearing.Persistence.Tests/WorkspacePersistenceTests.cs`.
- `AwsTunnel` record (`Profile`, `Region?`, `BastionName`, `BastionEnvironment?`) with `SameRoute` (trimmed,
  null equals null), doc comment saying no secret lives in it. Mirror `Core/Data/SshTunnel.cs`.
- `ConnectionInfo.AwsTunnel` beside `SshTunnel`, null default.
- `SupportsSshTunnel` → `SupportsTunnel` everywhere (seven files); the doc comment now speaks of a TCP forward
  of either kind.
- `IAwsLoginCooldown` (`DateTimeOffset? FailedAt(string profile)`, `MarkFailed`, `Clear`) and
  `FileAwsLoginCooldown` (`aws-login-cooldown.json`, best-effort like `FileVerifiedLogins`, but **no cached
  map**: `FailedAt` re-reads the file; a write re-reads, changes its own profile's entry and writes — two
  processes share the file). The 5-minute rule and "a future stamp is expired" live in `AwsTunnels` (B3),
  the store only keeps times.
- Tests first: store (stamp, clear, a second instance sees a stamp written and a clear made by the first
  **after both were constructed**, a write by one keeps another profile's entry written by the other,
  unreadable file reads as none, a write that fails does not throw); `project.json` round trip with and
  without `AwsTunnel`.
Acceptance: SC1 (project half), SC6 (store half), build green, every existing test green.
Boundary: no behaviour changes for any existing connection; Core gains no reference (§0.1).
Depends: none — first batch, creates the types the others use. Governing: §0.1, §2.1, §5.2, §1.1.

## Batch 2 — Processes
Files: `src/Bearing.Sessions/CliProcess.cs` (new), `src/Bearing.Sessions/AzCli.cs`,
`src/Bearing.Sessions/AwsCli.cs` (new), `src/Bearing.Sessions/ProcessTree.cs` (new),
`src/Bearing.Data/Aws/AwsErrorText.cs` (new), `src/Bearing.Data/DynamoDb/DynamoDbErrors.cs`,
`tests/Bearing.App.Tests/AwsCliTests.cs` (new), `tests/Bearing.App.Tests/ProcessTreeTests.cs` (new).
- `CliProcess.RunAsync(ProcessStartInfo, timeout, …)`: the body of `AzCli.RunAsync` from `Process.Start` on
  (no window, both streams read inside the try, timeout vs caller's cancel told apart, tree kill). `AzCli`
  keeps `Resolve`, `WindowsArguments`, `Describe`, `NeedsLogin` and its own not-found sentences.
- `AwsErrorText.Scrub` = today's `DynamoDbErrors.Scrub` body; the latter delegates.
- `IAwsCli` (internal): `FindBastionAsync` → typed result (found id / none matched / call failed + last
  stderr line), `IdentityWorksAsync`, `HasSsoSettingsAsync` (D9: `aws configure get sso_session` /
  `sso_start_url`, true when either prints a value, true when the question cannot be answered),
  `SsoLoginAsync` (lines handed to a callback), `StartSession` → a session object (ready task, exited task,
  the cause line, dispose ends the tree).
- Ready and cause (D8, spec Behaviour 4c, probe results): ready = the marker **and** still running 750 ms
  later (the window is a parameter, so tests use a short one); an exit before the marker or inside the window
  is a failed start whatever the exit code. The cause is a pure function over the captured lines
  (`AwsCli.CauseLine`): last stderr line starting `aws: [ERROR]:`; else last non-blank stdout line with its
  `SessionId: <id> :` prefix removed; else last non-blank stderr line outside the plugin's version-warning
  block; a line still holding a session id yields no cause.
- `AwsCli`: pure argument builders (the exact lists of spec Behaviour 4; region and Environment only when set);
  `Resolve` for macOS/Linux with the well-known directories, also added to the child's PATH; stdin redirected
  and closed; ready detection as `ssm.rs::wait_until_ready` (marker, probe from 5 s, 30 s, early exit).
- `ProcessTree`: Windows job object with kill-on-close via `DllImport` (`CreateJobObjectW`,
  `SetInformationJobObject`, `AssignProcessToJobObject`, `TerminateJobObject`, `CloseHandle`); elsewhere
  `Process.Kill(entireProcessTree: true)` plus the descendant pids recorded by `Snapshot()` (called when the
  session is ready), each checked against its start time before it is signalled. `Kill()` is **synchronous**
  and idempotent. Every live tree sits in a static registry; one `AppDomain.ProcessExit` handler kills them
  all (`KillAll()`, callable from a test).
- `SsoLoginAsync` ends only the `aws` process on cancel or timeout — never its descendants (the browser).
- Tests first: argument lists; ready by marker, by listening port, early exit with the last stderr line,
  silent process times out (real child shells — `cmd /c` on Windows, `/bin/sh -c` elsewhere, one helper);
  classification of the plugin-missing, region-missing and profile-not-found lines (wording taken from
  Step 0; the plugin-missing line was not measurable and stays as assumed); the marker followed by an
  exit inside the window is a failed start with exit code 0 and the cause from stdout (real child shell,
  the probe's lines verbatim with a made-up session id); the version warning is never the cause; the
  session id never survives into the cause; `Resolve`; scrub; a grandchild is gone after `Kill()`, after `KillAll()`, and when the root was
  killed first (the recorded-pid path; non-Windows leg).
Acceptance: SC2 (arguments), SC4 (classification, scrub), SC8, SC14 (process half); `AzCli`'s existing tests
green unchanged.
Boundary: `AzCli`'s public surface and every sentence it produces stay as they are; nothing in this batch is
reachable from a connect yet. Depends: B1 (argument builders take `AwsTunnel`). Governing: §1.1, §1.9c, §2.6, §4.1.

## Batch 3 — Sessions
Files: `src/Bearing.Sessions/ITunnelHandle.cs` (new), `src/Bearing.Sessions/SshTunnels.cs`,
`src/Bearing.Sessions/AwsTunnels.cs` (new), `src/Bearing.Sessions/ConnectionFactoryBuilder.cs`,
`src/Bearing.Sessions/CredentialResolver.cs`, `src/Bearing.Sessions/ConnectionSession.cs`,
`src/Bearing.Sessions/ConnectionSessionManager.cs`, `src/Bearing.Sessions/SchemaBrowser.cs`,
`src/Bearing.Sessions/ConnectionEndpoint.cs`, `tests/Bearing.App.Tests/AwsTunnelTests.cs` (new),
`tests/Bearing.App.Tests/AwsTunnelSessionTests.cs` (new), `tests/Bearing.App.Tests/ConnectionEndpointTests.cs`.
- `ITunnelHandle` (`Endpoint`, `IsAlive`, `WhenLost`, `LossIsFailure`); `SshTunnelHandle` implements it (true).
- `AwsTunnels` (mirror `SshTunnels` / `SharedSshClient`): per-key opening queue; counted shared session;
  bastion cache forgotten on a failed start; the flow of spec Behaviour 4d and 5 (identity check, one retry,
  one login at a time, cooldown, user-asked bypass, cancel = `Declined` with no stamp); `Cooldown` and
  `Notice` properties; sentences of the failure table; `AwsTunnelHandle` (`LossIsFailure` false, lost when
  the process exits).
  D9: identity refused → `HasSsoSettingsAsync`; false → the stored-key sentence, no notice, no login, no
  stamp, no retry; true → the login flow. D8: a failed start (before the marker or inside the window)
  never reaches the provider and carries the cause line, scrubbed.
  The handle's dispose kills the tree **before any await**; ending a session ourselves never runs `WhenLost`
  (the `_ended` filter of `SharedSshClient`); a session leaves the registry on loss and on end. The dialog's
  Test (`TestAsync`) always gets an unshared session. Profile-not-found is classified before any login. A
  stamp in the future is expired. `AwsTunnels` has an internal constructor taking `IAwsCli`; `CredentialResolver`
  an internal one passing it on.
- `ConnectionFactoryBuilder.RouteAsync`: both tunnels → refuse; `SupportsTunnel` false → refuse, the SSH
  sentence word for word as today (`SshTunnelTests` asserts it), the AWS tunnel with its own; `ForwardTarget`'s
  two sentences name the tunnel kind; AWS → `credentials.Aws.OpenAsync(…, userAsked)`; `TestAsync` passes
  `userAsked: true`, and so does the path from `ConnectionSessionManager.ConnectForUserAsync`.
- `ConnectionSession.TunnelLost`, the manager's and the browser's fields → `ITunnelHandle`;
  `SameConnection` adds `AwsTunnel.SameRoute`; `EvictLostTunnelAsync` sets the Failed mark unless the handle
  says `LossIsFailure` false (a session with no handle keeps the mark — `ConnectionSessionManagerTests`).
- `ConnectionEndpoint`: ` via aws <BastionName>`; a loopback target reads `<BastionName>:port via aws`.
- Tests first, with a hand-rolled `FakeAwsCli` (records calls, scripted results, a gate for "one login at a
  time" with a not-complete assertion before it opens): SC2, SC3, SC4, SC5, SC6, SC7, SC11, SC14, SC15.
  Mutation checks: remove the cooldown branch, the both-tunnels refusal, the `LossIsFailure` test and the
  no-SSO-settings branch once each and watch red.
Acceptance: SC2–SC7, SC11, SC14, SC15; `SshTunnelTests`, `SshHostKeyPinTests` green unchanged.
Boundary: an SSH tunnel behaves exactly as before, including the Failed mark on loss; no host decides whether
a login runs — that stays in `AwsTunnels` (§2.6). Depends: B2. Governing: §1.1, §1.9c, §1.10, §1.12, §2.6, §9.4, §9.4a.

## Batch 4 — App
Files: `src/Bearing.App/Connections/AwsTunnelForm.cs` (new), `src/Bearing.App/Controls/AwsTunnelFields.axaml`
(new), `src/Bearing.App/Controls/AwsTunnelFields.axaml.cs` (new), `src/Bearing.App/Views/ConnectionDialog.axaml`,
`src/Bearing.App/Views/ConnectionDialog.axaml.cs`, `src/Bearing.App/Connections/ConnectionClipboard.cs`,
`src/Bearing.App/ViewModels/ConnectionsViewModel.cs`, `src/Bearing.App/App.axaml.cs`,
`src/Bearing.App/Demo/DemoWorkspace.cs`, `tests/Bearing.App.Tests/AwsTunnelFormTests.cs` (new),
`tests/Bearing.App.Tests/AwsTunnelAppTests.cs` (new), `tests/Bearing.App.Tests/ConnectionManagementTests.cs`,
`tests/Bearing.App.Tests/ConnectionExportTests.cs`, `tests/Bearing.App.Tests/Ui/ConnectionEditorTests.cs`.
- `AwsTunnelForm.Build` / `Problem` (pure; mirror `SshTunnelForm`): Profile and Bastion Name required; a SQL
  Server named instance on the Connection tab is a problem, as it is for SSH.
- `AwsTunnelFields`: Profile (editable), Region (optional), Name tag, Environment tag, the note of spec
  Behaviour 12; **suggestions are handed in** (the dialog passes `AwsConfigProfiles` / `AwsRegions`; a test
  passes its own — nothing here reads `~/.aws/config` by itself); picking a profile fills a blank Region;
  raises one `Changed` event; exposes `Tunnel` (built through the form helper).
- Dialog: tab header "Tunnel" (`x:Name` `SshTab` → `TunnelTab`; `Ui/ConnectionEditorTests` finds it by name
  in two places and is updated); a picker replaces the SSH checkbox (None / SSH / AWS Session Manager); SSH
  fields unchanged below it; build, save, test and the "tested this" comparison take either tunnel; Save
  refuses on a problem and selects the tab. The dialog's code-behind gains wiring only.
- `ConnectionClipboard.Entry` carries `AwsTunnel`.
- `ConnectionsViewModel`: `SameNetwork` adds `AwsTunnel.SameRoute`; `OnTunnelLostAsync` words the sentence by
  the saved connection's tunnel kind ("The AWS session for '<name>' ended — the next query reconnects.").
- `App.axaml.cs`: `var awsCooldown = _demo?.AwsLoginCooldown ?? new FileAwsLoginCooldown();` then
  `vm.Context.Credentials.Aws.Cooldown = …` and `Notice = message => Dispatcher.UIThread.Post(…StatusText…)`.
  `DemoWorkspace`: a cooldown file inside the demo root.
- Tests: form helper; clipboard round trip, and the `Conn()` fixture of `ConnectionManagementTests` carries an
  `AwsTunnel` so both reflection round trips stop passing vacuously; `AwsTunnelAppTests` — the lost-session
  status sentence for an AWS and for an SSH connection, `SameNetwork` on each `AwsTunnel` field, the demo
  workspace's cooldown file sits under the demo root; headless — the picker shows the right field group,
  typing into the AWS fields builds the record, a missing Profile shows the problem (`KeyTextInput`, §4.5).
Acceptance: SC1 (clipboard half), SC10; every existing dialog test green.
Boundary: `MainWindow`, `ResultView`, `ShellViewModel` and `WorkspaceContext` are not edited; no connect
logic in the dialog or the control (§2.3). Depends: B3. Governing: §0.2, §0.4, §2.3, §2.5, §4.5, §9.7, §1.9c.

## Batch 5 — Command, words, live
Files: `src/Bearing.Cli/Program.cs`, `tests/Bearing.Cli.Tests/CredentialWiringTests.cs`,
`.claude/rules/security.md`, `.claude/rules/data-layer.md`, `docs/CLI.md`,
`tests/Bearing.App.Tests/LiveAwsTunnelTests.cs` (new).
- `Program.cs`: `Credentials(providers, secrets, cooldown, stderr)` — the two new parameters set
  `Aws.Cooldown` and `Aws.Notice` (notice and forwarded, scrubbed `aws sso login` lines); the caller passes
  `new FileAwsLoginCooldown()` and `Console.Error`. Nothing else in the command changes.
- Test: built with a fake cooldown and a `StringWriter`, the resolver's notice sink writes there and holds no
  other writer; the store it was given is the one `AwsTunnels` asks. The real data directory is not touched.
- `security.md` §1.13 (what Bearing runs, what it never reads, the cooldown, process ownership and the exit
  hook, loss handling, what was measured and what was not), §1.9d's "`SshTunnelHandle.Endpoint`" sentence and
  §1.10's "SSH tunnel lost" row reworded for both kinds; `data-layer.md` §5.1b's `SupportsSshTunnel` →
  `SupportsTunnel`; `docs/CLI.md` one paragraph.
- `LiveAwsTunnelTests`: `SkippableFact`s reading `BEARING_TEST_AWS_TUNNEL_PROFILE`, `_REGION` (optional),
  `_BASTION_NAME`, `_BASTION_ENV` (optional), `_TARGET_HOST`, `_TARGET_PORT`; open, connect a TCP socket to
  the loopback port, dispose, assert the process is gone. Run with the user's values or report not verified.
Acceptance: SC9, SC12 (or stated not verified), SC13.
Boundary: the command's stdout, exit codes and query-log entries are unchanged for every existing case.
Depends: B3 (independent of B4: no shared file). Governing: §1.11, §1.11e, §4.2, §1.1.

## Gate sequence
Step 0 probe → 5 batches (build + affected tests after each) → full `dotnet test` → `dotnet format
--verify-no-changes` → Phase 3.5 drift check → Stage 1 compliance-reviewer → Stage 2 [test-reviewer,
context-miner, architecture-reviewer, silent-failure-hunter] → finding-verifier → cleanup → lessons.

## Probe results
Step 0 ran on 2026-12-20: `docs/plans/2026-12-20-aws-ssm-tunnel-probe.md`. Loopback-only and several
connections per session held; the failed-start shape did not, which is where D8 comes from (and D9, D10).
