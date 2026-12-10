using UnityEngine;

namespace Map.CameraControllers
{
    /// <summary>
    /// ENGINE: how the perspective map camera moves (the visual style's optional camera section; see
    /// VisualStyleDataFile). Without the section the camera keeps its own inspector settings. With it the camera
    /// works in height above the point it looks at, in map px:
    ///
    ///   height      [lowest, highest] above the look-at point
    ///   backOffset  how far south of the look-at point the camera stands (a fixed offset: the view tilts more the
    ///               lower the camera, all but straight down far out)
    ///   fov         vertical field of view, degrees
    ///   zoomStep    [near, growth, power]: one wheel notch moves the height by near + growth * height^power
    ///   follow      how fast the drawn camera follows its target (zoom and pan): each second it covers all but
    ///               exp(-follow) of the remaining way (0 = at once)
    ///   panSpeed    keys and screen edge: share of the camera's height moved sideways per second
    ///   panVertical north/south pan speed as a share of the sideways one
    ///   outside     how far past the map's top and bottom edge the view may go
    ///   wrap        true: the map wraps around horizontally (MapWrap; left out, the controller's own setting)
    ///
    /// The camera's zoom value (BaseCameraController.currentZoom, minZoom..maxZoom) stays linear in the height, so
    /// what reads it keeps working.
    /// </summary>
    public sealed class MapCameraStyle
    {
        public Vector2 Height = new Vector2(40f, 3000f);
        public float BackOffset = 30f;
        public float Fov = 45f;
        public Vector3 ZoomStep = new Vector3(35f, 0f, 1f);
        public float Follow = 10f;
        public float PanSpeed = 1.25f;
        public float PanVertical = 0.6f;
        public float Outside = 200f;
        /// <summary>The map wraps around horizontally (null: the camera controller's own setting).</summary>
        public bool? Wrap;

        /// <summary>The height change of one wheel notch at this height (map px).</summary>
        public float StepAt(float height) => ZoomStep.x + ZoomStep.y * Mathf.Pow(Mathf.Max(height, 0f), ZoomStep.z);
    }

    /// <summary>ENGINE: the current camera style; null when the visual style has no camera section.</summary>
    public static class MapCameraStyles
    {
        public static MapCameraStyle Current { get; private set; }
        public static int Version { get; private set; }

        public static void Set(MapCameraStyle style)
        {
            Current = style;
            Version++;
        }
    }
}
