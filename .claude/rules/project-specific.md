---
paths:
  - "src/Bearing.App/**"
  - "tests/Bearing.App.Tests/Ui/**"
---

# Project-Specific Rules (§9.x)

The rules for all UI code. The other §9.x rules are split by area; `AGENTS.md` lists which file has which.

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
- Tokens in `Themes/Tokens.axaml` (the dark values); accent via `App.SetConnectionAccent(hex)`.
- Every colour brush there needs a twin with the same key in `Themes/Tokens.Light.axaml` (`ColorSchemeTests`).
  Light/dark rewrites each brush's colour in place (`Theming/ColorSchemes`), so brushes captured in C# follow. DO NOT
  move tokens into theme dictionaries.
