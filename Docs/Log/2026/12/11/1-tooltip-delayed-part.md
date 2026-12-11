# Tooltip delayed part, world tooltip that follows the pointer

**Date:** 2026-12-11
**Area:** Engine (`Utils.Tooltips`, `Utils.TooltipLayer`, `DebugBridge`)

## What

- **Delayed part.** A tooltip's raw text may hold `Tooltips.MoreMark`. What follows it shows only after
  `TooltipLayer.MoreDelay` (default 1 s): on a UI element counted from when the pointer came onto it, over the world
  from when the pointer last rested. Before that, the text is cut at the mark, along with the line breaks just
  before it. The cut happens before `Tooltips.Format`, so the game's markup never sees the mark.
- **World tooltip follows the pointer.** `Tooltips.WorldText` shows after `WorldDelay` over the world, with no need
  to rest first. It is worked out again on every frame the pointer moves, so the text changes as the pointer crosses
  the map. Before, it needed the pointer to rest and was refreshed only every `RefreshSeconds`.
- **`TooltipLayer.PointerOverride`** (test aid) and the bridge's `hover FX FY | off`: the layer reads a given
  screen position instead of the mouse, and mouse buttons don't hide the tooltip meanwhile, so a `screenshot` can
  show a tooltip.

## Why

Strategy game tooltips often carry a second tier: the description and the click hints after a separator line. A
player hovering past shouldn't have to read them; one who stays on the element wants them. A map's province tooltip
is read as the pointer sweeps, so it has to show at once and keep up with the pointer.

## Decisions

- **The mark lives in the raw text**, not as a second text function, so every way of giving a tooltip (a plain
  string, `Tooltips.Set`, `WorldText`) can have a delayed part without new API.
- **Rest over the world, time on an element.** An element doesn't change under a moving pointer, but the world does.
  So over the world, moving more than `WorldMoveTolerance` restarts the delay and folds the part away again.
