using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using Utils;

namespace Map.CameraControllers
{
    /// <summary>
    /// ENGINE: horizontal map wrapping, for code outside the camera. The camera controller sets it: whether the map
    /// wraps, its world width and centre, and where the view is. Everything on the map keeps its one position (the
    /// map's own copy); the map's other copies are drawn by MapWrapViews. Code that puts a map point on the screen
    /// uses NearView (the copy the player sees), code that reads a point off the screen gets the map's own copy
    /// (ProvinceSelector does that).
    /// </summary>
    public static class MapWrap
    {
        /// <summary>True when the map wraps around horizontally.</summary>
        public static bool Enabled { get; internal set; }

        /// <summary>The map's width in world units (one wrap).</summary>
        public static float WorldWidth { get; internal set; }

        /// <summary>World x of the map's centre.</summary>
        public static float MapCenterX { get; internal set; }

        /// <summary>World x the view is centred on (the camera controller's focus), updated every frame.</summary>
        public static float ViewCenterX { get; internal set; }

        /// <summary>The copy of a world point (moved by whole map widths) nearest the view: where it shows on screen.
        /// The point itself when the map doesn't wrap.</summary>
        public static Vector3 NearView(Vector3 world)
        {
            if (!Enabled || WorldWidth <= 0f) return world;
            world.x += WorldWidth * Mathf.Round((ViewCenterX - world.x) / WorldWidth);
            return world;
        }

        /// <summary>The copy of a world point nearest x (moved by whole map widths).</summary>
        public static float Near(float x, float reference)
        {
            if (!Enabled || WorldWidth <= 0f) return x;
            return x + WorldWidth * Mathf.Round((reference - x) / WorldWidth);
        }

        /// <summary>A world point moved by whole map widths onto the map's own copy.</summary>
        public static Vector3 OnMap(Vector3 world)
        {
            world.x = Near(world.x, MapCenterX);
            return world;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset()
        {
            Enabled = false;
            WorldWidth = 0f;
            MapCenterX = 0f;
            ViewCenterX = 0f;
        }
    }

    /// <summary>
    /// ENGINE: draws the wrapped map's other copies, past the map's east and west edges.
    ///
    /// The terrain copies are drawn by the map camera itself (the map plane's mesh and material one map width
    /// over), so all terrain is in place before anything transparent. Everything else (borders, labels, clouds,
    /// models, weather...) is drawn by up to two overlay cameras (URP camera stack) that follow the map camera
    /// one map width to each side, each on only while the view sees past that side's edge; they leave out the
    /// map plane by its layer (the plane is moved to a free, unnamed layer if it shares one with other things:
    /// URP culls a stack's cameras before any per-camera callback, so a layer is the dependable way). Nothing on the map needs to know: every renderer draws for every camera. Each layer is cut at its
    /// own copy's edge, at its own height (lines clip at the seam, the cloud layer is a map-sized quad), so the
    /// copies meet exactly however high they are drawn. The overlays keep the map camera's depth (lines and
    /// figures are hidden behind the terrain copies' hills), and post processing runs once, on the stack's last
    /// camera, with the map camera's setting.
    /// </summary>
    sealed class MapWrapViews
    {
        readonly Camera main;
        readonly MeshRenderer plane;
        readonly MeshFilter planeMesh;
        readonly Camera[] views = new Camera[2];   // 0: shifted -width (shows the map's west part past its east edge), 1: +width
        readonly bool[] showing = new bool[2];
        readonly float[] shift = new float[2];
        readonly MaterialPropertyBlock planeBlock = new MaterialPropertyBlock();
        static readonly Vector3[] Corners = { new Vector3(0f, 0f), new Vector3(1f, 0f), new Vector3(0f, 1f), new Vector3(1f, 1f) };

        public MapWrapViews(Camera main, GameObject mapPlane)
        {
            this.main = main;
            plane = mapPlane != null ? mapPlane.GetComponent<MeshRenderer>() : null;
            planeMesh = mapPlane != null ? mapPlane.GetComponent<MeshFilter>() : null;
            planeLayer = PlaneLayer(mapPlane);
        }

        readonly int planeLayer;   // the map plane's layer, left out of the views' culling mask (-1: none free)

        /// <summary>A layer of the map plane's own: its current one when it is a named layer nothing else is
        /// assumed to share (not Default), else the highest unnamed layer, which it is moved to.</summary>
        static int PlaneLayer(GameObject mapPlane)
        {
            if (mapPlane == null) return -1;
            if (mapPlane.layer != 0) return mapPlane.layer;
            for (int l = 31; l >= 8; l--)
            {
                if (!string.IsNullOrEmpty(LayerMask.LayerToName(l))) continue;
                mapPlane.layer = l;
                ArchonLogger.Log($"MapWrapViews: map plane on layer {l} (the wrap views leave it out)", "map_rendering");
                return l;
            }
            ArchonLogger.LogWarning("MapWrapViews: no free layer for the map plane; the wrap views draw it too", "map_rendering");
            return -1;
        }

        /// <summary>Place the views for this frame: after the map camera moved. reliefDepth: how far the terrain
        /// reaches below y = 0 (the view is widest there).</summary>
        public void Update(float mapWidth, float mapCenterX, float reliefDepth)
        {
            if (main == null || mapWidth <= 0f) return;
            ViewRangeX(-reliefDepth, out float minX, out float maxX);
            float left = mapCenterX - 0.5f * mapWidth, right = mapCenterX + 0.5f * mapWidth;
            Set(0, maxX > right, -mapWidth);
            Set(1, minX < left, mapWidth);
            PostProcessOnce();
            DrawTerrainCopies();
        }

        bool postMoved;   // the map camera's post processing is handed to a view this frame
        bool mainPost;    // the map camera's own setting, kept while it is handed over

        /// <summary>URP post-processes each camera of a stack that has it on, and an overlay's pass covers the
        /// whole picture: with the map camera's on too, its part would be tone mapped and graded twice (darker
        /// than the copies). So while a view is the stack's last camera, it alone post-processes, with the map
        /// camera's setting; the map camera gets its own back when no view is on.</summary>
        void PostProcessOnce()
        {
            var data = main.GetUniversalAdditionalCameraData();
            if (data == null) return;
            if (!postMoved) mainPost = data.renderPostProcessing;
            Camera last = null;
            foreach (var c in data.cameraStack)
                if (c != null && c.isActiveAndEnabled) last = c;
            bool move = last != null && (last == views[0] || last == views[1]);
            foreach (var view in views)
            {
                if (view == null) continue;
                bool on = move && view == last && mainPost;
                var viewData = view.GetUniversalAdditionalCameraData();
                if (viewData.renderPostProcessing != on) viewData.renderPostProcessing = on;
            }
            bool mainOn = move ? false : mainPost;
            if (data.renderPostProcessing != mainOn) data.renderPostProcessing = mainOn;
            postMoved = move;
        }

        public void Dispose()
        {
            var data = main != null ? main.GetUniversalAdditionalCameraData() : null;
            if (data != null && postMoved) data.renderPostProcessing = mainPost;
            postMoved = false;
            for (int i = 0; i < views.Length; i++)
            {
                if (views[i] == null) continue;
                data?.cameraStack?.Remove(views[i]);
                Object.Destroy(views[i].gameObject);
                views[i] = null;
            }
        }

        /// <summary>The terrain past each edge the view sees, for the map camera only: the map plane one map width
        /// over (the overlay that shows that side is shifted the other way).</summary>
        void DrawTerrainCopies()
        {
            if (plane == null || planeMesh == null || planeMesh.sharedMesh == null || plane.sharedMaterial == null) return;
            plane.GetPropertyBlock(planeBlock);
            var rp = new RenderParams(plane.sharedMaterial)
            {
                camera = main,
                layer = plane.gameObject.layer,
                matProps = planeBlock,
                shadowCastingMode = plane.shadowCastingMode,
                receiveShadows = plane.receiveShadows,
                worldBounds = new Bounds(Vector3.zero, Vector3.one * 1e5f),
            };
            var m = plane.transform.localToWorldMatrix;
            for (int i = 0; i < 2; i++)
            {
                if (!showing[i]) continue;
                // view 0 is shifted west to show the map's west part past the east edge: that terrain goes east
                var copy = Matrix4x4.Translate(new Vector3(-shift[i], 0f, 0f)) * m;
                Graphics.RenderMesh(rp, planeMesh.sharedMesh, 0, copy);
            }
        }

        void Set(int i, bool on, float dx)
        {
            showing[i] = on;
            shift[i] = dx;
            var view = views[i];
            if (!on)
            {
                if (view != null && view.enabled) view.enabled = false;
                return;
            }
            if (view == null) view = views[i] = Create(i);
            view.enabled = true;
            view.fieldOfView = main.fieldOfView;
            view.orthographic = main.orthographic;
            view.orthographicSize = main.orthographicSize;
            view.nearClipPlane = main.nearClipPlane;
            view.farClipPlane = main.farClipPlane;
            view.cullingMask = planeLayer >= 0 ? main.cullingMask & ~(1 << planeLayer) : main.cullingMask;
            view.rect = main.rect;
            view.transform.SetPositionAndRotation(main.transform.position + new Vector3(dx, 0f, 0f), main.transform.rotation);
        }

        Camera Create(int i)
        {
            var go = new GameObject(i == 0 ? "MapWrapView_West" : "MapWrapView_East") { hideFlags = HideFlags.DontSave };
            go.transform.SetParent(main.transform.parent, false);
            var cam = go.AddComponent<Camera>();
            cam.CopyFrom(main);
            cam.depth = main.depth + 1;
            var baseData = main.GetUniversalAdditionalCameraData();
            var data = cam.GetUniversalAdditionalCameraData();
            data.renderType = CameraRenderType.Overlay;
            data.renderShadows = false;
            data.renderPostProcessing = false;   // PostProcessOnce hands it over while this view is the last
            data.antialiasing = baseData.antialiasing;
            KeepDepth(data);
            baseData.cameraStack.Add(cam);
            return cam;
        }

        /// <summary>The overlay draws against the map camera's depth (the terrain copies), not a cleared one. URP has
        /// the setting on overlay cameras in the inspector but no setter for it.</summary>
        static void KeepDepth(UniversalAdditionalCameraData data)
        {
            var field = typeof(UniversalAdditionalCameraData).GetField("m_ClearDepth",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            if (field != null && field.FieldType == typeof(bool)) field.SetValue(data, false);
            else ArchonLogger.LogWarning("MapWrapViews: can't keep the map camera's depth for the wrap views (URP changed)", "map_rendering");
        }

        /// <summary>World x range the view sees down to height bottom (rays down to it from each corner; unbounded
        /// when a corner sees the horizon). The ground there is where the view is widest.</summary>
        void ViewRangeX(float bottom, out float minX, out float maxX)
        {
            minX = float.PositiveInfinity;
            maxX = float.NegativeInfinity;
            foreach (var c in Corners)
            {
                var ray = main.ViewportPointToRay(c);
                if (ray.direction.y >= -1e-5f)
                {
                    minX = float.NegativeInfinity;
                    maxX = float.PositiveInfinity;
                    return;
                }
                float t = (bottom - ray.origin.y) / ray.direction.y;
                float x = ray.origin.x + ray.direction.x * Mathf.Max(t, 0f);
                minX = Mathf.Min(minX, x);
                maxX = Mathf.Max(maxX, x);
            }
        }
    }
}
