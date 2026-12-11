using System.Collections.Generic;
using UnityEngine;
using Map.Rendering.Border;

namespace Map.Rendering
{
    /// <summary>
    /// Draws the per-class border meshes with Graphics.DrawMesh.
    /// One material per class; draw order between classes comes from the render queue
    /// (same-queue transparent draws are distance sorted, so order would otherwise be arbitrary).
    /// </summary>
    public class BorderMeshRenderer
    {
        private readonly int baseQueue; // render queue of the first class (Transparent-100 = after opaque terrain)

        private static readonly int BorderTexId = Shader.PropertyToID("_BorderTex");
        private static readonly int UseTextureId = Shader.PropertyToID("_BorderUseTexture");
        private static readonly int TexAlphaOnlyId = Shader.PropertyToID("_BorderTexAlphaOnly");
        private static readonly int SoftnessId = Shader.PropertyToID("_BorderSoftness");
        private static readonly int SrcBlendId = Shader.PropertyToID("_BorderSrcBlend");
        private static readonly int DstBlendId = Shader.PropertyToID("_BorderDstBlend");
        private static readonly int BlendOpId = Shader.PropertyToID("_BorderBlendOp");
        private static readonly int PremultiplyId = Shader.PropertyToID("_BorderPremultiply");
        private static readonly int ColorId = Shader.PropertyToID("_BorderColor");
        private static readonly int ColorSourceId = Shader.PropertyToID("_BorderColorSource");
        private static readonly int WidthId = Shader.PropertyToID("_BorderWidth");
        private static readonly int WidthPerLevelId = Shader.PropertyToID("_BorderWidthPerLevel");
        private static readonly int MinScreenWidthId = Shader.PropertyToID("_BorderMinScreenWidth");
        private static readonly int TileId = Shader.PropertyToID("_BorderTile");
        private static readonly int ScrollId = Shader.PropertyToID("_BorderScroll");
        private static readonly int FadeId = Shader.PropertyToID("_BorderFade");
        private static readonly int MapWorldBoundsId = Shader.PropertyToID("_MapWorldBounds");
        private static readonly int HeightmapId = Shader.PropertyToID("_HeightmapTexture");
        private static readonly int HeightScaleId = Shader.PropertyToID("_HeightScale");
        private static readonly int TerrainTessellationId = Shader.PropertyToID("_TerrainTessellation");

        private readonly Shader shader;
        private readonly Dictionary<string, Shader> customShaders = new Dictionary<string, Shader>();
        private readonly Dictionary<string, Material> materials = new Dictionary<string, Material>();
        private readonly List<(Mesh mesh, Material material)> drawList = new List<(Mesh, Material)>();

        private Vector4 mapWorldBounds;
        private Texture heightmap;
        private float heightScale;
        private Vector4 terrainTessellation;

        public BorderMeshRenderer(int baseQueue = 2900)
        {
            this.baseQueue = baseQueue;
            shader = Shader.Find("Archon/BorderMesh");
            if (shader == null)
                ArchonLogger.LogError("BorderMeshRenderer: Archon/BorderMesh shader not found", "map_rendering");
        }

        public void SetMapWorldBounds(Vector3 worldMin, Vector3 worldSize)
        {
            mapWorldBounds = new Vector4(worldMin.x, worldMin.z, worldSize.x, worldSize.z);
            foreach (var m in materials.Values) m.SetVector(MapWorldBoundsId, mapWorldBounds);
        }

        public void SetHeightmapParams(Texture heightmapTexture, float scale)
        {
            heightmap = heightmapTexture;
            heightScale = scale;
            foreach (var m in materials.Values) ApplyHeight(m);
        }

        private void ApplyHeight(Material m)
        {
            if (heightmap != null) m.SetTexture(HeightmapId, heightmap);
            m.SetFloat(HeightScaleId, heightScale);
            m.SetVector(TerrainTessellationId, terrainTessellation);
        }

        /// <summary>The terrain mesh's tessellation (TerrainTessellationOf), so strips stay above its flat stretches.</summary>
        public void SetTerrainTessellation(Vector4 tessellation)
        {
            if (tessellation == terrainTessellation) return;
            terrainTessellation = tessellation;
            foreach (var m in materials.Values) m.SetVector(TerrainTessellationId, terrainTessellation);
        }

        /// <summary>
        /// The map plane's terrain mesh as the border shader needs it: (longest base triangle edge in world units,
        /// tessellation factor, factor min distance, max distance), from the plane's mesh and its material
        /// (_TessellationFactor/_TessellationMinDistance/_TessellationMaxDistance); x 0 when it isn't tessellated.
        /// baseEdge: BaseEdgeLength(plane), measured once.
        /// </summary>
        public static Vector4 TerrainTessellationOf(MeshRenderer plane, float baseEdge)
        {
            var m = plane != null ? plane.sharedMaterial : null;
            if (m == null || baseEdge <= 0f || !m.HasProperty("_TessellationFactor")) return Vector4.zero;
            float min = m.HasProperty("_TessellationMinDistance") ? m.GetFloat("_TessellationMinDistance") : 0f;
            float max = m.HasProperty("_TessellationMaxDistance") ? m.GetFloat("_TessellationMaxDistance") : 1f;
            return new Vector4(baseEdge, Mathf.Max(1f, m.GetFloat("_TessellationFactor")), min, max);
        }

        /// <summary>Longest triangle edge of the plane's mesh in world units (before tessellation).</summary>
        public static float BaseEdgeLength(MeshRenderer plane)
        {
            var mf = plane != null ? plane.GetComponent<MeshFilter>() : null;
            var mesh = mf != null ? mf.sharedMesh : null;
            if (mesh == null || !mesh.isReadable) return 0f;
            var v = mesh.vertices;
            var t = mesh.triangles;
            var scale = plane.transform.lossyScale;
            float longest = 0f;
            for (int i = 0; i + 2 < t.Length; i += 3)
                for (int e = 0; e < 3; e++)
                {
                    Vector3 d = Vector3.Scale(v[t[i + e]] - v[t[i + (e + 1) % 3]], scale);
                    longest = Mathf.Max(longest, d.magnitude);
                }
            return longest;
        }

        /// <summary>
        /// Rebuild the draw list for new meshes and/or new class styles.
        /// </summary>
        public void SetMeshes(IReadOnlyList<Mesh> meshes, IReadOnlyList<int> meshClassIds, IReadOnlyList<string> classNames)
        {
            drawList.Clear();
            if (shader == null) return;

            var ordered = new List<(Mesh mesh, BorderClassStyle style)>();
            for (int i = 0; i < meshes.Count; i++)
            {
                var style = BorderClassStyles.Resolve(classNames[meshClassIds[i]]);
                if (style.Visible && !BorderClassStyles.IsHidden(style.Name))
                    ordered.Add((meshes[i], style));
            }
            ordered.Sort((a, b) => a.style.Order != b.style.Order ? a.style.Order.CompareTo(b.style.Order)
                                                                    : string.CompareOrdinal(a.style.Name, b.style.Name));

            // One queue step per style (a class can have many meshes, e.g. spatial chunks), so the queues
            // stay below other renderers' (highlight outlines) however many meshes there are
            int rank = -1;
            string lastStyle = null;
            for (int i = 0; i < ordered.Count; i++)
            {
                var (mesh, style) = ordered[i];
                var material = GetMaterial(style);
                if (style.Name != lastStyle)
                {
                    rank++;
                    lastStyle = style.Name;
                    ApplyStyle(material, style);
                    material.renderQueue = baseQueue + rank;
                }
                drawList.Add((mesh, material));
            }
        }

        /// <summary>
        /// Draw one mesh in several passes with explicit styles (no class lookup), in list order,
        /// e.g. highlight glow then outline. Null mesh or styles clears the draw list.
        /// </summary>
        public void SetPasses(Mesh mesh, IReadOnlyList<BorderClassStyle> passes)
        {
            drawList.Clear();
            if (shader == null || mesh == null || passes == null) return;

            for (int i = 0; i < passes.Count; i++)
            {
                var style = passes[i];
                if (style == null || !style.Visible) continue;
                var material = GetMaterial(style);
                ApplyStyle(material, style);
                material.renderQueue = baseQueue + i;
                drawList.Add((mesh, material));
            }
        }

        private Material GetMaterial(BorderClassStyle style)
        {
            var classShader = ShaderFor(style);
            if (!materials.TryGetValue(style.Name, out var m))
            {
                m = new Material(classShader) { name = $"BorderMesh ({style.Name})" };
                m.SetVector(MapWorldBoundsId, mapWorldBounds);
                ApplyHeight(m);
                materials[style.Name] = m;
            }
            else if (m.shader != classShader)
            {
                m.shader = classShader; // the style's shader changed (hot reload)
            }
            return m;
        }

        /// <summary>The class's custom line shader (BorderClassStyle.ShaderName), or Archon/BorderMesh.</summary>
        private Shader ShaderFor(BorderClassStyle style)
        {
            if (string.IsNullOrEmpty(style.ShaderName)) return shader;
            if (!customShaders.TryGetValue(style.ShaderName, out var custom))
            {
                custom = Shader.Find(style.ShaderName);
                if (custom == null)
                    ArchonLogger.LogError($"BorderMeshRenderer: line shader '{style.ShaderName}' (class {style.Name}) not found, using Archon/BorderMesh", "map_rendering");
                customShaders[style.ShaderName] = custom;
            }
            return custom != null ? custom : shader;
        }

        private static void ApplyStyle(Material m, BorderClassStyle s)
        {
            m.SetTexture(BorderTexId, s.Texture != null ? s.Texture : Texture2D.whiteTexture);
            m.SetFloat(UseTextureId, s.Texture != null ? 1f : 0f);
            m.SetFloat(TexAlphaOnlyId, s.TextureAlphaOnly ? 1f : 0f);
            m.SetFloat(SoftnessId, s.Softness);
            m.SetFloat(SrcBlendId, (float)(s.Lighten ? UnityEngine.Rendering.BlendMode.One : UnityEngine.Rendering.BlendMode.SrcAlpha));
            m.SetFloat(DstBlendId, (float)(s.Lighten ? UnityEngine.Rendering.BlendMode.One : UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha));
            m.SetFloat(BlendOpId, (float)(s.Lighten ? UnityEngine.Rendering.BlendOp.Max : UnityEngine.Rendering.BlendOp.Add));
            m.SetFloat(PremultiplyId, s.Lighten ? 1f : 0f);
            // Color source: 0 = explicit color, 1 = country globals, 2 = province globals
            m.SetFloat(ColorSourceId, s.Color.HasValue ? 0f : (s.Name == BorderClassNames.Country ? 1f : 2f));
            m.SetColor(ColorId, s.Color ?? Color.white);
            m.SetFloat(WidthId, s.Width);
            m.SetFloat(WidthPerLevelId, s.WidthPerLevel);
            m.SetFloat(MinScreenWidthId, s.MinScreenWidth);
            m.SetFloat(TileId, s.Tile);
            m.SetFloat(ScrollId, s.Scroll);
            m.SetVector(FadeId, new Vector4(s.Fade.x, s.Fade.y, 0f, 0f));
        }

        public void RenderBorders()
        {
            foreach (var (mesh, material) in drawList)
            {
                Graphics.DrawMesh(mesh, Matrix4x4.identity, material, 0, null, 0, null,
                    UnityEngine.Rendering.ShadowCastingMode.Off, false);
            }
        }

        public void Dispose()
        {
            foreach (var m in materials.Values)
                if (m != null) Object.Destroy(m);
            materials.Clear();
            drawList.Clear();
        }
    }
}
