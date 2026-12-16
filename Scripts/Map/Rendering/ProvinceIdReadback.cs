using UnityEngine;

namespace Map.Rendering
{
    /// <summary>
    /// ENGINE: CPU copy of the province ID texture, one ushort per map pixel in the pixel space the
    /// mesh border and label systems use (row 0 = top of the map, x right). Synchronous GPU readback:
    /// call at load / rare rebuilds, not per frame.
    /// </summary>
    public static class ProvinceIdReadback
    {
        public static ushort[] Read(MapTextureManager textureManager)
        {
            var source = textureManager != null ? textureManager.ProvinceIDTexture : null;
            if (source == null) return null;
            int width = textureManager.MapWidth, height = textureManager.MapHeight;

            var previous = RenderTexture.active;
            RenderTexture.active = source;
            // RGBA32 (the ID texture's own layout): the raw bytes read as r, g, b, a in GetPixels32's pixel order,
            // without the managed Color32 copy of the whole map (4 bytes a pixel of garbage)
            var temp = new Texture2D(width, height, TextureFormat.RGBA32, false);
            temp.ReadPixels(new Rect(0, 0, width, height), 0, 0);     // into the CPU copy: no Apply, nothing goes back up
            RenderTexture.active = previous;

            var raw = temp.GetRawTextureData<uint>();
            int count = width * height;
            if (raw.Length < count) { Object.Destroy(temp); return null; }
            var ids = new ushort[count];
            unsafe
            {
                uint* src = (uint*)Unity.Collections.LowLevel.Unsafe.NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(raw);
                fixed (ushort* dst = ids)
                    for (int i = 0; i < count; i++)
                        dst[i] = (ushort)(src[i] & 0xFFFF);     // r + (g << 8), as ProvinceIDEncoder.UnpackProvinceID
            }
            Object.Destroy(temp);
            return ids;
        }
    }
}
