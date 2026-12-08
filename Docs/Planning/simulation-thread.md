# Simulation Thread

**Status:** Stages 0 and 1 built (`TimeManager.ThreadMode`: Inline, the default, Blocking, Window). For one game the audit is clean and the same days from a late save give the same game state in every mode. Free mode (stage 2 below, reordered) is built and is that game's default

## Core Principle

Frame rate must not depend on how much simulation there is: the simulation runs on a thread of its own, and the
main thread draws what the last finished hour left, without waiting for the next one.

## The Problem

Today the simulation runs inside the frame. The time manager turns real time into game hours, and each frame runs
the hours due (a few at most), every hourly and daily system included, before Unity renders. So a frame takes the
simulation's time plus the presentation's:

- In a late-game world war, one game hour costs around 10 ms on a test save with thousands of units, spread over
  dozens of systems with no single hot spot left.
- At a fast speed (tens of hours a second) that is most of every second: the frame rate falls to 20-30 although the
  map, the UI and the GPU need a few milliseconds.
- Making each system cheaper helps, and has been done (change-driven work, cheaper lookups, scripted triggers
  answered natively, a path heuristic), but the cost grows with the number of units and the game must not cap
  them. A baseline that can only be made so cheap still decides the frame rate.

Fewer hours per frame at high speed would hide the cost by changing the game. The rule stays: what an hour
simulates never depends on the speed. Speed only decides how many hours are run per real second.

## The Solution

One simulation thread runs the hours: everything the hourly and daily ticks do today, in the same order, on one
thread, so results stay deterministic (lockstep multiplayer, replays, saves). The main thread renders, takes input
and shows state. The two meet at **hour boundaries**, the only moments the game state is complete and consistent.

### Who owns what

- **Simulation thread:** all game state, between hour boundaries. Systems, the command queue's execution,
  scripted content, the AI, the session recorder.
- **Main thread:** Unity objects (textures, meshes, materials, UI), input, the camera, presentation state.
- **Neither reads the other's mutable state** outside an agreed hand-off.

### Three ways presentation reaches the game state

1. **Published views (every frame).** What presentation reads every frame is published by the simulation at the
   end of each hour, into a buffer the main thread owns until the next publish: province owners and controllers
   (the existing double-buffered province snapshot is the model), unit positions and counter contents, battles,
   the date, top-bar figures. The main thread swaps to the newest complete view at frame start, never a half-done
   hour. A view is built from what changed that hour, not by copying everything.
2. **Hand-offs (presentation work the simulation triggers).** Today simulation code marks counters dirty, refreshes
   a map mode or writes a texture in a synchronous hook. Those become messages posted to the main thread and run
   there, in order, after the view that caused them is swapped in. The engine's event bus becomes this channel:
   events emitted during an hour are delivered with that hour's view.
3. **Pauses (rare, on demand).** Some reads can't be published ahead: a tooltip worked out on hover, a panel that
   evaluates scripted triggers, a save, the debug bridge. The main thread asks the simulation to stop at the next
   hour boundary, reads (or runs commands) with the state complete and still, and lets it go. Panels refresh at a
   human rate, so this happens a few times a second at most, and only while such a panel is open.

### Presentation is immediate, the simulation may be an hour late

What the player does shows at once: a drawn plan's line, a selection, a pressed button's state, an opened
window. None of that waits for the simulation. What the simulation makes of it (units marching to the plan) may
follow at the next hour boundary. So the drawing side owns what it draws and updates it in the frame of the
input, from the player's intent, and the command carries the same intent to the simulation; the UI never draws
by waiting for a command's result to come back in a view.

### Commands

Player commands are queued by the main thread and executed by the simulation thread at the next hour boundary,
before that hour runs. This is the lockstep model's order already (multiplayer executes commands at a tick, not
mid-hour); single player gets the same rule. A command's result is seen in the next published view, a frame or
two later. A UI that needs an answer at once (validation: may this be done) asks during a pause, or reads
published state.

### Speed

The time manager on the simulation thread keeps the same fixed-point accumulator: real time in, game hours out,
at the chosen speed. When it is ahead it sleeps; when the hours cost more than real time allows, the game runs
slower than the speed asks (as other games of the genre do), and the frame rate does not drop. The frame-count cap
on hours per frame goes away: frames no longer run hours.

### Determinism

One thread runs all simulation, in the same order as today, so nothing about the results changes. What changes is
when the main thread sees them: a view is always a whole hour. Parallelism inside the simulation (jobs, Burst) is
a later, separate step: each system that splits its work must still merge it in a fixed order.

## Migration

The move is staged so the game keeps running at every step.

0. **Blocking mode.** The hours run on the simulation thread while the main thread waits for it
   (`TimeManager.ThreadMode`, the debug bridge's `simthread`). Nothing runs at the same time and nothing is gained;
   a simulation call into a main-thread-only API throws with its stack, so the audit is a list of exceptions
   rather than a reading of the code. Window mode starts once a long run in this mode is clean.
   Running only finds the calls on paths that happen to run, one at a time, so the list comes from the thread
   audit (`Tools~/thread-audit`): it reads the compiled assemblies, walks every call reachable from the time
   manager's hour (events and lambdas included) and reports each one that ends in a Unity call not marked thread
   safe, with the chain leading to it. A finding is fixed by posting the presentation call
   (`SimulationThread.PostToMain`, the first form of the hand-off channel: run on the main thread after the
   frame's hours, at once when the simulation is inside the frame) or by taking the Unity call out of the
   simulation's path. An event only presentation listens to is raised through it.
1. **Window mode.** The simulation runs on its thread during the part of the frame that only renders, and the main
   thread joins it before any game code runs. Presentation code is unchanged (it only ever runs while the
   simulation is idle). This proves the thread's plumbing (time manager, commands, events, recorder, Lua, the
   debug bridge), finds every simulation call into main-thread-only APIs (textures, materials, Unity's time and
   random, scene objects), and gains the render time. The first audit found a few dozen such calls, mostly
   "presentation, refresh yourself" calls that become hand-offs.

   As built: two steps in Unity's player loop. The join is the first step of `Initialization`, before input,
   scripts and UI. The start is in `PostLateUpdate` just before `FinishFrameRendering`, after the scripts'
   LateUpdate and the UI's update and repaint. At the join the simulation finishes the hour it is in and leaves
   the hours still due for the next window, so a frame waits for one hour at most and the hours per frame follow
   what fits beside rendering; hours it could not run are not owed beyond one frame's worth (the clock slows).
   Main-thread code that runs inside the window (render callbacks, IMGUI repaint, end-of-frame coroutines) must
   not touch game state: `SimulationThread.AssertIdle` at the command processor and the event bus's delivery
   catches the two obvious ways in. Measured on a late-game save at the top speed, over eight seconds
   in the middle of a run: 48 ms a frame with four hours in each (21 fps) became 13 ms with one hour in each
   (77 fps), at the same 83 game hours per second.
2. **Free running, every reader on pauses** (reordered: this was stage 3, after the views). `ThreadMode.Free`:
   a frame that finds the hours still running does not wait. `SimulationThread.IsStateAvailable` is false in
   it, every per-frame reader of game state checks that first and keeps what it drew last, and the event bus
   delivers in a frame that has the state. A frame that finds the hours done joins, reads as always and starts
   the next hours. Hours run back to back for `FreeSyncSeconds` (20 ms) before the simulation stops at an hour
   for a frame to read. A frame with input the game acts on (`TimeManager.SyncWanted`, the game's predicate,
   asked after the input is read) waits for the hour, so the player's actions stay immediate; the debug bridge
   and saves wait too (`JoinNow`). `SimulationThread.CheckRead()` in central accessors logs any main-thread
   read the guards missed, with its call chain.

   Measured on the same late-game save at the top speed: 13 ms a frame (76 fps) in window mode became 6.5 ms
   (155 fps), at the same 80 game hours per second, and the same days give the same game state as inline.
   A sync interval of 0 (stop after every hour) keeps the frame rate and costs game speed: 67 hours per second,
   the simulation idle between each hour and the next frame's start. A handler that must read outside a
   guarded place (a hover preview) calls `TimeManager.JoinNow()` first and waits for the hour.
3. **Published views, where they pay.** A reader whose skipped frames show, or whose reads cost the simulation
   too much waiting, gets a view published at the hour instead.
4. **Parallel systems.** Separately: systems whose work splits cleanly (supply, combat per battle, path searches,
   trigger evaluation per country) use jobs with a fixed merge order.

## Checked Before Building

Measured in the editor on a thread of our own, not assumed:

- **Jobs can be scheduled and completed from the simulation thread.** Stage 4 can use Unity's job system.
- **`Allocator.Temp` cannot be used there** (main thread and job workers only), and Unity exposes no scope that
  allows it. Simulation code takes scratch memory from `TempMemory` instead: `Allocator.Temp` on the main thread,
  a rewindable block of the simulation thread's own there, taken back after each piece of work. A method that
  returns an array made with its caller's allocator uses `CollectionHelper.CreateNativeArray`.
- **`Time.*`, `UnityEngine.Random`, `Camera.main` and object searches throw there.** The event bus stamped events
  with `Time.time`; it uses its own clock now. `Debug.Log`, a null check on a ScriptableObject and
  `Application.dataPath` work.
- **A new thread does not take the main thread's culture.** The simulation thread copies it, or number and text
  formatting could differ between the modes.

## Open Points

- **Commands return their result at once today**, and UI code uses it (the message, whether it went through).
  Until free running they still can (the simulation is idle whenever UI code runs). Free running needs each such
  caller to validate first (against published state or in a pause) and take the outcome from the next view; AI
  commands, submitted on the simulation thread inside the hour, keep executing at once.
- **A pause must not block the main thread** for the rest of an hour, or the frame waits on the simulation
  again. The request is posted; the simulation parks at the next boundary; the reads run in the first frame
  that finds it parked. Only a save and the debug bridge wait.
- **The missing check is on the live state itself**: its accessors assert that the main thread is not reading
  while the simulation runs. Without it stage 3 depends on having found every reader by reading code.
- **Systems driven by queued events** (a system that advances on the bus's monthly tick event) run on the main
  thread once the bus is the hand-off channel. They move to the time manager's synchronous ticks first.
- **A posted event arrives after the frame's remaining hours.** A handler that used to stop the clock at once
  (a window that pauses the game when it opens) no longer does; a stop that matters to the game is the
  simulation's own decision, made in the hour.
- **Simulation code that computes what is drawn** (line geometry from the heightmap texture and scene
  transforms, inside the hour) is neither a hand-off nor a view yet: the drawing part moves out of the hour,
  or reads map data kept off Unity's objects.
- **Lifecycle**: an exception in an hour must reach the log and not end the thread silently; the thread ends
  with play mode and before a domain reload; a paused editor parks it; loading a save stops it first.
- **Garbage collection stops every thread.** Garbage made by the simulation still shows as frame spikes, so the
  allocation work in the hot paths stays worth doing.

## Anti-Patterns

- **Locks around game state.** Locking each read makes both threads wait on each other and hides the ownership
  rule; a profile shows waiting instead of work. Hand off whole hours instead.
- **Copying everything every hour.** A full copy of the game state per hour costs as much as a slow system. Views
  are built from what changed.
- **Reading live state "just this once" from presentation.** It works until the simulation runs at the same
  moment. Every read goes through a view, a hand-off or a pause.
- **Simulation calling into presentation.** A hook that redraws a texture inside the hour ties the hour to the main
  thread. Post it.
- **Changing the hour to make it fit.** Fewer AI passes or coarser rules at high speed make speed change the game.

## Trade-offs

**Benefits**
- Frame rate follows the presentation's cost; a huge war slows the game clock, not the frames.
- One simulation core is used fully; the main thread is free for a richer map.
- The ownership rule (simulation state vs presentation state) becomes explicit and checkable.

**Costs**
- Presentation lags the simulation by up to a frame (it shows the last whole hour).
- Commands take effect at the next hour boundary instead of at once.
- Every per-frame reader needs a published view, and every simulation-to-presentation call a hand-off: work in
  each system that has them.
- Bugs of the new kind (a read outside the rule) are timing-dependent; the window mode and debug checks (the
  simulation thread asserting it is not on the main thread, views asserting they are read on it) are what keep
  them findable.

## Summary

1. The simulation runs whole hours on its own thread, in today's order: results don't change.
2. The main thread draws the last published hour and never waits for the next one.
3. Presentation reads game state through published views (per frame), hand-offs (simulation-triggered) or pauses
   (on demand); nothing else.
4. Commands execute at hour boundaries on the simulation thread.
5. Speed sets the hours per second; when the hours cost more, the clock slows, not the frames.
6. Migrate in stages: window mode, published views, free running, then jobs inside systems.

## Related Patterns

- Time system: the accumulator, layered tick frequencies.
- Double-buffered province snapshot: the first published view.
- Event bus: frame-coherent batching, becomes the hand-off channel.
- Command system and multiplayer lockstep: commands at tick boundaries.
- Performance architecture: change-driven work, which keeps views cheap to build.
