# Inline icons in any text, terms with nested tooltips
**Date**: 2026-12-13
**Status**: Built, compiled offline (not yet run in Unity)

## Goal
Icons inline in labels as well as tooltips (one mechanism, sized to the text), and CK3/Vic3-style terms: an
underlined word in a tooltip that opens its own tooltip.

## What was built
- `Scripts/Utils/TextIcons.cs` - runtime TextCore `SpriteAsset` from registered textures (resampled to `CellHeight`,
  packed into one atlas), made the panel text settings' default sprite asset; the previous default becomes its
  fallback and is restored on quit. `TextSettings.fallbackSpriteAssets` is obsolete-as-error, hence the swap.
  `spriteSheet` and `faceInfo` have internal setters: set by reflection (`link.xml` keeps them). Any failure leaves
  `Ready` false and tokens expand to the icon's words.
- `Scripts/Utils/TextTokens.cs` - `{icon:NAME}` and `{term:ID|words}` expansion, the term registry (texts from the
  game's data), `EnableTerms(label)` for term tooltips in labels.
- `Scripts/Utils/Tooltips.cs` - `TooltipLayer` keeps a stack of levels: a tooltip with term links locks after
  `LockDelay` (bar across its top) or on a middle click; a term hovered for `TermDelay` opens a nested box; leaving
  everything for `LeaveGrace` or clicking elsewhere closes the stack. Middle click no longer hides.
- `link.xml` - preserves `SpriteAsset`, `TextAsset`, `PanelTextSettings`.

## Risks to check in Unity
- Whether the Advanced Text Generator draws a runtime-built sprite asset (`TextIcons.Enabled = false` falls back to
  words). Look for `TextIcons:` in `Logs/core_ui.log`.
- Link hover events (`PointerOverLinkTagEvent`) need the label pickable; the locked layer sets picking on its boxes.

## Docs
`Docs/Engine/ui-architecture.md`: Inline icons in text, Terms (nested tooltips).
