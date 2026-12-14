# Unit figure: holes, the weapon grip, torn on slopes
**Date**: 2026-12-14
**Session**: 1
**Status**: ⚠️ Partial (attack and defend not yet looked at in game; a battle's two figures still stand too close)
**Priority**: High

---

## Session Goal

The army figure on the map (`roman_foot`) had holes, did not hold its pilum, and looked crumpled on parts of the map. Three separate causes, three fixes.

---

## 1. Holes in the model

**Cause:** the Meshy body arrives split at its UV seams. The old build decimated it without welding first, which shredded it: 3,739 loose islands, 11,112 open edges.

**Fix:** `Tools/blender/hegemon_unit_meshy.py` `_import_welded`: weld (remove doubles 1e-5), validate, no decimation. Body 9,622 verts / 20,000 tris, 0 open edges; the assembled figure is checked for open edges at every build.

The engine's rendering was read (MapModel shader, MapModel.cs, GlbReader.cs, MapModelRenderer.cs) and was not the cause of the holes.

## 2. The pilum not in his hand

**Cause:** the body comes with relaxed, open hands. Nothing closed them; the shaft was parented to the hand bone and passed beside or through the fingers.

**What went wrong on the way (four attempts):**
1. Fingers folded flat about three knuckle lines, grip point fixed by hand. A flat fist has no hollow: the shaft sat at the fingers.
2. Grip point moved to the middle of the folded fingers' bounding box. The shaft then ran through the fingers. Declared fixed from small renders; it was not.
3. The hand cut off at the wrist and a generated fist (tubes and a rounded box) put in its place. Measured correct, but read as a second hand stuck on the arm: flat colour, a visible stump.
4. The body's own hand closed round the shaft (kept).

**Fix (`close_hands`):**
- The hand's frame from its own geometry: down the hand, across to the thumb, out of its back (the fingers' slab, not the whole hand's, which is tilted 27 degrees by the thumb).
- The hand's faces subdivided (140 to about 1,000 verts a hand) so it can bend.
- The thumb found by connectivity: what stands apart from the fingers past 58 mm from the wrist. A coordinate box does not find it (the first guess cut through the forefinger).
- Fingers bent round a bar lying under their bases, as a bend deformer: the palm side stays on the bar's surface, so it cannot pass through. Thickness from the vertex normal (palm side to back).
- The thumb led on its own path: straight to the bar's underside, then round it, beside the forefinger.
- `GRIP` (centre, shaft, back, down) comes out of the same construction, so the gear bone is in the hollow by definition.

**The check that settled it (`check_grip`):** samples every triangle near the grip and reports the nearest the hand comes to the shaft's axis and how far round the shaft the hand closes. The build raises if the hand is cut or open. Result: 14.4 mm (R) and 14.7 mm (L) against a 14 mm shaft, closed 360 degrees. Attempt 1's geometry fails this check at once (5.7 mm).

## 3. Figures torn like cardboard on sloping land (engine)

**Cause:** `Archon/MapModel` reads uv3 for every vertex: the vertex's ground point, so each part of a static model (a town's houses) stands on its own terrain height. `MapModel.BuildMesh` wrote uv3 only for models with a `_GROUND` attribute. A figure has none, and the shader was then handed other data for it, so each vertex sampled the terrain height somewhere else. On flat land every sample is the same height and nothing shows; on a slope every vertex is lifted differently. That is why Rome looked right and the Alps did not.

**Fix:** `Scripts/Map/Rendering/Models/MapModel.cs` always writes uv3 (zeros without `_GROUND`: the anchor). Comment in `Shaders/MapModel.shader` updated.

**Checked:** the same army in province 1962 (Etruscan hills), same camera, before and after: torn sleeves and face before, clean after.

---

## Files

- `Tools/blender/hegemon_unit_meshy.py` (game): rewritten. Welded import, rig from a joint table, auto weights limited to 4, `close_hands`, `check_grip`, poses by a small IK solver, 2048 atlas, export.
- `Tools/models/units/roman_foot.glb`, `roman_foot.png` (game): rebuilt, 26,583 tris, 21 joints, clips idle, idle_look, move, attack, defend.
- `Tools/blender/hegemon_units_nanogpt.blend` (game): saved over with the rebuilt scene; the old figure and `old_rig` are no longer in it.
- `Scripts/Map/Rendering/Models/MapModel.cs`, `Shaders/MapModel.shader` (engine): uv3 always written.

## Not done

- Attack and defend seen in Blender only (12 directions each), not yet in a battle in game.
- A battle's two figures stand 6 map px apart (`SideGap` in `HegemonUnitModels.cs`), about 1.7 m at the figures' scale, while a thrust reaches about 1.6 m and a shield stands 0.5 m forward: they overlap. Same-side neighbours are spread along the same axis. The gap should come from the figure's scale in metres.

---

## Workflow: getting it right sooner

1. **Measure before looking.** A grip, a hole, a foot on the ground are geometric facts. Write the check first (`check_grip`, open edges), make the build fail on it, and only then render. Attempts 1 and 2 were judged by eye from small renders and both were wrong.
2. **Look at the source before designing the fix.** Twelve close renders of the open hand and a connectivity count showed at once what the hand was (separate thumb, short fingers). That took one step and came after three attempts instead of before the first.
3. **Fix what is there before replacing it.** Replacing the hand was faster to make correct by the numbers and wrong for the figure. Replacement of a generated asset's part is a decision for the user.
4. **Close-ups at the size of the problem.** Review renders framed on the hand (0.2 to 0.3 m across), from all round and along the shaft, for every clip. A whole-figure render cannot show a grip.
5. **Test figures where the map is not flat.** Every in-game check was at Rome, on level ground, so the slope bug stayed hidden. A model check is one figure on a plain and one on a mountainside, idle and marching.
6. **An optional vertex stream is a trap.** If a shader reads a stream, the mesh writes it. Worth a pass over the other instanced shaders for the same pattern.
7. **Say what was not checked.** "Fixed" was claimed twice on the grip without the evidence. Report the measurement and the views looked at, and name what is still unseen.
