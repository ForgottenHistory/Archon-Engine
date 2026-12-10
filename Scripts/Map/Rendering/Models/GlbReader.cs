using System;
using System.IO;
using System.Text;
using Newtonsoft.Json.Linq;

namespace Map.Rendering.Models
{
    /// <summary>
    /// ENGINE: a minimal reader for binary glTF 2.0 (.glb): the JSON chunk and the binary chunk, and accessors
    /// read out as flat arrays. Covers what MapModel needs: tightly packed accessors in the file's own buffer
    /// (no external .bin, no sparse accessors, no byteStride). Public for games that read a static model of their own.
    /// </summary>
    public sealed class GlbReader
    {
        public readonly JObject Json;
        private readonly byte[] bin;

        private GlbReader(JObject json, byte[] bin)
        {
            Json = json;
            this.bin = bin;
        }

        public static GlbReader Read(string path)
        {
            byte[] b = File.ReadAllBytes(path);
            if (b.Length < 20 || BitConverter.ToUInt32(b, 0) != 0x46546C67)
                throw new InvalidDataException($"{path}: not a .glb file");
            int jsonLength = BitConverter.ToInt32(b, 12);
            if (BitConverter.ToUInt32(b, 16) != 0x4E4F534A) throw new InvalidDataException($"{path}: first chunk is not JSON");
            var json = JObject.Parse(Encoding.UTF8.GetString(b, 20, jsonLength));
            byte[] binary = Array.Empty<byte>();
            int at = 20 + jsonLength;
            if (at + 8 <= b.Length)
            {
                int binLength = BitConverter.ToInt32(b, at);
                binary = new byte[binLength];
                Buffer.BlockCopy(b, at + 8, binary, 0, binLength);
            }
            return new GlbReader(json, binary);
        }

        private static int ComponentsOf(string type) => type switch
        {
            "SCALAR" => 1, "VEC2" => 2, "VEC3" => 3, "VEC4" => 4, "MAT4" => 16,
            _ => throw new InvalidDataException($"accessor type {type} not supported")
        };

        /// <summary>Elements and components per element of an accessor.</summary>
        public (int count, int components) Shape(int accessor)
        {
            var a = (JObject)Json["accessors"][accessor];
            return ((int)a["count"], ComponentsOf((string)a["type"]));
        }

        private (int offset, int count, int components, int componentType) Locate(int accessor)
        {
            var a = (JObject)Json["accessors"][accessor];
            var view = (JObject)Json["bufferViews"][(int)a["bufferView"]];
            int offset = (int?)view["byteOffset"] ?? 0;
            offset += (int?)a["byteOffset"] ?? 0;
            return (offset, (int)a["count"], ComponentsOf((string)a["type"]), (int)a["componentType"]);
        }

        public float[] Floats(int accessor)
        {
            var (offset, count, comps, type) = Locate(accessor);
            if (type != 5126) throw new InvalidDataException($"accessor {accessor} is not float");
            var r = new float[count * comps];
            Buffer.BlockCopy(bin, offset, r, 0, r.Length * 4);
            return r;
        }

        public int[] Ints(int accessor)
        {
            var (offset, count, comps, type) = Locate(accessor);
            int n = count * comps;
            var r = new int[n];
            switch (type)
            {
                case 5121: for (int i = 0; i < n; i++) r[i] = bin[offset + i]; break;
                case 5123: for (int i = 0; i < n; i++) r[i] = BitConverter.ToUInt16(bin, offset + i * 2); break;
                case 5125: for (int i = 0; i < n; i++) r[i] = (int)BitConverter.ToUInt32(bin, offset + i * 4); break;
                default: throw new InvalidDataException($"accessor {accessor}: component type {type} is not an integer");
            }
            return r;
        }
    }
}
