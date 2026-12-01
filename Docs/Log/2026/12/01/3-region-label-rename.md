# Region Labels Follow a Rename; Digit-First Localisation Keys
**Date**: 2026-12-01
**Session**: 3
**Status**: ✅ Complete (compiles; not yet play-tested)
**Priority**: Low

---

## Goal

Let a game rename a region (a state given a new name during play) and have its map label follow, the way
`MapLabelText.Invalidate(country)` already does for a country.

## Problem Found

### Region labels kept the text they were placed with
`MapLabelRenderer` in region mode (`Regions`) subscribed to nothing: regions don't change hands, so it never placed
a label again. A game whose `IMapRegionLabelSource.GetRegionText` started returning a new name had no way to say so.

### Localisation keys starting with a digit were dropped
`YAMLTokenizer.IsIdentifierStart` took only letters and `_`, so a Paradox-style key such as `8_lux_name` lost its
first characters (the digits were skipped, `_lux_name` became the key) and `Get("8_lux_name")` returned the key.
Keys with dots (`germany.1.t`) broke the same way. Values are always quoted, so a bare digit can only begin a key:
digits may now start an identifier, and `.` may be part of one.

## What Changed

- `MapLabelText.InvalidateRegion(region)` and its `RegionChanged` event (in `MapLabelSource.cs`).
- The region-mode renderer subscribes to it and marks the region dirty, the same path as a country's rename: a
  label's holder is the region id in region mode, so the dirty set needs nothing new.
- `CURRENT_FEATURES.md` lists it beside `Invalidate`.
