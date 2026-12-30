---
paths:
  - "src/Bearing.Updates/**"
  - "src/Bearing.Desktop/**"
  - "build/{release,velopack}.sh"
  - "packaging/**"
  - "Directory.Build.props"
  - ".github/workflows/release.yml"
  - "docs/RELEASING.md"
  - "docs/release-notes/**"
  - "src/Bearing.App/Services/{ReleaseNotesCoordinator,UpdateCoordinator}.cs"
  - "tests/Bearing.Updates.Tests/**"
---

# Packaging, Updates and Releases (§9.6, §1.11f)

## §9.6 — Velopack
- Pack id is `BearingSql`, **not** `bearing` (installer deletes `%LocalAppData%\<packId>` on uninstall,
  where user data lives). It's also the permanent update identity — never rename.
- `VelopackApp.Build().Run()` stays first in `Bearing.Desktop/Program.cs`. Updating lives behind
  `IUpdateService` in `Bearing.Updates`.
- macOS: arm64-only (one package per channel; Intel needs a second channel), ad-hoc signed; Developer ID
  signing via `SIGN_APP_IDENTITY` / `SIGN_INSTALL_IDENTITY` / `NOTARY_PROFILE`, passed only when set.
  Homebrew cask `packaging/homebrew/bearing.rb`.
- `build/velopack.sh` must run on **bash 3.2**: expand arrays as `${ARR[@]+"${ARR[@]}"}`.
- Workflow jobs calling `gh` need `GH_REPO`. `.nupkg` names carry the channel except on `win`
  (`$PKG_CHANNEL_TAG`).
- No `PublishSingleFile` for Velopack builds. Apply updates through the normal window close
  (`UpdateCoordinator.RestartToApply`).

## §9.6a — Version = git tag; releases publish themselves
- Publishing a GitHub Release triggers `.github/workflows/release.yml`. See `docs/RELEASING.md`.
- MinVer derives the version. DO NOT add `<Version>` or "bump the version". Dev builds are
  `x.y.z-alpha.0.N`; `ALLOW_UNTAGGED=1` packs `<tag>-local.<sha>`.
- Keep the post-upload asset verification and the failed-job return-to-draft.
- Pre-releases must reach `vpk upload --pre` (re-asserted after).
- Notes: `docs/release-notes/<version>.md` wins; otherwise leave a web-typed description alone.

## §1.11f — Windows installer PATH / shortcut
Velopack hooks add/remove the install dir in the per-user PATH (`WindowsPath` / `WindowsPathEntry`).
- Read with `DoNotExpandEnvironmentNames`, write back the existing `RegistryValueKind`; read the value
  before `GetValueKind` (it throws on missing); create missing as `ExpandString`. Append, don't prepend.
- `WindowsShortcut` repairs 1.0.x shortcuts that point at the renamed exe — only when the target is in the
  install dir, has the stale name, and the fix differs.
- WHEN a release renames anything the installer wrote, decide what happens to existing copies. Best-effort
  (§5.2).
