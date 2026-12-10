using UnityEngine;

namespace Map.CameraControllers
{
    /// <summary>
    /// ENGINE LAYER: Perspective (3D) camera for viewing tessellated terrain
    /// Extends BaseCameraController with perspective-specific zoom, rotation, and positioning
    /// Provides Total War / Civ-style camera with distance + angle + rotation
    ///
    /// With a camera section in the visual style (MapCameraStyle) it moves by that instead of the inspector
    /// settings: height above the look-at point (linear in the zoom value), a fixed back offset (so the tilt follows
    /// from the height), wheel steps that grow with the height, pan speed in proportion to the height, and the drawn
    /// camera following its target (zoom and pan) exponentially, frame rate independent.
    /// </summary>
    public class PerspectiveCameraController : BaseCameraController
    {
        [Header("Perspective Settings")]
        [Tooltip("Zoom threshold - above this value, camera looks straight down (90 degrees)")]
        public float straightDownThreshold = 3.0f;

        [Tooltip("Pitch angle when fully zoomed in (at minZoom, typical: 10-45)")]
        [Range(0f, 60f)]
        public float maxZoomedInPitchAngle = 30f;

        [Tooltip("Camera distance from ground at max zoom out")]
        public float maxDistance = 100f;

        [Tooltip("Camera distance from ground at max zoom in")]
        public float minDistance = 10f;

        // State
        private float currentDistance;
        private float currentPitchAngle; // Calculated from zoom level

        // Styled (MapCameraStyle): the drawn look-at point, following targetPosition
        private Vector3 viewFocus;
        private bool viewFocusSet;

        /// <summary>The camera style in force, or null (no camera section, or the map's pixel size unknown).</summary>
        private MapCameraStyle Styled => MapCameraStyles.Current != null && WorldPerMapPx > 0f ? MapCameraStyles.Current : null;

        /// <summary>Styled: the height above the look-at point at a zoom value, map px.</summary>
        private float HeightPxAt(float zoom, MapCameraStyle s) =>
            Mathf.Lerp(s.Height.x, s.Height.y, Mathf.InverseLerp(minZoom, maxZoom, zoom));

        private float ZoomAtHeightPx(float heightPx, MapCameraStyle s) =>
            Mathf.Lerp(minZoom, maxZoom, Mathf.InverseLerp(s.Height.x, s.Height.y, heightPx));

        protected override void SetupCamera()
        {
            base.SetupCamera();

            if (mapCamera != null)
            {
                mapCamera.orthographic = false;

                // Initialize distance based on zoom
                currentDistance = Mathf.Lerp(minDistance, maxDistance, (currentZoom - minZoom) / (maxZoom - minZoom));
            }
        }

        public override void Initialize()
        {
            base.Initialize();

            // For perspective camera, targetPosition is the ground focus point (Y=0)
            // Camera height comes from distance calculation in UpdateCameraTransform
            targetPosition.y = 0f;

            // Position camera at initial distance and angle
            UpdateCameraTransform();
        }

        protected override void ApplySmoothMovement()
        {
            var style = Styled;
            if (style != null)
            {
                ApplyStyledMovement(style);
                return;
            }
            viewFocusSet = false;
            base.ApplySmoothMovement();

            // Calculate pitch based on zoom level
            CalculatePitchFromZoom();

            // Update camera transform (position and rotation)
            UpdateCameraTransform();
        }

        void ApplyStyledMovement(MapCameraStyle s)
        {
            if (mapCamera == null) return;
            var target = new Vector3(targetPosition.x, 0f, targetPosition.z);
            if (!viewFocusSet)
            {
                viewFocus = target;
                viewFocusSet = true;
            }
            // exponential follow: frame rate independent (a share of the remaining way per second)
            float a = s.Follow > 0f ? 1f - Mathf.Exp(-s.Follow * Time.unscaledDeltaTime) : 1f;
            currentZoom = Mathf.Abs(targetZoom - currentZoom) < 1e-5f ? targetZoom : Mathf.Lerp(currentZoom, targetZoom, a);
            viewFocus = (viewFocus - target).sqrMagnitude < 1e-10f ? target : Vector3.Lerp(viewFocus, target, a);
            UpdateFogOfWarZoomLevel();
            PlaceStyledCamera(s);
        }

        void PlaceStyledCamera(MapCameraStyle s)
        {
            float worldPerPx = WorldPerMapPx;
            float height = HeightPxAt(currentZoom, s) * worldPerPx;
            float back = Mathf.Max(s.BackOffset, 0f) * worldPerPx;
            currentDistance = Mathf.Sqrt(height * height + back * back);
            currentPitchAngle = Mathf.Atan2(height, back) * Mathf.Rad2Deg;
            var position = viewFocus + new Vector3(0f, height, -back);
            mapCamera.transform.SetPositionAndRotation(position, Quaternion.LookRotation(viewFocus - position, Vector3.up));
            if (s.Fov > 0f && !Mathf.Approximately(mapCamera.fieldOfView, s.Fov)) mapCamera.fieldOfView = s.Fov;
        }

        protected override float ZoomAfterScroll(float zoom, float scrollDelta)
        {
            var s = Styled;
            if (s == null) return base.ZoomAfterScroll(zoom, scrollDelta);
            // a notch is 0.1 of the axis; each (or each part of one, for smooth wheels) moves the height by the
            // style's step at the height it starts from: away from the player = down
            float notches = Mathf.Abs(scrollDelta) * 10f;
            float sign = scrollDelta > 0f ? -1f : 1f;
            float h = HeightPxAt(zoom, s);
            while (notches > 1e-4f)
            {
                float part = Mathf.Min(notches, 1f);
                h += sign * s.StepAt(h) * part;
                notches -= part;
            }
            return ZoomAtHeightPx(Mathf.Clamp(h, s.Height.x, s.Height.y), s);
        }

        protected override Vector3 PanVelocity(Vector3 direction, float speed)
        {
            var s = Styled;
            if (s == null) return base.PanVelocity(direction, speed);
            // the camera's height per second times panSpeed sideways, panVertical of that north/south
            float perSecond = s.PanSpeed * HeightPxAt(currentZoom, s) * WorldPerMapPx;
            var d = direction.normalized;
            return new Vector3(d.x * perSecond, 0f, d.z * perSecond * s.PanVertical);
        }

        protected override void OnWrapped(float dx)
        {
            if (viewFocusSet) viewFocus.x += dx;
        }

        protected override void SnapToTarget()
        {
            var s = Styled;
            if (s == null)
            {
                base.SnapToTarget();
                return;
            }
            viewFocus = new Vector3(targetPosition.x, 0f, targetPosition.z);
            viewFocusSet = true;
            UpdateFogOfWarZoomLevel();
            PlaceStyledCamera(s);
        }

        void CalculatePitchFromZoom()
        {
            // Camera X rotation starts at 90 (straight down) and decreases as we zoom in
            // Final camera X rotation = 90 - maxZoomedInPitchAngle
            // Example: 90 - 15 = 75 when fully zoomed in

            if (currentZoom >= straightDownThreshold)
            {
                // Zoomed out past threshold - straight down
                currentPitchAngle = 90f;
            }
            else
            {
                // Between minZoom and threshold - interpolate from (90 - maxZoomedInPitchAngle) to 90
                float t = (currentZoom - minZoom) / (straightDownThreshold - minZoom);
                float minAngle = 90f - maxZoomedInPitchAngle;  // e.g., 90 - 15 = 75
                currentPitchAngle = Mathf.Lerp(minAngle, 90f, t);
            }

            currentPitchAngle = Mathf.Clamp(currentPitchAngle, 0f, 90f);
        }

        void UpdateCameraTransform()
        {
            if (mapCamera == null) return;

            // Camera X rotation is directly currentPitchAngle
            // Ranges from 90 (straight down) to (90 - maxZoomedInPitchAngle) when zoomed in

            Vector3 focusPoint = targetPosition;

            float cameraXRotation = currentPitchAngle;

            // Convert to radians for position calculation
            float angleRad = cameraXRotation * Mathf.Deg2Rad;

            // Position camera: height and distance based on angle
            // At 90: directly above (max height, no Z offset)
            // At lower angles: further back in Z, lower in Y
            Vector3 offset = new Vector3(
                0f,
                Mathf.Sin(angleRad) * currentDistance,  // Height
                -Mathf.Cos(angleRad) * currentDistance  // Distance back (negative = south)
            );

            mapCamera.transform.position = focusPoint + offset;
            mapCamera.transform.rotation = Quaternion.Euler(cameraXRotation, 0f, 0f);

            #if UNITY_EDITOR
            // Debug: Log current pitch angle
            if (global::Utils.KeyboardFocus.KeyDown(KeyCode.P))
            {
                ArchonLogger.Log($"Pitch Angle: {currentPitchAngle:F1}, Camera X Rot: {cameraXRotation:F1}, Zoom: {currentZoom:F2}, Distance: {currentDistance:F1}", "map_rendering");
            }
            #endif
        }

        protected override void ApplyZoom(float zoom)
        {
            // Map zoom value (minZoom-maxZoom) to distance (minDistance-maxDistance)
            // Higher zoom value = further away (zoomed out)
            float t = (zoom - minZoom) / (maxZoom - minZoom);
            currentDistance = Mathf.Lerp(minDistance, maxDistance, t);
        }

        protected override float GetCameraViewHeight()
        {
            var s = Styled;
            if (s != null)   // ground seen top to bottom, near enough: the camera all but looks straight down
                return 2f * HeightPxAt(currentZoom, s) * WorldPerMapPx * Mathf.Tan(mapCamera.fieldOfView * 0.5f * Mathf.Deg2Rad);

            // Calculate view height at ground plane based on distance and FOV
            float halfFOV = mapCamera.fieldOfView * 0.5f * Mathf.Deg2Rad;
            float viewHeight = 2f * currentDistance * Mathf.Tan(halfFOV);
            return viewHeight;
        }

        protected override float GetCameraViewWidth()
        {
            return GetCameraViewHeight() * mapCamera.aspect;
        }

        protected override Vector3 GetWorldPositionAtMouse(Vector3 mouseScreenPos)
        {
            // Raycast from camera to ground plane (Y = 0)
            Ray ray = mapCamera.ScreenPointToRay(mouseScreenPos);
            Plane groundPlane = new Plane(Vector3.up, Vector3.zero);

            if (groundPlane.Raycast(ray, out float enter))
            {
                return ray.GetPoint(enter);
            }

            return mapCamera.transform.position; // Fallback
        }

        protected override Vector3 GetCameraFocusPoint()
        {
            // For perspective, focus point is the target position on the ground
            return targetPosition;
        }

        protected override float GetZoomRatio(float newZoom, float oldZoom)
        {
            var s = Styled;
            if (s != null) return HeightPxAt(newZoom, s) / HeightPxAt(oldZoom, s);

            // Calculate distance ratio for perspective zoom
            float newDistance = Mathf.Lerp(minDistance, maxDistance, (newZoom - minZoom) / (maxZoom - minZoom));
            float oldDistance = Mathf.Lerp(minDistance, maxDistance, (oldZoom - minZoom) / (maxZoom - minZoom));
            return newDistance / oldDistance;
        }

        protected override Vector3 ScreenToWorldDelta(Vector3 screenDelta)
        {
            // Convert screen delta to world delta at ground plane
            Vector3 screenPos = Input.mousePosition;
            Vector3 worldPosBefore = GetWorldPositionAtMouse(screenPos);
            Vector3 worldPosAfter = GetWorldPositionAtMouse(screenPos + screenDelta);

            return worldPosBefore - worldPosAfter;
        }

        protected override void ClampVerticalPosition()
        {
            var s = Styled;
            if (s != null)
            {
                // the view may go past the map's top and bottom by the style's outside; when it sees more than
                // that, it stays centred
                float half = GetCameraViewHeight() * 0.5f;
                float limit = actualMapHeight * 0.5f + s.Outside * WorldPerMapPx - half;
                targetPosition.z = limit > 0f ? Mathf.Clamp(targetPosition.z, -limit, limit) : 0f;
                return;
            }
            // Calculate visible height at ground plane
            float viewHeight = GetCameraViewHeight();
            float maxZ = (actualMapHeight / 2f) - (viewHeight / 2f);
            float minZ = -(actualMapHeight / 2f) + (viewHeight / 2f);

            targetPosition.z = Mathf.Clamp(targetPosition.z, minZ, maxZ);

            // Don't clamp actual camera position - it's derived from targetPosition
        }

        #if UNITY_EDITOR
        /// <summary>
        /// Debug gizmos for camera focus point
        /// </summary>
        void OnDrawGizmos()
        {
            if (mapCamera == null || !isInitialized) return;

            // Draw focus point
            Gizmos.color = Color.yellow;
            Gizmos.DrawWireSphere(targetPosition, 1f);

            // Draw camera view frustum
            Gizmos.color = Color.cyan;
            Vector3 camPos = mapCamera.transform.position;
            Gizmos.DrawLine(camPos, targetPosition);
        }
        #endif
    }
}
