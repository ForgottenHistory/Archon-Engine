# Map models: animated glTF figures on the map

**Date:** 2026-12-09
**Area:** Engine (`Map.Rendering.Models`, `Shaders/MapModel.shader`)

## What

A new mechanism for 3D figures standing on the map: a game converts its models to glTF and writes entity definitions (model, states with weighted clip options, attachments on joints); `MapModelRenderer` draws them instanced with GPU skinning from a baked bone texture, runs their states and hangs attachments on their joints. See `Docs/Engine/map-models.md`.

## Decisions

- **glTF, read by our own small reader** rather than a package: the engine reads a known subset (one buffer, tight accessors), and the files stay open in Blender and other viewers.
- **Bones baked into a texture, one row per frame**: an instance's pose is one row index, so hundreds of animated figures are one draw per model and material, with no per-figure `SkinnedMeshRenderer` or animator. Nearest frame, no interpolation (clips are sampled at 30 fps).
- **States on the CPU, presentation time**: picking variants, ends of non-looping clips and attachments' states are cheap per figure and need no GPU work.

## Lessons

- **Draped map overlays draw with `ZTest Always`** (borders, rivers, line layers), so a 3D object in the opaque queue is painted over by every line that crosses it, which looks like the object is see-through. Draw it after them (queue 2935), still depth-testing against the terrain.
- A dithered zoom fade reads as transparency when the camera sits inside its band: keep the band narrow.
- A skeleton can carry joints no vertex uses with an all-zero inverse bind matrix (their pose comes only from animations); a converter has to give them a rest pose (the parent's) before inverting.
