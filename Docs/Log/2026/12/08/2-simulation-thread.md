# The hours moved to a simulation thread

**Date:** 2026-12-08
**Area:** Engine (`SimulationThread`, `TimeManager`, `TempMemory`, `Tools~/thread-audit`)

## What

A game's late-game frame rate at its top speed was 21 fps: the simulation could not keep up, so every frame ran
the cap of four hours at about 12 ms each. The hours now run on their own thread, in four modes of
`TimeManager.ThreadMode` built in order: Blocking (find the main-thread-only calls), Window (hours while the main
thread renders: 76 fps), Free (frames don't wait: 155 fps). Game speed stayed at 80 hours per second throughout,
and the same days give the same save as inline. The reference is `Docs/Engine/simulation-thread.md`.

## Lessons

- **Find thread faults statically, not one per run.** The first runs gave one exception each (`Allocator.Temp`,
  `Application.isPlaying`, `Time.unscaledTime`, `Time.frameCount`). A call-graph walk over the compiled assemblies
  from the hour tick listed all 273 calls in 130 methods at once.
- **`Allocator.Temp` has no off-thread form.** Unity allows it only on the main thread and job workers, and there
  is no C# API for the scope that would allow it elsewhere. A rewindable allocator per thread replaces it; its
  handle changes at every rewind, and `new NativeArray<T>(n, allocator)` rejects custom allocators.
- **A new thread does not inherit the culture.** Number formatting in the simulation changed until the thread
  copied the main thread's.
- **Measure the middle of a run.** A first benchmark timed a whole `advance`, idle frames before and after
  included, and showed 6.0 ms against 4.6 ms. Sampled over eight seconds mid-run, the same case was 48 ms against
  13 ms.
- **The cheap route to frames that don't wait was skipping reads, not publishing views.** The plan had every
  per-frame reader move to a view published at the hour before frames could stop waiting. Letting a frame without
  state keep what it drew last, and making input frames wait for the hour, needed a guard per reader and gave the
  whole gain; the feared loss of game speed did not appear at a 20 ms sync interval.
- **A top-of-method guard is wrong for a reader that also draws** (`Graphics.DrawMesh` every frame): guard the
  rebuild, not the draw.
- **A runtime read check finds what the inventory missed.** A check in a few central accessors reported the
  owner-texture update on its first free-mode run.
- **Don't touch the editor while a benchmark runs.** One measurement (30 fps, 14 hours per second) was an
  artefact of clicks in the editor's console during the run.
- **The thread does not raise game speed.** Parallel work inside systems does, and little of it splits cleanly:
  shared lazy caches and scratch buffers, a pathfinder that is not thread-safe, AI work already staggered by
  country.
- **Rare paths find the Allocator.Temp the audit can't.** Years into a run, a focus reward renamed a province and
  the name lookup (`LocalizationManager.Get`) hashed its key through an `Allocator.Temp` array on the simulation
  thread. Localization now hashes keys without allocating and takes its scratch buffers from `TempMemory`;
  `thread-audit` lists Unity main-thread APIs, not allocators, so a grep for `Allocator.Temp` in code the hours
  reach is the check.
