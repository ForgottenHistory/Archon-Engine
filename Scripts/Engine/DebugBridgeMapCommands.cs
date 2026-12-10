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
    ///   camera                            - the drawn camera: look-at point and height (map px), pitch, fov, zoom
    ///   camera wheel N [FX FY]            - turn the wheel N notches (positive = in), the pointer at a screen fraction
    ///   camera pan left|right|up|down S   - hold a pan direction for S seconds (as the arrow keys)
    ///   camera record PATH | mark TEXT | stop - write the drawn camera every frame to a TSV (t, phase, camera x y z,
    ///                                       look-at x y z; map px, x east, y up, z north from the map's bottom edge)
    /// The camera commands give a camera routine the same inputs every run (tools that compare camera feel).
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
            DebugBridge.Register("camera",
                "camera [wheel N [FX FY] | pan left|right|up|down SECONDS | record PATH | mark TEXT | stop]: the drawn " +
                "camera; injected wheel notches (+ = in) and pans; a per-frame recording (map px)", Camera);
        }

        static void Camera(DebugBridge.Request r)
        {
            var engine = ArchonEngine.Instance;
            BaseCameraController camera = engine != null ? engine.CameraController : null;
            var textures = engine != null ? engine.TextureManager : null;
            if (camera == null || camera.mapPlane == null || camera.mapCamera == null || textures == null) { r.Fail("no map camera"); return; }
            string[] w = r.Words;
            string verb = w.Length > 0 ? w[0].ToLowerInvariant() : "";
            switch (verb)
            {
                case "":
                    r.Reply(CameraProbe.Describe(camera, textures.MapWidth, textures.MapHeight));
                    return;
                case "wheel":
                {
                    if (w.Length < 2 || !TryFloat(w[1], out float notches)) { r.Fail("camera wheel N [FX FY]"); return; }
                    Vector2? at = null;
                    if (w.Length >= 4 && TryFloat(w[2], out float fx) && TryFloat(w[3], out float fy)) at = new Vector2(fx, fy);
                    camera.InjectWheel(notches, at);
                    r.Reply("ok");
                    return;
                }
                case "pan":
                {
                    if (w.Length < 3 || !TryFloat(w[2], out float seconds)) { r.Fail("camera pan left|right|up|down SECONDS"); return; }
                    Vector3 dir;
                    switch (w[1].ToLowerInvariant())
                    {
                        case "left": dir = Vector3.left; break;
                        case "right": dir = Vector3.right; break;
                        case "up": dir = Vector3.forward; break;
                        case "down": dir = Vector3.back; break;
                        default: r.Fail("direction: left, right, up or down"); return;
                    }
                    camera.InjectPan(dir, seconds);
                    r.Reply("ok");
                    return;
                }
                case "record":
                    if (w.Length < 2) { r.Fail("camera record PATH"); return; }
                    CameraProbe.Start(camera, textures.MapWidth, textures.MapHeight, string.Join(" ", w, 1, w.Length - 1));
                    r.Reply("recording");
                    return;
                case "mark":
                    CameraProbe.Phase = w.Length > 1 ? string.Join("_", w, 1, w.Length - 1) : "";
                    r.Reply("ok");
                    return;
                case "stop":
                    r.Reply($"{CameraProbe.Stop()} rows");
                    return;
                default:
                    r.Fail("camera [wheel N [FX FY] | pan DIR SECONDS | record PATH | mark TEXT | stop]");
                    return;
            }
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
            Vector3 local = camera.mapPlane.transform.InverseTransformPoint(MapWrap.OnMap(camera.FocusPoint));
            float u = (local.x - b.min.x) / b.size.x;
            float v = 1f - (local.z - b.min.z) / b.size.z;
            return string.Format(CultureInfo.InvariantCulture, "looking at {0:0} {1:0}, zoom {2:0.##} (range {3:0.##}..{4:0.##})",
                u * size.x, v * size.y, camera.TargetZoom, camera.minZoom, camera.maxZoom);
        }

        static bool TryFloat(string s, out float value) =>
            float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    /// <summary>ENGINE (debug): writes the drawn map camera every frame (after the camera moved) for the bridge's
    /// camera command.</summary>
    sealed class CameraProbe : MonoBehaviour
    {
        static CameraProbe instance;
        internal static string Phase = "";
        BaseCameraController camera;
        int mapWidth, mapHeight, rows;
        System.IO.StreamWriter writer;
        float t0;

        internal static void Start(BaseCameraController camera, int mapWidth, int mapHeight, string path)
        {
            Stop();
            var dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(dir)) System.IO.Directory.CreateDirectory(dir);
            instance = camera.gameObject.AddComponent<CameraProbe>();
            instance.camera = camera;
            instance.mapWidth = mapWidth;
            instance.mapHeight = mapHeight;
            instance.writer = new System.IO.StreamWriter(path, false);
            instance.writer.WriteLine("t\tphase\tx\ty\tz\tlook_x\tlook_y\tlook_z");
            instance.t0 = Time.realtimeSinceStartup;
            Phase = "start";
        }

        internal static int Stop()
        {
            if (instance == null) return 0;
            int n = instance.rows;
            instance.writer?.Dispose();
            Destroy(instance);
            instance = null;
            return n;
        }

        void LateUpdate()
        {
            if (writer == null || camera == null) return;
            var cam = camera.mapCamera.transform;
            var look = cam.position;
            var ray = new Ray(cam.position, cam.forward);
            if (new Plane(Vector3.up, Vector3.zero).Raycast(ray, out float enter)) look = ray.GetPoint(enter);
            ToMapPx(camera, mapWidth, mapHeight, cam.position, out float x, out float y, out float z);
            ToMapPx(camera, mapWidth, mapHeight, look, out float lx, out float ly, out float lz);
            writer.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0:0.#####}\t{1}\t{2:0.####}\t{3:0.####}\t{4:0.####}\t{5:0.####}\t{6:0.####}\t{7:0.####}",
                Time.realtimeSinceStartup - t0, Phase, x, y, z, lx, ly, lz));
            rows++;
        }

        void OnDestroy() => writer?.Dispose();

        /// <summary>World to map px: x east from the left edge, y up, z north from the bottom edge.</summary>
        static void ToMapPx(BaseCameraController camera, int mapWidth, int mapHeight, Vector3 world, out float x, out float y, out float z)
        {
            var mesh = camera.mapPlane.GetComponent<MeshFilter>()?.sharedMesh;
            Bounds b = mesh != null ? mesh.bounds : new Bounds(Vector3.zero, new Vector3(10f, 0f, 10f));
            var t = camera.mapPlane.transform;
            Vector3 local = t.InverseTransformPoint(world);
            float worldPerPx = t.lossyScale.x * b.size.x / mapWidth;
            x = (local.x - b.min.x) / b.size.x * mapWidth;
            z = (local.z - b.min.z) / b.size.z * mapHeight;
            y = world.y / worldPerPx;
        }

        internal static string Describe(BaseCameraController camera, int mapWidth, int mapHeight)
        {
            var cam = camera.mapCamera;
            var look = cam.transform.position;
            var ray = new Ray(cam.transform.position, cam.transform.forward);
            if (new Plane(Vector3.up, Vector3.zero).Raycast(ray, out float enter)) look = ray.GetPoint(enter);
            float onMap = MapWrap.OnMap(look).x - look.x;   // the map's own copy (the view may be past the seam)
            ToMapPx(camera, mapWidth, mapHeight, cam.transform.position + new Vector3(onMap, 0f, 0f), out float x, out float y, out float z);
            ToMapPx(camera, mapWidth, mapHeight, look + new Vector3(onMap, 0f, 0f), out float lx, out _, out float lz);
            float pitch = cam.transform.eulerAngles.x;
            return string.Format(CultureInfo.InvariantCulture,
                "look-at {0:0.#} {1:0.#} (map px, z from the bottom), height {2:0.#}, back {3:0.#}, pitch {4:0.#} deg, fov {5:0.#}, zoom {6:0.###} (target {7:0.###})",
                lx, lz, y, lz - z, pitch, cam.fieldOfView, camera.currentZoom, camera.TargetZoom);
        }
    }
}
