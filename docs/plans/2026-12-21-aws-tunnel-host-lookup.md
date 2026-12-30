# Plan — AWS tunnel: look the server up by its EC2 Name tag

Spec: `docs/specs/2026-12-21-aws-tunnel-host-lookup.md` · Sidecar: `docs/specs/2026-12-21-aws-tunnel-host-lookup.json`
Measured CLI output: `docs/plans/2026-12-21-aws-tunnel-host-lookup-probe.md` (results live there, not here)

Wave schedule: `W0: B1 · W1: B2 B3 · W2: B4` (B4 depends on both B2 and B3) — run inline, in order B1, B2, B3, B4.

Commands are quoted from `tech-stack-dotnet` → *Build & Test Commands*: compile `dotnet build --nologo -v q`,
batch test `dotnet test --nologo -v q --no-build --filter <project>`, full `dotnet test --nologo -v q --no-build`,
format `dotnet format whitespace --verify-no-changes` and `dotnet format style --verify-no-changes`.
Fixture values are neutral (`db-server`, `db-bastion`, `10.0.0.5`, profile `prod`); the user's live values go in
environment variables only.

## B1 — Core and the provider flag

Files: `src/Bearing.Core/Data/AwsTunnel.cs`, `src/Bearing.Core/Data/IDbProvider.cs`,
`src/Bearing.Data/Search/SearchProvider.cs`, `tests/Bearing.Persistence.Tests/WorkspacePersistenceTests.cs`,
`tests/Bearing.Data.Tests/SearchProviderTests.cs`, `tests/Bearing.App.Tests/AwsTunnelSessionTests.cs`,
`tests/Bearing.App.Tests/AwsTunnelAppTests.cs`

- `AwsTunnel.HostIsNameTag` (`bool`, init, default false), documented; `SameRoute` compares it.
- `IDbProvider.TunnelUsesHostName => false`, documented next to `SupportsTunnel` and the tunnel factory
  overload; `SearchProvider` declares it true beside its override.
- Tests: project.json round trip with the flag on, and a project without the field loads false; the provider
  flag is true for both search engines and false for the others; one more row in each "other route" theory
  (`AwsTunnelSessionTests.OtherRoutes`, `AwsTunnelAppTests`).

Acceptance: SC1 (project.json half), SC7 (flag), SC8. Checkpoint: build green, the four test classes green.
Boundary: no behaviour changes for any existing connection — the flag defaults to false and nothing reads it
yet; `Bearing.Core` gains no reference.
Depends: none (first batch; adds the field and the flag every later batch reads).
Governing constraints: §0.1, §2.1, §1.1, §1.9d.

## B2 — The lookup in the connect recipe

Files: `src/Bearing.Sessions/AwsCli.cs`, `src/Bearing.Sessions/AwsTunnels.cs`,
`src/Bearing.Sessions/ConnectionFactoryBuilder.cs`, `tests/Bearing.App.Tests/AwsCliTests.cs`,
`tests/Bearing.App.Tests/AwsTunnelTests.cs`

- `AwsCli`: `ServerLookup` (Found / NoneMatched / SeveralMatched / NoAddress / Failed), `IAwsCli.FindServerAsync`,
  `ServerLookupArguments` and `ReadServerLookup` (pure), `FindServerAsync` over the existing `RunAsync` and
  `Classify`. The address must be a dotted quad: four parts, `IPAddress.TryParse`, `AddressFamily.InterNetwork`
  (`TryParse` alone accepts `1`).
- `AwsTunnels`: `Route.HostIsNameTag`; the lookup in `AttemptAsync` after the bastion, before the port; steps
  `NoServer`, `SeveralServers`, `ServerNoAddress` (settled) and `ServerLookup` (not settled); the spec's four
  sentences. Nothing is cached. `Attempt` gains the match count, `Sentence(attempt, route)` gains the tag (the
  host it was asked for), and the four new steps get their own arms ahead of the default arm, which reads
  `Problem` — the three settled steps have none.
- `ConnectionFactoryBuilder.RouteAsync`: the three refusals before `OpenAsync`; `ForwardTarget` skips the
  named-instance refusal when the flag is on.
- Tests first, against `FakeAwsCli` (gains a `Servers` queue and records `server <tag>`): order of calls, one
  lookup per session start, retry looks up again, the three settled outcomes with zero identity / login /
  stamp, the failed call through identity and login, Test's own session, the three refusals with zero CLI
  calls, the backslash case. `AwsCliTests`: exact arguments, the reader's theory, `FindServerAsync` on a child
  script (found, none, non-zero exit, missing CLI, cancel).

Acceptance: SC2–SC7. Checkpoint: build green, `AwsCliTests` and `AwsTunnelTests` green, every existing test in
them unchanged and green.
Boundary: with the flag off the CLI calls, their order and every sentence stay exactly as they are; whether a
login runs is still decided only in `AwsTunnels`; no AWS secret is read and the looked-up address is kept for
one session start only.
Depends: B1 (the field and the provider flag).
Governing constraints: §1.1, §1.9c, §1.13, §2.6, §4.1.

## B3 — The dialog

Files: `src/Bearing.App/Connections/AwsTunnelForm.cs`, `src/Bearing.App/Controls/AwsTunnelFields.axaml`,
`src/Bearing.App/Controls/AwsTunnelFields.axaml.cs`, `src/Bearing.App/Connections/ConnectionFieldModel.cs`,
`src/Bearing.App/Views/ConnectionDialog.axaml.cs`, `tests/Bearing.App.Tests/AwsTunnelFormTests.cs`,
`tests/Bearing.App.Tests/Ui/ConnectionEditorTests.cs`, `tests/Bearing.App.Tests/ConnectionExportTests.cs`

- `AwsTunnelForm`: `Build(…, hostIsNameTag = false)`; `Problem` — blank host and comma with the flag on, no
  named-instance problem then; `Note` gains the lookup sentence and "EC2 instances only — not RDS".
- `AwsTunnelFields`: `AwsHostIsNameTagBox` under the bastion rows; `Tunnel` and `Load` carry the flag;
  `HostLookupOffered` (false hides the box and builds false); the box raises `Changed`.
- `ConnectionFieldModel.TunnelUsesHostName`; the dialog sets `AwsFields.HostLookupOffered` in `UpdateEngineRows`,
  and a Host edit re-shows the tunnel problem (`ShowTunnelProblem(TunnelProblemNow())`), so a blank Host or a
  comma is said when it is typed, not only at Save.
- The new `Note` sentence holds neither "secret" nor "credentials" (`AwsTunnelFormTests` pins that).
- Tests: form (build, problems, note), headless dialog (the box builds and loads the flag, hidden and false on
  Elasticsearch, problems shown and Save refused), clipboard round trip with the flag.

Acceptance: SC1 (clipboard half), SC9. Checkpoint: build green, the three test classes green.
Boundary: no connect logic in the dialog or the control; what the fields build and what is missing stays in
`AwsTunnelForm`; the dialog asks the provider flag and never compares an engine id; `MainWindow`, `ResultView`
and `ShellViewModel` are not edited.
Depends: B1 (the field and the provider flag). Shares no file with B2.
Governing constraints: §0.2, §0.4, §2.3, §2.5, §4.5, §1.9d.

## B4 — Words and the live run

Files: `.claude/rules/security.md`, `docs/CLI.md`, `tests/Bearing.App.Tests/LiveAwsTunnelTests.cs`

- §1.13: the server lookup — what is asked, what is kept, the four outcomes, no cache, the engines refused, what
  is not verified (only the comma was measured among the filter syntax's special characters). `docs/CLI.md`: one sentence.
- `LiveAwsTunnelTests`: a skippable test reading `BEARING_TEST_AWS_TUNNEL_TARGET_NAME` (opens through the
  lookup, proves the server by the TDS reply when `_TARGET_PROTOCOL=tds`), and one for an unknown tag.
- Full build, full test run against the baseline, both format checks, the live run with the user's values.

Acceptance: SC10 (or stated not verified), SC11.
Boundary: the rule text says only what was built and measured and names what was not verified; the live values
stay in environment variables, never in a file.
Depends: B2 (the live test drives the lookup) and B3 (the full run and §1.13's words cover the dialog).
Governing constraints: §1.1, §1.13, §4.2, §1.11.
