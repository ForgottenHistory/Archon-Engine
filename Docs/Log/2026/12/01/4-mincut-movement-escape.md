# Minimum Cut; Re-orders Keep a Leg's Progress; Consumable Key Presses
**Date**: 2026-12-01
**Session**: 4
**Status**: ✅ Complete (compiles; not yet play-tested)
**Priority**: Medium

---

## Goal

Three small mechanisms a game asked for in one session: a line through the province graph chosen as a minimum cut,
movement orders that don't throw away a leg already under way, and a popup that closes on Escape before the screen
under it.

## What Changed

### `Core.Graph.MinCut`
Maximum flow / minimum cut on a small directed graph with integer capacities (Dinic). Build the graph once, change
the capacities of some edges (`SetCapacity`), `Solve` again: the flow is reset each time. `SourceSide(node)` gives
the source side of the cut. Integer capacities and edges searched in the order added keep it deterministic. A game
uses it to choose a defensive line: our provinces are nodes, crossings from the enemy go to the sink at the cost
of holding them, every province hangs on the source at its worth times a price, and sweeping the price gives
lines from a last stand to the whole border. A few hundred nodes solve well under a millisecond.

### `UnitMovementQueue.StartMovementTicks` keeps the leg under way
Every new order cancelled the current movement and started the first leg from zero, so ordering a marching unit
to the same place again (or anywhere on through the same next province) reset its progress: a player could
reset it by clicking. Now an order whose first leg is the one under way (same origin, same next province) keeps
the ticks already spent on it (at least one tick still to go). Any other order cancels as before.

### `KeyboardFocus.Consume` / `IsConsumed`
Hotkeys all read `KeyDown` independently, so one Escape closed whichever screen's `Update` ran first, and a popup
over a screen couldn't be closed before it. The first handler of a press can now `Consume(key)`; `KeyDown(key)`
says no to every later reader that frame. A popup reads Escape early (`DefaultExecutionOrder`) and consumes it.
Readers that use `Input.GetKeyDown` directly don't see a consumed press.

## Notes

- Keeping a leg's progress assumes the leg's time comes from the same rules; a game whose leg time changes with
  the order (a different speed) gets the new total with the old elapsed ticks subtracted.
