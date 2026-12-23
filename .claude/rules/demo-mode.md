---
paths:
  - "src/Bearing.Demo/**"
  - "src/Bearing.App/Demo/**"
  - "src/Bearing.App/App.axaml.cs"
  - "src/Bearing.Desktop/Program.cs"
  - "tests/Bearing.App.Tests/Demo/**"
  - "tests/**/Demo*.cs"
---

# Demo Mode (§9.7)

## §9.7 — Demo mode is a whole session
`--demo` / `BEARING_DEMO`: `DemoProvider` replaces Postgres in the registry for the process.
- Isolation: `App.DemoWorkspace` points every store at one temp dir (deleted on close) with
  `NoSecretStore`. Never touch `BearingPaths.DataDir`/`ConfigDir`, recent projects, the real query log or
  the keychain.
- Demo connection keeps `RequireWriteConfirmation`. Ships in Release. The empty-state button relaunches.
- `DemoWorkspace.DisposeAsync` closes the query log first.
