using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using Utils;

namespace Map.Rendering.Markers
{
    /// <summary>One sprite pinned to a map position (city seals, ports, sites): drawn upright, facing the camera.</summary>
    public struct MapMarker
    {
        /// <summary>Map position in map px (x right, y down: row 0 = top).</summary>
        public Vector2 Pixel;
        /// <summary>Sprite rect in the atlas, atlas px (row 0 = top).</summary>
        public Rect AtlasRect;
        /// <summary>The sprite point that sits on the map position, sprite px from its top-left.</summary>
        public Vector2 Pivot;
        /// <summary>Screen px per atlas px at the reference zoom (see MapMarkerRenderer.Growth).</summary>
        public float Scale;
        /// <summary>Zoom fade in screen px per map px: hidden below x, fully shown above y. y &lt;= x: always shown.</summary>
        public Vector2 Fade;
    }

    /// <summary>
    /// ENGINE: draws map markers (sprites from one atlas) in a single draw call. Each marker stands on the
    /// heightmap at its map position, faces the camera, and keeps a screen size (screen px per atlas px), growing
    /// a little when zoomed in (Growth); markers fade in by zoom (MapMarker.Fade), so a game can show great
    /// places from far out and small ones only up close. Markers are drawn far to near (north first).
    /// The game owns what the markers are and their art; call SetMarkers again when they change.
    /// </summary>
    public sealed class MapMarkerRenderer : MonoBehaviour
    {
        private const int RenderQueue = 2960;   // over the map labels (Transparent-50)

        private static readonly int MainTexId = Shader.PropertyToID("_MainTex");
        private static readonly int HeightmapId = Shader.PropertyToID("_HeightmapTexture");
        private static readonly int HeightScaleId = Shader.PropertyToID("_HeightScale");
        private static readonly int MapWorldBoundsId = Shader.PropertyToID("_MapWorldBounds");
        private static readonly int GrowthId = Shader.PropertyToID("_MarkerGrowth");

        private Material material;
        private Mesh mesh;
        private Vector3 worldMin, worldSize;
        private int mapWidth, mapHeight;
        private Vector4 growth = new Vector4(1f, 0.25f, 0.85f, 1.6f);

        public int Count { get; private set; }
        public bool Visible { get; set; } = true;

        /// <summary>Size change with zoom: scale = clamp((screen px per map px / x) ^ y, z, w).
        /// x = reference zoom, y = exponent (0 = fixed screen size), z/w = smallest/largest factor.</summary>
        public Vector4 Growth
        {
            get => growth;
            set { growth = value; if (material != null) material.SetVector(GrowthId, growth); }
        }

        public bool Initialize(MapTextureManager textures, Transform mapPlane)
        {
            Dispose();
            if (textures == null || textures.MapWidth <= 0) return false;
            var shader = Shader.Find("Archon/MapMarker");
            if (shader == null)
            {
                ArchonLogger.LogError("MapMarkerRenderer: Archon/MapMarker shader not found", "map_rendering");
                return false;
            }
            mapWidth = textures.MapWidth;
            mapHeight = textures.MapHeight;
            material = new Material(shader) { renderQueue = RenderQueue, name = "MapMarkers" };

            var mr = mapPlane != null ? mapPlane.GetComponent<MeshRenderer>() : null;
            if (mr != null)
            {
                worldMin = mr.bounds.min;
                worldSize = mr.bounds.size;
                material.SetFloat(HeightScaleId, mr.sharedMaterial != null && mr.sharedMaterial.HasProperty("_HeightScale")
                    ? mr.sharedMaterial.GetFloat("_HeightScale") : 10f);
            }
            else
            {
                worldMin = new Vector3(-5f, 0f, -5f);
                worldSize = new Vector3(10f, 0f, 10f);
            }
            material.SetVector(MapWorldBoundsId, new Vector4(worldMin.x, worldMin.z, worldSize.x, worldSize.z));
            if (textures.HeightmapTexture != null) material.SetTexture(HeightmapId, textures.HeightmapTexture);
            material.SetVector(GrowthId, growth);
            mesh = new Mesh { name = "MapMarkers", indexFormat = IndexFormat.UInt32 };
            return true;
        }

        /// <summary>Replace all markers. The atlas stays owned by the caller.</summary>
        public void SetMarkers(Texture2D atlas, IReadOnlyList<MapMarker> markers)
        {
            if (material == null || mesh == null) return;
            material.SetTexture(MainTexId, atlas);
            mesh.Clear();
            Count = 0;
            if (atlas == null || markers == null || markers.Count == 0) return;

            var order = new int[markers.Count];
            for (int i = 0; i < order.Length; i++) order[i] = i;
            System.Array.Sort(order, (a, b) => markers[a].Pixel.y.CompareTo(markers[b].Pixel.y));

            int n = markers.Count;
            var pos = new Vector3[n * 4];
            var uv = new Vector2[n * 4];
            var corner = new Vector4[n * 4];
            var fade = new Vector2[n * 4];
            var tris = new int[n * 6];
            float aw = atlas.width, ah = atlas.height;
            float wppX = worldSize.x / mapWidth, wppZ = worldSize.z / mapHeight;
            for (int k = 0; k < n; k++)
            {
                var m = markers[order[k]];
                var anchor = new Vector3(worldMin.x + m.Pixel.x * wppX, 0f, worldMin.z + (mapHeight - m.Pixel.y) * wppZ);
                Rect r = m.AtlasRect;
                // corners: sprite px relative to the pivot, y up
                float x0 = -m.Pivot.x, x1 = r.width - m.Pivot.x;
                float y0 = -(r.height - m.Pivot.y), y1 = m.Pivot.y;
                float u0 = r.x / aw, u1 = (r.x + r.width) / aw;
                float v1 = 1f - r.y / ah, v0 = 1f - (r.y + r.height) / ah;
                int b = k * 4;
                pos[b] = pos[b + 1] = pos[b + 2] = pos[b + 3] = anchor;
                uv[b] = new Vector2(u0, v0); uv[b + 1] = new Vector2(u1, v0);
                uv[b + 2] = new Vector2(u0, v1); uv[b + 3] = new Vector2(u1, v1);
                corner[b] = new Vector4(x0, y0, m.Scale, wppX); corner[b + 1] = new Vector4(x1, y0, m.Scale, wppX);
                corner[b + 2] = new Vector4(x0, y1, m.Scale, wppX); corner[b + 3] = new Vector4(x1, y1, m.Scale, wppX);
                fade[b] = fade[b + 1] = fade[b + 2] = fade[b + 3] = m.Fade;
                int t = k * 6;
                tris[t] = b; tris[t + 1] = b + 2; tris[t + 2] = b + 1;
                tris[t + 3] = b + 2; tris[t + 4] = b + 3; tris[t + 5] = b + 1;
            }
            mesh.vertices = pos;
            mesh.uv = uv;
            mesh.SetUVs(1, corner);
            mesh.SetUVs(2, fade);
            mesh.triangles = tris;
            // vertices move in the shader (height, billboard): never cull
            mesh.bounds = new Bounds(worldMin + worldSize * 0.5f, worldSize + new Vector3(0f, 1000f, 0f));
            Count = n;
        }

        private void LateUpdate()
        {
            if (!Visible || Count == 0 || mesh == null || material == null) return;
            Graphics.DrawMesh(mesh, Matrix4x4.identity, material, 0, null, 0, null, ShadowCastingMode.Off, false);
        }

        private void Dispose()
        {
            if (material != null) Destroy(material);
            if (mesh != null) Destroy(mesh);
            material = null;
            mesh = null;
            Count = 0;
        }

        private void OnDestroy() => Dispose();
    }
}
