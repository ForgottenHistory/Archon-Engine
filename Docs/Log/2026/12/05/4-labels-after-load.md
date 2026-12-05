# Map labels after a load

**Date:** 2026-12-05
**Area:** Engine (Map)

## What

`MapLabelRenderer` keeps each province's label holder (its owner, or the game's `GetLabelHolder`) and re-places a
country's label only when a `ProvinceOwnershipChangedEvent` or `ProvinceControllerChangedEvent` names it. Loading a
save replaces ownership in place without those events, so the labels kept the old game's places: a country's name
over land it no longer held, countries that came back with no label.

`MapLabelRenderer.RefreshAll()` reads every province's holder again and places every label (the region renderer too).
`MapSystemCoordinator.RefreshAllVisuals()`, which a post-load finalizer calls, now calls it on every label renderer
under the map object, after the owner texture, borders and map modes.

## Learned

A visual that follows change events needs a whole-state refresh path as well: a load (or anything else that
replaces state wholesale) sends no events. Anything new that caches per-province state from events belongs in
`RefreshAllVisuals`.
