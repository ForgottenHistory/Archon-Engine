# Unit owner transfer
**Date**: 2026-12-02
**Status**: ✅ Complete
**Priority**: Medium

---

## Session Goal

**Primary Objective:**
- Let a unit change country without being disbanded and created again: a game splitting a country in two (a civil war, a rebellion, a released subject taking its garrison) hands part of the army to the new country.

---

## What Changed

- `UnitSystem.TransferUnit(unitID, newCountryID)`: the unit keeps its id, province, strength and cold data; its owner changes, it moves from the old country's unit list to the new one's, and any queued march is cancelled (the new owner decides where it goes).
- `UnitOwnerChangedEvent { UnitID, OldCountryID, NewCountryID, TimeStamp }` in `UnitEvents.cs`, emitted by it.

## Why not disband and recreate

Disbanding loses what the game keeps per unit id (its name, equipment, experience, battle history, the game's own per-unit records), and anything listening to `UnitDestroyedEvent` would treat a handover as a loss. Keeping the id keeps all of it.

## For games

Anything the game keys by unit and owner should listen to `UnitOwnerChangedEvent` the way it listens to `UnitDestroyedEvent`: groupings of units by country (armies, selections, orders) drop the unit; caches of units per country refresh; drawing that colours units by owner redraws. Per-unit state that belongs to the unit itself (its equipment, its name) stays as it is.
