using Map.Rendering;
using UnityEngine;

namespace Map.Utils
{
    /// <summary>
    /// ENGINE: every province's centre (map pixels, row 0 = top, pixel centres at +0.5) and pixel count, worked out
    /// once per province ID texture and shared by every ProvinceCenterLookup. Built on the GPU
    /// (ProvinceCentroids.compute: centre of mass by atomic sums; a centre that falls outside its province moves to
    /// the province's nearest pixel), only the small per-province results read back. Built during map loading
    /// (MapSystemCoordinator), so nothing pays for it in play; a lookup asking first builds it then. Without
    /// compute shaders, a one-time CPU readback does the same.
    /// </summary>
    public static class ProvinceCentroids
    {
        const int MaxProvinces = 65536;     // province IDs are 16-bit
        const int SumStride = 5;            // count, x low, x high, y low, y high

        static Texture builtFor;
        static Vector2[] centres;
        static int[] counts;

        static ComputeShader shader;
        static readonly int ProvinceIDTextureId = Shader.PropertyToID("ProvinceIDTexture");
        static readonly int SumsId = Shader.PropertyToID("Sums");
        static readonly int CentresId = Shader.PropertyToID("Centres");
        static readonly int BestId = Shader.PropertyToID("Best");
        static readonly int BestIndexId = Shader.PropertyToID("BestIndex");
        static readonly int MapWidthId = Shader.PropertyToID("MapWidth");
        static readonly int MapHeightId = Shader.PropertyToID("MapHeight");

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset() { builtFor = null; centres = null; counts = null; }    // each Play anew (no domain reload)

        /// <summary>Whether the centres are built for the texture manager's current province ID texture.</summary>
        public static bool IsBuiltFor(MapTextureManager textures) =>
            textures != null && textures.ProvinceIDTexture != null && builtFor == textures.ProvinceIDTexture && centres != null;

        /// <summary>The centres and counts for the texture manager's province ID texture, built if they aren't (a
        /// new texture: built again). False when there is no texture to build from.</summary>
        public static bool Get(MapTextureManager textures, out Vector2[] centresOut, out int[] countsOut)
        {
            if (!IsBuiltFor(textures)) Build(textures);
            centresOut = IsBuiltFor(textures) ? centres : null;
            countsOut = centresOut != null ? counts : null;
            return centresOut != null;
        }

        /// <summary>Work out the centres now (map loading calls this; later calls with the same texture do nothing).</summary>
        public static void Build(MapTextureManager textures)
        {
            if (textures == null || textures.ProvinceIDTexture == null || IsBuiltFor(textures)) return;
            float start = Time.realtimeSinceStartup;
            bool gpu = SystemInfo.supportsComputeShaders && LoadShader() && BuildOnGpu(textures);
            if (!gpu && !BuildOnCpu(textures))
            {
                ArchonLogger.LogWarning("ProvinceCentroids: no province ID texture to read, no centres", "map_initialization");
                return;
            }
            builtFor = textures.ProvinceIDTexture;
            ArchonLogger.Log($"ProvinceCentroids: centres for provinces up to {centres.Length - 1} on the {(gpu ? "GPU" : "CPU")} in "
                             + $"{(Time.realtimeSinceStartup - start) * 1000f:F0} ms", "map_initialization");
        }

        static bool LoadShader()
        {
            if (shader == null)
                shader = global::Core.Modding.ModLoader.LoadAssetWithFallback<ComputeShader>("ProvinceCentroids", "Shaders/ProvinceCentroids");
            if (shader == null) ArchonLogger.LogWarning("ProvinceCentroids: compute shader not found, the CPU builds the centres", "map_initialization");
            return shader != null;
        }

        static bool BuildOnGpu(MapTextureManager textures)
        {
            var idTexture = textures.ProvinceIDTexture;
            int width = textures.MapWidth, height = textures.MapHeight;
            int accumulate = shader.FindKernel("Accumulate"), nearest = shader.FindKernel("Nearest"), nearestIndex = shader.FindKernel("NearestIndex");
            int groupsX = (width + 7) / 8, groupsY = (height + 7) / 8;

            var sums = new ComputeBuffer(MaxProvinces * SumStride, sizeof(uint));
            var centreBuffer = new ComputeBuffer(MaxProvinces, sizeof(float) * 2);
            var best = new ComputeBuffer(MaxProvinces, sizeof(uint));
            var bestIndex = new ComputeBuffer(MaxProvinces, sizeof(uint));
            try
            {
                shader.SetInt(MapWidthId, width);
                shader.SetInt(MapHeightId, height);

                // pass 1: counts and coordinate sums
                sums.SetData(new uint[MaxProvinces * SumStride]);
                shader.SetTexture(accumulate, ProvinceIDTextureId, idTexture);
                shader.SetBuffer(accumulate, SumsId, sums);
                shader.Dispatch(accumulate, groupsX, groupsY, 1);
                var raw = new uint[MaxProvinces * SumStride];
                sums.GetData(raw);

                int maxId = 0;
                var c = new Vector2[MaxProvinces];
                var n = new int[MaxProvinces];
                for (int id = 1; id < MaxProvinces; id++)
                {
                    int at = id * SumStride;
                    uint count = raw[at];
                    if (count == 0) continue;
                    maxId = id;
                    n[id] = (int)count;
                    double sx = raw[at + 1] + ((double)raw[at + 2] * 4294967296.0);
                    double sy = raw[at + 3] + ((double)raw[at + 4] * 4294967296.0);
                    c[id] = new Vector2((float)(sx / count + 0.5), (float)(sy / count + 0.5));
                }

                // passes 2 and 3: each province's pixel nearest its centre of mass
                var fill = new uint[MaxProvinces];
                for (int i = 0; i < fill.Length; i++) fill[i] = uint.MaxValue;
                best.SetData(fill);
                bestIndex.SetData(fill);
                centreBuffer.SetData(c);
                foreach (int k in new[] { nearest, nearestIndex })
                {
                    shader.SetTexture(k, ProvinceIDTextureId, idTexture);
                    shader.SetBuffer(k, CentresId, centreBuffer);
                    shader.SetBuffer(k, BestId, best);
                    shader.SetBuffer(k, BestIndexId, bestIndex);
                }
                shader.Dispatch(nearest, groupsX, groupsY, 1);
                shader.Dispatch(nearestIndex, groupsX, groupsY, 1);
                var bestRaw = new uint[MaxProvinces];
                var indexRaw = new uint[MaxProvinces];
                best.GetData(bestRaw);
                bestIndex.GetData(indexRaw);

                // a centre inside its province has one of its pixels within half a pixel (2 in quarter pixels)
                for (int id = 1; id <= maxId; id++)
                {
                    if (n[id] == 0 || bestRaw[id] <= 2 || indexRaw[id] == uint.MaxValue) continue;
                    uint index = indexRaw[id];
                    c[id] = new Vector2(index % (uint)width + 0.5f, index / (uint)width + 0.5f);
                }

                System.Array.Resize(ref c, maxId + 1);
                System.Array.Resize(ref n, maxId + 1);
                centres = c;
                counts = n;
                return true;
            }
            catch (System.Exception e)
            {
                ArchonLogger.LogWarning($"ProvinceCentroids: the GPU pass failed ({e.Message}), the CPU builds the centres", "map_initialization");
                return false;
            }
            finally
            {
                sums.Release();
                centreBuffer.Release();
                best.Release();
                bestIndex.Release();
            }
        }

        /// <summary>The fallback: a CPU readback of the province ID texture, one pass for the centres of mass and one
        /// for the provinces whose centre falls outside them.</summary>
        static bool BuildOnCpu(MapTextureManager textures)
        {
            ushort[] ids = ProvinceIdReadback.Read(textures);
            int width = textures.MapWidth, height = textures.MapHeight;
            if (ids == null || ids.Length < width * height) return false;

            int maxId = 0;
            for (int i = 0; i < ids.Length; i++) if (ids[i] > maxId) maxId = ids[i];
            var sumX = new long[maxId + 1];
            var sumY = new long[maxId + 1];
            var n = new int[maxId + 1];
            for (int y = 0, i = 0; y < height; y++)
                for (int x = 0; x < width; x++, i++)
                {
                    int id = ids[i];
                    sumX[id] += x;
                    sumY[id] += y;
                    n[id]++;
                }

            var c = new Vector2[maxId + 1];
            var nearestDist = new float[maxId + 1];
            bool anyOutside = false;
            for (int id = 1; id <= maxId; id++)
            {
                if (n[id] == 0) continue;
                c[id] = new Vector2((float)sumX[id] / n[id] + 0.5f, (float)sumY[id] / n[id] + 0.5f);
                int px = Mathf.Clamp((int)c[id].x, 0, width - 1);
                int py = Mathf.Clamp((int)c[id].y, 0, height - 1);
                if (ids[py * width + px] != id) { nearestDist[id] = float.MaxValue; anyOutside = true; }
            }
            if (anyOutside)
            {
                var nearest = new Vector2[maxId + 1];
                for (int y = 0, i = 0; y < height; y++)
                    for (int x = 0; x < width; x++, i++)
                    {
                        int id = ids[i];
                        if (nearestDist[id] == 0f) continue;
                        float dx = x + 0.5f - c[id].x, dy = y + 0.5f - c[id].y;
                        float d = dx * dx + dy * dy;
                        if (d < nearestDist[id]) { nearestDist[id] = d; nearest[id] = new Vector2(x + 0.5f, y + 0.5f); }
                    }
                for (int id = 1; id <= maxId; id++)
                    if (nearestDist[id] > 0f && nearestDist[id] < float.MaxValue) c[id] = nearest[id];
            }
            n[0] = 0;
            centres = c;
            counts = n;
            return true;
        }
    }
}
