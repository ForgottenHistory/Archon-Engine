# Frame Budget for Loading
**Date**: 2026-11-29
**Session**: 1
**Status**: ✅ Complete (compiles; not yet play-tested)
**Priority**: Medium

---

## Goal

Load large script and data sets over several frames without single frames that hitch.

## Problems Found

### Fixed unit counts per frame hitch
Loaders spread their files over frames by count ("6 files a frame"). Script files differ in size by two orders of
magnitude (a few KB to 400 KB of Lua), so a frame that drew several large ones took 70+ ms: one profiled frame
spent 72 ms in a single loader coroutine's `MoveNext`, 3 ms of it in a garbage collection. Frames of small files
wasted time instead. Several loaders running in the same frame each took their own count, so their costs added up.

## What Changed

`Core.Common.FrameBudget`: one budget for the whole frame. A step at the front of `EarlyUpdate` (installed in the
player loop at `SubsystemRegistration`, once even without a domain reload) restarts a stopwatch. Loaders do one unit
of work, then yield when `FrameBudget.Spent` is true. Everything earlier in the frame counts against the budget, and
loaders in the same frame share it. A loader always does at least one unit a frame, so it moves on even when the
frame is already over budget.

`Milliseconds` is the game's choice: `DefaultMilliseconds` (8) while the game is playable, larger behind a loading
screen, where a frame rate of 20 is fine and loading finishes sooner.

## Notes

- A single unit is still atomic. A 400 KB script file that takes 60 ms to compile takes one 60 ms frame. A loading
  screen hides that. Splitting it would need compiling on a worker thread.
