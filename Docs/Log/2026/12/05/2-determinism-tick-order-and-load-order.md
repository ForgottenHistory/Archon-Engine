# Determinism: movement stepped in order with the hour, countries and provinces loaded in a fixed order
**Date**: 2026-12-05
**Session**: 2
**Status**: ✅ Complete
**Priority**: High

---

## Session Goal

**Primary Objective:**
- Two runs from the same start with the same commands gave different results. Find out why and make them agree.

**Success Criteria:**
- The same results whether a frame advances one hour or many.
- The same country ids every session.

---

## What Was Wrong

### Movement ran from the per-frame event queue
`TimeManager.AdvanceHour` calls `OnHourlyTick` straight away, which is where game simulation runs. Unit movement, though, stepped on `HourlyTickEvent` / `DailyTickEvent`, which `EventBus` queues and delivers once per frame. When a frame advanced several hours (high speed, or a debug "advance N"), all of that frame's movement steps ran after all of its simulation hours. So where a unit stood when the game's hourly logic looked at it depended on how many hours each frame ran. Two runs with the same commands split into different chunks diverged by a couple of hours within two weeks of game time.

### Country ids changed between sessions
`Json5CountryConverter` parsed country files with `Parallel.ForEach` into a `ConcurrentBag`, and the bag's order became the countries' id order. The same tag got a different id each session (seen: 64, 364, 304 for one country). `Json5ProvinceConverter` did the same for provinces. Province ids come from the files, but their list order still varied.

---

## Changes

### `TimeManager.AfterHour` (`Action<ulong>`, the tick)
This is called at the end of every hour, after that hour's `OnHourlyTick` and, when the hour ends a day, after the day's own ticks. It is synchronous, so it runs once per hour, in order, however many hours a frame advances. That is the order movement already had when a frame ran a single hour.

### `UnitSystem.StepHour(bool newDay)`
`GameState` wires every unit layer to `AfterHour`. A layer steps hourly if its `MovementQueue.TicksPerDay > 1`, and otherwise on the first hour of a new day. `UnitSystem` no longer subscribes to the tick events.

### Load order
- **Countries:** country files are sorted (ordinal) and parsed in parallel into their file's slot, so country ids follow the sorted file order every session.
- **Provinces:** the parsed list is sorted by province id.

---

## Still Open

Game handlers of unit events (`UnitMovementCompletedEvent` and the like) still run from the per-frame queue. A game that changes state there (an arrival starting a fight, taking a province) still depends on frame chunking, so it should react synchronously instead: a callback from the movement queue, or by checking at its own hourly step.

---

## Quick Reference for Future Claude

- Never drive simulation state from `EventBus` tick events: they are delivered once per frame, batched. Use `TimeManager.OnHourlyTick` / `OnDailyTick` (game logic) or `AfterHour` (engine state that follows the hour). Tick events are for presentation (redraws, UI refresh).
- Parallel loaders must keep a fixed order (index slots, or sort afterwards) wherever the order decides ids or iteration order.
- Saves from before this change store the old, session-dependent country ids.
