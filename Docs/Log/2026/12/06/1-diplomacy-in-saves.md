# Diplomacy in saves, and a save that plays on the same

**Date:** 2026-12-06
**Area:** Engine (`Core.SaveLoad.SaveManager`, `Core.Diplomacy.DiplomacySaveLoadHandler`, `CountrySystem`,
`UnitSystem`, `UnitMovementQueue`, `TimeManager`)

## What

Saves had no diplomacy in them. `DiplomacySystem` is a `GameSystem` with `OnSave` / `OnLoad`, but `SaveManager`
only calls those on the systems in `GameState.GetAllRegisteredGameSystems()`, and `GameState` creates its
`DiplomacySystem` itself without registering it. So opinions, treaty flags and wars were never written, and a load
kept whatever relations the game had before it.

`SaveManager` now saves and loads `GameState.Diplomacy` first, then the registered systems (`SavedGameSystems`,
skipping it if a game registers it too).

The handler also wrote relations in the hash map's iteration order, which depends on the map's insert history: the
same relations wrote different bytes before and after a load. It now writes them in key order.

## Also

- **Blocked units.** `UnitMovementQueue` never saved `blockedUnits`, nor cleared it on load: units blocked before a
  load stayed blocked, and units blocked in the saved game came back moving. Now written after the paths (a save
  without them reads as none).
- **Hash order.** `CountrySystem` (tag maps, tags, cold data), `UnitSystem` (cold data) and the movement queue wrote
  hash maps in their own order. All now write in key order.
- **`TimeManager.AddHold(predicate)`.** The clock doesn't advance while any hold returns true, whatever the pause
  state. A game whose set-up is spread over frames and writes start state (content loading) holds time until it is
  done. Otherwise time started early applies the start state on a later day, and a save made before that lacks it.

## Lesson

An engine system that `GameState` creates directly needs its save wired explicitly. Implementing `OnSave` on a
`GameSystem` is not enough: only registered systems are reached. Anything keyed in a native or managed hash map
should be written sorted, so a save, load, save round trip gives the same file and can be compared byte for byte.

Sorting the file is not enough for a game that keeps playing, though. A hash set's iteration order follows its
history of removals (freed slots are reused), so a running game and the same game loaded hold equal contents in
different orders. If simulation code decides anything by walking one, the two runs part ways. Saves and determinism
share that requirement: a walk whose order matters must use a canonical order.
