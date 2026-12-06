# Lists in id order, synchronous change hooks: a loaded game plays on the same

**Date:** 2026-12-06
**Area:** Engine (`Core.Diplomacy`, `ProvinceDataManager` / `ProvinceSystem`, `UnitSystem`, `UnitMovementQueue`)

## What

A save made mid-war, loaded and played on, has to give the same game as the one that kept running. Compared byte
for byte (save X, play N days, save P; load X, play N days, save Q), the two parted within days. Saves were already
written in key order (1-diplomacy-in-saves.md). The cause was the order of the simulation's walks: a running game
and the same game loaded hold equal hash maps whose iteration orders differ, because the order follows the map's
history of inserts and removals.

The engine's list queries over hash maps now return id order:

- `DiplomacySystem`: `GetEnemies`, `GetAllWars`, `GetAllies`, `GetGuaranteeing`, `GetGuaranteedBy`,
  `GetCountriesWithOpinionAbove` / `Below`.
- `ProvinceDataManager.GetCountryProvinces` (both overloads).
- `UnitSystem.GetUnitsInProvince`, `GetCountryUnits`.
- `UnitMovementQueue.GetMovingUnits` now returns a new sorted `List<ushort>` (it returned the dictionary's keys).
  `ProcessTick` handles the hour's arrivals in id order. The order units arrive in decides who enters a province
  first, and that alone was enough to split two runs in under a day.

New synchronous hooks for simulation code. EventBus events are queued and delivered once a frame, a varying number
of ticks after the change (2026/12/05/2-determinism-tick-order-and-load-order.md):

- `ProvinceSystem.OwnerChanged`, `ControllerChanged` (province, old, new), raised by `ProvinceDataManager` before
  the queued event is emitted.
- `UnitSystem.Destroyed` (unit, province, country) from `DisbandUnit`, and `OwnerChanged` (unit, old, new) from
  `TransferUnit`.

## Lesson

A running game and a loaded one must agree at every point a save can be made. Three things break that:

1. **Walks in hash order.** Any walk whose order decides something (who acts first, who takes the last slot, which
   tie wins) must be in a canonical order. Engine queries return sorted lists so callers don't have to remember.
   A walk that only sums or only checks membership can stay as it is.
2. **Caches that outlive a save point.** A cache built during an hour and kept after it holds state from before the
   save, which a loaded game rebuilds from the state after it. Clear it when the hour ends, key it by the tick, or
   save it. "Once a day, on first ask" caches need saving: the first ask happened before the save.
3. **Queued events driving simulation.** Their delivery tick depends on frame timing. Use the synchronous hooks and
   keep events for presentation.

Testing this needs the byte compare. A round trip (save, load, save) can't see unsaved state, because it is the same
on both sides. The useful narrowing steps: compare windows of a day after loads at several days to find where it
starts; compare saves every two hours to find the hour; then dump the live values of the first differing section
in both runs. A tie broken differently shows up as two values swapped between the runs.
