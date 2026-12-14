# Map models torn on sloping land (ground stream)
**Date**: 2026-12-14
**Session**: 1
**Status**: ✅ Complete
**Priority**: High

---

## Session Goal

Animated map models (a unit figure) looked torn apart on sloping land and clean on flat land.

---

## Ground stream (uv3) always written

**Cause:** `Archon/MapModel` reads uv3 for every vertex: the vertex's ground point, so each part of a static model (a town's houses) stands on its own terrain height. `MapModel.BuildMesh` wrote uv3 only for models with a `_GROUND` attribute. A figure has none, and the shader was then handed other data for it, so each vertex sampled the terrain height somewhere else. On flat land every sample is the same height and nothing shows; on a slope every vertex is lifted differently. That is why figures on plains looked right and those in mountains did not.

**Fix:** `Scripts/Map/Rendering/Models/MapModel.cs` always writes uv3 (zeros without `_GROUND`: the anchor). Comment in `Shaders/MapModel.shader` updated.

**Checked:** the same figure on hilly ground, same camera, before and after: torn sleeves and face before, clean after.

---

## Files

- `Scripts/Map/Rendering/Models/MapModel.cs`, `Shaders/MapModel.shader`: uv3 always written.

---

## Lessons

1. **An optional vertex stream is a trap.** If a shader reads a stream, the mesh writes it. Worth a pass over the other instanced shaders for the same pattern.
2. **Test figures where the map is not flat.** Every check was on level ground, so the slope bug stayed hidden. A model check is one figure on a plain and one on a mountainside, idle and marching.
