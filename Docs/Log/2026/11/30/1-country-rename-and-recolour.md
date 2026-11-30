# Country Rename and Recolour at Run Time
**Date**: 2026-11-30
**Session**: 1
**Status**: ✅ Complete (compiles; not yet play-tested)
**Priority**: Low

---

## Goal

Let a game rename or recolour a country during play (a country taking on another name, flag and colour) and have
the map follow.

## Problems Found

### A colour change never reached the map
`CountrySystem.SetCountryColor` updated the country data and emitted `CountryColorChangedEvent`, but nothing
listened. The political palette (`_CountryColorPalette`) is filled once by `EnginePoliticalMapMode.UpdateTextures`,
so a recoloured country kept its old colour on the map.

### Labels kept the text they were placed with
`MapLabelRenderer` places a country's labels again only when provinces change hands. A game whose
`IMapLabelSource.GetLabelText` started returning a new name had no way to say so.

## What Changed

- `MapModeManager` subscribes to `CountryColorChangedEvent` and repaints that one palette texel.
- `MapLabelText.Invalidate(country)` (in `MapLabelSource.cs`): the label renderer marks the country dirty and places
  its labels again with the text the label source returns now, the same path as a change of hands.

## Notes

- Only the political palette is repainted. Anything else that caches country colours (a game's own textures, unit
  counters) has to listen to `CountryColorChangedEvent` itself.
