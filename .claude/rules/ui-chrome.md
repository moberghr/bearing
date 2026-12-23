---
paths:
  - "src/Bearing.App/Controls/{ConnectionBar,ConnectionBeacon,ConnectionTestStatusView,EditorActionRail,FrameEdge,LineIcon,ProjectPicker,SidebarView,TabContextMenu,TabOverflowMenu,TabTooltipCard}*"
  - "src/Bearing.App/{Converters,Themes,Theming}/**"
  - "src/Bearing.App/Input/Tab*.cs"
  - "src/Bearing.App/ViewModels/WorkspaceViewModel.cs"
  - "src/Bearing.App/Views/{MainWindow,Tab}*"
  - "src/Bearing.App/Views/ResultsPaneController.cs"
  - "tests/**/{ConnectionStatus,EditorActionRail,EnvironmentPalette,EnvironmentWash,MainMenu,ManualCommitChrome,PinnedTab,ShellTab,SidebarHeader,TabConnectionCard,TabDrag,TabFrameGap,TabHeader,TabOverflow,TabPointer,TabReorder,TabStrip}*.cs"
---

# Window Chrome, Tabs and Connection State (§9.3a, §9.12, §9.17)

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

## §9.17 — Window chrome after the redesign (docs/redesign, DECISIONS.md)
No toolbar row. Per-tab context lives in `Controls/ConnectionBar` (picker · run timer · transaction chip,
Roll back, Commit + badge · commit-mode dropdown); Run / Explain / Format in `Controls/EditorActionRail` (#130),
left of the editor and outside AvaloniaEdit. Run exists **only** there. Bar, rail and editor share row 0 of
`WorkspaceGrid` (rail runs up beside the bar to the tab strip, `EditorPaneEdge` on top); keep the results rows'
indices — `ResultsPaneController` sets them by number. The project picker tops the sidebar
(`Controls/ProjectPicker`); the status bar is `Env | conn › db | safety note | status message`.
- Rail and window menus invoke **registered commands** through the registry the window hands in (§9.2); their
  tooltips/gestures come from the live keymap, synced after the resolvers are set (`WireChrome`).
- Menus whose items depend on state are built on click and shown with `ShowAt` (§9.12's rule); fixed ones are
  the button's `Flyout`, so tests can reach the items.
- The status bar's safety note reads the connection's **settings** (read-only / confirm writes), never its
  environment name (§1.1).
- `LineIcon` sets no stroke: any new button class hosting one needs a `Button.<class> Path` stroke style, or
  the icon draws invisibly (`SidebarHeaderTests` pins the connections header).
