using System.Collections.Generic;
using System.IO;
using Core.Loaders;
using Core.Modding;
using Newtonsoft.Json.Linq;
using UnityEngine;
using Utils;

namespace Archon.Engine.Map
{
    /// <summary>
    /// ENGINE: Texture2DArray entries of the visual style data file (one shader parameter, many same-sized images,
    /// one sampler: terrain material layers, decal sets). Same options as a texture entry (filter, wrap, linear,
    /// mipmaps), plus the layers:
    ///
    ///   _TerrainDiffuse: { textureArray: ["gfx/a.png", "gfx/b.png"] }
    ///   _TerrainDiffuse: { textureArray: { list: "gfx/map/terrain/materials.json5", key: "materials",
    ///                                      path: "gfx/map/terrain/{0}_diffuse.png" },
    ///                      size: 512, compress: true, linear: false }
    ///
    /// The list form reads a string array (key) from a JSON5 file and fills {0} with each name, so the layer
    /// order lives in one data file the shader's index texture also counts in.
    /// size: layer edge in px (sources are box-downsampled by mip; default the first image's size).
    /// compress: block-compress the layers (DXT5/BC3 on desktop), a quarter of the memory of RGBA32.
    /// Every layer must match the first one's size (after size) and format.
    /// </summary>
    public static class VisualStyleTextureArrays
    {
        private const string Subsystem = "map_rendering";

        private static readonly Dictionary<string, Texture2DArray> loaded = new Dictionary<string, Texture2DArray>();

        /// <summary>True when a texture entry describes an array.</summary>
        public static bool IsArrayEntry(JToken token) => token is JObject o && o["textureArray"] != null;

        /// <summary>Load (or share within one style apply) the array an entry describes. Null + error on failure.</summary>
        public static Texture2DArray Load(JObject options, HashSet<string> keysThisApply, out string error)
        {
            error = null;
            var paths = ResolveLayers(options["textureArray"], out error);
            if (paths == null) return null;

            bool linear = (bool?)options["linear"] == true;
            bool mipmaps = (bool?)options["mipmaps"] != false;
            bool compress = (bool?)options["compress"] == true;
            int size = options["size"] != null ? (int)options["size"] : 0;
            string key = $"array|{string.Join(";", paths)}|{linear}|{mipmaps}|{compress}|{size}|{options["filter"]}|{options["wrap"]}";

            if (keysThisApply.Contains(key) && loaded.TryGetValue(key, out var shared) && shared != null)
                return shared;

            var sw = System.Diagnostics.Stopwatch.StartNew();
            Texture2DArray array = null;
            for (int layer = 0; layer < paths.Count; layer++)
            {
                var source = LoadLayer(paths[layer], linear, mipmaps, compress, size, out error);
                if (source == null)
                {
                    if (array != null) Object.Destroy(array);
                    error = $"layer {layer}: {error}";
                    return null;
                }

                if (array == null)
                {
                    size = source.width;
                    array = new Texture2DArray(source.width, source.height, paths.Count, source.format, source.mipmapCount > 1, linear)
                    {
                        name = Path.GetFileName(paths[0]) + $" [{paths.Count}]",
                        filterMode = ParseFilter(options["filter"]?.ToString()),
                        wrapMode = ParseWrap(options["wrap"]?.ToString()),
                        anisoLevel = 4
                    };
                }
                else if (source.width != array.width || source.height != array.height || source.format != array.format
                         || source.mipmapCount != array.mipmapCount)
                {
                    error = $"layer {layer} ({paths[layer]}): {source.width}x{source.height} {source.format} does not match " +
                            $"layer 0's {array.width}x{array.height} {array.format}";
                    Object.Destroy(source);
                    Object.Destroy(array);
                    return null;
                }

                for (int mip = 0; mip < source.mipmapCount; mip++)
                    Graphics.CopyTexture(source, 0, mip, array, layer, mip);
                Object.Destroy(source);
            }

            if (loaded.TryGetValue(key, out var previous) && previous != null)
                Object.Destroy(previous);
            loaded[key] = array;
            keysThisApply.Add(key);

            ArchonLogger.Log($"VisualStyleTextureArrays: {array.name} {array.width}x{array.height} {array.format}, " +
                             $"{paths.Count} layers ({sw.ElapsedMilliseconds}ms)", Subsystem);
            return array;
        }

        private static List<string> ResolveLayers(JToken spec, out string error)
        {
            error = null;
            var names = new List<string>();

            if (spec is JArray list)
            {
                foreach (var t in list) names.Add((string)t);
            }
            else if (spec is JObject o && o["list"] != null && o["path"] != null)
            {
                string listPath = DataFileResolver.Resolve((string)o["list"]);
                if (!File.Exists(listPath)) { error = $"layer list not found: {listPath}"; return null; }
                var root = Json5Loader.LoadJson5File(listPath);
                if (!(root[(string)o["key"] ?? "layers"] is JArray items)) { error = $"{listPath}: no '{o["key"]}' array"; return null; }
                string pattern = (string)o["path"];
                foreach (var t in items) names.Add(pattern.Replace("{0}", (string)t));
            }
            else
            {
                error = "textureArray: expected [paths] or { list, key, path }";
                return null;
            }

            if (names.Count == 0) { error = "textureArray: no layers"; return null; }

            var paths = new List<string>(names.Count);
            foreach (var n in names)
            {
                string p = DataFileResolver.Resolve(n);
                if (!File.Exists(p)) { error = $"texture not found: {p}"; return null; }
                paths.Add(p);
            }
            return paths;
        }

        /// <summary>One layer as a readable-free Texture2D: decoded, downsampled to size, mipmapped, compressed.</summary>
        private static Texture2D LoadLayer(string path, bool linear, bool mipmaps, bool compress, int size, out string error)
        {
            error = null;
            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, mipmaps || size > 0, linear);
            if (!tex.LoadImage(File.ReadAllBytes(path)))
            {
                Object.Destroy(tex);
                error = $"could not decode image: {path}";
                return null;
            }

            if (size > 0 && tex.width > size)
            {
                // Pick the mip whose width is size: LoadImage built the chain with a box filter.
                int mip = 0;
                while ((tex.width >> mip) > size && mip < tex.mipmapCount - 1) mip++;
                int w = Mathf.Max(tex.width >> mip, 1), h = Mathf.Max(tex.height >> mip, 1);
                var small = new Texture2D(w, h, TextureFormat.RGBA32, mipmaps, linear);
                small.SetPixels32(tex.GetPixels32(mip));
                small.Apply(mipmaps);
                Object.Destroy(tex);
                tex = small;
            }

            if (compress)
                tex.Compress(true);
            return tex;
        }

        private static FilterMode ParseFilter(string s)
        {
            switch (s?.ToLowerInvariant())
            {
                case "point": return FilterMode.Point;
                case "bilinear": return FilterMode.Bilinear;
                default: return FilterMode.Trilinear;
            }
        }

        private static TextureWrapMode ParseWrap(string s)
        {
            switch (s?.ToLowerInvariant())
            {
                case "clamp": return TextureWrapMode.Clamp;
                case "mirror": return TextureWrapMode.Mirror;
                default: return TextureWrapMode.Repeat;
            }
        }
    }
}
