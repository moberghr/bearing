---
paths:
  - "src/Bearing.Data/Postgres/**"
  - "src/Bearing.Core/Data/SessionTimeZonePolicy.cs"
  - "src/Bearing.Results/{CellFormat,DisplayZone,SqlValue}.cs"
  - "src/Bearing.App/Results/{ColumnKinds,ResultEditModel}.cs"
  - "src/Bearing.App/Formatting/DisplayTimeZone.cs"
  - "tests/**/{CellFormat,ColumnKinds,Postgres,SessionTimeZone,TemporalMapping,TimeZoneDisplay}*.cs"
---

# Postgres and Temporal Values (§5.1, §5.5)

## §5.1 — Postgres (`Bearing.Data/Postgres`)
- Npgsql directly, behind `Core` provider interfaces.
- Column origin = table OID + attnum (`TableOID`/`ColumnAttributeNumber`); `BaseTableName` is null.
- Propagate `CancellationToken` through every async DB call.

## §5.5 — Temporal mappings (Npgsql 10, pinned by `TemporalMappingTests`)
| Postgres | .NET |
|---|---|
| `timestamptz` | `DateTime`, `Kind = Utc` |
| `timestamp` | `DateTime`, `Kind = Unspecified` |
| `timetz` | `DateTimeOffset` |
| `date` / `time` / `interval` | `DateOnly` / `TimeOnly` / `TimeSpan` |

- `CellFormat` branches on `Kind`: Utc → `CellFormat.Zone` with offset; Unspecified as-is, no offset (header
  badge `ColumnKinds.IsTimestampWithoutZone`, never in cell text).
- Keep the edit round trip (`TryParseDate`'s `utcColumn`).

## §5.5a — Session time zone rides the startup packet (#163)
- `ConnectionInfo.SessionTimeZone`: null = this machine's zone, `server` = send nothing, else a zone id.
  Legacy bag `Timezone` wins while null; the key is reserved.
- Sent as Npgsql `Timezone` (startup packet, never `SET`). Always IANA (`ZoneFor`, Windows ids mapped with
  the machine's region via `FromWindowsId`); a zone with no IANA name sends nothing.
- Part of `SamePool`/`SameConnection` (resolved zone), not `SameNetwork`. Named in the status tip where
  `IDbProvider.SupportsSessionTimeZone`; hidden on SQL Server.
- `SqlValue.Literal` writes `timestamptz` with `+00:00`. Live tests: pin offsets in timestamp literals.
