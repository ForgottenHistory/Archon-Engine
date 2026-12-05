# Unit layers

**Date:** 2026-12-05
**Area:** Engine (Core, Map, StarterKit)

## What

A game can keep kinds of units apart in **unit layers**: a fleet layer beside the armies, for example. Each layer is
a `UnitSystem` of its own, with its own IDs, province and country mappings, movement queue (and so its own
`ArrivalBlocker`, `LegTicks`, `TicksPerDay`) and save section.

- `UnitSystem.Layer` (byte) and `UnitSystem.Name`. `GameState.Units` is layer 0, named "units".
- `GameState.CreateUnitLayer(name, capacity)` adds a layer (the same name returns the existing one),
  `GetUnitLayer(name)` / `GetUnitLayer(byte)` find one, `UnitLayers` lists them all (`[0]` is `Units`). Create
  layers when the game sets up its systems, before a save is loaded. `GameState` disposes them all.
- Every unit event (`UnitCreatedEvent`, `UnitDestroyedEvent`, `UnitOwnerChangedEvent`, `UnitMovedEvent`,
  `UnitCountChangedEvent`) and movement event (`UnitMovementStartedEvent`, `...CompletedEvent`,
  `...CancelledEvent`) carries `Layer`.
- `SaveManager` saves and loads each extra layer as the section `"UnitSystem:" + Name`. A save without that section
  (made before the layer existed) leaves the layer as it was, with a warning.
- The engine's own subscribers (`UnitPathRenderer`, StarterKit's `LedgerUI`, `UnitInfoUI`, `UnitVisualization`)
  follow layer 0 only.

Pathfinding needed nothing: `PathOptions.CostCalculator` already gives a call its own movement rules (water only, for
ships), and the path cache is skipped whenever a calculator is set.

## Why

The alternative was one `UnitSystem` with a unit-kind flag. Then every system that walks units (combat, supply,
selection, AI) would have to skip the other kinds, and a missed check is a silent bug: a battle against a ship.
With layers, code that knows only one kind of unit never sees the others.

## Rule for subscribers

IDs overlap between layers (each starts at 1), so a handler of a unit or movement event that follows one kind of
unit must check `evt.Layer` first, and look the unit up in `GameState.GetUnitLayer(evt.Layer)`, not in
`GameState.Units`.
