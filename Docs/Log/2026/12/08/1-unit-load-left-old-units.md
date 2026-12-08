# Loading a save left the previous game's units alive

**Date:** 2026-12-08
**Area:** Engine (`UnitSystem.LoadState` / `Clear`)

## What

`UnitSystem.LoadState` calls `Clear()`, which emptied the sparse maps (province and country lookups, cold data,
free ids) and the unit counter, but not the `units` slot array. A unit is alive while its slot's `unitCount > 0`,
and a load writes only the slots the save holds. Every slot the saved game had freed kept whatever unit the game
before the load had there.

A late-game save loaded into a session that had just started a new game kept 476 of the start's divisions, owned
by countries long gone and standing where they started. They walked into the plans, combat and occupation (one kept
retaking a province every day), and the simulation cost 424 ms a game day against 246 for the same save loaded into
the session that made it. That session never showed it: its slots held the saved game's own units.

## Fix

`Clear()` sets every slot of the array to `default` before the load fills it.

## Lesson

A state array whose "alive" flag lives in the slot itself must be reset slot by slot on load; clearing the lookups
built on it is not enough. Test a load in a fresh session (another game running first), not only in the one that
made the save: `savecheck` loads over the same game, where every slot is already right.
