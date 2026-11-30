# Runtime UI Toolkit Tooltips
**Date**: 2026-11-30
**Session**: 2
**Status**: ✅ Complete (compiles; not yet play-tested)
**Priority**: Medium

---

## Goal

One tooltip mechanism for every runtime screen, instead of each screen building its own hover label.

## Problems Found

### `tooltip` does nothing at runtime
UI Toolkit raises `TooltipEvent` and draws tooltips only in Editor windows. On a runtime panel an element's
`tooltip` (UXML `tooltip="..."` or code) is stored and never shown. A game that wrote dozens of them got none.

### Hand-made hover labels per screen
Screens that needed tooltips each added an absolute label, moved it on pointer events and hid it on leave: the same
style block copied per screen, no edge handling (one clamped x to a hard-coded width), no delay, and per-screen
bookkeeping for text that changes while shown.

### Stale doc
`ui-architecture.md` pointed at a `TooltipUI.cs` from an earlier game layer that no longer exists. The map modes'
`GetProvinceTooltip` had no caller left.

## What Changed

- `Utils.Tooltips` (`Scripts/Utils/Tooltips.cs`): `Set(element, Func<string>, live)` / `Clear`, plus game hooks
  `Format` (markup to rich text) and `WorldText(screenPos)` (tooltip over no UI, e.g. the map mode's
  `MapModeManager.GetProvinceTooltip`).
- `Utils.TooltipLayer`: a UI document sorted over the others on the same PanelSettings. Each frame it picks the
  element under the pointer (`panel.Pick`) and walks up to the first element with a `Set` function or a plain
  `tooltip`, so the existing `tooltip` strings work unchanged. Delay, pointer follow, flip at the edges, hidden while
  a button is held; a new label stays invisible for one frame until laid out at its size.
- `ui-architecture.md`: a Tooltips section; CURRENT_FEATURES lists it.

## Design Notes

- **Polling with `Pick` over per-element callbacks**: no registration, so elements built later or rebuilt under the
  pointer just work, and one pick per frame is cheap.
- **Once per showing vs live**: effect descriptions run script code, so a `Set` function runs once when its tooltip
  shows unless the caller asks for live refreshes. A list rebuilt while hovered hands over to the new element
  without the delay, so its text still updates.
- **Utils, not Map**: the mechanism only needs UnityEngine; the map hook is a delegate the game fills.
