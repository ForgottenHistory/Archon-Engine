using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Rendering;
using Utils;

namespace Map.Rendering.Models
{
    /// <summary>One animation of a MapModel: its frames are rows of the model's bone texture.</summary>
    public sealed class MapModelClip
    {
        public string Name;
        public int StartRow;
        public int Frames;
        public float Fps;
        public float Duration => Frames / Mathf.Max(Fps, 1e-3f);
    }

    /// <summary>
    /// ENGINE: a skinned, animated model loaded from a .glb, ready for instanced drawing (MapModelRenderer).
    ///
    /// - Mesh: every primitive of the file's mesh nodes as one submesh, with its material. Per vertex: bone
    ///   indices in uv1 and weights in uv2 (four each). A primitive without a skin rides an extra identity bone
    ///   (index BoneCount - 1), placed at its node's rest transform.
    /// - Bone texture (RGBAFloat, linear, point): row 0 is the rest pose, then each clip's frames; per bone three
    ///   texels holding the first three rows of its skin matrix (joint world x inverse bind). The vertex shader
    ///   skins from it with Load, so a figure's whole pose is one row index.
    /// - Joint matrices on the CPU for the joints attachments hang on (Load's attachJoints): the joint's model-space
    ///   world matrix at any row, for placing an attached model.
    ///
    /// Axes: glTF is right-handed; Unity is left-handed. X is mirrored on load (positions, normals, matrices
    /// S M S, triangle winding flipped), the usual mapping, so a figure facing glTF +Z faces Unity +Z.
    /// UVs: glTF's v runs down from the image top, Unity's up from the bottom (v = 1 - v).
    /// Ground points (optional custom attribute _GROUND, VEC2 float: model-space x, z): where each vertex's part
    /// meets the terrain, in uv3. The shader stands every part on the heightmap at its own ground point, so a static
    /// model made of parts (a city's houses and walls) steps down a slope instead of floating; without the attribute
    /// every vertex stands at the figure's anchor.
    /// Vertex colours (optional COLOR_0, float VEC3/VEC4, linear as glTF says): multiply the base colour (white
    /// without), so a model can carry its colours and baked occlusion in its vertices and use no texture.
    /// </summary>
    public sealed class MapModel : IDisposable
    {
        public const int RenderQueue = 2955;   // after the map labels (2950, ZTest Always): figures and towns stand over the names; before markers (2960)

        public string Path { get; private set; }
        public Mesh Mesh { get; private set; }
        public Material[] Materials { get; private set; }
        public Texture2D BoneTexture { get; private set; }
        public int BoneCount { get; private set; }
        public int Rows { get; private set; }
        public bool Skinned { get; private set; }

        private readonly Dictionary<string, MapModelClip> clips = new Dictionary<string, MapModelClip>();
        private readonly Dictionary<string, int> attachSlot = new Dictionary<string, int>();
        private Matrix4x4[] attachMatrices; // [row * attachSlot.Count + slot]

        public IEnumerable<MapModelClip> Clips => clips.Values;

        public MapModelClip Clip(string name) => name != null && clips.TryGetValue(name, out var c) ? c : null;

        /// <summary>A joint's model-space world matrix at a bone texture row; false when the joint wasn't asked for at load.</summary>
        public bool JointMatrix(string joint, int row, out Matrix4x4 m)
        {
            m = Matrix4x4.identity;
            if (joint == null || attachMatrices == null || !attachSlot.TryGetValue(joint, out int slot)) return false;
            row = Mathf.Clamp(row, 0, Rows - 1);
            m = attachMatrices[row * attachSlot.Count + slot];
            return true;
        }

        /// <summary>
        /// Load a .glb. textureLoader(full path, linear) returns a texture (shared, owned by the caller) or null.
        /// attachJoints: joint names whose matrices are kept on the CPU.
        /// </summary>
        public static MapModel Load(string path, Shader shader, ICollection<string> attachJoints, Func<string, bool, Texture2D> textureLoader)
        {
            var glb = GlbReader.Read(path);
            var json = glb.Json;
            var model = new MapModel { Path = path };
            var nodes = (JArray)json["nodes"] ?? new JArray();
            int nodeCount = nodes.Count;

            // Node hierarchy and rest transforms (glTF space)
            var parent = new int[nodeCount];
            var rest = new Matrix4x4[nodeCount];
            for (int i = 0; i < nodeCount; i++) parent[i] = -1;
            for (int i = 0; i < nodeCount; i++)
            {
                var n = (JObject)nodes[i];
                if (n["children"] is JArray kids) foreach (var k in kids) parent[(int)k] = i;
                rest[i] = Trs(Vec3(n["translation"], Vector3.zero), Quat(n["rotation"]), Vec3(n["scale"], Vector3.one));
            }

            // Skin
            int[] joints = Array.Empty<int>();
            Matrix4x4[] inverseBind = Array.Empty<Matrix4x4>();
            if (json["skins"] is JArray skins && skins.Count > 0)
            {
                var skin = (JObject)skins[0];
                joints = ((JArray)skin["joints"]).ToInts();
                inverseBind = new Matrix4x4[joints.Length];
                float[] ibm = skin["inverseBindMatrices"] != null ? glb.Floats((int)skin["inverseBindMatrices"]) : null;
                for (int j = 0; j < joints.Length; j++)
                    inverseBind[j] = ibm != null ? ColumnMajor(ibm, j * 16) : Matrix4x4.identity;
            }
            int rigidBone = joints.Length;
            model.BoneCount = joints.Length + 1;
            model.Skinned = joints.Length > 0;

            model.BuildMesh(glb, json, nodes, parent, rest, rigidBone, shader, textureLoader, System.IO.Path.GetDirectoryName(path));
            model.BakeClips(glb, json, nodes, parent, rest, joints, inverseBind, attachJoints);
            return model;
        }

        private void BuildMesh(GlbReader glb, JObject json, JArray nodes, int[] parent, Matrix4x4[] rest, int rigidBone,
                               Shader shader, Func<string, bool, Texture2D> textureLoader, string folder)
        {
            var positions = new List<Vector3>();
            var normals = new List<Vector3>();
            var uvs = new List<Vector2>();
            var bones = new List<Vector4>();
            var weights = new List<Vector4>();
            var grounds = new List<Vector2>();
            var colors = new List<Color>();
            var submeshes = new List<int[]>();
            var materials = new List<Material>();
            var meshes = (JArray)json["meshes"];

            for (int ni = 0; ni < nodes.Count; ni++)
            {
                var node = (JObject)nodes[ni];
                if (node["mesh"] == null || meshes == null) continue;
                bool nodeSkinned = node["skin"] != null;
                Matrix4x4 nodeWorld = WorldOf(ni, parent, rest);
                foreach (JObject prim in (JArray)meshes[(int)node["mesh"]]["primitives"])
                {
                    var attrs = (JObject)prim["attributes"];
                    if (attrs["POSITION"] == null) continue;
                    int baseVertex = positions.Count;
                    float[] p = glb.Floats((int)attrs["POSITION"]);
                    float[] n = attrs["NORMAL"] != null ? glb.Floats((int)attrs["NORMAL"]) : null;
                    float[] uv = attrs["TEXCOORD_0"] != null ? glb.Floats((int)attrs["TEXCOORD_0"]) : null;
                    float[] gp = attrs["_GROUND"] != null ? glb.Floats((int)attrs["_GROUND"]) : null;
                    float[] vc = attrs["COLOR_0"] != null ? glb.Floats((int)attrs["COLOR_0"]) : null;
                    int vcComps = attrs["COLOR_0"] != null ? glb.Shape((int)attrs["COLOR_0"]).components : 0;
                    bool skinned = nodeSkinned && attrs["JOINTS_0"] != null && attrs["WEIGHTS_0"] != null;
                    int[] ji = skinned ? glb.Ints((int)attrs["JOINTS_0"]) : null;
                    float[] jw = skinned ? glb.Floats((int)attrs["WEIGHTS_0"]) : null;
                    int count = p.Length / 3;
                    for (int v = 0; v < count; v++)
                    {
                        var pos = new Vector3(p[v * 3], p[v * 3 + 1], p[v * 3 + 2]);
                        var nrm = n != null ? new Vector3(n[v * 3], n[v * 3 + 1], n[v * 3 + 2]) : Vector3.up;
                        if (!skinned)
                        {
                            pos = nodeWorld.MultiplyPoint3x4(pos);
                            nrm = nodeWorld.MultiplyVector(nrm).normalized;
                        }
                        positions.Add(new Vector3(-pos.x, pos.y, pos.z));
                        normals.Add(new Vector3(-nrm.x, nrm.y, nrm.z));
                        uvs.Add(uv != null ? new Vector2(uv[v * 2], 1f - uv[v * 2 + 1]) : Vector2.zero);
                        grounds.Add(gp != null ? new Vector2(-gp[v * 2], gp[v * 2 + 1]) : Vector2.zero); // mirrored like x
                        colors.Add(vc != null ? new Color(vc[v * vcComps], vc[v * vcComps + 1], vc[v * vcComps + 2], 1f) : Color.white);
                        if (skinned)
                        {
                            bones.Add(new Vector4(ji[v * 4], ji[v * 4 + 1], ji[v * 4 + 2], ji[v * 4 + 3]));
                            weights.Add(new Vector4(jw[v * 4], jw[v * 4 + 1], jw[v * 4 + 2], jw[v * 4 + 3]));
                        }
                        else
                        {
                            bones.Add(new Vector4(rigidBone, 0, 0, 0));
                            weights.Add(new Vector4(1, 0, 0, 0));
                        }
                    }
                    int[] idx = prim["indices"] != null ? glb.Ints((int)prim["indices"]) : Sequence(count);
                    var tris = new int[idx.Length];
                    for (int t = 0; t + 2 < idx.Length; t += 3)
                    {
                        // the X mirror flips the winding
                        tris[t] = baseVertex + idx[t];
                        tris[t + 1] = baseVertex + idx[t + 2];
                        tris[t + 2] = baseVertex + idx[t + 1];
                    }
                    submeshes.Add(tris);
                    materials.Add(MakeMaterial(json, prim["material"] != null ? (int)prim["material"] : -1, shader, textureLoader, folder));
                }
            }

            Mesh = new Mesh { name = System.IO.Path.GetFileNameWithoutExtension(Path) };
            if (positions.Count > 65535) Mesh.indexFormat = IndexFormat.UInt32;
            Mesh.SetVertices(positions);
            Mesh.SetNormals(normals);
            Mesh.SetUVs(0, uvs);
            Mesh.SetUVs(1, bones);
            Mesh.SetUVs(2, weights);
            // always written, zeros without _GROUND: the shader reads uv3 for every vertex, and a mesh without the
            // stream gives it other data (seen: figures torn apart on sloping land, each vertex on its own height)
            Mesh.SetUVs(3, grounds);
            Mesh.SetColors(colors);
            Mesh.subMeshCount = submeshes.Count;
            for (int s = 0; s < submeshes.Count; s++) Mesh.SetTriangles(submeshes[s], s, false);
            Mesh.RecalculateBounds();
            Mesh.UploadMeshData(true);
            Materials = materials.ToArray();
        }

        private static Material MakeMaterial(JObject json, int index, Shader shader, Func<string, bool, Texture2D> textureLoader, string folder)
        {
            // Drawn after the map's draped overlays (rivers, borders, game lines: queues 2890-2939, ZTest Always, so
            // they would cover anything drawn before them) and before the atmosphere (2940), labels, markers and the
            // game's counters. The figure still depth-tests against the terrain.
            var mat = new Material(shader) { renderQueue = RenderQueue };
            if (index < 0 || !(json["materials"] is JArray mats) || index >= mats.Count) return mat;
            var m = (JObject)mats[index];
            mat.name = (string)m["name"] ?? "MapModel";
            var baseTex = m["pbrMetallicRoughness"]?["baseColorTexture"]?["index"];
            string uri = baseTex != null ? (string)json["images"]?[(int)json["textures"][(int)baseTex]["source"]]?["uri"] : null;
            if (uri != null)
            {
                var tex = textureLoader?.Invoke(System.IO.Path.Combine(folder, uri), false);
                if (tex != null) mat.SetTexture("_MainTex", tex);
            }
            return mat;
        }

        private void BakeClips(GlbReader glb, JObject json, JArray nodes, int[] parent, Matrix4x4[] rest, int[] joints,
                               Matrix4x4[] inverseBind, ICollection<string> attachJoints)
        {
            // Which joints the CPU keeps
            var jointOfName = new Dictionary<string, int>();
            for (int j = 0; j < joints.Length; j++)
            {
                string name = (string)nodes[joints[j]]["name"];
                if (name != null && !jointOfName.ContainsKey(name)) jointOfName[name] = j;
            }
            var kept = new List<int>();
            if (attachJoints != null)
                foreach (var name in attachJoints)
                    if (name != null && jointOfName.TryGetValue(name, out int j) && !attachSlot.ContainsKey(name))
                    {
                        attachSlot[name] = kept.Count;
                        kept.Add(j);
                    }

            // Clips and their rows
            var anims = json["animations"] as JArray;
            var clipList = new List<(MapModelClip clip, JObject anim)>();
            int rows = 1;
            int maxRows = Mathf.Max(SystemInfo.maxTextureSize, 2048);
            if (anims != null && joints.Length > 0)
            {
                foreach (JObject anim in anims)
                {
                    int frames = 1;
                    float last = 0f;
                    var samplers = (JArray)anim["samplers"];
                    foreach (JObject s in samplers)
                    {
                        var (n, _) = glb.Shape((int)s["input"]);
                        if (n > frames)
                        {
                            frames = n;
                            var times = glb.Floats((int)s["input"]);
                            last = times[n - 1];
                        }
                    }
                    if (rows + frames > maxRows)
                    {
                        ArchonLogger.LogWarning($"MapModel {Path}: bone texture full, clip {(string)anim["name"]} left out", "map_rendering");
                        continue;
                    }
                    var clip = new MapModelClip
                    {
                        Name = (string)anim["name"] ?? $"clip{clipList.Count}",
                        StartRow = rows,
                        Frames = frames,
                        Fps = frames > 1 && last > 0f ? (frames - 1) / last : 30f,
                    };
                    clips[clip.Name] = clip;
                    clipList.Add((clip, anim));
                    rows += frames;
                }
            }
            Rows = rows;

            int width = BoneCount * 3;
            var data = new float[width * rows * 4];
            attachMatrices = kept.Count > 0 ? new Matrix4x4[rows * kept.Count] : null;
            var local = new Matrix4x4[rest.Length];
            var world = new Matrix4x4[rest.Length];
            var done = new bool[rest.Length];

            void WriteRow(int row)
            {
                Array.Clear(done, 0, done.Length);
                for (int j = 0; j < joints.Length; j++)
                {
                    var skin = Mirror(World(joints[j], parent, local, world, done) * inverseBind[j]);
                    PutBone(data, width, row, j, skin);
                }
                PutBone(data, width, row, BoneCount - 1, Matrix4x4.identity);
                for (int k = 0; k < kept.Count; k++)
                    attachMatrices[row * kept.Count + k] = Mirror(World(joints[kept[k]], parent, local, world, done));
            }

            Array.Copy(rest, local, rest.Length);
            WriteRow(0);

            var t = new Vector3[rest.Length];
            var q = new Quaternion[rest.Length];
            var sc = new Vector3[rest.Length];
            var touched = new bool[rest.Length];
            foreach (var (clip, anim) in clipList)
            {
                var samplers = (JArray)anim["samplers"];
                var channels = new List<(int node, int path, float[] values, int keys)>();
                foreach (JObject ch in (JArray)anim["channels"])
                {
                    var target = (JObject)ch["target"];
                    if (target["node"] == null) continue;
                    string p = (string)target["path"];
                    int path = p == "translation" ? 0 : p == "rotation" ? 1 : p == "scale" ? 2 : -1;
                    if (path < 0) continue;
                    var s = (JObject)samplers[(int)ch["sampler"]];
                    var values = glb.Floats((int)s["output"]);
                    var (keys, _) = glb.Shape((int)s["input"]);
                    channels.Add(((int)target["node"], path, values, keys));
                }
                for (int f = 0; f < clip.Frames; f++)
                {
                    // each frame starts from the rest pose; channels override their part
                    Array.Clear(touched, 0, touched.Length);
                    foreach (var (node, path, values, keys) in channels)
                    {
                        if (!touched[node])
                        {
                            var n = (JObject)nodes[node];
                            t[node] = Vec3(n["translation"], Vector3.zero);
                            q[node] = Quat(n["rotation"]);
                            sc[node] = Vec3(n["scale"], Vector3.one);
                            touched[node] = true;
                        }
                        int k = Mathf.Min(f, keys - 1);
                        if (path == 0) t[node] = new Vector3(values[k * 3], values[k * 3 + 1], values[k * 3 + 2]);
                        else if (path == 1) q[node] = new Quaternion(values[k * 4], values[k * 4 + 1], values[k * 4 + 2], values[k * 4 + 3]);
                        else sc[node] = new Vector3(values[k * 3], values[k * 3 + 1], values[k * 3 + 2]);
                    }
                    for (int i = 0; i < rest.Length; i++) local[i] = touched[i] ? Trs(t[i], q[i], sc[i]) : rest[i];
                    WriteRow(clip.StartRow + f);
                }
            }

            BoneTexture = new Texture2D(width, rows, TextureFormat.RGBAFloat, false, true)
            {
                name = System.IO.Path.GetFileNameWithoutExtension(Path) + "_bones",
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp,
            };
            BoneTexture.SetPixelData(data, 0);
            BoneTexture.Apply(false, true);
        }

        private static void PutBone(float[] data, int width, int row, int bone, Matrix4x4 m)
        {
            int at = (row * width + bone * 3) * 4;
            for (int r = 0; r < 3; r++)
            {
                data[at + r * 4] = m[r, 0];
                data[at + r * 4 + 1] = m[r, 1];
                data[at + r * 4 + 2] = m[r, 2];
                data[at + r * 4 + 3] = m[r, 3];
            }
        }

        private static Matrix4x4 World(int node, int[] parent, Matrix4x4[] local, Matrix4x4[] world, bool[] done)
        {
            if (done[node]) return world[node];
            world[node] = parent[node] >= 0 ? World(parent[node], parent, local, world, done) * local[node] : local[node];
            done[node] = true;
            return world[node];
        }

        private static Matrix4x4 WorldOf(int node, int[] parent, Matrix4x4[] rest)
        {
            var m = rest[node];
            for (int p = parent[node]; p >= 0; p = parent[p]) m = rest[p] * m;
            return m;
        }

        /// <summary>S M S with S the X mirror: glTF's right-handed space to Unity's.</summary>
        private static Matrix4x4 Mirror(Matrix4x4 m)
        {
            m.m01 = -m.m01; m.m02 = -m.m02; m.m03 = -m.m03;
            m.m10 = -m.m10; m.m20 = -m.m20; m.m30 = -m.m30;
            return m;
        }

        private static Matrix4x4 Trs(Vector3 t, Quaternion q, Vector3 s)
        {
            // Matrix4x4.TRS wants a unit quaternion; keyframes can drift a little
            float len = Mathf.Sqrt(q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w);
            if (len > 1e-8f) q = new Quaternion(q.x / len, q.y / len, q.z / len, q.w / len);
            else q = Quaternion.identity;
            return Matrix4x4.TRS(t, q, s);
        }

        private static Matrix4x4 ColumnMajor(float[] a, int o)
        {
            var m = new Matrix4x4();
            for (int c = 0; c < 4; c++)
                for (int r = 0; r < 4; r++)
                    m[r, c] = a[o + c * 4 + r];
            return m;
        }

        private static Vector3 Vec3(JToken t, Vector3 fallback) =>
            t is JArray a && a.Count >= 3 ? new Vector3((float)a[0], (float)a[1], (float)a[2]) : fallback;

        private static Quaternion Quat(JToken t) =>
            t is JArray a && a.Count >= 4 ? new Quaternion((float)a[0], (float)a[1], (float)a[2], (float)a[3]) : Quaternion.identity;

        private static int[] Sequence(int n)
        {
            var r = new int[n];
            for (int i = 0; i < n; i++) r[i] = i;
            return r;
        }

        public void Dispose()
        {
            if (Mesh != null) UnityEngine.Object.Destroy(Mesh);
            if (BoneTexture != null) UnityEngine.Object.Destroy(BoneTexture);
            if (Materials != null) foreach (var m in Materials) if (m != null) UnityEngine.Object.Destroy(m);
            Mesh = null; BoneTexture = null; Materials = null;
        }
    }

    internal static class JArrayExtensions
    {
        public static int[] ToInts(this JArray a)
        {
            var r = new int[a.Count];
            for (int i = 0; i < r.Length; i++) r[i] = (int)a[i];
            return r;
        }
    }
}
