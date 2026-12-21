# Probe: the server lookup's output (2026-12-21)

Measured before the spec was sealed, with the real `aws` CLI (aws-cli/2.36.37, Windows 11) under the user's
profile. Read-only `describe-instances` calls; instance ids and addresses below are replaced with neutral ones.

Command, as the feature will issue it (each argument separate):

```
aws ec2 describe-instances --filters "Name=tag:Name,Values=<tag>" "Name=instance-state-name,Values=running"
    --query "Reservations[].Instances[].[InstanceId,PrivateIpAddress]" --output text --profile <profile>
```

| Case | stdout | exit |
|---|---|---|
| one running instance has the tag | `i-0aaaaaaaaaaaaaaaa<TAB>10.0.0.5<CR><LF>` | 0 |
| two instances match (asked as `Values=<tag-a>,<tag-b>`) | two such lines, one per instance | 0 |
| no instance has the tag | nothing | 0 |

Also measured:

- A comma in `Values=` separates values: `Values=a,b` matched the instance tagged `a` and the one tagged `b`.
  A tag holding a comma therefore cannot be asked for in this syntax.
- The JSON form of `--filters` (`[{"Name":"tag:Name","Values":["<tag>"]}, …]`) returns the same line. Not used:
  the bastion lookup uses the shorthand form and the two stay alike.

Not measured:

- a running instance without a private IPv4 address (what the second column holds)
- the lookup's failure output (expired login, no permission) — the bastion lookup's shapes are assumed
- `*` / `?` wildcards in the tag value
- anything on macOS or Linux
