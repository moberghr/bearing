# Open a script on a named connection — `bearing <file.sql> [--connection <name>] [--database <db>]`

Status: design approved by the user through the coordinating session (bearing · main); this spec records the
decisions taken while implementing it. Revised 2026-12-03 on user feedback: each option is optional on its
own, and the per-file status hint is kept (it names what was set) rather than replaced by one closing line.

## Behaviour

`bearing a.sql b.sql [--connection prod] [--database analytics]` opens the scripts as today (running window's
current project, else a fresh window in the last project) and sets each **newly opened** tab's connection to
the connection of that name in the project the tab opened in, and its database to the one given — on the
named connection, or, without `--connection`, on the connection the tab got anyway (the project's default).

- **No options = exactly as before**: the tab is on the project's default connection and the status lines are
  unchanged ("Opened x.sql from … — it runs against 'p'. Its tab menu…"). Pinned by a test.
- **CLI (`CliParser`)**: `--connection` / `--database` are accepted only alongside script paths, each on its
  own or together. Blank values are missing values (`Next`). Every other option given with scripts is still
  refused by name, and a query command given `--connection`/`--database` refuses them by name (its connection
  is its first argument) (§1.11e).
- **Status, per file**: the existing hint stays, and with options it names what was set — "… it runs against
  'p' on prod › analytics." — or, after the project, why not ("…, but its connection was not set: …"). A
  file that could not be opened stays named on the last line rather than being overwritten by a later one.
- **`--database` with no connection to apply to** (no `--connection`, no project default): the script opens,
  and its status line says the database had no connection to apply to.
- **Nothing connects.** The tab is assigned through `ConnectionsViewModel.SetTabConnection` /
  `SetTabDatabase` — the picker's own path, which only warms a pool for a server that is *already linked*
  (§9.4). An unlinked server is not reached.
- **Name matching** is the CLI's rule (`BearingHost.ResolveAsync`): case-insensitive, and two matches are an
  error naming the ambiguity — never pick one.
- **Unknown / ambiguous name, or no project**: the scripts open anyway on whatever a new tab gets (the
  project's default connection) and the status line says what was asked for and why it was not set. A
  `--database` given with that name is not applied to the default instead: it was asked for on the named one.
- **Which project**: each tab is set as it opens, in the project on screen at that moment — the one it opened
  in — so a later file already open elsewhere (which brings that project forward) cannot lend its connection.
- **Database**: cannot be validated without connecting — there is no cached database list (the picker's
  list is read from a linked server, `RefreshTabDatabasesAsync`). It is set as given; when it differs from
  the connection's own database the status line says it is checked when the tab first runs, and that run
  reports a wrong name.
- **A file that is already open** keeps its tab and its connection (it may hold a transaction or edits;
  switching under it is the picker's job, with its guards). The status line says it was left as it was.

### Why any connection may be named, not only exposed ones (§1.11)

`ExternalAccess` gates what *another program* may read through `bearing query`. This feature reads nothing:
it hands a file path and a name to the user's own window, which assigns a tab exactly as a click on the
picker would. No row, schema or credential crosses back to the caller — the command's only output is
"handed over" or a usage error — so naming an unexposed connection discloses nothing the caller could not
already read from `project.json`. The query commands' rule is untouched: `ExternalAccessPolicy` is not
called and not changed here.

## Carrying it

### Running window — `ScriptOpenChannel` (Bearing.Persistence, reachable from Cli, Desktop and App)

Today the listener compares the first line with `bearing-open 1` and, on a mismatch, closes without
answering; the sender reads no `ok` and reports "not taken".

- A request naming **neither** is still sent as version 1, byte for byte — an older window keeps working for
  plain `bearing a.sql`.
- A request naming a connection **or a database** is version 2: `bearing-open 2`, the connection line, the
  database line (each empty = none), the paths, a blank line. A database alone is v2 with an empty connection
  line. An older window refuses the hello and opens **nothing** — no half-open.
- `SendAsync` now tells the three outcomes apart (`Accepted`, `NoWindow`, `NotAccepted`, `Unsendable`).
  `NotAccepted` for a v2 request makes the command fail with a sentence ("a Bearing window is open but did
  not take them — it may be older than this command; restart it…") instead of starting a second window that
  would race the first one's `session.json`.
- The listener accepts both versions; its callback receives a `ScriptOpenRequest`.

### Fresh launch — `bearing-app <paths> [--connection <name>] [--database <db>]`

- `ScriptOpenRequest.ToArguments` / `FromArguments` (Persistence) are the one encoding, used by the command
  (`AppLauncher`) and read by the app (`StartupScripts`, `Bearing.Desktop/Program.cs`). The option values are
  never mistaken for scripts (a connection called `x.sql`).
- Malformed launch arguments (a blank or missing value) open the scripts with no connection or database set
  and say why in the status line; the command never produces them.
- AppImage: `AppImageCommand.ShouldForward` treats `--connection <v>` / `--database <v>` beside script paths
  as the app's own arguments, as it does `--demo` — forwarding to the command would start the window from
  inside a mount that is about to go. `AbsoluteScripts` keeps option values verbatim.

## Change manifest

| File | Change |
|---|---|
| `src/Bearing.Persistence/ScriptOpenRequest.cs` | new — request record, launch-argument encoding |
| `src/Bearing.Persistence/ScriptOpenChannel.cs` | v2 message, `SendAsync` outcome, listener takes requests |
| `src/Bearing.Cli/CliParser.cs` | `--connection` / `--database` |
| `src/Bearing.Cli/AppLauncher.cs` | `OpenAsync(ScriptOpenRequest)`, NotAccepted handling |
| `src/Bearing.Cli/CliRunner.cs` | pass the request |
| `src/Bearing.Cli/Commands.cs` | help |
| `src/Bearing.Desktop/Program.cs` | send/parse the request |
| `src/Bearing.Updates/AppImageCommand.cs` | don't forward the open shape with options |
| `src/Bearing.App/Workspace/StartupScripts.cs` | parse to a request |
| `src/Bearing.App/Workspace/ExternalScripts.cs` | assign connection/database, status |
| `src/Bearing.App/Connections/ConnectionNames.cs` | add pure `Resolve` (name → connection) |
| `src/Bearing.App/ViewModels/ShellViewModel.Projects.cs` | one delegating overload |
| `src/Bearing.App/App.axaml.cs` | listener/startup take the request |
| `docs/CLI.md` | document opening scripts |
| tests: `CliTests`, `Fakes` (Cli), `ScriptOpenChannelTests`, `ScriptOpenRequestTests`, `ExternalScriptTests`, `AppImageCommandTests` | |

security_impact: low — a new message shape on a current-user-only pipe; no exposure rule changes.

## Out of scope

Reassigning already-open tabs; validating the database by connecting; a `--project` for opening scripts.
