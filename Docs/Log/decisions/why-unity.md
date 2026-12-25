People ask why Archon is built on Unity rather than in C++ or Rust.
Grand strategy is heavy on simulation, and Clausewitz, the engine everyone compares to, is custom.

The short answer is that a custom engine means building a general game engine before you can start on the grand strategy one. You need a renderer, a UI framework, an editor, asset import, audio, input, networking and builds for every platform. Libraries cover some of it, but then you're the one gluing them together and keeping them working. The UI alone would be a huge project, since a grand strategy game is about half UI. Unity has all of that already, so the time goes to the parts it doesn't have: the deterministic simulation, the map, AI, diplomacy and modding.

## What about performance?

Most of the performance problems so far had nothing to do with the language or the engine. It's about the same every time: the first version of something runs badly, we profile it, and it turns out to be running far more often than it needs to. Then we cache it, update only what changed, or run it less often. Written in C++, it would have been the same mistake, just running a bit faster.

When raw speed does matter, Unity can get close to native. Burst compiles through LLVM, just like Clang and Rust. The catch is that the data has to be laid out for it, in flat unmanaged arrays rather than classes and dictionaries. That can be a lot of work, but it pays off: decaying 610k opinion modifiers went from 26 ms to 3 ms once the storage was flattened and a Burst job could process it ([the decision](diplomacy-flat-storage-architecture.md)). Fast C++ needs much the same care with its data.

We use Burst, Jobs and native collections, but not the Entities package. Provinces and countries are mostly fixed sets with stable IDs, so an array indexed by ID already gives us the memory layout an ECS would.

## What we give up

A custom engine would have real advantages. Threading would be simpler, there would be no garbage collector to work around, and the renderer could be built for exactly one kind of game. All code would compile to native without being restructured for Burst first. And nobody else's bugs, upgrades or licensing would be our problem.

We do feel some of that. Most of Unity's API only works on the main thread, which made it a good deal harder to move the simulation to its own thread. It worked out though. So far, Unity's limits have cost us effort, but they haven't stopped us.

## When we'd change our minds

It would take profiling that keeps pointing at code which already does as little work as possible, on well laid out data, and is still too slow with Burst. Even then, moving that code to a native library and keeping Unity for everything else would come first. Unity's licensing or direction going somewhere we can't follow would be the other reason.

If a full port ever did make sense, it should wait until the systems are settled. By then we'd know what the design is and which parts actually need the speed. The simulation is deterministic, so we could also run both versions from the same start with the same commands and compare them day by day.

Until then, it's enough to keep Unity's API out of simulation code where that's practical, and to keep the split between ENGINE and GAME clean. Both are worth doing anyway. Beyond that, we'd rather work on grand strategy than chase hypothetical perfection.
