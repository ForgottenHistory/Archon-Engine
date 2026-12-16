using System;
using System.Collections.Generic;
using System.IO;
using Core.Loaders;
using Newtonsoft.Json.Linq;
using UnityEngine;
using Utils;

namespace Map.Rendering.Models
{
    /// <summary>One way to play a state: a clip, how likely it is among the state's options, and what follows it.</summary>
    public sealed class MapModelStateOption
    {
        public string Clip;
        public float Chance = 1f;
        public bool Loop = true;
        public float Blend;
        public float Speed = 1f;
        /// <summary>The state played when a non-looping clip ends; null: the same state again (a new pick).</summary>
        public string Next;
        /// <summary>Attachment slot -> the state that attachment plays while this option runs.</summary>
        public Dictionary<string, string> Propagate = new Dictionary<string, string>();
    }

    /// <summary>A model hung on a joint of another.</summary>
    public struct MapModelAttachment
    {
        public string Slot;
        public string Joint;
        public string Entity;
    }

    /// <summary>A drawable thing: a model, its scale, its states and what it carries.</summary>
    public sealed class MapModelEntity
    {
        public string Name;
        public string Model;   // full path of the .glb
        public float Scale = 1f;
        public string DefaultState = "idle";
        public Dictionary<string, MapModelStateOption[]> States = new Dictionary<string, MapModelStateOption[]>();
        public MapModelAttachment[] Attach = Array.Empty<MapModelAttachment>();
    }

    /// <summary>
    /// ENGINE: entity definitions from a JSON5 file, and the models they use, loaded the first time an entity is
    /// drawn (MapModel.Load) and kept. The file:
    /// <code>
    /// { entities: { name: { model: "path/under/the/file's/folder.glb", scale: 1, default_state: "idle",
    ///     states: { idle: [ { clip, chance, loop, blend, speed, next, propagate: { slot: state } } ] },
    ///     attach: [ { name: slot, joint, entity } ] } } }
    /// </code>
    /// Textures are loaded once per file (sRGB colour, mipmapped) and shared.
    /// </summary>
    public sealed class MapModelLibrary : IDisposable
    {
        private readonly Dictionary<string, MapModelEntity> entities = new Dictionary<string, MapModelEntity>();
        private readonly Dictionary<string, MapModel> models = new Dictionary<string, MapModel>();
        private readonly HashSet<string> failed = new HashSet<string>();
        private readonly Dictionary<string, Texture2D> textures = new Dictionary<string, Texture2D>();
        private readonly Dictionary<string, HashSet<string>> attachJointsOfModel = new Dictionary<string, HashSet<string>>();
        private readonly Shader shader;

        public int EntityCount => entities.Count;
        public int LoadedModels => models.Count;

        private MapModelLibrary(Shader shader) { this.shader = shader; }

        public static MapModelLibrary Load(string entitiesFile, Shader shader)
        {
            var lib = new MapModelLibrary(shader);
            if (!File.Exists(entitiesFile))
            {
                ArchonLogger.LogWarning($"MapModelLibrary: {entitiesFile} not found", "map_rendering");
                return lib;
            }
            string folder = Path.GetDirectoryName(entitiesFile);
            var root = Json5Loader.LoadJson5File(entitiesFile);
            if (root?["entities"] is JObject all)
            {
                foreach (var prop in all.Properties())
                {
                    if (!(prop.Value is JObject e)) continue;
                    var entity = new MapModelEntity
                    {
                        Name = prop.Name,
                        Model = e["model"] != null ? Path.Combine(folder, (string)e["model"]) : null,
                        Scale = (float?)e["scale"] ?? 1f,
                        DefaultState = (string)e["default_state"] ?? "idle",
                    };
                    if (e["states"] is JObject states)
                        foreach (var st in states.Properties())
                        {
                            var list = new List<MapModelStateOption>();
                            if (st.Value is JArray opts)
                                foreach (var o in opts)
                                {
                                    var option = new MapModelStateOption
                                    {
                                        Clip = (string)o["clip"],
                                        Chance = (float?)o["chance"] ?? 1f,
                                        Loop = (bool?)o["loop"] ?? true,
                                        Blend = (float?)o["blend"] ?? 0f,
                                        Speed = (float?)o["speed"] ?? 1f,
                                        Next = o["next"]?.Type == JTokenType.String ? (string)o["next"] : null,
                                    };
                                    if (o["propagate"] is JObject prop2)
                                        foreach (var p in prop2.Properties()) option.Propagate[p.Name] = (string)p.Value;
                                    list.Add(option);
                                }
                            if (list.Count > 0) entity.States[st.Name] = list.ToArray();
                        }
                    if (e["attach"] is JArray attach)
                    {
                        var list = new List<MapModelAttachment>();
                        foreach (var a in attach)
                            list.Add(new MapModelAttachment { Slot = (string)a["name"], Joint = (string)a["joint"], Entity = (string)a["entity"] });
                        entity.Attach = list.ToArray();
                    }
                    lib.entities[entity.Name] = entity;
                    if (entity.Model != null)
                    {
                        if (!lib.attachJointsOfModel.TryGetValue(entity.Model, out var set))
                            lib.attachJointsOfModel[entity.Model] = set = new HashSet<string>();
                        foreach (var a in entity.Attach) if (a.Joint != null) set.Add(a.Joint);
                    }
                }
            }
            ArchonLogger.Log($"MapModelLibrary: {lib.entities.Count} entities from {entitiesFile}", "map_rendering");
            return lib;
        }

        public bool Has(string entity) => entity != null && entities.ContainsKey(entity);

        public MapModelEntity Entity(string name) => name != null && entities.TryGetValue(name, out var e) ? e : null;

        /// <summary>Every entity, for a caller that loads the models ahead of use (Model once each, spread over frames,
        /// so the first figures shown don't stall the frame that shows them).</summary>
        public IEnumerable<MapModelEntity> Entities => entities.Values;

        /// <summary>The entity's model, loaded on first use; null when it can't be loaded (logged once).</summary>
        public MapModel Model(MapModelEntity e)
        {
            if (e?.Model == null || failed.Contains(e.Model)) return null;
            if (models.TryGetValue(e.Model, out var m)) return m;
            try
            {
                attachJointsOfModel.TryGetValue(e.Model, out var joints);
                m = MapModel.Load(e.Model, shader, joints, LoadTexture);
                models[e.Model] = m;
                return m;
            }
            catch (Exception ex)
            {
                failed.Add(e.Model);
                ArchonLogger.LogWarning($"MapModelLibrary: {e.Model} not loaded: {ex.Message}", "map_rendering");
                return null;
            }
        }

        private Texture2D LoadTexture(string path, bool linear)
        {
            if (textures.TryGetValue(path, out var tex)) return tex;
            tex = null;
            if (File.Exists(path))
            {
                tex = new Texture2D(2, 2, TextureFormat.RGBA32, true, linear)
                {
                    name = Path.GetFileNameWithoutExtension(path),
                    wrapMode = TextureWrapMode.Repeat,
                    filterMode = FilterMode.Trilinear,
                    anisoLevel = 4,
                };
                if (!tex.LoadImage(File.ReadAllBytes(path), true))
                {
                    UnityEngine.Object.Destroy(tex);
                    tex = null;
                }
            }
            textures[path] = tex;
            return tex;
        }

        public void Dispose()
        {
            foreach (var m in models.Values) m.Dispose();
            foreach (var t in textures.Values) if (t != null) UnityEngine.Object.Destroy(t);
            models.Clear();
            textures.Clear();
        }
    }
}
