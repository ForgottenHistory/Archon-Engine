using UnityEngine;
using Map.Rendering;

namespace Map.CameraControllers
{
    /// <summary>
    /// ENGINE LAYER: Base class for grand strategy camera controllers
    /// Provides shared functionality: pan, drag, edge scroll, wrapping, smooth movement
    /// Derived classes implement specific projection modes (orthographic vs perspective)
    /// </summary>
    public abstract class BaseCameraController : MonoBehaviour
    {
        [Header("Map References")]
        public GameObject mapPlane;
        public float mapWorldWidth = 100f;
        public float mapWorldHeight = 100f;

        [Header("Camera Settings")]
        public UnityEngine.Camera mapCamera;
        public float minZoom = 0.1f;
        public float maxZoom = 5f;
        public float zoomSpeed = 1f;
        public float currentZoom = 4f;

        [Header("Scrolling Settings")]
        public float dragSpeed = 1f;
        public float edgeScrollSpeed = 30f;
        public float edgeScrollBorder = 20f;
        public float arrowKeySpeed = 40f;
        public bool enableEdgeScroll = true;
        public bool enableDragScroll = true;
        public bool enableArrowKeys = true;

        [Header("Smooth Movement")]
        [Tooltip("Smoothing for camera position (0 = instant, higher = smoother)")]
        [Range(0f, 0.5f)]
        public float positionSmoothTime = 0.15f;

        [Tooltip("Smoothing for zoom transitions (0 = instant, higher = smoother)")]
        [Range(0f, 0.5f)]
        public float zoomSmoothTime = 0.1f;

        [Tooltip("Enable zoom-to-cursor (zoom toward mouse position instead of screen center)")]
        public bool zoomToCursor = true;

        [Tooltip("Scale movement speed with zoom level (faster when zoomed out)")]
        public bool scaleSpeedWithZoom = true;

        [Header("Wrapping")]
        [Tooltip("The map wraps around horizontally (the visual style's camera wrap overrides this)")]
        public bool enableHorizontalWrapping = true;
        public bool clampVerticalMovement = true;

        [Header("Unit Visibility")]
        [Tooltip("Hide unit visuals when zoomed out above this level")]
        public float hideUnitsAboveZoom = 3.5f;

        [Header("Fog of War")]
        [Tooltip("Disable fog of war when zoomed out above this level (0 = always enabled)")]
        public float disableFogOfWarAboveZoom = 4.0f;
        [Tooltip("Fade transition time when enabling/disabling fog of war (0 = instant)")]
        [Range(0f, 2f)]
        public float fogOfWarFadeTime = 0.5f;

        [Header("Map Labels")]
        [Tooltip("Threshold for switching between province/country labels")]
        public float labelSwitchZoomThreshold = 2.5f;

        /// <summary>The map's size in map pixels (set by the engine before Initialize), for settings given in map
        /// px (MapCameraStyle). Zero when unknown.</summary>
        public Vector2Int MapPixelSize { get; set; }

        /// <summary>World units per map pixel (from the map plane and MapPixelSize), 0 when unknown.</summary>
        protected float WorldPerMapPx => MapPixelSize.x > 0 && actualMapWidth > 0f ? actualMapWidth / MapPixelSize.x : 0f;

        // Protected state accessible to derived classes
        protected float currentFogOfWarDisable = 0f;
        protected float targetFogOfWarDisable = 0f;

        // Private state
        private MapWrapViews wrapViews;
        private Vector3 lastMousePosition;
        private bool isDragging = false;
        protected float actualMapWidth;
        protected float actualMapHeight;
        protected bool isInitialized = false;

        // Smooth movement
        protected Vector3 targetPosition;
        protected Vector3 positionVelocity;
        protected float targetZoom;
        protected float zoomVelocity;

        void Start()
        {
            // Don't initialize yet - wait for explicit call
        }

        public virtual void Initialize()
        {
            if (isInitialized) return;

            SetupCamera();
            CalculateMapDimensions();
            MapWrap.Enabled = Wraps && actualMapWidth > 0f;
            MapWrap.WorldWidth = actualMapWidth;
            MapWrap.MapCenterX = MapCenterX;

            // Apply initial zoom
            targetZoom = currentZoom;
            targetPosition = mapCamera.transform.position;
            ApplyZoom(currentZoom);

            UpdateFogOfWarZoomLevel();

            isInitialized = true;
            ArchonLogger.Log($"{GetType().Name} initialized successfully", "map_rendering");
        }

        /// <summary>
        /// Setup camera - derived classes override to set projection mode
        /// </summary>
        protected virtual void SetupCamera()
        {
            if (mapCamera == null)
            {
                mapCamera = GetComponent<UnityEngine.Camera>();
                if (mapCamera == null)
                {
                    mapCamera = UnityEngine.Camera.main;
                }
            }
        }

        void CalculateMapDimensions()
        {
            if (mapPlane != null)
            {
                Vector3 planeScale = mapPlane.transform.localScale;
                actualMapWidth = planeScale.x * 10f;
                actualMapHeight = planeScale.z * 10f;
                ArchonLogger.Log($"Map dimensions: {actualMapWidth} x {actualMapHeight} world units", "map_rendering");
            }
        }

        /// <summary>Whether the map wraps horizontally: the visual style's camera wrap when it has one, else
        /// enableHorizontalWrapping.</summary>
        public bool Wraps => MapCameraStyles.Current?.Wrap ?? enableHorizontalWrapping;

        static readonly int MapWrapXId = Shader.PropertyToID("_ArchonMapWrapX");

        float MapCenterX => mapPlane != null ? mapPlane.transform.position.x : 0f;

        /// <summary>Wrap state for this frame: MapWrap for other code, the views of the map's other copies.</summary>
        void UpdateWrap()
        {
            bool wraps = Wraps && actualMapWidth > 0f;
            MapWrap.Enabled = wraps;
            Shader.SetGlobalFloat(MapWrapXId, wraps ? 1f : 0f);
            MapWrap.WorldWidth = actualMapWidth;
            MapWrap.MapCenterX = MapCenterX;
            MapWrap.ViewCenterX = GetCameraFocusPoint().x;
            if (!wraps)
            {
                wrapViews?.Dispose();
                wrapViews = null;
                return;
            }
            HandleWrapping();
            MapWrap.ViewCenterX = GetCameraFocusPoint().x;
            if (wrapViews == null) wrapViews = new MapWrapViews(mapCamera, mapPlane);
            var mr = mapPlane != null ? mapPlane.GetComponent<MeshRenderer>() : null;
            float reliefDepth = mr != null && mr.sharedMaterial != null && mr.sharedMaterial.HasProperty("_HeightScale")
                ? 0.5f * mr.sharedMaterial.GetFloat("_HeightScale") : 0f;
            wrapViews.Update(actualMapWidth, MapCenterX, reliefDepth);
        }

        protected virtual void OnDestroy()
        {
            wrapViews?.Dispose();
            wrapViews = null;
            MapWrap.Enabled = false;
        }

        void Update()
        {
            if (!isInitialized) return;

            // Unfocused window or pointer off the view (another monitor): the map takes no input from the player.
            // Injected input (InjectWheel, InjectPan) works all the same.
            bool inputLive = Application.isFocused && PointerInsideView();
            HandleZoom(inputLive);
            if (inputLive)
            {
                HandleDragScroll();
                HandleEdgeScroll();
            }
            else
            {
                isDragging = false;
            }
            HandleArrowKeys(Application.isFocused);

            ApplySmoothMovement();

            if (clampVerticalMovement)
            {
                ClampVerticalPosition();
            }

            UpdateWrap();
        }

        /// <summary>
        /// Set by UI that wants the mouse wheel (scroll lists): while true the map does not zoom.
        /// </summary>
        public static bool ScrollCaptured;

        /// <summary>
        /// Set by the game: whether the wheel at a screen position (pixels, y up) belongs to the UI there (a panel, a
        /// list), not the map. Asked only when the wheel turns.
        /// </summary>
        public static System.Func<Vector2, bool> ScrollBlocked;

        // Injected input (tools and tests, e.g. the debug bridge's camera command): wheel notches and a held pan, as
        // if from the player, so a routine can be run the same way every time
        private float injectedScroll;
        private Vector2? injectedCursor;
        private Vector3 injectedPan;
        private float injectedPanSeconds;

        /// <summary>Turn the wheel by notches (positive = in, as the wheel turned away from the player), with the
        /// pointer at a fraction of the screen (0..1 from the bottom left; null = where the mouse is).</summary>
        public void InjectWheel(float notches, Vector2? screenFraction = null)
        {
            injectedScroll += notches * 0.1f;
            injectedCursor = screenFraction;
        }

        /// <summary>Hold a pan direction (x east, z north; each -1, 0 or 1) for seconds, as the arrow keys do.</summary>
        public void InjectPan(Vector3 direction, float seconds)
        {
            injectedPan = direction;
            injectedPanSeconds = seconds;
        }

        void HandleZoom(bool inputLive)
        {
            if (ScrollCaptured) return;
            float scrollDelta = (inputLive ? Input.GetAxis("Mouse ScrollWheel") : 0f) + injectedScroll;
            Vector2? cursor = injectedCursor;
            injectedScroll = 0f;
            injectedCursor = null;

            if (scrollDelta != 0 && ScrollBlocked != null
                && ScrollBlocked(cursor is Vector2 c ? new Vector2(c.x * Screen.width, c.y * Screen.height) : (Vector2)Input.mousePosition))
                scrollDelta = 0f;
            if (scrollDelta != 0 && mapCamera != null)
            {
                float oldZoom = targetZoom;
                targetZoom = Mathf.Clamp(ZoomAfterScroll(targetZoom, scrollDelta), minZoom, maxZoom);

                // Zoom to cursor
                if (zoomToCursor && oldZoom != targetZoom)
                {
                    Vector3 mousePos = cursor is Vector2 f
                        ? new Vector3(f.x * Screen.width, f.y * Screen.height, 0f) : Input.mousePosition;
                    Vector3 worldPosBefore = GetWorldPositionAtMouse(mousePos);

                    // Derived classes handle zoom application differently
                    // against the target before this notch (the focus is the target): quick notches each scale
                    // about the cursor once, instead of again from the drawn zoom
                    float zoomRatio = GetZoomRatio(targetZoom, oldZoom);

                    Vector3 offset = (worldPosBefore - GetCameraFocusPoint()) * (1f - zoomRatio);
                    targetPosition += new Vector3(offset.x, 0, offset.z);
                }
            }
        }

        static bool PointerInsideView()
        {
            Vector3 m = Input.mousePosition;
            return m.x >= 0f && m.y >= 0f && m.x <= Screen.width && m.y <= Screen.height;
        }

        void HandleDragScroll()
        {
            if (!enableDragScroll) return;

            bool dragButton = Input.GetMouseButton(2) || (Input.GetMouseButton(1) && Input.GetKey(KeyCode.LeftShift));

            if (dragButton && !isDragging)
            {
                isDragging = true;
                lastMousePosition = Input.mousePosition;
            }
            else if (!dragButton && isDragging)
            {
                isDragging = false;
            }

            if (isDragging)
            {
                Vector3 mouseDelta = Input.mousePosition - lastMousePosition;
                Vector3 worldDelta = ScreenToWorldDelta(mouseDelta);

                worldDelta *= dragSpeed;

                targetPosition += worldDelta;
                mapCamera.transform.position += worldDelta;
                lastMousePosition = Input.mousePosition;
            }
        }

        /// <summary>
        /// Set by UI that covers the screen (a full-screen view): while true the pointer at a screen edge does not
        /// move the map.
        /// </summary>
        public static bool EdgeScrollCaptured;

        void HandleEdgeScroll()
        {
            if (!enableEdgeScroll || isDragging || EdgeScrollCaptured) return;

            Vector3 mousePos = Input.mousePosition;
            Vector3 moveDirection = Vector3.zero;

            if (mousePos.x >= 0 && mousePos.x <= edgeScrollBorder)
            {
                moveDirection.x = -1;
            }
            else if (mousePos.x <= Screen.width && mousePos.x >= Screen.width - edgeScrollBorder)
            {
                moveDirection.x = 1;
            }

            if (mousePos.y >= 0 && mousePos.y <= edgeScrollBorder)
            {
                moveDirection.z = -1;
            }
            else if (mousePos.y <= Screen.height && mousePos.y >= Screen.height - edgeScrollBorder)
            {
                moveDirection.z = 1;
            }

            if (moveDirection != Vector3.zero)
                targetPosition += PanVelocity(moveDirection, edgeScrollSpeed) * Time.deltaTime;
        }

        void HandleArrowKeys(bool inputLive)
        {
            if (!enableArrowKeys) return;

            Vector3 moveDirection = Vector3.zero;

            if (inputLive && global::Utils.KeyboardFocus.Key(KeyCode.LeftArrow))
            {
                moveDirection.x = -1;
            }
            else if (inputLive && global::Utils.KeyboardFocus.Key(KeyCode.RightArrow))
            {
                moveDirection.x = 1;
            }

            if (inputLive && global::Utils.KeyboardFocus.Key(KeyCode.DownArrow))
            {
                moveDirection.z = -1;
            }
            else if (inputLive && global::Utils.KeyboardFocus.Key(KeyCode.UpArrow))
            {
                moveDirection.z = 1;
            }

            if (injectedPanSeconds > 0f)
            {
                moveDirection = injectedPan;
                injectedPanSeconds -= Time.unscaledDeltaTime;
            }

            if (moveDirection != Vector3.zero)
                targetPosition += PanVelocity(moveDirection, arrowKeySpeed) * Time.deltaTime;
        }

        /// <summary>
        /// Apply smooth damping to camera position and zoom
        /// Derived classes override to handle zoom application differently
        /// </summary>
        protected virtual void ApplySmoothMovement()
        {
            if (mapCamera == null) return;

            // Smooth zoom transition
            if (Mathf.Abs(currentZoom - targetZoom) > 0.001f)
            {
                if (zoomSmoothTime > 0f)
                {
                    currentZoom = Mathf.SmoothDamp(currentZoom, targetZoom, ref zoomVelocity, zoomSmoothTime);
                }
                else
                {
                    currentZoom = targetZoom;
                }
                ApplyZoom(currentZoom);
            }

            UpdateFogOfWarZoomLevel();

            // Smooth position transition
            if (Vector3.Distance(mapCamera.transform.position, targetPosition) > 0.001f)
            {
                if (positionSmoothTime > 0f)
                {
                    Vector3 smoothedPosition = Vector3.SmoothDamp(mapCamera.transform.position, targetPosition, ref positionVelocity, positionSmoothTime);
                    mapCamera.transform.position = smoothedPosition;
                }
                else
                {
                    mapCamera.transform.position = targetPosition;
                }
            }
        }

        protected void UpdateFogOfWarZoomLevel()
        {
            if (disableFogOfWarAboveZoom <= 0f) return;

            bool shouldDisableFog = currentZoom >= disableFogOfWarAboveZoom;
            targetFogOfWarDisable = shouldDisableFog ? 1.0f : 0.0f;

            if (Mathf.Abs(currentFogOfWarDisable - targetFogOfWarDisable) > 0.001f)
            {
                if (fogOfWarFadeTime > 0f)
                {
                    float fadeSpeed = 1f / fogOfWarFadeTime;
                    currentFogOfWarDisable = Mathf.MoveTowards(currentFogOfWarDisable, targetFogOfWarDisable, fadeSpeed * Time.deltaTime);
                }
                else
                {
                    currentFogOfWarDisable = targetFogOfWarDisable;
                }
            }

            MapShaderGlobals.SetFogOfWarZoomDisable(currentFogOfWarDisable);
        }

        float GetZoomSpeedMultiplier()
        {
            if (!scaleSpeedWithZoom) return 1f;

            float zoomNormalized = (currentZoom - minZoom) / (maxZoom - minZoom);
            return Mathf.Lerp(0.5f, 2.0f, zoomNormalized);
        }

        void HandleWrapping()
        {
            // the camera stays over the map's own copy: past an edge it moves a map width back (the view is the same)
            Vector3 camPos = mapCamera.transform.position;
            float halfWidth = actualMapWidth / 2f;
            float center = MapCenterX;

            if (camPos.x > center + halfWidth)
            {
                camPos.x -= actualMapWidth;
                mapCamera.transform.position = camPos;
                targetPosition.x -= actualMapWidth;
                OnWrapped(-actualMapWidth);
            }
            else if (camPos.x < center - halfWidth)
            {
                camPos.x += actualMapWidth;
                mapCamera.transform.position = camPos;
                targetPosition.x += actualMapWidth;
                OnWrapped(actualMapWidth);
            }
        }

        protected virtual void ClampVerticalPosition()
        {
            // Derived classes override - different for ortho vs perspective
        }

        // Public API
        /// <summary>Pan (smoothly) so the view is centred on a point on the map; the zoom stays.</summary>
        public void CenterCameraOn(Vector3 worldPosition) => LookAt(worldPosition);

        /// <summary>
        /// Centre the view on a point on the map. zoom: the zoom to end at (NaN keeps the current one; clamped to
        /// minZoom..maxZoom). instant: jump there this frame instead of gliding.
        /// </summary>
        public void LookAt(Vector3 worldPosition, float zoom = float.NaN, bool instant = false)
        {
            // targetPosition is the camera position (orthographic) or the ground focus (perspective): x/z only.
            // On a wrapping map, the copy of the point nearest the view: the short way across the seam
            targetPosition.x = Wraps ? MapWrap.Near(worldPosition.x, targetPosition.x) : worldPosition.x;
            targetPosition.z = worldPosition.z;
            if (!float.IsNaN(zoom)) targetZoom = Mathf.Clamp(zoom, minZoom, maxZoom);
            if (!instant) return;
            currentZoom = targetZoom;
            zoomVelocity = 0f;
            positionVelocity = Vector3.zero;
            SnapToTarget();
        }

        /// <summary>Put the drawn camera where its target is at once (LookAt instant): zoom already set.</summary>
        protected virtual void SnapToTarget()
        {
            ApplyZoom(currentZoom);
            mapCamera.transform.position = targetPosition;
            ApplySmoothMovement();   // perspective: places the camera around the focus
        }

        /// <summary>The target zoom after the wheel turned by scrollDelta (Input "Mouse ScrollWheel": 0.1 a notch,
        /// positive away from the player = in). Clamped by the caller.</summary>
        protected virtual float ZoomAfterScroll(float zoom, float scrollDelta) => zoom - scrollDelta * zoomSpeed;

        /// <summary>World velocity of a key or screen edge pan in direction (x east, z north; each -1, 0 or 1), from
        /// the controller's speed setting for that input.</summary>
        protected virtual Vector3 PanVelocity(Vector3 direction, float speed) =>
            direction.normalized * speed * GetZoomSpeedMultiplier();

        /// <summary>The view wrapped around the map horizontally by dx world units (camera and target moved).</summary>
        protected virtual void OnWrapped(float dx) { }

        /// <summary>Map coordinates (0..1, v = 0 at the map's top row, like map pixels / map size) to world.</summary>
        public Vector3 MapUVToWorld(Vector2 uvFromTop)
        {
            var mesh = mapPlane.GetComponent<MeshFilter>()?.sharedMesh;
            Bounds b = mesh != null ? mesh.bounds : new Bounds(Vector3.zero, new Vector3(10f, 0f, 10f));
            var local = new Vector3(b.min.x + uvFromTop.x * b.size.x, 0f, b.min.z + (1f - uvFromTop.y) * b.size.z);
            return mapPlane.transform.TransformPoint(local);
        }

        /// <summary>The point the view is centred on, and the target zoom.</summary>
        public Vector3 FocusPoint => GetCameraFocusPoint();
        public float TargetZoom => targetZoom;

        public Bounds GetCameraBounds()
        {
            float height = GetCameraViewHeight();
            float width = GetCameraViewWidth();
            return new Bounds(GetCameraFocusPoint(), new Vector3(width, 0, height));
        }

        // Abstract methods - derived classes must implement
        /// <summary>
        /// Apply zoom value to camera (orthographic size vs perspective distance/angle)
        /// </summary>
        protected abstract void ApplyZoom(float zoom);

        /// <summary>
        /// Get camera view height in world units
        /// </summary>
        protected abstract float GetCameraViewHeight();

        /// <summary>
        /// Get camera view width in world units
        /// </summary>
        protected abstract float GetCameraViewWidth();

        /// <summary>
        /// Get world position at mouse cursor
        /// </summary>
        protected abstract Vector3 GetWorldPositionAtMouse(Vector3 mouseScreenPos);

        /// <summary>
        /// Get camera focus point (orthographic: camera position, perspective: raycast to ground)
        /// </summary>
        protected abstract Vector3 GetCameraFocusPoint();

        /// <summary>
        /// Get zoom ratio between two zoom levels (for zoom-to-cursor)
        /// </summary>
        protected abstract float GetZoomRatio(float newZoom, float oldZoom);

        /// <summary>
        /// Convert screen space delta to world space delta (for dragging)
        /// </summary>
        protected abstract Vector3 ScreenToWorldDelta(Vector3 screenDelta);
    }
}
