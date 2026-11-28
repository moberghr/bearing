# Bearing main window redesign: implementation spec

Target: Bearing desktop app (.NET, Avalonia).
Source: the design board "Bearing – window layout options". The final design is boards I1–I4 (= option H: F + all G simplifications, with the split Run button from H2), plus later review feedback: connection-coloured tab titles and two icon fixes.

All pixel values come from a 1803 × 1080 mockup. Treat them as *intent* (relative sizes, spacing, hierarchy). They are not absolute rules. Reuse the app's existing styles, theme resources and controls wherever they match.

Files in this package:

| File | What it shows |
|---|---|
| `screenshots/00-current.png` | Current UI (baseline) |
| `screenshots/01-final-prod.png` | Final, production connection, no open transaction |
| `screenshots/02-final-test.png` | Final, test connection (green), Auto commit |
| `screenshots/03-final-dev.png` | Final, dev connection (no colour), Auto commit |
| `screenshots/04-final-prod-transaction-run-menu.png` | Final, prod with an open transaction and the Run menu open |
| `screenshots/05-final-prod-confirm-write.png` | Final, write confirmation dialog on prod |
| `screenshots/06-detail-tab-strip-prod-test-dev.png` | Close-up: tab strip and connection bar for prod / test / dev |
| `reference-html/*.html` | The same screens as static HTML. Open in a browser or read the inline styles for exact sizes and colours |

---

## 1. Big picture: what changes

**Today:** one global toolbar under the title bar holds everything. It has the workspace, connection, Connected label, disconnect, database, Run, Auto, and Alt. Every tab silently shares that connection.

**Final:** connection and database belong to the **tab**. The global toolbar is removed. The window becomes:

```
┌ Title bar (unchanged, no red stripe) ───────────────────────────────────────────┐
├ Rail ┬ Sidebar ────────────┬ Tab strip (directly under title bar) ──────────────┤
│ 52px │ [Workspace ▾]       │ Connection bar of the ACTIVE tab:                   │
│      │ CONNECTIONS  🔍 … + │ [● conn › db ▾] [▶ Run|▾]          [↶][✓3] [Manual▾]│
│      │ > prod - main   ◉   ├─────────────────────────────────────────────────────┤
│      │ > unreachable   ⊘   │ Editor                                              │
│      │                     ├─────────────────────────────────────────────────────┤
│      │                     │ Result · 100 rows … ∑ count ↓ all   ↓Export [Tabbed▾] ✕│
│      │                     │ Grid                                                │
├──────┴─────────────────────┴─────────────────────────────────────────────────────┤
│ ● Production | prod - main › pagila | Writes ask before running        v1.6.1… │
└──────────────────────────────────────────────────────────────────────────────────┘
```

The **connection colour** (environment colour) is used consistently, as a light tint on:

- the tabs that use that connection
- the active tab's connection bar
- the connection's row in the sidebar
- the tab title text
- the status-bar environment label

Production is red, test is green, dev has no colour. Any user-chosen colour must work.

---

## 2. Removed from the current UI

| Current element | What happens to it |
|---|---|
| Global toolbar row (whole 46px row under title bar) | **Removed.** Its controls move as below. |
| Workspace dropdown in toolbar | Moves to the **top of the sidebar** (full width). |
| "Workspace options" `…` button | Merged into the workspace dropdown ("switch workspace or edit workspaces"). |
| Schema diagram button | Removed from the main chrome. ⚠ **Open question:** the final design gives it no new home. Suggest the connection context menu or the Run/editor context menu, and ask the owner. |
| Connection dropdown + "Connected" label + Disconnect button + Database dropdown | Replaced by **one picker per tab** in the connection bar: `● conn › db ▾`. Disconnect lives inside that picker's flyout. |
| Run ▶ icon button | Becomes a **split button** `▶ Run │ ▾` in the connection bar. |
| `Auto` button | Becomes the **commit-mode dropdown** on the right of the connection bar. |
| `Alt` hint button | **Removed** (no Alt hint anywhere). |
| Sidebar filter textbox (always visible) | **Removed.** A 🔍 icon button opens filtering; typing while the tree has focus also starts filtering. |
| Sidebar header icons (list ≡, folder 📁, + filled) | Replaced by three **outlined** icon buttons: 🔍 Filter, `…` View options (list/folders, sort), `+` New connection. |
| Green "connected" dot on every tab | **Removed.** Tabs show a status icon **only when something is wrong** (disconnected/error). |
| "RESULTS" header row with Stacked/Tabbed segmented control + maximize button | **Removed.** Merged into a single results toolbar row. Layout becomes a small dropdown. |
| `+ Add` / `Delete rows` (always visible) | Shown **only when rows are selected**. |
| Status bar: green 4px top border, "Connected" label, run stats ("Done · 157 ms") | **Removed.** Run stats appear only in the results toolbar. The status bar shows the environment and context instead. |
| 2px dark-red stripe at the top of the title bar | **Removed.** |
| Coloured PK/FK badges in grid headers | Made **grey** (muted). |

---

## 3. Final screen, region by region

### 3.1 Title bar

No change except removing the red stripe. Text stays "Bearing — {workspace}".

### 3.2 Left rail (52px)

Same items as today: logo, Connections (active, filled background `#2A323C`, radius 9), Scripts, History, Activity, and Settings at the bottom. Its top now starts directly under the title bar, because there is no toolbar row.

### 3.3 Sidebar (~448px)

1. **Workspace picker** at the top. Full-width button, height ~30, radius 8, background `#1A2027`, border `#333C48`. Contents: folder icon (`#E3B457`) + workspace name (14px, weight 500, `#E6EAEE`) + chevron right-aligned. The flyout holds the workspace list plus "Edit workspaces…" (the old Workspace options).
   - Tooltip: "Workspace: default, switch workspace or edit workspaces".
2. 1px divider `#2A323C`.
3. **Header row:** "CONNECTIONS" (12.5px, bold, `#8A949F`, uppercase) on the left. Three icon buttons on the right, each 27 × 23, transparent, border `#333C48`, radius 6, icon `#A3ABB4`:
   - 🔍 Filter. Tooltip "Filter (or just start typing)". It reveals an inline filter box; Esc closes it and clears the filter.
   - `…` View options. Tooltip "View: list or folders, sort".
   - `+` New connection.
4. **Connection rows** (height ~25). Each row contains:
   - expand chevron
   - DB icon (`#5B9BE8`)
   - name (14px, `#E8ECF0`)
   - host:port (12px, `#79838F`)
   - status icon right-aligned: connected = green ring-dot `#3FB950`; disconnected = red slashed circle `#E0483C`

   The row background is the **connection colour at 8% alpha** over the panel background. The unreachable example uses amber `rgb(199,155,59)` at 8%. No colour means no tint.

### 3.4 Tab strip (height ~34, directly under title bar)

Background `#161B21`, bottom border `#2A323C`.

**Each tab** is ~29 high, with top corners radius 6, padding ~10–13px horizontally. It contains:

- title (14px)
- a status icon only if the tab's connection is disconnected/failing (red slashed circle, 14px, 8px left margin)
- a close `×` (11px, `#A3ABB4`), right-aligned

| State | Background | Border | Title |
|---|---|---|---|
| Inactive | connection colour @ 6% over `#161B21` (none if no colour) | none | weight 400, **muted connection colour** |
| Active | `#1A2027` + connection colour @ 6% | 1px `#2A323C` on top/left/right, **no bottom**, so it merges into the connection bar | weight 600, **bright connection colour** |
| No connection colour (dev) | as above without tint | as above | inactive `#79838F`, active `#E6EAEE` (today's colours) |

**Tab title colours** (from review feedback; see screenshot 06):

| Connection | Active (bright) | Inactive (muted) |
|---|---|---|
| Production red `#E5534B` | `#F0857E` | `#AF6B6D` |
| Test green `#3FB950` | `#79CE84` | `#5C9E70` |
| Yellow `#E3B457` | `#EAC781` | `#AE9C73` |
| Unreachable/amber `#C79B3B` | – | `#A08F65` |

Compute the colours from the connection colour so that custom colours work:

- `bright = Lerp(color, White, 0.30)`
- `muted = Lerp(color, #79838F, 0.50)`

**Tab tooltip** on hover shows a small card, so the user can tell which connection a background tab uses without switching:

- line 1: file name (weight 600)
- line 2: 8px env dot + "prod - main · **Production**" (env label in light env colour)
- line 3: "pagila · manual commit" (`#8A949F`)

**Right end of the strip:** "Open tab list" (▾, 39 × 19) and "New query tab" (+, 27 × 22). Both have background `#45494D`, radius 4, and are unchanged from today.

### 3.5 Connection bar (per tab, height ~34)

This shows the **active tab's** context. Background `#1A2027` + connection colour @ 6%; bottom border `#2A323C`. Left to right:

1. **Connection + database picker**, ~250 × 28, radius 8, border `#333C48`. Contents:
   - status dot (8px): connected = grey `#8A949F`; disconnected = red slashed icon
   - connection name (14px, weight 500, `#F0F3F6`)
   - `›` (`#6B747E`)
   - database name (14px, `#C3CAD2`)
   - chevron

   The flyout contains:
   - Connections list (switching changes this tab only)
   - Databases of the current connection
   - Separator, then Disconnect / Reconnect

   Tooltip: "Connected · switch connection or database, disconnect". Accessible name: "Connection: prod - main, database: pagila. Connected".
2. **Run split button**, 12px gap after the picker:
   - main part 62 × 26: ▶ + "Run" (13px, weight 500), left radius 7; it runs the current statement (Ctrl+Enter)
   - arrow part 24 × 26, right radius 7

   The arrow opens a menu (~240 wide, items 30 high, background `#1A2027`, border `#333C48`, radius 9, shadow) with these items:
   - Run statement (`Ctrl+Enter`, shortcut text `#6B747E` right-aligned)
   - Run all statements
   - separator
   - Explain plan
   - Format SQL

   The same actions also go in the editor's right-click menu. In Avalonia, the built-in `SplitButton` with a `MenuFlyout` fits.
3. *(spacer)*
4. **Transaction controls.** They are visible only while a transaction is open (manual commit with pending changes):
   - Roll back icon button, 28 × 24, border `#333C48`, radius 6
   - Commit ✓ icon button, same size, with a **count badge** top-right showing pending statements: pill, background `#5A2A28`, text `#F2B8B3`, 10px bold, 1px border in the bar colour
   - 1 × 18 divider `#333C48`

   Tooltips: "Transaction open · 3 pending · Roll back / Commit".
5. **Commit-mode dropdown**: "Manual" / "Auto" + chevron, ~70–84 × 24, radius 6, border `#333C48`, text 13px weight 500. Default is **Manual for production** and Auto otherwise. Tooltip on prod: "Commit mode (production default: Manual)".

### 3.6 Editor

Unchanged. The old left "action rail" (Run / diagram / format icons) does **not** exist in the final design. Run lives in the connection bar.

### 3.7 Results panel

A splitter (10px, `#2A323C`) sits between the editor and the results. Results use **one toolbar row** (height ~34, background `#161B21`, bottom border `#2A323C`).

Left side, all 13px `#79838F`:

- run stats: "Result · 100 rows · 73 ms · Done · 157 ms"
- ~10px gap, then `∑ count`
- `↓ all` (fetch all rows)

Right side:

- `+ Add` and `Delete rows`, **only when rows are selected**
- `↓ Export`
- **Layout dropdown** (~96 × 24, radius 6, border `#333C48`, 12.5px `#C3CAD2`) showing the current layout icon + "Tabbed" + chevron. It offers Stacked / Tabbed / Inline. Tooltip: "Results layout: Stacked, Tabbed or Inline".
- close `×`

Keep **≥ 10px gaps** between right-side items; nothing may touch or overflow the row's right edge.

**Icon fix:** the down-arrow used by "all" and "Export" was clipped on its left side. Use a centred full arrow, for example in a 9 × 12 box: `M4.5 1v9.5 M1.5 7.5 l3 3 3-3`, stroke 1.3, round caps.

Grid header row (32 high, background `#0F1319`): unchanged, except that **PK / FK badges are grey**: background `#2A323C`, text `#A3ABB4`, 9.5px bold, radius 3.

### 3.8 Status bar (height ~26)

Background `#0F1319`, **1px** top border `#2A323C`. Text is 12.5px `#8A949F`. Left, separated by `|` (`#3A434E`, 10px margins):

```
● Production  |  prod - main › pagila  |  Writes ask before running
```

- env dot (8px, connection colour) + **environment name in a light env colour**: prod `#E8A39D`, test `#8FD19A`, dev `#C3CAD2` with a grey dot `#8A949F`
- connection name (`#D8DEE6`) `›` database
- a note shown on production only: "Writes ask before running"

Right side: version (13px, `#5B6571`).

Not shown in the status bar: "Connected", run timings, Alt hint.

### 3.9 Write confirmation on production (new)

When a statement that **changes data** (INSERT/UPDATE/DELETE/DDL…) is run on a connection marked Production, show a modal before executing it:

- overlay `rgba(8,10,13,0.62)` over the whole window
- dialog 520 wide, padding 22/24/20, background `#1A2027`, border `#333C48`, radius 12, large soft shadow

Dialog contents:

- small header: red dot + "Production · prod - main › pagila" (13px, `#E8A39D`)
- title: "Run this change on production?" (18px, weight 600, `#F0F3F6`)
- body: "It changes data and stays uncommitted until you commit." (`#A3ABB4`). In Auto mode use something like "It changes data and is committed immediately." (wording not in the mockup; adjust as needed.)
- the SQL to be run: monospace 13.5px, background `#0F1319`, border `#2A323C`, radius 8, scrolls if long
- buttons, right-aligned with an 8px gap:
  - **Cancel**: outline, default focus, Esc cancels
  - **Run on production**: background `#C9433B`, white, weight 600

Read-only statements (SELECT/EXPLAIN) never prompt.

---

## 4. Environment / connection colour model

Each connection has an optional **environment** (Production / Test / Development / …) and an optional **colour**. Prod defaults to red, test to green, dev to none.

| Use | Formula / value |
|---|---|
| Tab background tint | colour @ 6% |
| Connection bar tint | colour @ 6% over `#1A2027` |
| Sidebar row tint | colour @ 8% |
| Active tab title | `Lerp(colour, White, .30)` |
| Inactive tab title | `Lerp(colour, #79838F, .50)` |
| Status-bar env label | light env colour (prod `#E8A39D`, test `#8FD19A`) ≈ `Lerp(colour, White, .45)` |
| Env dot | colour itself |
| Danger button (confirm dialog) | prod: `#C9433B` |

Implement this once, for example as a converter or helper (`ConnectionColor → brush set`), and bind to it. Don't hard-code per environment.

## 5. Shared palette (dark theme, from the mockup)

These should map onto existing theme resources where they exist.

| Role | Value |
|---|---|
| Window/sidebar background | `#161B21` |
| Rail, status bar, grid header | `#0F1319` |
| Panel (editor, connection bar, active tab, menus, dialog) | `#1A2027` |
| Hairline borders | `#2A323C` |
| Control borders | `#333C48` |
| Text primary / strong | `#E6EAEE` / `#F0F3F6` |
| Text secondary | `#C3CAD2` |
| Text muted | `#79838F` |
| Section labels | `#8A949F` |
| Icon default | `#A3ABB4` |
| Accent (active rail icon) | `#35D0BE` |
| Link/DB icon | `#5B9BE8` |
| OK / connected | `#3FB950` |
| Error / disconnected | `#E0483C` |
| Folder icon | `#E3B457` |

Font: Inter (UI) at 12.5–14px; Inconsolata / JetBrains Mono for SQL and the grid.

---

## 6. Suggested implementation order

1. **Model:** per-tab connection + database + commit mode, plus per-connection environment & colour. Switching in one tab must not affect the other tabs.
2. **Layout:** remove the global toolbar; move the workspace picker into the sidebar; add the per-tab connection bar (picker, Run split button, commit mode).
3. **Tabs:** tint, title colours, status icon only on problems, rich tooltip.
4. **Sidebar:** header buttons, filter-on-demand, row tints.
5. **Results:** merged toolbar, layout dropdown, Add/Delete on selection, icon fix, grey key badges.
6. **Status bar** content.
7. **Transaction controls** and **production write confirmation**.
8. Remove the leftovers: Alt hint, title-bar stripe, Connected labels, old results header.

## 7. Acceptance checklist

- [ ] There is no toolbar row between the title bar and the tabs.
- [ ] Two tabs can use different connections/databases, and the connection bar follows the active tab.
- [ ] Prod tabs are red-tinted with red titles (bright when active, muted when inactive); test is green; dev has none.
- [ ] A disconnected tab shows the red slashed icon; healthy tabs show no dot.
- [ ] Hovering a tab shows file / connection · environment / database · commit mode.
- [ ] The Run split button works: Ctrl+Enter runs the statement, and the menu has Run all, Explain plan and Format SQL.
- [ ] Commit mode defaults to Manual on prod and Auto elsewhere. With pending changes, Roll back / Commit appear with a count badge.
- [ ] A write on prod shows the confirmation dialog; Cancel is default and Esc cancels; SELECT doesn't prompt.
- [ ] The results show one toolbar row; Add/Delete appear only with a selection; no item overlaps or overflows; arrow icons aren't clipped.
- [ ] The status bar shows `● Env | conn › db | (prod note)` and the version, with no "Connected", timings or Alt hint.
- [ ] The sidebar has the workspace picker on top, header 🔍 … +, filter on demand / type-to-filter, and tinted rows.
- [ ] Keyboard and screen-reader names are kept, using the tooltips / accessible names given above.
