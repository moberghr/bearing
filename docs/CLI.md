# `bearing` — querying Bearing's connections from outside

`bearing` is one command for both halves of Bearing. On its own it opens the window:

```console
$ bearing          # opens the Bearing app
```

Given a command, it runs read-only queries against the connections the user has **exposed**. That half is
meant for AI agents and scripts: an agent can explore and query a database without ever being told the host,
the user, the database name or the password, and without being able to write.

It does not talk to a running Bearing and does not need one. It reads the same `project.json` and the same OS
keychain the app does, and runs statements through the same code the editor runs them through.

## The two gates

Nothing is reachable unless **both** are true:

1. The connection's owner ticked **"Let the `bearing` command query this connection, read-only"** in the
   connection dialog's Safety group. The default is off, for every connection that exists and every one
   that ever existed.
2. The credential can be obtained without a window — a password in the OS keychain, an OS identity, or an
   `az` session. A connection that asks for its password each session can only be opened in Bearing itself,
   and is listed as unavailable with that reason.

**The boundary is "anything running as you."** `bearing` runs as the user and can read the same keychain
the app reads; what stops it querying a server is that nobody marked the connection. That is a real gate, and
it is the only one. It is not a sandbox, and nothing here should be described as one.

**And it gates discovery, not access.** The mark lives in `project.json` and the keychain is keyed by the
connection's id, so anything running as you can copy that file, set the mark on connections you never
exposed, and point `--project` at the copy. Read-only is still forced — the settings are applied when the
connection is opened, not read from the file — so what this widens is *which servers* a caller can read, not
what it can do to them. The mark is the right place for the decision and it is worth making; it is not a
thing that holds against the account it runs under. The control that holds is the database role.

## Commands

```
bearing                                Open the Bearing window.
bearing <file.sql> [...] [--connection <name>] [--database <db>]
                                       Open scripts in the window (see below).
bearing [--project <dir>] [--table | --tsv] <command> [arguments]

  connections                        The exposed connections: name, engine, environment. Also
                                     the project it read, and the names of the connections in
                                     it that are not exposed.
  tables <connection>                Tables and views. --schema <name> narrows it.
  describe <connection> <table>      Columns, types, nullability, primary key, foreign keys.
  query <connection> [sql]           Run a read-only query. --file <path> to read it from a file
                                     (- for stdin), --out <path> to write .csv or .xlsx.
  explain <connection> [sql]         Its query plan, as a tree. --analyze to measure it.
                                     PostgreSQL only; other engines report plans in a form this
                                     cannot read, and say so rather than sending the statement.
```

Elasticsearch and OpenSearch are queried in their own languages rather than in SQL alone; see
[Elasticsearch and OpenSearch connections](#elasticsearch-and-opensearch-connections).

```console
$ bearing query reporting --file monthly.sql --out report.xlsx
Wrote 12,480 rows in 3 result sets to /home/k/report.xlsx (xlsx).

$ echo "select count(*) from film" | bearing query reporting --file -
```

An xlsx takes **one sheet per result set**; a CSV holds one table and refuses a batch that returned more,
because the caller named a path and a script that finds no file at it is broken in a way an error is not.
With `--out` the row count is unlimited unless you pass `--max-rows`, since a capped export is a silently
truncated file. Everywhere else the default is 200 rows — and an explicit `--max-rows` is honoured at any
size rather than clamped. If a cap did stop the read, the response says so (`"truncated": true`) — the file
itself cannot.

**One statement written to a CSV streams**: rows reach the file a batch at a time and the whole result is
never in memory, so `--out report.csv` can be pointed at a table larger than this process. It is written to
a temp file and moved into place at the end, so a read that fails part-way — a timeout, a dropped
connection, a server error at row 900,000 — leaves no file rather than a convincing fraction of one.

**An xlsx cannot stream.** A workbook has to be built from every row, so an `.xlsx` export is bounded by
memory however it was asked for. So is a CSV of a multi-statement batch, which would not be one table
anyway. For a very large result, ask for one statement and a `.csv`.

`--timeout <secs>` can only **lower** what the connection already allows. Raising it would let a caller
lift a limit its owner set, which is the inversion §1.9 exists to prevent.

Output is JSON by default — that is what a script should parse, and it is stable. `--table` is for a person
reading a terminal and is explicitly *not* stable; it also renders a null and an empty string identically.
`--tsv` is the same layout tab-separated, for an agent reading the output rather than parsing it: JSON
repeats every key on every row, and a padded grid spends its width on spaces. Every cell is escaped
(`\t`, `\n`, `\r`, `\\`) and a null is `\N` — Postgres' COPY text conventions — so unlike `--table` it
is unambiguous. Its shape is no more promised than `--table`'s; only the escaping is.

**Several statements in one `query`** run in order, and each is its own result set: one entry in the JSON
`results` array, or one grid after another (a blank line between) under `--table` / `--tsv`. If any of them
fails, the command fails and prints nothing but the error — there are no partial results.

Exit codes: `0` fine, `1` the command could not be completed (the reason is on stderr), `2` the arguments
were wrong. A refusal never writes to stdout, so a caller reading stdout gets data or nothing.

```console
$ bearing connections --table
name         engine      access     available
-----------  ----------  ---------  ---------
agent-reads  PostgreSQL  read-only  true

$ bearing query agent-reads "select title, rental_rate from film order by title limit 3" --table
title             rental_rate
----------------  -----------
ACADEMY DINOSAUR  0.99
ACE GOLDFINGER    4.99
ADAPTATION HOLES  2.99
(3 rows in 758 ms)

$ bearing query agent-reads "update film set title = 'x'"
'agent-reads' is exposed to external tools for reads only, so UPDATE will not run. Its owner can widen
that in Bearing, or run the statement there themselves.
$ echo $?
1
```

## What stops a query doing damage

Three things, in the order they apply. The first is the one that actually holds.

**1. Only reads are sent at all.** An exposed connection accepts a statement only if its leading keyword is
one this engine calls a read — on PostgreSQL `SELECT`, `WITH`, `EXPLAIN`, `SHOW`, `TABLE`, `VALUES`.
Everything else is refused before it reaches the server, including `SET`, `BEGIN`, `COMMIT` and any shape
nobody listed. That last part is the point: a new SQL construct defaults to refused.

```console
$ bearing query agent-reads "begin read write; select nextval('film_film_id_seq')"
agent-reads: 'BEGIN' is not allowed on a connection exposed to external tools — it is what would let a
read-only session become writable. Send one read.
```

That example is not hypothetical. Before the allow-list existed, `begin read write; select nextval(…)` and
`set transaction read write; select nextval(…)` both **ran**, on a connection exposed read-only — because
neither `BEGIN` nor `SET` is a write, and the read-only session setting governs the *next* transaction
rather than the one already in progress.

**2. The session is opened read-only anyway.** On PostgreSQL that rides the startup packet, so the server
refuses writes the client could not see — a volatile function, dynamic SQL:

```console
$ bearing query agent-reads "select nextval('film_film_id_seq')"
agent-reads: cannot execute nextval() in a read-only transaction
```

That message is Postgres', not Bearing's. On **SQL Server** there is no session read-only to ask for, so
layer 1 is the whole of it there.

**2b. Three catalogs are not readable**, because of what they hold rather than what they are:
`pg_authid` and `pg_shadow` (password hashes), `pg_subscription` (a publisher's connection string) and
`pg_user_mappings` (a foreign server's password, shown in full to the mapping's owner — so this one does not
even need a privileged connection). Bearing's own catalog reads have never selected these columns; an
exposed connection could, until it couldn't.

**3. A handful of functions are refused inside otherwise-ordinary reads** — `pg_terminate_backend`,
`pg_cancel_backend`, `pg_read_file`, `pg_ls_dir`, `set_config`, `lo_import`/`lo_export`. These are reads, or
signals, so read-only never bounded them; measured on a superuser connection with read-only fully in force,
`select pg_read_file('/etc/passwd')` returned the file.

**Layers 2b and 3 stop accidents, not a determined caller**, and it would be dishonest to present them
otherwise: a name can be reached through a wrapper function, a `search_path` that resolves elsewhere, or SQL
built at runtime. They are read off the statement's *tokens*, so a comment between the name and its
parenthesis no longer hides a call — that one was a text match and four characters defeated it.

### The boundary is the database role

Layers 1–3 are a very good fence. The thing that is a *wall* is the role the connection authenticates as.
If you expose a connection, point it at a role that cannot do the damage in the first place:

```sql
create role agent_ro nosuperuser nologin;
grant connect on database app to agent_ro;
grant usage on schema public to agent_ro;
grant select on all tables in schema public to agent_ro;
alter role agent_ro connection limit 5;
```

That last line matters for a different reason: one `bearing` invocation opens exactly one connection
(measured), but nothing bounds how many invocations run at once, and no client-side setting can. A
`CONNECTION LIMIT` can.

If the connection is a **superuser**, none of layers 1–3 is worth much on its own — a superuser `SELECT`
reads the server's filesystem and `pg_authid`. That is not a reason to refuse superuser connections; it is
the reason the role is the control that matters.

### Two more limits on every exposed session

A statement timeout is filled in (30 s) when the connection has none, so a runaway query cannot outlive the
caller — it is per statement, so a long script can still take a long time. And the connection's
manual-commit setting is cleared, because nothing here can press Commit.

The session time zone is **not** changed: it is the connection's own setting, which by default is the zone of
the machine running `bearing` — the same zone the app on that machine computes in, so `::date` and
`timestamptz::timestamp` answer the same from both. A script that must not depend on where it runs wants the
connection pinned to a zone (Session time zone ▸ A specific zone, e.g. `UTC`).

## Amazon DynamoDB connections

A DynamoDB connection can be exposed like any other, and the command reads it with two further limits. The
first applies to every exposed DynamoDB connection; the second is the one that decides whether a `SELECT` runs.

**`SELECT` only.** PartiQL's only read is `SELECT`, so it is the only statement an exposed DynamoDB connection
accepts; `INSERT`, `UPDATE`, `DELETE` and every other leading keyword are refused before anything is sent. The
connection is read-only on the client alone — DynamoDB has no read-only session for Bearing to ask for — so, as on
SQL Server, layer 1 above is the whole of it. What stops a write at the server is an IAM policy that grants none,
and that role is the boundary here as everywhere else on this page.

**Keyed reads only.** Whatever the connection's *Confirm full table scans* setting says, every `SELECT` in a
batch is classified first, and one runs only if its `WHERE` pins the partition key of what it reads (the table, or
the named index) with `=` or `IN`. That setting is a question for the person at the keyboard, and nobody is at
this one to answer it. A scan is refused, saying what it would read:

```console
$ bearing query orders-db "select * from \"Orders\""
'orders-db': this SELECT would read the whole of "Orders" — the WHERE has no = or IN on its partition key
"CustomerId". The bearing command runs keyed reads only; add a partition-key condition, or run it in Bearing.
```

When Bearing cannot tell — the statement could not be followed, or the table list or its keys did not load
within 4 seconds — it says that instead, and never claims the statement scans:

```console
$ bearing query orders-db "select * from \"Ordres\" where CustomerId = 'c1'"
'orders-db': Bearing could not check whether this SELECT on "Ordres" is keyed: the table list Bearing loaded has
no table named "Ordres". The bearing command runs keyed reads only, so it was not run; run it in Bearing.
```

Both refusals are logged like any other (`Success = false`, the SQL verbatim), and neither reaches the server.
Keyed is not the same as small, and this check is accident prevention: it is not cost control and not a
guarantee. The boundary is an IAM policy.

**`query` returns the first page.** A DynamoDB result is read a page at a time and has no `LIMIT`/`OFFSET`, so a
`query` without `--out` answers with the first page (at most `--max-rows`, default 200) and says
`"truncated": true` when DynamoDB still has more. DynamoDB also ends a page after 10 requests however few rows
it found; such a page says `"stopped_by": "request_budget"` beside `"truncated": true` (in `--table`: "stopped by
the engine's request budget"), because no row limit was reached and raising `--max-rows` would not help.
**`--out` follows the continuation:** it keeps reading until
the result is exhausted — or until `--max-rows` rows, when you pass one — before the file is complete, and a
read that fails part-way leaves no file. A CSV of one statement streams a page at a time, like any other engine;
an xlsx is built from every row.

**`explain` is refused** — DynamoDB reports no plan this command can read, and it says so rather than sending the
statement.

DynamoDB connections sign in with an AWS profile (or the SDK's default credential chain), which the command
resolves exactly as the app does: the AWS SDK reads the profile in-process, and the command asks for no AWS secret
and the keychain holds none. A profile that needs
signing in again fails with the profile's name and the `aws sso login --profile <name>` to run. And `tables` and
`describe` list the region's tables and their declared key attributes, as they list tables elsewhere.

## Elasticsearch and OpenSearch connections

An Elasticsearch or OpenSearch connection can be exposed like any other, under the same forced settings:
read-only on, manual commit off, and the 30 s timeout when the connection has none. Read-only is on the client
alone — neither engine has a read-only session for Bearing to ask for — so, as on SQL Server, layer 1 above is
the whole of it.

**The language is read from each statement's first word.** Elasticsearch takes Elasticsearch SQL and ES|QL,
OpenSearch takes OpenSearch SQL and PPL, and one `query` can mix them: each statement is judged on its own and
comes back as its own result set. These are the reads an exposed connection runs:

| Engine | SQL | Piped language |
|---|---|---|
| Elasticsearch | `SELECT`, `SHOW`, `DESCRIBE`, `DESC` | ES\|QL `FROM`, `ROW`, `TS` |
| OpenSearch | `SELECT`, `SHOW`, `DESCRIBE` | PPL `SEARCH`, `SOURCE` (`source=logs`), `INDEX` |

Any other first word is refused as "not a read", as on every engine — including OpenSearch's `DELETE`, which is
refused as a write, and PPL's `rest`, refused before anything is sent:

```console
$ bearing query logs "rest get /_cluster/settings"
logs: 'REST' is not a read. A connection exposed to external tools runs only DESCRIBE, INDEX, SEARCH, SELECT,
SHOW, SOURCE — anything else is refused, including statements that would change how this session behaves.
```

**Some reads are refused by name**, on top of the allow-list:

- an ES|QL statement using `COMPLETION` or `RERANK` (they call an inference endpoint, outside the data) or `INTO`
  (it writes to an index);
- a PPL statement using `ml`, `kmeans` or `ad` (they run a machine-learning job on the cluster) or `rest` (it
  reads the cluster's management endpoints);
- any statement naming an index that begins with `.` — `select * from ".security"`, `from .kibana | limit 1`,
  `source=.opendistro_security` — which by convention is a hidden or system index. A dot inside a field path
  (`select a.b from logs`) or a string (`where name = '.x'`) is not an index name, and runs.

```console
$ bearing query logs "from logs | completion prompt"
logs: 'COMPLETION' is not available through an exposed connection: it sends rows to an inference endpoint,
outside the data. This stops accidents and is not a boundary — a role without the privilege is.
```

These refusals are logged like any other and none reaches the server. **They stop accidents, not a determined
caller.** The boundary is what the connection signs in as: a role or API key without the privilege on
Elasticsearch, a role or an IAM policy without it on OpenSearch.

**`query` returns the first page of a SQL result.** Elasticsearch SQL and OpenSearch SQL page with a cursor: a
`query` without `--out` answers with the first page (at most `--max-rows`, default 200) and says
`"truncated": true` when the server has more. **`--out` follows the cursor** to the end — or to `--max-rows`
rows, when you pass one — before the file is complete, as for DynamoDB. OpenSearch pages only a plain `SELECT`;
any other shape comes back whole, capped by the cluster's `plugins.query.size_limit`.

**A cursor the command will not read on is closed before it exits.** That is the one a `query` leaves behind on a
result with more rows, and the one an export holds when it stops at `--max-rows`. The close is best-effort and
silent: if it fails, nothing is reported and the cursor expires on the server, as it did before. A command you
cancel (Ctrl+C) closes nothing. When the server does not answer the close, it can add up to a few seconds to a
`query` whose result has more rows. The close is not a statement, so it is not in the query log.

**ES|QL and PPL answers come back whole.** The server has no paging for them, so a `query` gets every row the
server returned — capped by the server (ES|QL adds `LIMIT 1000` when the statement has none). `--max-rows` still
holds: a larger answer is trimmed to it and says `"truncated": true`, with or without `--out`.

**A warning the server attaches to an answer is carried as `notice`** ("No limit defined, adding default limit
of [1000]"), the server's text as Bearing received it. In the JSON it is a string field of that result set,
after the others, and absent when the server said nothing — every other engine's results never have it. In a
script with several statements each result carries its own. Under `--table` and `--tsv` it is one line,
`notice: …`, between the rows and the `(N rows in … ms)` line (`--tsv` escapes it like a cell, so it stays one
line; the data rows are unchanged). An `--out` export's response lists the distinct notices of every page it
wrote, in result order and continuation pages included, as `notices` (one `notice: …` line each after "Wrote …"
under `--table`); the file itself carries only the rows.

**A partial ES|QL answer says so there.** When Elasticsearch could not read a shard it still answers, marked
`is_partial`, and rows may be missing. That answer is not `"truncated"` — no cap cut it and there is nothing more
to read — so `notice` is what marks it:

```json
{
  "results": [
    {
      "columns": [ { "name": "id", "type": "long" } ],
      "rows": [ [ 1 ], [ 2 ], [ 3 ] ],
      "row_count": 3,
      "truncated": false,
      "duration_ms": 41,
      "notice": "Elasticsearch marked this answer as partial (is_partial), so rows may be missing."
    }
  ]
}
```

An OpenSearch answer cut by the cluster's `plugins.query.size_limit` carries no mark, in Bearing or through the
command: OpenSearch sends none (measured on 3.10).

**`explain` is refused** on both engines — neither reports a plan this command can read.

`tables` lists indices, data streams (as tables) and aliases (as views); `describe` lists an index's mapped fields
with dotted names (`customer.name`). An index name with dashes or dots (`logs-2026.11.21`) is described by its
whole name.

## Connections through AWS Session Manager

A connection whose Tunnel tab names an AWS bastion is reached the same way from the command as from the app:
`bearing` looks the bastion up, has your `aws` CLI open a Session Manager port-forwarding session, runs the
statement through it and ends the session before it exits. It needs AWS CLI v2 and the Session Manager plugin
on the machine, and every invocation pays for a lookup and a session start — a few seconds. Where the Tunnel
tab says Host is an EC2 Name tag, each invocation also looks up the one running instance carrying that tag and
forwards to its private address; no instance, or more than one, fails the command with a sentence that says which.

**The command may open your browser.** When AWS refuses the profile's login and the profile has SSO settings,
`bearing` runs `aws sso login --profile <name>` and tries once more. It says so first — the notice, and
whatever `aws sso login` prints (the address and code to use where no browser can open), go to **stderr**;
stdout stays the answer. A login that fails is remembered for five minutes, per profile, in a file the app
and the command share, so a script calling `bearing` in a loop gets one browser tab and then an error naming
`aws sso login --profile <name>`, not a tab per run. Runs started at the same moment can still each open one.
A profile with stored keys is never sent to a login: a refusal is reported as one.

## Which project

`--project <dir>`, or the most recently opened project when it is omitted. Put the explicit form in anything
you save: the fallback follows whoever last opened a project in Bearing. `connections` names the project it
read (`project` in the JSON) — an agent cannot see which one "most recent" is, so it is told.

It also lists, by name only, the project's connections that are **not** exposed (`not_exposed`). Without it
an agent shown only `prod` cannot tell "there is no staging" from "staging exists and nobody exposed it",
and only the second is something it can ask the owner about. That is not a widening of the gate: naming
the connection on a direct hit already answered it ("'stage' is not exposed…"), and anything that can run
this command can read the same `project.json`. Engine, environment and address stay with the exposed ones.

The project file is re-read on every invocation, so revoking a connection's exposure takes effect on the next
command — there is no cached grant to wait out.

## What it records

Every `query` writes a row to the same SQLite query log the app keeps, marked with its origin — so
`bearing`'s statements sit in your history beside your own and are told apart at a glance:

```
12:04  [cli] select count(*) from payment      88 ms
12:04        select * from film limit 100      12 ms
```

**A refused statement is recorded too**, with the refusal as its error. Strictly nothing ran, and §1.3 calls
the log the record of SQL the user ran — but the reason this path exists is that the caller is not the
person at the keyboard, and "an agent tried to lift read-only and was stopped" is the most useful line the
log can hold.

The log is the user's own settings: retention and literal redaction are honoured exactly as the app applies
them, because §1.3 makes redaction a property of *when a row was written*. The audit export (#113) carries
the origin, so "what ran against production last week" includes what an agent ran and says so.

`tables` and `describe` are not logged — they read the catalog, and §9.13's precedent is that a panel's own
reads are not the record of what someone ran.

## A cost worth knowing

Every invocation is a fresh process and therefore a fresh connection: there is no pool to reuse, and `tables`
and `describe` re-read the catalog each time. That is the right trade for a command called a few times a
minute and the wrong one inside a loop — prefer one well-aimed `query` with an aggregate over many small ones.

## Installing it

`bearing` ships inside Bearing's own package, so it installs, updates and uninstalls with the app and can
never drift from the project format it reads.

- **macOS** — the Homebrew cask puts it on `PATH`; `brew install --cask moberghr/bearing/bearing`, then
  `xattr -dr com.apple.quarantine /Applications/Bearing.app` (the app is unsigned).
- **Windows** — the installer puts the install directory on your user `PATH`, and takes it off again when
  you uninstall. Every update re-asserts the entry and adding is idempotent, so a reinstall does not leave
  two. It is read and written unexpanded, so a `%SystemRoot%` already in your `PATH` stays a variable
  rather than being frozen to today's value.
- **Linux** — the AppImage is the command: started with arguments it runs `bearing`, started with none
  (or only `--demo`) it opens the window. So `ln -s ~/Applications/BearingSql.AppImage ~/.local/bin/bearing`
  is the whole install. (The image has a single entry point, the window's, which hands the arguments on.)

Inside the install directory there are two executables: `bearing` (this command) and `bearing-app` (the
window). It is round that way because a command has to be a console program — a Windows GUI executable
cannot write to a pipe or return a useful exit code — and the name people already know should be the one
they can type. The Start Menu entry and the macOS bundle point at `bearing-app`, and `bearing` with no
arguments starts exactly that, so nothing about opening Bearing changes.

## Opening scripts

```console
$ bearing report.sql
$ bearing report.sql checks.sql --connection reporting --database analytics
$ bearing report.sql --database staging
```

A `.sql` argument is a script to open, not a command (`./query.sql` opens a file called that). The scripts
open in the Bearing window that is already open — in its current project — or, when none is, in a new
window on the last project used. The file stays where it is on disk; its tab's menu copies it into the
project or moves it to another one. Without options a new tab gets the project's default connection, as it
always has.

`--connection <name>` puts each newly opened tab on the connection of that name in the project the scripts
open in. `--database <db>` sets the tab's database — on the named connection, or, without `--connection`, on
the connection the tab gets anyway (the project's default). Either works alone. They are the only options
opening scripts takes; anything else is refused by name, and a blank value is a missing one. The status line
for each script names the connection and database it was set to.

- **Nothing connects.** The tab is assigned exactly as the connection picker would assign it; the server is
  reached when you run, as always.
- **Any connection in the project can be named, exposed or not.** This only sets a tab in your own window
  and reads nothing back — the command prints nothing but a usage error — so it is not the exposure rule the
  query commands follow, and it does not widen it.
- **The name is matched as the query commands match it**, ignoring case. A name that matches nothing, or
  more than one connection, still opens the scripts; the window's status line says why the tab was not set
  (and the database is not set either — it was asked for on that connection).
- **The database is not checked when the tab is set** — Bearing would have to connect to list them. The
  status line says so, and the first run reports a database that does not exist. A `--database` with no
  connection to apply to (no `--connection`, and the project has no default) still opens the script and says so.
- A script that is already open keeps its tab and its connection.
- A window older than the command does not understand a request that names a connection or a database. It
  opens nothing, and the command says so rather than starting a second window on the same project; restart
  Bearing.

## Registering it with an agent

Claude Code needs no configuration — it has a shell. Allowing it without a prompt each time is one permission
rule:

```
Bash(bearing query:*)
Bash(bearing connections:*)
Bash(bearing tables:*)
Bash(bearing describe:*)
```

Telling the agent what it has is worth a line in `CLAUDE.md`:

> Databases are reachable read-only through `bearing`. Run `bearing connections` to see which, then
> `bearing tables <name>` and `bearing query <name> "<sql>"`. Writes are refused.

An MCP server was built for this and dropped in favour of the CLI: it reached clients with no shell, but cost
tool definitions in every session's context and could not be scripted. If it is wanted again it is another
front end over the same internals, not a second implementation.
