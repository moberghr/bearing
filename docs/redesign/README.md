# Bearing redesign: handoff package for Claude Code

## How to use

1. Unzip this folder into the Bearing repo, e.g. `docs/redesign/` (or anywhere Claude Code can read).
2. Start Claude Code in the repo and paste the prompt below.

## Prompt

```
Read docs/redesign/SPEC.md and look at every image in docs/redesign/screenshots/
(00-current.png is today's UI; 01–06 are the target). The HTML files in
docs/redesign/reference-html/ are the same screens. Read their inline styles
when you need an exact size or colour.

The app is .NET + Avalonia. Implement the redesign described in SPEC.md.

Before writing code:
1. Explore the solution and map each region in SPEC.md §3 (sidebar, tab strip,
   connection bar, results toolbar, status bar, dialogs) to the existing
   views/viewmodels/styles that render it today.
2. Check how the active connection/database/commit mode is stored now. The
   redesign makes them per tab (SPEC §6 step 1). Tell me what has to change in
   the model.
3. Give me a short plan following SPEC §6, list the files you'll touch, and
   raise the open questions (e.g. where the Schema diagram action should go).
   Wait for my OK.

Then implement one step at a time. Reuse the existing theme resources and
controls, and put the connection-colour maths in one helper/converter (SPEC §4).
Build after each step and fix any warnings you introduce. At the end, go
through the acceptance checklist in SPEC §7 and report each item.
```

## Contents

- `SPEC.md`: the full spec (removed items, final layout region by region, colour model, palette, order, checklist)
- `screenshots/`: current vs final (prod / test / dev / open transaction + Run menu / prod write confirmation / tab-strip close-up)
- `reference-html/`: the static mockups the screenshots were taken from
