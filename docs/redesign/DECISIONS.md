# Redesign: decisions on top of SPEC.md

SPEC.md was written against the UI, not the code. Where the two met, the owner decided (2026-11-20):

| # | Spec says | Decision |
|---|---|---|
| 1 | Schema diagram button has no home | **Not applicable.** Bearing has no schema diagram; the tree icon in `00-current.png` is the **Explain** button (`Icon.Explain`), which the spec already moves into the Run menu. Explain-and-analyse stays in the Query menu. |
| 2 | Commit mode is per tab | **Stays per connection** (§1.10). The bar's dropdown sets the session override (`CommitModes`) for the active tab's connection. |
| 3 | Manual commit is the prod default | **Added to the production preset.** Existing connections are not changed. |
| 4 | Prod accepts writes behind a confirmation | Production preset **keeps read-only** as its default. Existing connections are not changed. The §3.9 dialog appears wherever `RequireWriteConfirmation` asks (the trigger is the setting, not the environment name). |
| 5 | Tabs show a status icon "only when something is wrong" | **Revised 2026-11-22:** a new `ConnectionState.Failed` (latest attempt failed, or a tunnel dropped — `IConnectionSessionManager.LastConnectFailed`). Only Failed is red and only Failed shows on a tab; a never-opened connection is a neutral grey ring. A dismissed password prompt or a cancel is not a failure. |
| 6 | Grey "connected" dot in the connection picker | Use the existing `ConnectionBeacon` (§9.3a: one state mark). |
| 7 | Prod red is `#E5534B` | Keep the app's preset colour (`#E5484D`). |
| 8 | §3.6: no action rail beside the editor | **Built** (owner, 2026-11-20): #130's rail — Run (Stop while running; right-click: Run all), Explain (right-click: Explain and analyse), Format — left of the line numbers. **Run lives only in the rail** (owner, 2026-11-22): the connection bar's Run split button was removed. |
| 9 | §4 tints: tab / connection bar 6%, sidebar row 8% | **Raised to 18% / 22%** (owner, 2026-11-25): at the spec values the wash was barely visible. Text colours (bright / muted / label) unchanged. `EnvironmentPalette.SurfaceTint` / `RowTint`. |
| 10 | §3.6: action rail on the editor background | **Washed** with the active tab's environment at the surface tint (owner, 2026-11-26). |
| 11 | §3.5: connection bar = `#1A2027` + colour @ 6% | **No wash** (owner, 2026-11-26): plain editor background. The active tab's tint therefore no longer continues into the bar below it. |
| 12 | §3.5/§3.6: connection bar spans the workspace above the editor and rail | **Rail runs up to the tab strip** beside the bar, and a 2px line in the environment colour tops bar and rail (`EditorPaneEdge`), linking the tinted tab to the tinted rail (owner, 2026-11-26). |
| 13 | §3.4: active tab = hairline `#2A323C` top/left/right, every tab tinted 6%, muted titles | **Active tab filled in the environment colour** (owner, 2026-11-27, "solid label tab", replacing the 30% tint + outline of 2026-11-26), fading from 22% toward white at the top to the colour at its foot (`ActiveFadeLift`; flat read as blocky): 2px outline in the same colour over its hairlines, title white or near-black by WCAG contrast (`EnvironmentPalette.OnFill`, `Bright` removed). It stands on the editor pane's line, now unbroken (`FrameEdge` no longer tracks the strip). Inactive tabs an 18% wash (`InactiveTabTint`, 12% read too muted), grey titles. Untagged active tab: the same fade in the neutral grey, title by contrast, a neutral 2px outline (`Text.Faint`, `PART_Outline`) standing on the pane's line, also `Text.Faint` (converter `frame`). |

## Already true in the code (spec §6 step 1)

- Connection and database are already per tab (`EditorTabViewModel.ConnectionId` / `DatabaseName`); the old
  toolbar only showed and edited the selected tab's values.
- Open transactions are per tab (`TabTransactions`).
- Write confirmation exists (`ConfirmWriteDialog`, `WriteGuard`); §3.9 restyles it.

## Colour

All environment colour maths lives in one helper (`Theming/EnvironmentPalette`), using the spec §4 formulas.

## Calls made during implementation (2026-11-20) — review these

| Spec says | What was built | Why |
|---|---|---|
| §3.3 typing in the tree starts filtering | **Not built.** Typing in the tree still drives the existing type-ahead jump (matches inside expanded nodes). The filter box opens from 🔍; Esc closes and clears it. | The two would fight over the same keys, and the type-ahead finds things the filter can't (tables inside a database). |
| §3.3 "…" View options: list/folders, sort | View menu = Simple / Full tree layout + New folder…. No sort. | Bearing has no connection sort; "list/folders" maps to the existing tree-shape setting (§9.14). |
| §3.3 "Workspace" picker | Says **project**. | The app's word everywhere else (menus, dialogs). |
| §3.4 title 14px | **13px kept.** | Wider tabs wrap the strip sooner (#65); drag targets are measured in whole tabs. |
| §3.4 inactive tab | The old 80% opacity is gone. | So titles render the spec's colours. |
| §3.5 grey dot when connected | The existing `ConnectionBeacon` (DECISIONS #6). | §9.3a. |
| §3.5 / §3.8 | The uncommitted-transaction chip moved from the status bar into the connection bar, beside Roll back / Commit; the live run timer moved beside Run. | §1.10 requires the amber idle chip; the timer is the only feedback during a long run. |
| §3.7 one toolbar row | One result: Layout dropdown + ✕ end its meta row. Several results: a slim "N results" row above their own meta rows. | Stacked sets each need their meta row. |
| §3.7 Add/Delete only with a selection | Also shown on an editable result with **no rows**. | Nothing to select there; adding the first row would be keyboard-only. |
| §3.8 no run timings | The status *message* stays (`StatusText`), after the env/connection/note segments. A finished run still reports there, and its total ("Done · 157 ms") is also stamped on the results' meta row (`ResultSetViewModel.RunSummary`), as §3.7 shows. | Refusals and failures are reported through it (§1.x). |
| §3.8 prod note | `Read-only · writes are refused` or `Writes ask before running`, from the connection's **settings**, not its environment name. | §1.1: never assert an arrangement nobody checked. |
| §3.9 overlay over the window | A modal window (520 wide, editor surface), not an in-window overlay. Copy: existing heading/summary kept (tests pin them), plus the commit note; button "Run on production". | The modal already disables the owner; row counts and warnings (§1.5) stay. |
| §3.6 / §2 "Schema diagram" | Explain moved into the Run menu; Explain-and-analyse stays in the Query menu. | See #1 above. |
| §8 title-bar stripe | Nothing removed. | Bearing draws nothing there; the title bar is the OS's. |

### Project rule to amend (not edited here)

`.claude/rules/project-specific.md` §9.3a says the environment palette owns **surfaces only**. Tab titles and the
status bar's environment label are now text in a derived environment colour (`EnvironmentPalette.Label`; the active tab's title is `OnFill`, see #13).
Suggested wording: "Environment palette owns surfaces, plus two derived text uses — tab titles and the status-bar
environment label (EnvironmentPalette). Never raw user hex on text; never on a state mark."
