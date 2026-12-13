# Map Models

Animated 3D figures standing on the map (units, ambient objects), drawn instanced from glTF files.
Code: `Scripts/Map/Rendering/Models/`, shader `Shaders/MapModel.shader`.

## Pieces

| Class | Role |
|---|---|
| `GlbReader` | Minimal binary glTF 2.0 reader: JSON chunk, binary chunk, accessors as flat arrays (tightly packed, in the file's own buffer) |
| `MapModel` | One `.glb` ready to draw: a mesh (one submesh per primitive, bone indices in uv1, weights in uv2), materials, a **bone texture** and the CPU matrices of the joints attachments hang on |
| `MapModelLibrary` | Entity definitions from a JSON5 file; models and textures loaded on first use and shared |
| `MapModelRenderer` | The game's figures (`SetFigures`): runs their states, places attachments, culls, draws |

## Entities

An entity is a model plus behaviour. The file (the game's converter writes it):

```json5
{ entities: { name: {
    model: "path/under/the/file's/folder.glb", scale: 1, default_state: "idle",
    states: { idle: [ { clip, chance, loop, blend, speed, next, propagate: { slot: state } } ] },
    attach: [ { name: slot, joint, entity } ] } } }
```

- A state has options; one is picked by `chance`. A looping clip repeats; a non-looping one ends into `next`, or into a new pick of the same state (so idles vary).
- An attachment is another entity on a joint. It plays its parent's state, or the one the running option's `propagate` names for its slot; an entity without that state plays its default.
- An animation hides an attachment by scaling its joint to nothing: a joint matrix with a determinant near zero is not drawn (nor what hangs on it).

## Bone texture

Each clip is baked at load into rows of an `RGBAFloat` texture (point, linear): row 0 the rest pose, then every frame of every clip. Per bone three texels hold the first three rows of its skin matrix (joint world x inverse bind). The vertex shader skins with `Load`, so a figure's whole pose is **one row index** per instance. Primitives without a skin ride an extra identity bone (the last), placed at their node's rest transform.

The joints attachments use (the library collects them from the entities) are also kept on the CPU per row, to place attached models.

## Axes

glTF is right-handed, Unity left-handed: X is mirrored on load (positions, normals, matrices `S M S`, triangle winding flipped), the usual mapping, so a figure facing glTF +Z faces Unity +Z. glTF UVs run down from the image top: `v = 1 - v`.

## Drawing

- `MapFigure`: key (keeps the animation across `SetFigures`), entity, map pixel, yaw (0 = +Z = map north), scale (world units per model unit, times the entity's scale), state.
- Per frame: CPU culling by viewport and by zoom (`Fade`: screen px per map px, hidden below x, fully shown above y, dithered in between; (0, 0) turns it off; `Opacity` fades every figure at once, for a game that shows them by camera zoom instead), then one `Graphics.DrawMeshInstancedProcedural` per model and material. Per instance: a matrix to anchor-relative world space, the anchor's x/z, the bone row and the fade. The shader stands the anchor on the heightmap (`_HeightmapTexture`, `_HeightScale`, as the map does).
- Lean (`SeenFrom`, degrees above the horizon): a camera looking down more steeply than this on a figure tips the figure back, its top away from the camera, by the difference, about the horizontal axis across the line to the camera. A soldier seen from straight above would show only his helmet; leaned, he shows his front, as Paradox's unit models do. 90 (the default) leaves figures upright; static models standing on their own ground points (towns) keep it.
- Lighting: a fixed light (`_ModelLightDir`, ambient and diffuse in `_ModelLight`) and the map's night (`DayNight.hlsl`).
- Animation runs on real time (presentation), not game time.

## Render queue

**2955**, a material queue (`MapModel.RenderQueue`): after the map's draped overlays (rivers 2890, line layers 2893+, borders 2900+) and the map labels (2950), which draw with `ZTest Always` and would cover anything drawn before them, so no line or name crosses a figure or a town; before markers (2960). The figure depth-tests against the terrain and writes depth. It also comes after the atmosphere (2940): figures are shown close in, where the haze is gone.

## Not yet

Animation blending (`blend` is read, not used), normal and specular maps (in the material's glTF, not drawn), shadows, events (sounds, particles), LODs.
