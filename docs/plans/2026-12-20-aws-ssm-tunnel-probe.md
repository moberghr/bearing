# Step 0 probe results — AWS Session Manager tunnel

Plan: docs/plans/2026-12-20-aws-ssm-tunnel.md (sealed; results are kept here so the seal stays valid).
Measured 2026-12-20 on Windows 11, `aws-cli/2.36.37`, Session Manager plugin `1.2.650.0`, with the user's
profile, bastion and a SQL Server target on port 1433. Account ids, instance ids, addresses and session ids
are left out on purpose.

## What was run

Read-only calls (`sts get-caller-identity`, `ec2 describe-instances`, `ssm describe-sessions`, one
`rds describe-db-instances` and `aws configure get`), and **four** port-forwarding sessions — not the one the
plan names: two to a host the bastion could not resolve (they ended themselves), one to a closed port and the
main one (both ended by killing the process tree). A fifth start named an instance id that does not exist and
never opened a session.

## Matches the spec

| Question | Measured |
|---|---|
| Bastion lookup, match | exit 0, stdout is the instance id and a line break (`\r\n` on Windows) |
| Bastion lookup, wrong tag | exit 0, stdout empty (0 bytes), stderr empty |
| Unknown profile | exit 255, stderr `aws: [ERROR]: The config profile (<name>) could not be found` |
| No region | exit 253, stderr `aws: [ERROR]: An error occurred (NoRegion): You must specify a region. You can also configure your region by running "aws configure".` |
| Region left out (M1) | the profile's own region was used; lookup and session both worked with no `--region` |
| Ready line | stdout `Waiting for connections...`, about 0.7 s after `Starting session with SessionId: …`; 2.4–5.4 s after the process started (machine under load) |
| Listener address | `127.0.0.1:<port>` only, owned by `session-manager-plugin.exe`; no IPv6 listener; a connect to the machine's LAN address on that port was refused |
| Several connections | two TCP connections open at once through one session each got a TDS pre-login answer from the server |
| Process tree | `aws.exe` → `session-manager-plugin.exe` (plus a `conhost.exe`) |
| Tree kill | all three gone, the local port refuses, `aws` exit code 1 |
| `--parameters` as JSON in one argument | accepted (`{"host":[…],"portNumber":[…],"localPortNumber":[…]}`) |
| Instance not reachable by Session Manager | no ready line, exit 254, stderr `aws: [ERROR]: An error occurred (TargetNotConnected) when calling the StartSession operation: <id> is not connected.` |

## Contradicts or is not covered by the spec

1. **A target host the bastion cannot resolve fails after the ready line, with exit code 0 and the cause on
   stdout.** The plugin printed `Port <n> opened …` and `Waiting for connections...`, then 60 ms later
   `SessionId: <id> : lookup <host> on <resolver>:53: no such host` on **stdout**, and the process exited with
   code **0** about 0.2 s after that. The spec assumes a failed start exits non-zero before the ready line with
   the cause as its last stderr line (Behaviour 4c, the failure table's "session exits before ready" row, the
   first `[ASSUMED]` risk). As specified, Bearing would call this session ready, hand the driver a port that
   then refuses, and later report "the AWS session ended" without the cause.
2. **stderr always ends with the plugin's version warning here.** Every session start wrote
   `WARNING: An outdated SessionManagerPlugin version detected. …`, two more lines and a blank line to stderr
   before anything else. "The last stderr line" is therefore a blank line or a documentation URL unless blank
   lines and that warning are skipped; real CLI errors start `aws: [ERROR]:`.
3. **The cause line carries the session id** (`SessionId: <id> : …`), and so do `Starting session with
   SessionId:`, `Port <n> opened for sessionId` and `Connection accepted for session [<id>]`. Any stdout line
   shown to the user needs the id removed first (spec Behaviour 14).
4. **A closed target port is not detected at start.** The session stayed ready; nothing was printed. The
   failure only appears when a connection is made (the driver's error).
5. **Killed sessions stay listed (M6).** After the process tree was killed, `describe-sessions --state Active`
   still listed both killed sessions as `Connected` straight after, 60 s later and about 2.5 minutes later.
   When they leave the list was not measured.
6. **The user's profile is a static-key profile, not SSO** (it has an access key id and none of
   `sso_session`, `sso_start_url`, `role_arn`, `source_profile`, `credential_process`). `aws sso login` cannot
   renew it, so the D3 login path cannot be exercised live with this profile, and for such a profile a refused
   identity would lead to a login attempt that can only fail and a sentence naming a command that does not
   apply (the spec's third `[ASSUMED]` risk says the sentence gives no cause; it does not say the command is
   wrong for the profile).

## Not measured

- A logged-out SSO session (the profile is not SSO; no logout was done).
- The plugin-missing message (`SessionManagerPlugin is not found`) — the plugin is installed.
- How long a killed session stays `Connected` on the service.
- macOS and Linux (process tree shape, the PATH directories).

## Target note

The target name the user gave is an EC2 `Name` tag, not a name the bastion's resolver knows; the main run used
that instance's private DNS name. A connection's Host must be an address or name the bastion can resolve.
