using System.Globalization;
using Map.CameraControllers;
using Map.Utils;
using UnityEngine;

namespace Engine
{
    /// <summary>
    /// ENGINE: the debug bridge's built-in map commands (registered with the other built-ins by DebugBridge.Start).
    ///   lookat                            - where the camera looks (map pixels) and its zoom
    ///   lookat X Y [zoom] [now]           - centre on map pixel X,Y (row 0 = top)
    ///   lookat province ID [zoom] [now]   - centre on a province
    /// zoom is the camera controller's zoom value (minZoom close .. maxZoom far); now jumps instead of gliding.
    /// </summary>
    static class DebugBridgeMapCommands
    {
        static ProvinceCenterLookup centers;
        static ArchonEngine centersEngine;

        internal static void Register()
        {
            DebugBridge.Register("lookat",
                "lookat [X Y | province ID] [zoom] [now]: centre the camera on a map pixel (row 0 = top) or a province; " +
                "zoom: the camera zoom (small = close); now: jump. Alone: where it looks", LookAt);
        }

        static void LookAt(DebugBridge.Request r)
        {
            var engine = ArchonEngine.Instance;
            BaseCameraController camera = engine != null ? engine.CameraController : null;
            var textures = engine != null ? engine.TextureManager : null;
            if (camera == null || camera.mapPlane == null || textures == null) { r.Fail("no map camera"); return; }
            Vector2 size = new Vector2(textures.MapWidth, textures.MapHeight);

            string[] w = r.Words;
            bool now = w.Length > 0 && w[w.Length - 1].ToLowerInvariant() == "now";
            int count = now ? w.Length - 1 : w.Length;

            if (count == 0)
            {
                r.Reply(Describe(camera, size));
                return;
            }

            Vector2 pixel;
            int next;
            if (w[0].ToLowerInvariant() == "province")
            {
                if (count < 2 || !ushort.TryParse(w[1], out ushort id)) { r.Fail("lookat province ID [zoom] [now]"); return; }
                if (!TryProvincePixel(engine, size, id, out pixel)) { r.Fail($"province {id} is not on the map"); return; }
                next = 2;
            }
            else
            {
                if (count < 2 || !TryFloat(w[0], out float x) || !TryFloat(w[1], out float y))
                {
                    r.Fail("lookat [X Y | province ID] [zoom] [now]");
                    return;
                }
                pixel = new Vector2(x, y);
                next = 2;
            }

            float zoom = float.NaN;
            if (count > next && !TryFloat(w[next], out zoom)) { r.Fail($"zoom '{w[next]}' is not a number"); return; }

            Vector2 uv = new Vector2(pixel.x / size.x, pixel.y / size.y);
            camera.LookAt(camera.MapUVToWorld(uv), zoom, now);
            r.Reply(Describe(camera, size));
        }

        static bool TryProvincePixel(ArchonEngine engine, Vector2 size, ushort id, out Vector2 pixel)
        {
            pixel = default;
            if (engine.ProvinceMapping == null) return false;
            if (centers == null || centersEngine != engine)
            {
                centers = new ProvinceCenterLookup();
                centers.Initialize(engine.ProvinceMapping, engine.CameraController.mapPlane.transform,
                    (int)size.x, (int)size.y, engine.TextureManager);
                centersEngine = engine;
            }
            return centers.TryGetPixelCenter(id, out pixel);
        }

        static string Describe(BaseCameraController camera, Vector2 size)
        {
            // Inverse of MapUVToWorld through the plane's mesh bounds
            var mesh = camera.mapPlane.GetComponent<MeshFilter>()?.sharedMesh;
            Bounds b = mesh != null ? mesh.bounds : new Bounds(Vector3.zero, new Vector3(10f, 0f, 10f));
            Vector3 local = camera.mapPlane.transform.InverseTransformPoint(camera.FocusPoint);
            float u = (local.x - b.min.x) / b.size.x;
            float v = 1f - (local.z - b.min.z) / b.size.z;
            return string.Format(CultureInfo.InvariantCulture, "looking at {0:0} {1:0}, zoom {2:0.##} (range {3:0.##}..{4:0.##})",
                u * size.x, v * size.y, camera.TargetZoom, camera.minZoom, camera.maxZoom);
        }

        static bool TryFloat(string s, out float value) =>
            float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }
}
