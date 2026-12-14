using System.Collections.Generic;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Rendering;
using Utils;

namespace Map.Rendering.Models
{
    /// <summary>A figure the game wants on the map: an entity at a map position, playing a state.</summary>
    public struct MapFigure
    {
        /// <summary>Identifies the figure across SetFigures calls, so its animation carries on.</summary>
        public long Key;
        public string Entity;
        /// <summary>Map position in map px (x right, y down: row 0 = top).</summary>
        public Vector2 Pixel;
        /// <summary>Degrees about the up axis; 0 faces the model's own forward (+Z), which is map north.</summary>
        public float Yaw;
        /// <summary>World units per model unit (times the entity's own scale).</summary>
        public float Scale;
        /// <summary>The state to play (idle, move...); the entity's default state when null or unknown.</summary>
        public string State;
    }

    /// <summary>
    /// ENGINE: draws animated 3D figures standing on the map (units, ambient objects), from a MapModelLibrary.
    ///
    /// The game says what stands where (SetFigures); this runs each figure's states: an option is picked by
    /// chance, a looping clip repeats, a non-looping one ends into its next state (or a new pick of the same
    /// state, so idles vary). Attachments play their parent's state, or the one the option's propagate map names
    /// for their slot (an entity without that state plays its default). Attachments ride
    /// their joint's matrix at the frame shown, so a weapon an animation hides by scaling its joint to nothing
    /// is not drawn.
    ///
    /// Drawing: one instanced draw per model and material (Graphics.DrawMeshInstancedProcedural); per instance
    /// a matrix relative to its map anchor, the anchor and the bone texture row. The shader skins from the
    /// model's bone texture and stands the anchor on the heightmap. Figures are culled on the CPU by screen and
    /// by zoom (Fade: screen px per map px, hidden below x, fully shown above y; they dither in between; (0, 0) turns
    /// it off). Opacity fades every figure at once (a game showing them by camera zoom instead). SeenFrom leans figures
    /// back from a camera looking down on them steeply, so they show their fronts.
    /// Animation runs on real time (presentation), not game time.
    /// </summary>
    public sealed class MapModelRenderer : MonoBehaviour
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct Instance
        {
            public Matrix4x4 Local;   // model space to anchor-relative world space
            public Vector2 Anchor;    // world x, z
            public float Row;         // bone texture row
            public float Fade;        // 0..1
        }

        private sealed class Run
        {
            public MapModelEntity Entity;
            public MapModel Model;
            public string Requested;
            public string State;
            public MapModelStateOption Option;
            public MapModelClip Clip;
            public float Start;
            public Run[] Children;
        }

        private sealed class Figure
        {
            public MapFigure Spec;
            public Run Run;
        }

        private static readonly int InstancesId = Shader.PropertyToID("_ModelInstances");
        private static readonly int BoneTexId = Shader.PropertyToID("_BoneTex");
        private static readonly int HeightmapId = Shader.PropertyToID("_HeightmapTexture");
        private static readonly int HeightScaleId = Shader.PropertyToID("_HeightScale");
        private static readonly int MapWorldBoundsId = Shader.PropertyToID("_MapWorldBounds");

        private MapModelLibrary library;
        private Vector3 worldMin, worldSize;
        private int mapWidth, mapHeight;
        private float heightScale = 10f;
        private Texture heightmap;
        private Bounds drawBounds;
        private readonly Dictionary<long, Figure> figures = new Dictionary<long, Figure>();
        private readonly Dictionary<MapModel, List<Instance>> batches = new Dictionary<MapModel, List<Instance>>();
        private readonly Dictionary<MapModel, GraphicsBuffer> buffers = new Dictionary<MapModel, GraphicsBuffer>();
        private readonly Dictionary<MapModel, MaterialPropertyBlock> blocks = new Dictionary<MapModel, MaterialPropertyBlock>();
        private readonly System.Random random = new System.Random(1);
        private readonly HashSet<long> seen = new HashSet<long>();
        private readonly List<long> gone = new List<long>();

        public MapModelLibrary Library => library;
        public bool Visible { get; set; } = true;
        /// <summary>Zoom fade in screen px per map px: hidden below x, fully shown above y.</summary>
        public Vector2 Fade { get; set; } = new Vector2(2f, 3f);
        /// <summary>All figures' opacity (dithered), times each one's zoom fade; 0 draws nothing.</summary>
        public float Opacity { get; set; } = 1f;
        /// <summary>Degrees above the horizon a figure is seen from at most: one the camera looks down on more steeply
        /// leans back, its top away from the camera, by the difference (a camera straight above and 40 here: a 50
        /// degree lean), so a soldier seen from above still shows his front. 90: figures stand upright (static models
        /// such as cities, whose parts stand on their own ground points).</summary>
        public float SeenFrom { get; set; } = 90f;
        public int FigureCount => figures.Count;
        /// <summary>Instances drawn last frame (figures and their attachments).</summary>
        public int DrawnInstances { get; private set; }

        public bool Initialize(MapTextureManager textures, Transform mapPlane, string entitiesFile)
        {
            Dispose();
            if (textures == null || textures.MapWidth <= 0) return false;
            var shader = Shader.Find("Archon/MapModel");
            if (shader == null)
            {
                ArchonLogger.LogError("MapModelRenderer: Archon/MapModel shader not found", "map_rendering");
                return false;
            }
            mapWidth = textures.MapWidth;
            mapHeight = textures.MapHeight;
            heightmap = textures.HeightmapTexture;
            var mr = mapPlane != null ? mapPlane.GetComponent<MeshRenderer>() : null;
            if (mr != null)
            {
                worldMin = mr.bounds.min;
                worldSize = mr.bounds.size;
                heightScale = mr.sharedMaterial != null && mr.sharedMaterial.HasProperty("_HeightScale")
                    ? mr.sharedMaterial.GetFloat("_HeightScale") : 10f;
            }
            else
            {
                worldMin = new Vector3(-5f, 0f, -5f);
                worldSize = new Vector3(10f, 0f, 10f);
            }
            drawBounds = new Bounds(worldMin + worldSize * 0.5f, worldSize + new Vector3(0f, 1000f, 0f));
            library = MapModelLibrary.Load(entitiesFile, shader);
            return true;
        }

        /// <summary>World units per map px (x).</summary>
        public float WorldPerMapPixel => mapWidth > 0 ? worldSize.x / mapWidth : 0.1f;

        /// <summary>Replace the figures. A figure whose key and entity stay keeps its animation.</summary>
        public void SetFigures(IReadOnlyList<MapFigure> list)
        {
            seen.Clear();
            for (int i = 0; i < list.Count; i++)
            {
                var spec = list[i];
                seen.Add(spec.Key);
                if (figures.TryGetValue(spec.Key, out var f) && f.Spec.Entity == spec.Entity)
                {
                    f.Spec = spec;
                    continue;
                }
                var entity = library?.Entity(spec.Entity);
                if (entity == null)
                {
                    figures.Remove(spec.Key);
                    continue;
                }
                figures[spec.Key] = new Figure { Spec = spec, Run = NewRun(entity, 0) };
            }
            gone.Clear();
            foreach (var k in figures.Keys) if (!seen.Contains(k)) gone.Add(k);
            foreach (var k in gone) figures.Remove(k);
        }

        private Run NewRun(MapModelEntity entity, int depth)
        {
            var run = new Run { Entity = entity, Model = library.Model(entity) };
            if (depth < 4 && entity.Attach.Length > 0)
            {
                run.Children = new Run[entity.Attach.Length];
                for (int i = 0; i < entity.Attach.Length; i++)
                {
                    var child = library.Entity(entity.Attach[i].Entity);
                    if (child != null) run.Children[i] = NewRun(child, depth + 1);
                }
            }
            return run;
        }

        private void Pick(Run run, string state, float now)
        {
            var states = run.Entity.States;
            if (state == null || !states.TryGetValue(state, out var options))
            {
                state = run.Entity.DefaultState;
                if (state == null || !states.TryGetValue(state, out options)) options = null;
            }
            run.State = state;
            run.Start = now;
            run.Option = null;
            run.Clip = null;
            if (options == null || options.Length == 0 || run.Model == null) return;
            float total = 0f;
            foreach (var o in options) total += Mathf.Max(o.Chance, 0f);
            float r = (float)random.NextDouble() * total;
            MapModelStateOption pick = options[options.Length - 1];
            foreach (var o in options)
            {
                r -= Mathf.Max(o.Chance, 0f);
                if (r <= 0f) { pick = o; break; }
            }
            run.Option = pick;
            run.Clip = run.Model.Clip(pick.Clip);
        }

        /// <summary>Advance a run to now; returns the bone texture row to show.</summary>
        private int Advance(Run run, string requested, float now)
        {
            if (run.Requested != requested || run.State == null)
            {
                run.Requested = requested;
                Pick(run, requested, now);
            }
            if (run.Clip == null) return 0;
            float speed = Mathf.Max(run.Option.Speed, 0.01f);
            float elapsed = (now - run.Start) * speed;
            if (!run.Option.Loop && elapsed >= run.Clip.Duration)
            {
                Pick(run, run.Option.Next ?? run.State, now);
                if (run.Clip == null) return 0;
                elapsed = 0f;
            }
            int frame = (int)(elapsed * run.Clip.Fps);
            frame = run.Option.Loop ? frame % run.Clip.Frames : Mathf.Min(frame, run.Clip.Frames - 1);
            return run.Clip.StartRow + frame;
        }

        private void Emit(Run run, string requested, Matrix4x4 local, Vector2 anchor, float fade, float now)
        {
            int row = Advance(run, requested, now);
            if (run.Model != null)
            {
                if (!batches.TryGetValue(run.Model, out var list)) batches[run.Model] = list = new List<Instance>();
                list.Add(new Instance { Local = local, Anchor = anchor, Row = row, Fade = fade });
            }
            if (run.Children == null || run.Model == null) return;
            var attach = run.Entity.Attach;
            for (int i = 0; i < run.Children.Length; i++)
            {
                var child = run.Children[i];
                if (child == null || !run.Model.JointMatrix(attach[i].Joint, row, out var joint)) continue;
                if (Mathf.Abs(joint.determinant) < 1e-9f) continue; // hidden by its joint's scale
                // an attachment plays its parent's state (a rider moves with its horse) unless the option says otherwise
                string childState = run.Option != null && run.Option.Propagate.TryGetValue(attach[i].Slot, out var s) ? s : run.State;
                var m = local * joint * Matrix4x4.Scale(Vector3.one * child.Entity.Scale);
                Emit(child, childState, m, anchor, fade, now);
            }
        }

        private void LateUpdate()
        {
            DrawnInstances = 0;
            if (!Visible || Opacity <= 0f || library == null || figures.Count == 0) return;
            var cam = Camera.main;
            if (cam == null) return;
            foreach (var list in batches.Values) list.Clear();

            float now = Time.unscaledTime;
            float p11 = Mathf.Abs(cam.projectionMatrix[1, 1]);
            float wppX = worldSize.x / mapWidth, wppZ = worldSize.z / mapHeight;
            Vector2 fade = Fade;
            Quaternion lean = SeenFrom < 90f ? Lean(cam) : Quaternion.identity;
            foreach (var f in figures.Values)
            {
                var spec = f.Spec;
                var anchorWorld = new Vector3(worldMin.x + spec.Pixel.x * wppX, 0f, worldMin.z + (mapHeight - spec.Pixel.y) * wppZ);
                var vp = cam.WorldToViewportPoint(Map.CameraControllers.MapWrap.NearView(anchorWorld));
                if (vp.z <= 0f || vp.x < -0.1f || vp.x > 1.1f || vp.y < -0.1f || vp.y > 1.3f) continue;
                float worldPerScreenPx = 2f * Mathf.Max(vp.z, 1e-3f) / (p11 * Screen.height);
                float zoom = wppX / worldPerScreenPx;
                if (zoom < fade.x) continue;
                float a = (fade.y > fade.x ? Mathf.Clamp01((zoom - fade.x) / (fade.y - fade.x)) : 1f) * Mathf.Clamp01(Opacity);
                var turn = Quaternion.Euler(0f, spec.Yaw, 0f);
                turn = lean * turn;
                var local = Matrix4x4.TRS(Vector3.zero, turn, Vector3.one * (spec.Scale * f.Run.Entity.Scale));
                Emit(f.Run, spec.State, local, new Vector2(anchorWorld.x, anchorWorld.z), a, now);
            }

            var bounds = new Vector4(worldMin.x, worldMin.z, worldSize.x, worldSize.z);
            foreach (var kv in batches)
            {
                var model = kv.Key;
                var list = kv.Value;
                if (list.Count == 0 || model.Mesh == null) continue;
                if (!buffers.TryGetValue(model, out var buffer) || buffer.count < list.Count)
                {
                    buffer?.Release();
                    buffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, Mathf.NextPowerOfTwo(Mathf.Max(list.Count, 16)),
                                                Marshal.SizeOf<Instance>());
                    buffers[model] = buffer;
                }
                buffer.SetData(list, 0, 0, list.Count);
                if (!blocks.TryGetValue(model, out var block)) blocks[model] = block = new MaterialPropertyBlock();
                block.SetBuffer(InstancesId, buffer);
                block.SetTexture(BoneTexId, model.BoneTexture);
                if (heightmap != null) block.SetTexture(HeightmapId, heightmap);
                block.SetFloat(HeightScaleId, heightScale);
                block.SetVector(MapWorldBoundsId, bounds);
                for (int s = 0; s < model.Materials.Length; s++)
                    Graphics.DrawMeshInstancedProcedural(model.Mesh, s, model.Materials[s], drawBounds, list.Count, block,
                                                         ShadowCastingMode.Off, false, gameObject.layer);
                DrawnInstances += list.Count;
            }
        }

        /// <summary>The figures' lean (SeenFrom), one for the whole view: about the horizontal axis across the camera's
        /// line of sight, their up axis tipped away from the camera (towards the top of the screen) by how much more
        /// steeply than SeenFrom the camera looks down. From the view's direction, not from where each figure stands
        /// under the camera: close in the camera is almost overhead, and the direction from a figure to it swings
        /// right round as the figure crosses the point below the camera (figures fell over as the view moved).</summary>
        private Quaternion Lean(Camera cam)
        {
            Vector3 forward = cam.transform.forward, top = cam.transform.up;
            // away from the camera along the ground: the view's forward and the screen's up both point there for a
            // camera looking down, and never vanish together
            var away = new Vector3(forward.x + top.x, 0f, forward.z + top.z);
            if (away.sqrMagnitude < 1e-10f) return Quaternion.identity;
            float elevation = Mathf.Asin(Mathf.Clamp(-forward.y, -1f, 1f)) * Mathf.Rad2Deg;
            float lean = Mathf.Clamp(elevation - SeenFrom, 0f, 89f) * Mathf.Deg2Rad;
            if (lean <= 0f) return Quaternion.identity;
            Vector3 up = Vector3.up * Mathf.Cos(lean) + away.normalized * Mathf.Sin(lean);
            return Quaternion.FromToRotation(Vector3.up, up);
        }

        private void Dispose()
        {
            foreach (var b in buffers.Values) b?.Release();
            buffers.Clear();
            batches.Clear();
            blocks.Clear();
            figures.Clear();
            library?.Dispose();
            library = null;
        }

        private void OnDestroy() => Dispose();
    }
}
