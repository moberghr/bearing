# AWS Session Manager tunnel: look the server up by its EC2 Name tag

Date: 2026-12-21 · Scope: new-feature · Spec mode: extended · Baseline area: connection-tunnels
Builds on: `docs/specs/2026-12-20-aws-ssm-tunnel.md` (the tunnel itself, §1.13)

## Summary

A connection with an AWS Session Manager tunnel forwards to the Connection tab's Host "as the bastion sees it".
For a database on an EC2 instance that host is a private address derived from the instance's IP
(`ip-10-0-0-5.<region>.compute.internal`), which the user has to look up by hand and which changes when the
instance is replaced.

This change adds one option to the AWS tunnel: **Host is an EC2 Name tag**. With it on, Host holds the server
instance's `Name` tag, and every time Bearing starts a Session Manager session it first asks the user's `aws`
CLI for the one running instance with that tag and forwards to its private IPv4 address. Nothing is resolved
at save time and nothing is cached: the address is looked up per session start.

## Decisions (user, 2026-12-21 — "let's do it" on the recommended defaults)

- **D1 Host holds the tag.** One bool on `AwsTunnel` (`HostIsNameTag`), no second box. Host stays filled, so
  display, pool identity and messages keep working unchanged.
- **D2 Private IPv4 address, not the DNS name.** The bastion then has nothing to resolve.
- **D3 Looked up on every session start, never cached.** A stale address is not seen at session start (§1.13:
  a closed target is the driver's error later), so a cached one would stick for the process.
- **D4 Several matches are refused.** The bastion lookup takes the lowest instance id; a database is never
  picked from several.
- **D5 Refused on Elasticsearch and OpenSearch.** Through a tunnel those engines still use Host for the
  certificate, the `Host` header and the signature (§1.9d); a tag there is not a host name.
- **D6 EC2 instances only.** `describe-instances` does not find RDS or Aurora; the note says so.
- **D7 The session is shared by the tag, not by the address.** Reconnect (which ends the session) looks the
  address up again.

Decided here, not asked (stated at the gate): the server is found by its `Name` tag alone — the tunnel's
`Environment` tag is the bastion's and is not applied to the server lookup.

## Requirements

- R1: The system shall store whether an AWS-tunnelled connection's Host is an EC2 Name tag as
  `AwsTunnel.HostIsNameTag`, false when absent.
- R2: When a session starts for a connection whose `HostIsNameTag` is true, the system shall run
  `aws ec2 describe-instances` filtered by `tag:Name=<Host>` and `instance-state-name=running` under the
  tunnel's profile and region, and shall forward to the private IPv4 address of the one instance returned.
- R3: When a session start is attempted again, the system shall run the server lookup again (the retry, the
  dialog's Test, a new session after the last lease ended) and shall not reuse an address from an earlier start.
- R4: If the server lookup returns no running instance, then the system shall fail the connect with a sentence
  naming the tag and shall not run an identity check, a login or a cooldown stamp.
- R5: If the server lookup returns more than one running instance, then the system shall fail the connect with
  a sentence giving the count and shall not choose one of them.
- R6: If the one instance returned has no private IPv4 address, then the system shall fail the connect with its
  own sentence.
- R7: If the server lookup call itself fails, then the system shall treat it as it treats a failed bastion
  lookup: one identity check, one login for a profile with SSO settings, and one retry that looks up again.
- R8: If `HostIsNameTag` is true on an engine that uses the host name through a tunnel, then the system shall
  refuse the connect before any CLI call.
- R9: Where the engine uses the host name through a tunnel, the dialog shall not show the option and shall
  save `HostIsNameTag` as false.
- R10: If `HostIsNameTag` is true and Host is blank or holds a comma, then the system shall refuse the connect
  before any CLI call, and the dialog shall show the problem and refuse Save.
- R11: While `HostIsNameTag` is true, the system shall not apply the SQL Server named-instance refusal to Host.
- R12: While `HostIsNameTag` is false, the system shall issue exactly the CLI calls it issues today.
- R13: The system shall treat a change of `HostIsNameTag` as another route (`AwsTunnel.SameRoute` false).
- R14: The system shall pass to `start-session` as the host only a value that parses as an IPv4 address when
  `HostIsNameTag` is true.

## Success criteria

| Id | Outcome | Evidence |
|---|---|---|
| SC1 | `HostIsNameTag` round-trips through `project.json` and the clipboard; a project or clipboard entry without it loads false | test-run: `WorkspacePersistenceTests`, `ConnectionExportTests` |
| SC2 | The server lookup's argument list is exactly the specified one (region only when set); its output is read as found / none / several (with count) / no address, CRLF and stray text included | test-run: `AwsCliTests` |
| SC3 | A connect with the lookup on calls bastion lookup → server lookup → `start-session` with the looked-up address; with it off no server lookup is made and the session gets Host as written | test-run: `AwsTunnelTests` |
| SC4 | Leases sharing one session make one server lookup; a new session after the last lease ended makes another; the retry after a failed first attempt makes another | test-run: `AwsTunnelTests` |
| SC5 | None, several and no-address each fail with their own sentence and record zero identity checks, logins and cooldown stamps | test-run: `AwsTunnelTests` |
| SC6 | A failed server lookup call leads to one identity check, one login for an SSO profile and one retry that connects; a stored-key profile gets no login | test-run: `AwsTunnelTests` |
| SC7 | Refused before any CLI call: the lookup on an engine that uses the host name through a tunnel, a blank Host, a Host with a comma; a Host with a backslash is not refused as a named instance while the lookup is on | test-run: `AwsTunnelTests`, `SearchProviderTests` |
| SC8 | Changing `HostIsNameTag` fails `SameRoute`, `SameConnection` and `SameNetwork` | test-run: `AwsTunnelSessionTests`, `AwsTunnelAppTests` |
| SC9 | The Tunnel tab's checkbox builds and loads the flag; it is hidden and saved false for Elasticsearch; a blank Host and a comma are shown problems and Save is refused | test-run: `AwsTunnelFormTests`, `Ui/ConnectionEditorTests` |
| SC10 | Against the real CLI and a real bastion: a connection whose Host is a Name tag opens a session that reaches the server; an unknown tag fails with the none sentence | test-run: `LiveAwsTunnelTests` with `BEARING_TEST_AWS_TUNNEL_*` and `_TARGET_NAME` set — a skip is reported as not verified |
| SC11 | Build clean, full suite with no new failure against the baseline, no package added, format verify clean | build-output |

Not a success criterion, and not claimable by this run (§0.2): how the checkbox and the note look. The user's
eyeball QA of the Tunnel tab stays open.

## Architecture and design

**Core (`AwsTunnel`).** `bool HostIsNameTag { get; init; }` (default false) and its comparison in `SameRoute`.
No other Core type changes shape.

**Core (`IDbProvider`).** `bool TunnelUsesHostName => false;` — whether, through a tunnel, the engine still uses
the connection's Host as a name (certificate, `Host` header, signature). `SearchProvider` answers true: it is
the provider that overrides `CreateConnectionFactory(info, password, TunnelEndpoint)` to keep the real host, so
it is the one that knows. The dialog and the recipe ask the flag; nobody compares an engine id.

**Sessions (`AwsCli`).** One more thing asked of the CLI, on `IAwsCli`:

```csharp
Task<ServerLookup> FindServerAsync(AwsTunnel tunnel, string nameTag, CancellationToken ct);
```

- `ServerLookup`: `Found(string Address)` · `NoneMatched` · `SeveralMatched(int Count)` · `NoAddress` ·
  `Failed(AwsCliProblem Problem)` — the shape of `BastionLookup`, absences typed (§1.1).
- `ServerLookupArguments(tunnel, nameTag)` (pure): `ec2 describe-instances --filters
  Name=tag:Name,Values=<tag> Name=instance-state-name,Values=running --query
  Reservations[].Instances[].[InstanceId,PrivateIpAddress] --output text` then `--profile` and, when set,
  `--region` (`WithProfile`). Each a separate `ArgumentList` entry, as today.
- `ReadServerLookup(output)` (pure): one instance per line, `<instance id><whitespace><address>` (measured,
  `docs/plans/2026-12-21-aws-tunnel-host-lookup-probe.md`). A line counts only when its first token has an
  instance id's shape (the existing `InstanceId` pattern). No such line → `NoneMatched`; more than one →
  `SeveralMatched(n)`; exactly one whose second token parses as an IPv4 address → `Found`; otherwise
  `NoAddress`. Nothing else the CLI printed can become the `start-session` host (R14).
- `FindServerAsync` runs through the existing `RunAsync` (30 s, `CliNotFound` / `TimedOut` as `Failed`) and
  `Classify` for a non-zero exit — the same handling as `FindBastionAsync`, no second copy of it.

**Sessions (`AwsTunnels`).** `Route` gains `HostIsNameTag` (so `SessionId` tells a looked-up target from a
literal one, and `Route.Tunnel` hands the CLI the flag). In `AttemptAsync`, after the bastion is known and
before the port is picked: when the route's flag is on, `FindServerAsync(route.Tunnel, host, ct)`; `Found`
replaces the host handed to `StartSession`; the other four end the attempt. New attempt steps beside
`NoBastion` / `Lookup` / `Session`: `NoServer`, `SeveralServers`, `ServerNoAddress` (all three settled —
`IsSettled` true: no identity check, no login, no stamp) and `ServerLookup` (the call failed — goes through
the existing identity / login / one-retry flow unchanged). The session key keeps the tag (D7).

Sentences, each after the existing `AWS Session Manager for '<connection>': ` lead:

| Outcome | Sentence |
|---|---|
| none | `No running instance has the tag Name=<tag>. Host is looked up as an EC2 Name tag for this connection.` |
| several | `<n> running instances have the tag Name=<tag>, and Bearing does not pick one. Use a Name tag only one running instance has, or turn the lookup off and give the server's address.` |
| no address | `The running instance with the tag Name=<tag> has no private IPv4 address.` |
| call failed | the existing `Sentence(problem, route, "the server lookup")` — `The server lookup failed: <scrubbed cause>`, `The server lookup did not answer within 30 s.`, and the settings-built sentences for CLI missing, profile not found, no region |

**Sessions (`ConnectionFactoryBuilder`).** In `RouteAsync`, for an AWS tunnel with the flag on, before
`OpenAsync` and before any CLI call:

- `provider.TunnelUsesHostName` → `'<name>' looks its Host up as an EC2 Name tag, which <engine> connections
  can't use through a tunnel: they need the server's own host name for the certificate and the request. Turn
  the lookup off and give the host.`
- blank Host → `'<name>' looks its Host up as an EC2 Name tag, and Host is blank.`
- Host with a comma → `'<name>' looks its Host up as an EC2 Name tag, and a Name tag holding a comma can't be
  looked up.` (the CLI's filter syntax separates values at a comma — measured; two tags would be asked for).

`ForwardTarget` skips the named-instance refusal when the flag is on (R11) and is otherwise unchanged.

**App.** `AwsTunnelForm.Build` takes the flag (default false). `AwsTunnelForm.Problem(tunnel, databaseHost)`:
with the flag on, a blank host is `Host is required: with the lookup on, it is the server instance's Name tag.`,
a comma is `A Name tag holding a comma can't be looked up.`, and the named-instance problem is not raised.
`AwsTunnelForm.Note` gains the lookup sentence and "EC2 instances only — not RDS". `AwsTunnelFields` gets a
checkbox `AwsHostIsNameTagBox` ("Host is an EC2 Name tag — look up the server's private address") under the
bastion rows and a `HostLookupOffered` property: false hides the box and builds false.
`ConnectionFieldModel.TunnelUsesHostName` passes the provider flag through; the dialog sets
`AwsFields.HostLookupOffered` in `UpdateEngineRows`, beside the other engine rows. No connect logic in the
dialog or the control (§2.3); `ConnectionClipboard` and persistence need no change — they carry the record.

Pattern files to mirror: `AwsCli.FindBastionAsync` / `LookupArguments` / `LowestInstanceId`
(`src/Bearing.Sessions/AwsCli.cs`), `AwsTunnels.AttemptAsync` and its `Sentence` switch
(`src/Bearing.Sessions/AwsTunnels.cs`), `AwsTunnelForm.Problem` (`src/Bearing.App/Connections/AwsTunnelForm.cs`).

## Security and compliance impact

`security_impact: new-auth-path` — not a new way to sign in, but the change edits the file that decides when an
AWS login runs (`AwsTunnels`) and adds one more call that can lead into that flow (R7).

- **No AWS secret is read, stored or logged** (§1.1, §1.9c): the `aws` process resolves the profile, as today.
- **One new value reaches a process argument**: the Host text, inside the `--filters` entry. It is one
  `ArgumentList` entry, never a shell. A comma is refused (it would ask for two tags).
- **What is kept of the new call's output**: the one address, for that session start only. The instance id is
  read to count instances and dropped. The address is not a secret; a failure line goes through the existing
  `CauseLine` / `AwsErrorText.Scrub`.
- **Sign-in sentences stay built from the profile name alone.** The three settled outcomes never lead to a
  login or a stamp (R4–R6); only a failed call does, by the existing rule that an unanswered identity check is
  not a refusal.
- **`ExternalAccessPolicy` is untouched**: the `bearing` command gains nothing but the lookup.
- IAM: `ec2:DescribeInstances`, which the bastion lookup already needs.

## Constitution Check

| Rule | How the design meets it |
|---|---|
| §0.1 / §2.1 | `AwsTunnel` gains a bool, `IDbProvider` a default member; `Bearing.Core` gains no reference |
| §0.2 / §4.3 | Headless tests assert the built record, visibility and the shown problem; nothing is reported as looking right |
| §0.4 / §9.1 | `MainWindow.*`, `ResultView.*`, `ShellViewModel` are not edited |
| §0.5 / §2.3 / §2.5 | The lookup is in `Sessions`; the dialog's part is `AwsTunnelForm` (pure) and a checkbox |
| §2.6 | Whether and how the lookup runs is decided in the one connect recipe, shared by both hosts |
| §1.1 (recurring principle) | None / several / no address / call failed are four typed answers with four sentences; "not found" is never said for a failed call |
| §1.9c / §1.13 | No Bearing code reads an AWS secret; arguments are separate entries; settled outcomes run no login |
| §1.9d | The engines that keep the real host through a tunnel are refused, not handed a tag as a host name |
| §4.1 | `FakeAwsCli` (hand-rolled) gains the one method; no mocking library |
| §4.2 | The live test skips without its variables and a skip is reported as not verified |
| §1.11 | `ExternalAccessPolicy` and the command's output are unchanged |

No rule is bent.

## Change manifest

| Path | Action | Purpose |
|---|---|---|
| `src/Bearing.Core/Data/AwsTunnel.cs` | modify | `HostIsNameTag`, compared in `SameRoute` |
| `src/Bearing.Core/Data/IDbProvider.cs` | modify | `TunnelUsesHostName` (default false) |
| `src/Bearing.Data/Search/SearchProvider.cs` | modify | answers `TunnelUsesHostName` true |
| `src/Bearing.Sessions/AwsCli.cs` | modify | `ServerLookup`, `IAwsCli.FindServerAsync`, pure arguments and output reader |
| `src/Bearing.Sessions/AwsTunnels.cs` | modify | route flag, lookup per attempt, new steps and sentences |
| `src/Bearing.Sessions/ConnectionFactoryBuilder.cs` | modify | the three refusals; named-instance rule skipped with the lookup on |
| `src/Bearing.App/Connections/AwsTunnelForm.cs` | modify | `Build` flag, `Problem` cases, `Note` |
| `src/Bearing.App/Controls/AwsTunnelFields.axaml` | modify | the checkbox |
| `src/Bearing.App/Controls/AwsTunnelFields.axaml.cs` | modify | flag in `Tunnel` / `Load`, `HostLookupOffered` |
| `src/Bearing.App/Connections/ConnectionFieldModel.cs` | modify | `TunnelUsesHostName` pass-through |
| `src/Bearing.App/Views/ConnectionDialog.axaml.cs` | modify | sets `HostLookupOffered` in `UpdateEngineRows` |
| `.claude/rules/security.md` | modify | §1.13: the server lookup (mechanical: words only) |
| `docs/CLI.md` | modify | one sentence in "Connections through AWS Session Manager" (mechanical) |
| `tests/Bearing.App.Tests/AwsCliTests.cs` | modify | SC2 |
| `tests/Bearing.App.Tests/AwsTunnelTests.cs` | modify | SC3–SC7; `FakeAwsCli.FindServerAsync` |
| `tests/Bearing.App.Tests/AwsTunnelSessionTests.cs` | modify | SC8 |
| `tests/Bearing.App.Tests/AwsTunnelAppTests.cs` | modify | SC8 |
| `tests/Bearing.App.Tests/AwsTunnelFormTests.cs` | modify | SC9 |
| `tests/Bearing.App.Tests/Ui/ConnectionEditorTests.cs` | modify | SC9 |
| `tests/Bearing.App.Tests/ConnectionExportTests.cs` | modify | SC1 |
| `tests/Bearing.App.Tests/LiveAwsTunnelTests.cs` | modify | SC10 |
| `tests/Bearing.Persistence.Tests/WorkspacePersistenceTests.cs` | modify | SC1 |
| `tests/Bearing.Data.Tests/SearchProviderTests.cs` | modify | SC7 (the provider flag) |

No new dependency. No data-model change beyond the one serialized bool (`AwsTunnel.HostIsNameTag` in
`project.json` and the clipboard payload).

## Test manifest

| Test file | Covers |
|---|---|
| `tests/Bearing.App.Tests/AwsCliTests.cs` | SC2 |
| `tests/Bearing.App.Tests/AwsTunnelTests.cs` | SC3, SC4, SC5, SC6, SC7 |
| `tests/Bearing.App.Tests/AwsTunnelSessionTests.cs` | SC8 |
| `tests/Bearing.App.Tests/AwsTunnelAppTests.cs` | SC8 |
| `tests/Bearing.App.Tests/AwsTunnelFormTests.cs` | SC9 |
| `tests/Bearing.App.Tests/Ui/ConnectionEditorTests.cs` | SC9 |
| `tests/Bearing.App.Tests/ConnectionExportTests.cs` | SC1 |
| `tests/Bearing.Persistence.Tests/WorkspacePersistenceTests.cs` | SC1 |
| `tests/Bearing.Data.Tests/SearchProviderTests.cs` | SC7 |
| `tests/Bearing.App.Tests/LiveAwsTunnelTests.cs` | SC10 |

Every modified production file has a test: `AwsTunnel` (SC1, SC8), `IDbProvider` / `SearchProvider` (SC7),
`AwsCli` (SC2), `AwsTunnels` (SC3–SC6), `ConnectionFactoryBuilder` (SC7), `AwsTunnelForm` /
`AwsTunnelFields` / `ConnectionFieldModel` / `ConnectionDialog` (SC9). Fixture values are neutral
(`db-server`, `db-bastion`, `10.0.0.5`); the user's live values stay in environment variables.

## Implementation batches

- **B1 — Core and the provider flag.** `AwsTunnel.cs`, `IDbProvider.cs`, `SearchProvider.cs`; tests
  `WorkspacePersistenceTests`, `SearchProviderTests`, `AwsTunnelSessionTests`, `AwsTunnelAppTests`. SC1
  (project.json half), SC7 (flag), SC8.
- **B2 — The lookup in the connect recipe.** `AwsCli.cs`, `AwsTunnels.cs`, `ConnectionFactoryBuilder.cs`; tests
  `AwsCliTests`, `AwsTunnelTests`. SC2–SC7. Depends on B1.
- **B3 — The dialog.** `AwsTunnelForm.cs`, `AwsTunnelFields.axaml`, `AwsTunnelFields.axaml.cs`,
  `ConnectionFieldModel.cs`, `ConnectionDialog.axaml.cs`; tests `AwsTunnelFormTests`,
  `Ui/ConnectionEditorTests`, `ConnectionExportTests`. SC1 (clipboard half), SC9. Depends on B1.
- **B4 — Words and the live run.** `security.md`, `docs/CLI.md`, `LiveAwsTunnelTests`. SC10,
  SC11. Depends on B2 and B3.

## Risks and assumptions

Assumptions:

- [VERIFIED:docs/plans/2026-12-21-aws-tunnel-host-lookup-probe.md] The lookup prints one line per instance,
  `<instance id>` TAB `<private IP>`, CRLF on Windows; no match prints nothing and exits 0; a comma in the
  filter value asks for two tag values.
- [ASSUMED] A running instance with no private IPv4 address prints something other than an IPv4 address in the
  second column (`None`, or nothing). Not measured; any non-IPv4 second token is `NoAddress`.
- [ASSUMED] The server lookup's failure shapes (expired login, no permission, no region) are the bastion
  lookup's: it is the same command with another filter and query. Not measured separately.
- [ASSUMED] Other characters special to the CLI's filter syntax (quotes, brackets, braces, `=`, a backslash) are
  passed as written; only the comma was measured.
- [ASSUMED] `*` and `?` in the tag are EC2 filter wildcards (AWS documentation; not measured). They are passed
  as written; several matches are refused, one match is used.
- [VERIFIED:src/Bearing.Sessions/AwsTunnels.cs] A failed first attempt leads to the identity check unless it is
  settled; the new settled steps are added to `IsSettled`.
- [VERIFIED:src/Bearing.Data/Search/SearchProvider.cs] `SearchProvider` is the only provider overriding the
  tunnel factory overload, so the only one that answers `TunnelUsesHostName` true.

Risks:

- **A replaced instance during a live session.** The session keeps forwarding to the old address; the driver's
  error is shown. Reconnect ends the session and looks up again. Said in §1.13; not solved.
- **One more CLI call per session start** (per connect, not per query): the connect takes that call longer.
- **A hand-typed wildcard** matching one running instance connects to it. It is what was typed; several are
  refused.
- **Rollback.** A Bearing without this change ignores `HostIsNameTag` and forwards to the tag as if it were a
  host: the bastion cannot resolve it and the start fails with the plugin's cause (§1.13). Nothing connects to
  a wrong server. Release-note words only.
- **The Host label still says "Host"** while the box holds a tag; the checkbox and the note say what it means.
  Whether that reads clearly is the user's eyeball QA (§0.2).
- **Not verified live beyond SC10's profile:** an SSO profile, macOS/Linux — as for the tunnel itself (§1.13).

## Rejected alternatives

- trap: a separate "server Name tag" box with Host left blank — touches every place Host is shown or keyed
  (display, pool identity, messages); D1.
- trap: resolving to the private DNS name — needs DNS on the bastion and fails 60 ms after the ready line when
  it does not resolve; D2.
- trap: caching the address per process like the bastion id — a stale address is not caught at start; D3.
- trap: one combined `describe-instances` for bastion and server — the bastion is cached and the server is
  not, and the Environment filter applies to one of them only.
- trap: comparing provider ids to hide the option — the provider flag says it (`TunnelUsesHostName`).

## Out of scope

- RDS / Aurora endpoints, ECS or EKS targets
- an `Environment` (or any other) tag filter for the server lookup
- caching the looked-up address, or refreshing it while a session is live
- the SSH tunnel
- the bastion Name tag's own comma (pre-existing: `Name=tag:Name,Values=a,b` asks for two tags) — follow-up
- escaping EC2 filter wildcards
- `ConnectionEndpoint`'s display text (Host is shown as typed)
- IPv6-only instances
- the lookup for Elasticsearch / OpenSearch

## INVEST+C

16/16 on the +C items: real paths (1), named pattern files (2), a test class per criterion (3), out-of-scope
listed (4), security impact stated (5), no new dependencies (6), the one serialized field named (7), contracts
enumerated (8), one slice — connection tunnels (9), neighbours read (10), sentences and outcomes written out
(11), lessons consulted — the 2026-12-20 entries: probe failure shapes first, measured results in a sibling
file, live values out of fixtures (12), prior work checked (13), risks (14), rollback (15), test per production
file (16). INVEST: four batches, so "Small" is a soft miss — B2 and B3 are independent of each other.

## Prior Work Check

- `describe-instances` is issued from one place, `AwsCli.LookupArguments` (bastion). The server lookup is a
  second query with another result shape; it reuses `RunAsync`, `WithProfile`, `Classify`, `CauseLine` and the
  `InstanceId` pattern and copies none of them.
- No existing code resolves a host before a connect (`ForwardTarget` only picks the port).
- `IDbProvider` has no member saying an engine keeps the real host through a tunnel; `ProviderTraits` has none
  either. `TunnelUsesHostName` is new.

Verdict: not blocked.

## Open questions

None.
