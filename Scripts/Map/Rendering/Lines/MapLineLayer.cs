using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Map.Rendering.Border;
using UnityEngine;

namespace Map.Rendering.Lines
{
    /// <summary>One line of a MapLineLayer: a polyline in map pixels (x right, y down) and its line class.</summary>
    public struct MapLine
    {
        public Vector2[] Points;
        /// <summary>A line class of the visual style file's "borders" section (texture, width, tile, color, fade, order).</summary>
        public string ClassName;
    }

    /// <summary>
    /// ENGINE: draws lines the GAME supplies (railways, roads, trade routes, supply lines) on the map, with the mesh
    /// border pipeline: each line a strip draped on the terrain, styled by its line class in the visual style file
    /// (the "borders" section takes any class name). The game owns the geometry and decides when it changes; the
    /// layer rebuilds its meshes on SetLines and restyles when the style file reloads.
    ///
    /// Usage (GAME): add the component once the map exists, Initialize with the engine's texture manager and map plane,
    /// then SetLines whenever the lines change (not every frame: a rebuild costs about 1 ms per 1,000 short lines).
    /// A big network that changes during play uses SetLinesInBackground instead: the lines and their geometry are worked
    /// out on a worker thread and only the map squares that changed are uploaded, so no frame waits for the rebuild.
    /// Lines draw after rivers (2890) and before borders (2900+) unless a render queue is given; each line class takes
    /// one queue step above it, in style order. A second layer on a higher queue draws on top (an overlay).
    /// Junction caps are off by default: a textured line (track, road) overlaps at its ends instead of fanning.
    /// </summary>
    public sealed class MapLineLayer : MonoBehaviour
    {
        public const int DefaultQueue = 2893; // rivers 2890, borders 2900+: room for a few classes in between

        BorderMeshGenerator generator;
        BorderMeshRenderer meshRenderer;
        Transform mapPlane;
        int mapWidth, mapHeight;
        int appliedStyleVersion = -1;
        bool junctionCaps;
        readonly List<string> classNames = new List<string>();

        public bool IsInitialized => meshRenderer != null;

        /// <summary>Lines in the current meshes.</summary>
        public int LineCount { get; private set; }

        /// <summary>Set up on the map: its size in pixels, its plane, the heightmap the strips drape on.</summary>
        public bool Initialize(MapTextureManager textureManager, Transform mapPlaneTransform,
                               int renderQueue = DefaultQueue, bool withJunctionCaps = false)
        {
            Dispose();
            if (textureManager == null || mapPlaneTransform == null) return false;
            mapPlane = mapPlaneTransform;
            mapWidth = textureManager.MapWidth;
            mapHeight = textureManager.MapHeight;
            junctionCaps = withJunctionCaps;
            meshRenderer = new BorderMeshRenderer(renderQueue);
            var mr = mapPlane.GetComponent<MeshRenderer>();
            if (mr != null)
            {
                meshRenderer.SetMapWorldBounds(mr.bounds.min, mr.bounds.size);
                float heightScale = mr.sharedMaterial != null && mr.sharedMaterial.HasProperty("_HeightScale")
                    ? mr.sharedMaterial.GetFloat("_HeightScale") : 10f;
                if (textureManager.HeightmapTexture != null)
                    meshRenderer.SetHeightmapParams(textureManager.HeightmapTexture, heightScale);
            }
            return true;
        }

        /// <summary>Replace every line (rebuilds the meshes). Lines with fewer than two points are skipped.</summary>
        public void SetLines(IReadOnlyList<MapLine> lines)
        {
            if (meshRenderer == null) return;
            Abandon();
            generator?.Dispose();
            generator = new BorderMeshGenerator(mapWidth, mapHeight, mapPlane);
            classNames.Clear();
            var classIds = new Dictionary<string, int>();
            var arcs = new List<(BorderArc, int)>(lines.Count);
            foreach (var line in lines)
            {
                if (line.Points == null || line.Points.Length < 2 || string.IsNullOrEmpty(line.ClassName)) continue;
                if (!classIds.TryGetValue(line.ClassName, out int id))
                {
                    id = classNames.Count;
                    classIds[line.ClassName] = id;
                    classNames.Add(line.ClassName);
                }
                arcs.Add((new BorderArc { Points = line.Points }, id));
            }
            LineCount = arcs.Count;
            generator.GenerateMeshes(arcs, classNames, log: false, junctionCaps: junctionCaps);
            ApplyStyle();
        }

        // --- in the background ----------------------------------------------------------------------------------

        sealed class Work { public BorderMeshGenerator.LineUpdate Update; public int Lines; }

        // side of a square in map pixels: wide enough that a whole map of lines stays some dozens of draw calls
        const float BackgroundSquare = 1536f;

        Task<Work> work;                    // the rebuild under way (null: none)
        bool inBackground;                  // the generator keeps its chunks from one update to the next

        /// <summary>A background rebuild is under way: SetLinesInBackground waits for the next call.</summary>
        public bool IsBusy => work != null;

        /// <summary>
        /// Replace every line without holding up a frame. MAKE gives the lines; it runs on a worker thread, so it may read
        /// only what nobody changes until IsBusy is false again, and no Unity objects. The lines on the map stay as they
        /// are until the new ones are ready, some frames later. False (and nothing done) while a rebuild is under way:
        /// ask again when IsBusy is false.
        /// </summary>
        public bool SetLinesInBackground(Func<IReadOnlyList<MapLine>> make)
        {
            if (meshRenderer == null || work != null) return false;
            if (!inBackground)
            {
                generator?.Dispose();
                generator = new BorderMeshGenerator(mapWidth, mapHeight, mapPlane, BackgroundSquare);
                classNames.Clear();
                inBackground = true;
            }
            var into = generator;
            var names = new List<string>(classNames);       // ids stay as they were; new classes come after
            bool caps = junctionCaps;
            work = Task.Run(() =>
            {
                var lines = make();
                var ids = new Dictionary<string, int>();
                for (int i = 0; i < names.Count; i++) ids[names[i]] = i;
                var arcs = new List<(BorderArc, int)>(lines.Count);
                foreach (var line in lines)
                {
                    if (line.Points == null || line.Points.Length < 2 || string.IsNullOrEmpty(line.ClassName)) continue;
                    if (!ids.TryGetValue(line.ClassName, out int id))
                    {
                        ids[line.ClassName] = id = names.Count;
                        names.Add(line.ClassName);
                    }
                    arcs.Add((new BorderArc { Points = line.Points }, id));
                }
                return new Work { Update = into.PrepareLines(arcs, caps), Lines = arcs.Count };
            });
            workNames = names;
            return true;
        }

        List<string> workNames;

        /// <summary>The finished rebuild's changed squares uploaded.</summary>
        void TakeWork()
        {
            var done = work;
            work = null;
            if (done.IsFaulted)
            {
                ArchonLogger.LogError($"MapLineLayer: the lines could not be rebuilt - {done.Exception?.GetBaseException()}", "map_rendering");
                return;
            }
            classNames.Clear();
            classNames.AddRange(workNames);
            LineCount = done.Result.Lines;
            if (done.Result.Update.Changed == 0) return;
            generator.ApplyLines(done.Result.Update);
            ApplyStyle();
        }

        /// <summary>Waits for a rebuild under way and drops it (the layer is set another way, or goes).</summary>
        void Abandon()
        {
            inBackground = false;
            if (work == null) return;
            try { work.Wait(); } catch { /* it is dropped anyway */ }
            work = null;
        }

        void ApplyStyle()
        {
            if (generator == null || meshRenderer == null) return;
            meshRenderer.SetMeshes(generator.Meshes, generator.MeshClassIds, classNames);
            appliedStyleVersion = BorderClassStyles.Version;
        }

        float terrainBaseEdge = float.NaN;
        MeshRenderer plane;

        void LateUpdate()
        {
            if (meshRenderer == null || generator == null) return;
            if (work != null && work.IsCompleted) TakeWork();
            if (appliedStyleVersion != BorderClassStyles.Version) ApplyStyle(); // style file reloaded
            // the terrain's tessellation: lines stay above its flat stretches (BorderMeshCore TerrainSurfaceCeiling)
            if (plane == null && mapPlane != null) plane = mapPlane.GetComponent<MeshRenderer>();
            if (float.IsNaN(terrainBaseEdge)) terrainBaseEdge = BorderMeshRenderer.BaseEdgeLength(plane);
            meshRenderer.SetTerrainTessellation(BorderMeshRenderer.TerrainTessellationOf(plane, terrainBaseEdge));
            meshRenderer.RenderBorders();
        }

        void Dispose()
        {
            Abandon();
            generator?.Dispose();
            meshRenderer?.Dispose();
            generator = null;
            meshRenderer = null;
            LineCount = 0;
        }

        void OnDestroy() => Dispose();
    }
}
