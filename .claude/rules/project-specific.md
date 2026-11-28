# Project-Specific Rules (§9.x)

## §9.1 — God objects: extract types, don't grow files
`ShellViewModel`, `ResultView.*.cs` and `MainWindow.*.cs` are composition roots. Splitting into partial
files does not count as extraction.
- Pure logic → helpers under `Results/`, `Input/` or `Sql` (`GridSelectionOps`, `ResultSetBuilder`,
  `PaletteFilter`). Visuals → own `Views/`/`Controls/` class. Stateful coordination → a coordinator.
- Keep the public binding/callback surface; leave thin delegating members.
- Code-built visuals resolve brushes via `Controls/Tokens` (`Res` / `Tint`); no private `FindResource`.
  `Theming.ThemeBrush.AtAlpha` is the one exception.

## §9.2 — Input goes through the unified pipeline
- `src/Bearing.App/Input/` (`GestureParser`, `Keymap`, `CommandRegistry`, `KeyDispatcher`, `CommandIds`,
  `KeyScope`). Views call `TryHandle(e, scope)`.
- New shortcut = command + default binding in the keymap, never a new `OnKeyDown` branch. Grid spatial
  navigation is the exception.
- User overrides: `keybindings.json` via `KeymapLoader` over `KeymapDefaults`.

## §9.3 — Avalonia
- v12.1. Drag & drop: typed `DataTransfer`/`DataFormat`, `DoDragDropAsync`.
- Tokens in `Themes/Tokens.axaml`; dark Kanagawa in `App.axaml`; accent via `App.SetConnectionAccent(hex)`.

## §9.3a — Connection state = the beacon, on its own palette
- **Environment** palette owns **surfaces** — tabs (active filled, fading lighter toward the top; inactive 18%), the editor action
  rail (18%, from the active tab) and sidebar row tints; the connection bar has none — plus two lines in the colour
  itself: the active tab's 2px outline and the editor pane's 2px top edge (`FrameEdge`, unbroken: the solid tab
  stands on it), and two **derived** text uses: the active tab's title (white or ink by contrast, `OnFill`) and the
  status bar's environment name. All of it comes from `Theming/EnvironmentPalette` via `EnvironmentBrushConverter` — never the
  raw user hex on text, never on a state mark. **State** palette (`Status.*`) owns **icon strokes and label text
  only**, never fills; the env hue never colours a beacon.
- `Controls/ConnectionBeacon` is the one state mark (silhouette carries state). Don't draw a new glyph;
  don't go below 12px. Its `State` is a four-state `ConnectionState`, not a bool: **Connected** (ring + core),
  **Connecting** (dashed ring), **Disconnected** (hollow core, `Status.Idle` — never opened, closed on purpose,
  cancelled), **Failed** (hollow core struck through, red). Only Failed is a problem: a tab shows its beacon
  in that state alone (`EditorTabViewModel.HasConnectionProblem`).
- No power toggle any more: Connect / Cancel connecting / Disconnect / Reconnect is the last item of the
  connection bar picker's menu (`ToggleConnectionCommand`, label `ToggleTip`).
- Avalonia `StrokeDashArray` is in units of `StrokeThickness`.

## §9.4 — Server link vs per-database pool
- Pools are per (connection, database); "connected" is per connection. Every user-visible connected
  indicator reads `ConnectionSessionManager.IsLinked(Guid)`, never `TryGet`/`IsAnyLive`; "failed" reads
  `LastConnectFailed(Guid)`. Both meet in one derivation, `ConnectionsViewModel.ServerState`.
- `LastConnectFailed`: set when an attempt throws with nothing else live on the server, or an SSH tunnel drops.
  **Not** set by a cancel or a dismissed password prompt (`ConnectionFailedException.Declined` — typed, never
  read from the message). Cleared by a success and by `EvictConnectionAsync` (disconnect, edit). Changes raise
  `LinkChanged`.
- Link set by a successful `BuildAsync` on any database. Cleared by `EvictConnectionAsync`, last-session
  `EvictAsync` (including a lost SSH tunnel's), failed connect with nothing live, credential near expiry,
  `CloseAllAsync`. **Not** by the idle sweep.
- `SetTabDatabase` warms the new pool in the background only when already linked (never prompts).

## §9.4a — Sessions keyed by `SessionKey` (connection id + database)
- Switching database must not rebuild a pool; only real settings changes do (`SameConnection`).
- `EvictAsync(SessionKey)` for one database; `EvictConnectionAsync(Guid)` for server-level actions
  (Disconnect, edit, delete, refresh, project close).
- `LiveChanged` carries the `SessionKey`. `MaxPoolSize` capped at 10 per pool.

## §9.5 — antlr4-c3 completion
One `CodeCompletionCore`, per-dialect `ISqlParseRules` (`PgParseRules` / `TSqlParseRules`).
- Preferred rules: prefer the rule that **contains** the name (`expression`), keep inner rules where no
  container reaches (`full_column_name` for `update … set`). A rule only reachable under another preferred
  rule is dead.
- Treat "adding rule X silenced rule Y" as unverified until probed.
- WHEN touching a rule set, probe real carets and keep the probe as a test. Popup **size** is asserted
  (`A_predicate_popup_is_short_and_column_led`), not just intent.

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

## §9.7 — Demo mode is a whole session
`--demo` / `BEARING_DEMO`: `DemoProvider` replaces Postgres in the registry for the process.
- Isolation: `App.DemoWorkspace` points every store at one temp dir (deleted on close) with
  `NoSecretStore`. Never touch `BearingPaths.DataDir`/`ConfigDir`, recent projects, the real query log or
  the keychain.
- Demo connection keeps `RequireWriteConfirmation`. Ships in Release. The empty-state button relaunches.
- `DemoWorkspace.DisposeAsync` closes the query log first.

## §9.8 — Late tree reads that add rows start in `OnChildrenAttached`
`EnsureChildrenAsync` clears `Children` after `LoadChildrenAsync`, so appends belong in
`OnChildrenAttached`. Relabel-only reads (`FillSizesAsync`) are fine elsewhere. Raise an internal event
(`SizesLoaded`, `ObjectKindsLoaded`, `RolesLoaded`) so tests can wait.

## §9.9 — Explorer object kinds (#119 / #120)
- `GetDatabaseObjectsAsync` returns `DatabaseObjectKinds` in one late call (§9.8); each kind is
  best-effort on its own (`Best`) — so a broken query looks empty; only a live test catches it.
- Policies shown per table and per database. Procedures are their own group. Roles hang off the server.
- Postgres facts: exclude `relkind = 'c'` composite types; sequence ownership uses `deptype in ('a','i')`;
  pagila's sequences have no `OWNED BY`; a sequence's type is its own; null `last_value` ≠ 0.
- Don't write `$1 is null or …` with an untyped null — append the predicate instead.

## §9.9a — Explorer placement
- Defaults, identity, generated, collation, comments → `TableDetails`, not `ColumnInfo` (snapshot is the
  completion hot path). Generated never also reports a default; identity outranks default; only
  non-default collations shown. Comments go through `RelationDetailText.WithComment`.
- Partitions are children (`TableInfo.PartitionOf`, in the snapshot); orphaned partitions stay top-level.
- Rules exclude `_RETURN`. Tablespaces on the server node; event triggers, publications, foreign servers
  per database.
- Long-tail kinds share `SchemaObjectInfo` + `SchemaObjectNodeViewModel`; graduate to a record only when a
  field is used. `DatabaseObjectKinds` uses init-properties with empty defaults.

## §9.9b — Tree pitfalls
1. Late appends need a generation guard (`LoadGeneration` / `IsCurrentLoad`).
2. Pass hierarchies whole (`PartitionMap`, indexed), not sliced.
3. `left join` on one-to-many catalogs (`pg_inherits`) fans out — use a scalar subquery.
4. Model subscriptions must be detached when the visual is rebuilt (`_layoutSubscriptions`).
5. Write-time invariants need enforcing on existing state too (`DropHiddenColumns`).
6. Name coordinate spaces (visible-column count vs `DisplayIndex`; `ResultColumnMenu.FreezeThrough`).

## §9.10 — Freezing/hiding columns (#118)
- `ColumnLayout` per result set, applied in place (`ApplyColumnLayout`) — never rebuild the grid.
- Last visible column can't be hidden; freeze leaves ≥1 scrollable column.
- Hidden columns are unselectable (`GridSelectionOps.FirstColumn/LastColumn/StepColumn/Rectangle/
  AllCells`) but **still exported**; `HiddenColumnsText` marks it.
- Header menu `ResultColumnMenu` resolves from `ContextRequested` in the tunnel phase.

## §9.10a — Focus arriving in a grid is not a viewport event (#60)
- `SeedActive` seeds `FirstCellInView` with `scroll: false` (filter on `IsEffectivelyVisible` + non-zero
  size).
- A press is never a scroll; a commit is never a scroll. Only cursor motion (`MoveActive`) and
  `BeginEditActive` scroll.
- `SelectBand` / corner: write the model before taking focus; band origin stays the anchor, cursor is pulled
  into view (`InViewRow`/`InViewColumn`).
- `WireSelection` claims Tab's KeyDown **and** KeyUp in tunnel (except in a cell editor).
- Tests: `KeyPress` is down-only (send `KeyRelease`); click a different cell from the one you scrolled to;
  use `WideNumericResult` for stats-bar tests.

## §9.10b — Selecting a tree row must not scroll sideways
`TreeChrome` rewrites `TreeViewItem` bring-into-view to a zero-width rect at an x inside the viewport
(vertical reveal kept for F12). Class handler must run after Avalonia's (`RunClassConstructor` in the
static init); scoped to trees `Apply` was called on and to requests targeting the row container itself.
Tests must start from a non-zero horizontal offset.

## §9.10c — Digit grouping is display-only
`NumberGrouping` has exactly three callers: `ResultCellFactory.Shown`, `ResultCellFactory.InitialWidth`,
`CellStats.Format`. A fourth is a design question.
- **Never in `CellFormat.Display`** (clipboard, exports, DML, inspector, editor seed, `Coerce`).
- Fixed comma separator, invariant decimal point. Operates on the rendered string; non-matching text
  untouched. Columns follow `CellStats.IsNumeric` (no `BigInteger`) and CLR type (FKs group, text doesn't).
- A refused numeric edit is drawn amber. **Do not accept the grouped form on input.**
- `ColumnWidths.Sample` measures the grouped text. `NumberGrouping.Enabled` is app-global; `Apply` also
  takes the flag explicitly for tests.

## §9.11 — Go to definition (#117)
- `GoToDefinition.Resolve(sql, caret, snapshot)` is pure; caret position in a dotted chain decides the
  answer; aliases via `FromClauseExtractor`; returns null rather than guessing.
- `ConnectionsViewModel.RevealRelationAsync` descends (matching via `SchemaTreeReveal`) and returns
  `SchemaRevealResult`. Match schema + name, never `Title`.

## §9.12 — Tab strip
- Tab-list dropdown (`TabOverflowMenu`, the button's `Flyout`), always visible: a **drawn** caret (a `▾`
  glyph clipped) plus the hidden count as text, shown only when tabs are hidden (`TabOverflow.Chevron` returns
  the count, null for none). Its height is bound to the + button's — a path alone collapses it. Fill it from
  `PointerPressed` (tunnel) and `Refresh()` — never from `Opening`. `TabStripOverflow` is built after
  `_dispatcher`. `Toggle` refreshes posted. Test realized `MenuItem`s, not `IsOpen`.
- Ctrl+E picker, and `tab.expandStrip` (scrollbar `Disabled` → `WrapPanel` wraps; per-row `MaxHeight`).
- Keep the #65 layout-loop safeguards: the button always visible at a fixed 40px (so a count never re-flows
  the strip), `Sync` writes only on change. **No width reserved** from the count — the docked button is already
  outside the viewport, and reserving it again counted a visible tab as hidden.
- Drag reorder (`TabDragReorder`): pointer capture, not `DoDragDropAsync`; move on release only; label is
  the handle; hit-test row then X (`TabReorder.Hit`); release beyond `DropTolerance` moves nothing; Escape
  aborts; edge auto-scroll is a timer. Slot → index via `TabReorder.TargetIndex`.
  `WorkspaceViewModel.MoveTab` is the one mutation (re-pin with no move still calls `ResplitTabs`).

## §9.13 — Activity panel (#101)
`pg_stat_activity` every 2.5 s while visible; Cancel/Terminate on a row.
- Behind `IServerActivity`, not `IMetadataReader` (which stays read-only).
- Every action confirms; `IsCancel` button is also `IsDefault`; `ConfirmBackendActionAsync` defaults false.
- Terminate refused on read-only (`WriteRefusal.ReasonForTerminate`); Cancel allowed.
- Polling driven by `ShellViewModel.SyncPanelActivity` from both `OnActivePanelChanged` and
  `OnSidePaneOpenChanged`.
- Reads: `Sessions.TryGet` only, a lease per read, per-read deadline, skip overlapping ticks. Actions
  re-resolve the session after confirmation. A failed read keeps old rows. Row identity = pid +
  `backend_start`.
- Default scope: own database, non-idle (`state is distinct from 'idle'`); status line names the scope.
  Append predicates, not `$1 is null or …`.
- Neither the poll nor the actions are logged. Own control (`Controls/ActivityPanelView`).
- `ActivityFilter.RecheckVisibility`: visibility (`SeesAllSessions`) is re-read on polling start, refresh, filter
  change and after an action — not on timer ticks (MySQL pieces it from `SHOW GRANTS`, cached per session).

### §9.13a — Restricted roles don't see other sessions at all
Ask `ServerActivity.SeesAllSessions` separately and say so in the status line. WHEN a read depends on role
privileges, measure what the server withholds before designing around it.

## §9.14 — Database node shapes (#132)
`AppSettings.SchemaTreeMode`: **Simple** (default — relations inline, long tail in `Other objects`) or
**Full** (schema-first, database-wide kinds in `Administer`).
- `Arrange()` is the only builder, from cached data; a toggle re-reads nothing. Mode read live
  (`Func<SchemaTreeMode>`). Expansion below the database row isn't preserved.
- Kinds landing: Simple appends the bucket; Full re-arranges. Full collapses the schema level for a
  single-schema database. Decisions live in pure `SchemaTreeShape`.

### §9.14a — Deep relations
`DatabaseNodeViewModel.Relations` and `SchemaTreeReveal.RelationsUnder` recurse over materialised nodes
only. Sizes are cached (`_sizes`) and applied as rows are built (`ApplyCachedSizes`). Reveal expands only
the named schema.

### §9.14b — Counts
Landed-and-empty shows `—`; not-landed isn't built. Empty buckets are omitted. `Other objects` counts
objects, not sub-groups.

## §9.15 — Open cell editor isn't pending until committed (#147 / #148)
- `ResultView.CommitOpenEdit` runs before anything reads the pending set (save/discard/show-SQL, buttons and
  commands).
- Focus leaving the grid commits; Escape cancels.
- `CommitFirstCommands` (`grid.save`, `grid.discard`, `grid.showSql`): resolve the key, commit, then dispatch
  with that set as `only`. Don't add Ctrl+C/V/arrows.

## §9.16 — Client-side sort & filter (#106, design v4)
- `result.Rows` = every loaded row (pending changes, save, export read it). `result.ViewRows` = what the grid
  shows (`ResultFilterViewModel`, rules in pure `RowView`/`ColumnFilter`). **Anything meaning "order on
  screen"** — selection rectangles, copy order, arrows, paste, ring adjacency, inline sizing — uses `ViewRows`.
- Unfiltered/unsorted, `ViewRows` mirrors `Rows` change for change; a page is one `Reset` on both (`RowCollection.AppendRange`, §5.8), which keeps the scroll. Active: rebuilt
  by `RowView.Apply`; `AppendPage` defers to one rebuild; new rows pin at the bottom (mark `_newRows` *before*
  `Rows.Add`); `ReplaceRow` keeps its place. Auto-load is off while active; ⤓ all still loads.
- Header click still selects the column (#6). The sort glyph and the header filter input carry
  `ResultColumnHeader.ChromeClass`: they don't select (`GridPressTarget.HeaderChrome`), don't auto-fit on
  double-tap, and focus in a header doesn't seed the cursor. Header filter inputs swallow Enter/Esc/arrows. The
  header's right-click menu (`ResultColumnMenu`) also sorts and clears.
- Sort is a **total order** (`RowView.CompareValues`): numbers (incl. number-like text) before other comparables
  before text — never pair-by-pair, which cycles. Text is invariant-culture, case-insensitive. NULLs last
  ascending, first descending (Postgres's default).
- A sort on a part-fetched result says so via `LoadedOnlyNotice`, the sentence column selection uses.
- Typed filters on a result over `DebounceCells` wait for a pause (`ResultFilterViewModel.DefaultDebouncer`, set in
  `App`); any other rebuild cancels the wait. Export says when it ignored an active filter or sort.
- The header template keeps a ≥32px right column for its own sort arrow; `ResultColumnHeader` runs over it with
  a negative right margin (`TemplateSortColumn`). **Never copy the header's width onto its content**: under an
  auto-sized column the header's width comes from that content, and the two grow each other on every layout
  pass. The sort glyph isn't focusable (a held focus kept it visible). Find the cell editor with
  `ResultsHarness.CellEditor`, never "the TextBox in the grid".
- Escape in the grid (`grid.clearSelection`) clears the selection, then the filters (not the sort). Grid
  commands dispatch even with no rows on screen; only spatial motion needs one.
- Result chrome icons are drawn (`ResultChrome.Icon`, `Icons.axaml`), never ⤓ ⌕ ✕ glyphs — they render clipped.
- Gutter row numbers are the **screen position** in `ViewRows` (1..N top to bottom), not the load index — chosen
  deliberately: under a sort or filter "row 37" is the 37th row on screen. Don't map back to `Rows`.
- The quick filter searches **visible** columns only (`ColumnLayout.IsHidden`); hiding/showing a column re-applies
  it, a freeze doesn't. Column filters still apply to a hidden column (the badge counts them).
- Sort keys (`RowView.SortKey`) are computed once per row, never per comparison. Unfiltered, the mirror path
  raises no count notifications (nothing shown reads them) — keep ⤓ all at one notification per batch.
- NULL matches no column filter (`!=` included). Docs (json/jsonb/xml) filter but don't sort. Changing filter
  or sort clears this result's selection (deliberately not kept) and restyles every cell. §5 "→ SQL"
  push-to-server is not built yet.

## §9.17 — Window chrome after the redesign (docs/redesign, DECISIONS.md)
No toolbar row. Per-tab context lives in `Controls/ConnectionBar` (picker · run timer · transaction chip,
Roll back, Commit + badge · commit-mode dropdown); Run / Explain / Format in `Controls/EditorActionRail` (#130),
left of the editor and outside AvaloniaEdit. Run exists **only** there. Bar, rail and editor share row 0 of
`WorkspaceGrid` (rail runs up beside the bar to the tab strip, `EditorPaneEdge` on top); keep the results rows'
indices — `ResultsPaneController` sets them by number. The project picker tops the sidebar
(`Controls/ProjectPicker`); the status bar is `● Env | conn › db | safety note | status message`.
- Rail and window menus invoke **registered commands** through the registry the window hands in (§9.2); their
  tooltips/gestures come from the live keymap, synced after the resolvers are set (`WireChrome`).
- Menus whose items depend on state are built on click and shown with `ShowAt` (§9.12's rule); fixed ones are
  the button's `Flyout`, so tests can reach the items.
- The status bar's safety note reads the connection's **settings** (read-only / confirm writes), never its
  environment name (§1.1).
- `LineIcon` sets no stroke: any new button class hosting one needs a `Button.<class> Path` stroke style, or
  the icon draws invisibly (`SidebarHeaderTests` pins the connections header).
