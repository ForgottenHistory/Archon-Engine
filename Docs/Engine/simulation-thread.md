# Simulation Thread

**Status:** Implemented (`Core.Systems.SimulationThread`, `TimeManager.ThreadMode`). Default is Inline; a game opts in.
**Layer:** ENGINE mechanism; the GAME chooses the mode, guards its readers and says which input needs the game state

## Purpose

The simulation's hours run on a thread of their own, so the frame rate does not follow the cost of an hour. One
thread runs every hourly and daily tick in the same order as before, so results stay deterministic (saves, replays,
lockstep multiplayer). The main thread renders, takes input and shows state.

Measured in one game on a late save at its top speed, where an hour costs about 12 ms: 48 ms a frame with four
hours in each (21 fps) inline, 13 ms (76 fps) in window mode, 6.5 ms (155 fps) in free mode, all at the same
80 game hours per second and with the same game state after the same days. The thread raises the frame rate, not
the game speed: when the hours cost more than real time allows, the clock runs slower than the speed asks.

## Modes

`TimeManager.ThreadMode` (`SimulationThreadMode`), switchable while the game runs; the debug bridge's
`simthread [inline|blocking|window|free]` reads or sets it.

In the editor the menu **Archon > Simulation Thread** (Game's Choice, Inline, Window, Free; remembered per
machine) overrides the game's choice, for a comparison when something looks like a threading fault. A game passes
its choice through `SimulationThread.EditorChoice(mode)` where it sets the mode; a menu choice applies at once in
Play.

| Mode | Where the hours run | What a frame waits for |
|---|---|---|
| `Inline` | inside `TimeManager.Update` on the main thread | all of the frame's hours |
| `Blocking` | on the simulation thread, the main thread waiting | all of the frame's hours (a test mode: finds main-thread-only calls) |
| `Window` | on the simulation thread while the main thread renders | at most the rest of one hour, at the start of the next frame |
| `Free` | on the simulation thread | nothing, unless the frame has input the game acts on |

**Window.** Two steps in Unity's player loop. The hours start in `PostLateUpdate` just before
`FinishFrameRendering`, when the frame's scripts and UI are done. They are joined in the first step of
`Initialization` of the next frame, before input, scripts and UI. At the join the simulation finishes the hour it
is in and leaves the hours still due for the next window. Presentation code only ever runs while the simulation is
idle, so nothing in it needs to change.

**Free.** A frame that finds the hours still running does not wait: it draws what it has and reads no game state.
A frame that finds them done joins (which costs nothing), reads as always and starts the next hours. Hours run back
to back for `TimeManager.FreeSyncSeconds` (20 ms) before the simulation stops at an hour for a frame to read; 0
stops after every hour, which keeps the frame rate and costs about a fifth of the game speed when the hours are the
limit.

In both, hours the simulation could not run are owed for one frame's worth at most (`MAX_TICKS_PER_FRAME`): the
clock slows instead of running a burst later.

## Rules for simulation code

Code the hour or day tick can reach runs on the simulation thread in every mode but Inline.

- **No main-thread-only Unity APIs**: `Time.*`, `UnityEngine.Random`, textures, materials, shader globals, UI
  elements, `Camera.main`, object searches, `Application.isPlaying`. `Debug.Log`, null checks on Unity objects,
  `Application.dataPath`, and scheduling and completing jobs work. `Tools~/thread-audit` finds the calls
  statically (below).
- **Scratch native memory is `TempMemory.Allocator`**, never `Allocator.Temp` (which only works on the main thread
  and job workers). On the simulation thread it is a rewindable allocator, rewound after each piece of work; its
  handle changes at every rewind, so read `TempMemory.Allocator` fresh each time and never keep it.
  `new NativeArray<T>(n, customAllocator)` throws: use `TempMemory.Array<T>(n)` or
  `CollectionHelper.CreateNativeArray`. Lists, hash maps and hash sets take the allocator as usual.
- **Presentation the simulation triggers is a hand-off**: `SimulationThread.PostToMain(action)`. Off the
  simulation thread it runs at once; on it, it is queued and run on the main thread, in order, at the join. An
  event only presentation listens to is raised through a helper that posts. A posted action arrives after the
  hours already out, so a handler that stops the clock stops it a few hours late.
- **Clocks**: real time on the simulation thread is a `Stopwatch`, not `Time.unscaledTime`.
- The thread copies the main thread's culture (a new thread does not inherit it) and has a 16 MB stack.

## Rules for presentation code (Free mode)

- **Per-frame readers check `SimulationThread.IsStateAvailable` first** and keep what they drew last when it is
  false: the state-reading part of an `Update` or `LateUpdate`, not the drawing part (a mesh drawn with
  `Graphics.DrawMesh` must still be drawn every frame). The engine's own readers do this: the event bus's delivery
  (`GameState.Update`), `TextureUpdateBridge`, `MapModeManager`, `MapLabelRenderer`'s placement job,
  `ProvinceSelector`'s hover.
- **Input the game acts on waits for the hour**, so what the player does shows at once. The game sets
  `TimeManager.SyncWanted`, asked in the first step of `PreUpdate` (after the frame's input is read, before
  anything acts on it): a click, a key, a drag, a tool following the pointer.
- **A handler that must read outside those places** (a hover preview) calls `TimeManager.JoinNow()` first and
  waits for the hour that is out. The debug bridge does the same before a command; its waiting requests are asked
  only in frames that have the state.
- **Tooltips**: the game sets `Utils.Tooltips.MayReadNow`; while it says no, a shown tooltip stays as it is.

## The StarterKit

The StarterKit runs in Free mode (`Initializer`'s `simulationThread` field) and shows each rule in small:

- `EconomySystem` and `AISystem` do the month's work in `TimeManager.OnMonthlyTick`, the synchronous hook, so it
  runs inside the tick on the simulation thread. (They used to subscribe to the bus's `MonthlyTickEvent`, which
  is delivered on the main thread frames later.) They reach systems through `GameState.Countries`, `Provinces`
  and `Time`, not Unity's `GetComponent`, which only works on the main thread.
- What they tell the UI (`GoldChangedEvent`) goes through the event bus, delivered in a frame that has the state.
- `TimeUI` and `UnitVisualization` check `IsStateAvailable` before reading.
- `Initializer` sets `TimeManager.SyncWanted` (a click, a key, a held button) and `Tooltips.MayReadNow`.
- A multiplayer session switches to Inline (`NetworkInitializer`): the lockstep time sync is not thread-ready.
- A game that builds on the StarterKit's initializer and chooses the mode itself sets
  `Initializer.GameSetsThreadMode` before the scene loads.

## Finding mistakes

- **`Tools~/thread-audit`** (Mono.Cecil, reads the compiled assemblies): walks the call graph from
  `TimeManager.AdvanceHour` through direct calls, overrides, lambdas, event handlers and iterators, and lists every
  call that ends in a main-thread-only Unity method, with its call chain. Delegates passed to a hand-off are not
  followed. `--ignore Type::Method` for known exceptions.
- **`SimulationThread.CheckRead()`** in an accessor of game state logs an error, once per calling chain, when the
  main thread reads while the simulation runs. It is in `UnitSystem.GetUnit` / `GetAllUnits`,
  `ProvinceSystem.GetProvinceOwner` / `GetProvinceController`, `UnitMovementQueue.IsUnitMoving` /
  `TryGetMovementState` and `TimeManager.GetCurrentGameTime`; a game adds it to its own central accessors. A
  reader of anything else is not caught.
- **`SimulationThread.AssertIdle(what)`** at the command processor's submit and the event bus's delivery.
- **Same days, same save**: run the same days inline and threaded from one save, bring both to the same tick
  (`SynchronizeToTick`) and compare. Only the time manager's accumulator (the leftover fraction of real time)
  differs.

## Not built

- **Published views.** A per-frame reader whose skipped frames show, or whose reads make the simulation wait too
  long, would read a view published at the hour instead of the live state. Nothing has needed one.
- **Commands at hour boundaries.** Player commands still execute at once on the main thread, in a frame that has
  the game state. Queuing them for the next hour boundary (the lockstep order) would remove the wait on input
  frames.
- **Parallel work inside systems.** Jobs with a fixed merge order for loops whose items don't depend on each
  other. This, not the thread, is what raises game hours per second. Obstacles found in one game: lazily filled
  caches and scratch buffers shared across iterations, a pathfinder (`PathfindingSystem`, `PathCache`) that is not
  thread-safe, and AI work already staggered across the day so one hour has few items to spread.
- **Multiplayer time sync** (`NetworkTimeSync.HandleHostTick`) and **`FileLogger.RotateLogFile`** call
  main-thread APIs and have not been run on the simulation thread.
- **Garbage collection stops every thread**: garbage made by the simulation still shows as frame spikes.

## Anti-Patterns

- A guard at the top of an `Update` that also draws: the mesh flickers on the frames without state.
- Keeping the scratch allocator's handle across pieces of work.
- A system that advances on an event bus tick event: the bus delivers on the main thread, a frame or more after
  the hour. Systems tick from the time manager's synchronous hooks.
- Stopping the clock from a posted handler when the stop matters to the game: that is the simulation's own
  decision, made in the hour.
