using UnityEngine;
using System.Collections.Generic;
using Core;
using Core.Events;
using Core.Units;
using Map.Rendering;
using Map.Utils;

namespace StarterKit
{
    /// <summary>
    /// Unit visualization. Renders unit count badges at province centers using GPU instancing.
    /// Uses BillboardAtlasGenerator for number display (0-99).
    /// </summary>
    public class UnitVisualization : MonoBehaviour
    {
        [Header("Configuration")]
        [SerializeField] private float unitHeight = 2f;
        [SerializeField] private float badgeScale = 4f;

        [Header("References")]
        [SerializeField] private BillboardAtlasGenerator atlasGenerator;

        [Header("Path Rendering")]
        [SerializeField] private bool enablePathLines = true;

        [Header("Debug")]
        [SerializeField] private bool logDebug = true;

        // Dependencies
        private GameState gameState;
        private UnitSystem unitSystem;
        private ProvinceCenterLookup centerLookup;
        private CompositeDisposable subscriptions;
        private UnitPathRenderer pathRenderer;

        // GPU instancing data
        private Mesh quadMesh;
        private Material badgeMaterial;
        private List<Matrix4x4> matrices = new List<Matrix4x4>();
        private List<float> displayValues = new List<float>();
        private List<float> scaleValues = new List<float>();
        private MaterialPropertyBlock propertyBlock;

        // Tracking
        private Dictionary<ushort, UnitTrackData> trackedUnits = new Dictionary<ushort, UnitTrackData>();
        private Dictionary<ushort, int> provinceUnitCounts = new Dictionary<ushort, int>();
        private bool isDirty = false;
        private bool isInitialized = false;

        private struct UnitTrackData
        {
            public ushort provinceID;
            public ushort countryID;
        }

        public bool IsInitialized => isInitialized;

        public void Initialize(GameState gameStateRef, UnitSystem unitSystemRef)
        {
            if (isInitialized)
            {
                ArchonLogger.LogWarning("UnitVisualization: Already initialized", "starter_kit");
                return;
            }

            gameState = gameStateRef;
            unitSystem = unitSystemRef;

            // Get map dependencies from ArchonEngine
            var engine = Engine.ArchonEngine.Instance;
            if (engine == null || engine.ProvinceMapping == null || engine.TextureManager == null)
            {
                ArchonLogger.LogError("UnitVisualization: ArchonEngine, ProvinceMapping, or TextureManager not found", "starter_kit");
                return;
            }

            // Find map mesh
            var meshRenderer = engine.MapMeshRenderer;
            if (meshRenderer == null)
            {
                ArchonLogger.LogError("UnitVisualization: Map MeshRenderer not found", "starter_kit");
                return;
            }

            // Initialize province center lookup (shared ENGINE utility)
            centerLookup = new ProvinceCenterLookup();
            centerLookup.Initialize(
                engine.ProvinceMapping,
                meshRenderer.transform,
                engine.TextureManager.MapWidth,
                engine.TextureManager.MapHeight,
                engine.TextureManager // centers from the province ID texture
            );

            if (!centerLookup.IsInitialized)
            {
                ArchonLogger.LogError("UnitVisualization: Failed to initialize center lookup", "starter_kit");
                return;
            }

            // Initialize path renderer for movement visualization
            if (enablePathLines)
            {
                var pathRendererObj = new GameObject("UnitPathRenderer");
                pathRendererObj.transform.SetParent(transform);
                pathRenderer = pathRendererObj.AddComponent<UnitPathRenderer>();
                pathRenderer.Initialize(gameState, centerLookup);
            }

            // Create rendering resources
            CreateRenderingResources();

            // Subscribe to unit events (tokens auto-disposed on OnDestroy)
            subscriptions = new CompositeDisposable();
            subscriptions.Add(gameState.EventBus.Subscribe<UnitCreatedEvent>(OnUnitCreated));
            subscriptions.Add(gameState.EventBus.Subscribe<UnitDestroyedEvent>(OnUnitDestroyed));
            subscriptions.Add(gameState.EventBus.Subscribe<UnitMovedEvent>(OnUnitMoved));

            // Units created before this initialized (scenario start, loaded save) sent their
            // UnitCreatedEvent before we subscribed: seed from the unit system
            if (gameState.Units != null)
            {
                foreach (ushort unitId in gameState.Units.GetAllUnits())
                {
                    var unit = gameState.Units.GetUnit(unitId);
                    trackedUnits[unitId] = new UnitTrackData { provinceID = unit.provinceID, countryID = unit.countryID };
                }
            }

            isInitialized = true;
            isDirty = true;

            ArchonLogger.Log("UnitVisualization: Initialized", "starter_kit");
        }

        private void CreateRenderingResources()
        {
            // Create vertical quad mesh (shader handles billboarding)
            quadMesh = new Mesh();
            quadMesh.name = "UnitBadgeQuad";
            quadMesh.vertices = new Vector3[]
            {
                new Vector3(-0.5f, -0.5f, 0f),
                new Vector3(0.5f, -0.5f, 0f),
                new Vector3(-0.5f, 0.5f, 0f),
                new Vector3(0.5f, 0.5f, 0f)
            };
            quadMesh.uv = new Vector2[]
            {
                new Vector2(0f, 0f),
                new Vector2(1f, 0f),
                new Vector2(0f, 1f),
                new Vector2(1f, 1f)
            };
            // Double-sided
            quadMesh.triangles = new int[] { 0, 2, 1, 2, 3, 1, 1, 2, 0, 1, 3, 2 };
            quadMesh.RecalculateNormals();
            quadMesh.RecalculateBounds();

            // Load material from Resources (ensures shader is included in build)
            var baseMaterial = Resources.Load<Material>("Shaders/InstancedAtlasBadgeMaterial");
            if (baseMaterial == null)
            {
                ArchonLogger.LogError("UnitVisualization: Shaders/InstancedAtlasBadgeMaterial not found in Resources!", "starter_kit");
                return;
            }

            // Create instance so we don't modify the asset
            badgeMaterial = new Material(baseMaterial);

            // A material whose shader reference broke (e.g. the shader file moved and got a new
            // GUID) silently renders nothing with Unity's error shader: fall back by name
            if (badgeMaterial.shader == null || !badgeMaterial.shader.isSupported || badgeMaterial.shader.name == "Hidden/InternalErrorShader")
            {
                var shader = Shader.Find("Engine/InstancedAtlasBadge");
                if (shader != null)
                {
                    ArchonLogger.LogWarning("UnitVisualization: badge material shader missing, using Engine/InstancedAtlasBadge by name", "starter_kit");
                    badgeMaterial.shader = shader;
                }
                else
                {
                    ArchonLogger.LogError("UnitVisualization: badge shader Engine/InstancedAtlasBadge not found", "starter_kit");
                }
            }
            badgeMaterial.enableInstancing = true;
            badgeMaterial.renderQueue = 3000; // Render on top of map

            // Set background color (black with some transparency)
            badgeMaterial.SetColor("_BackgroundColor", new Color(0f, 0f, 0f, 0.8f));

            // Set atlas texture if generator is available
            if (atlasGenerator != null)
            {
                var atlas = atlasGenerator.AtlasTexture;
                if (atlas != null)
                {
                    badgeMaterial.SetTexture("_NumberAtlas", atlas);
                    ArchonLogger.Log($"UnitVisualization: Atlas assigned: {atlas.width}x{atlas.height}", "starter_kit");
                }
                else
                {
                    ArchonLogger.LogWarning("UnitVisualization: Atlas texture is null!", "starter_kit");
                }
            }
            else
            {
                ArchonLogger.LogWarning("UnitVisualization: BillboardAtlasGenerator not assigned - create one and assign it", "starter_kit");
            }

            propertyBlock = new MaterialPropertyBlock();

            ArchonLogger.Log($"UnitVisualization: Created material with shader '{badgeMaterial.shader.name}'", "starter_kit");
        }

        private void OnUnitCreated(UnitCreatedEvent evt)
        {
            if (evt.Layer != 0) return; // GameState.Units only, not the game's other unit layers
            trackedUnits[evt.UnitID] = new UnitTrackData
            {
                provinceID = evt.ProvinceID,
                countryID = evt.CountryID
            };
            isDirty = true;

            if (logDebug)
                ArchonLogger.Log($"UnitVisualization: Tracking unit {evt.UnitID} in province {evt.ProvinceID}", "starter_kit");
        }

        private void OnUnitDestroyed(UnitDestroyedEvent evt)
        {
            if (evt.Layer != 0) return; // GameState.Units only, not the game's other unit layers
            trackedUnits.Remove(evt.UnitID);
            isDirty = true;

            if (logDebug)
                ArchonLogger.Log($"UnitVisualization: Removed unit {evt.UnitID}", "starter_kit");
        }

        private void OnUnitMoved(UnitMovedEvent evt)
        {
            if (evt.Layer != 0) return; // GameState.Units only, not the game's other unit layers
            if (trackedUnits.TryGetValue(evt.UnitID, out var data))
            {
                data.provinceID = evt.NewProvinceID;
                trackedUnits[evt.UnitID] = data;
                isDirty = true;
            }
        }

        void LateUpdate()
        {
            if (!isInitialized) return;

            if (isDirty && Core.Systems.SimulationThread.IsStateAvailable)
            {
                RebuildMatrices();
                isDirty = false;
            }

            // Render all badges with per-instance display values
            if (matrices.Count > 0 && badgeMaterial != null && quadMesh != null)
            {
                // Clear and set per-instance properties
                propertyBlock.Clear();
                propertyBlock.SetFloatArray("_DisplayValue", displayValues.ToArray());
                propertyBlock.SetFloatArray("_Scale", scaleValues.ToArray());

                // Debug: log occasionally to see if rendering is happening
                if (Time.frameCount % 300 == 0 && logDebug)
                {
                    ArchonLogger.Log($"UnitVisualization: Rendering {matrices.Count} badges", "starter_kit");
                }

                Graphics.DrawMeshInstanced(quadMesh, 0, badgeMaterial, matrices.ToArray(), matrices.Count, propertyBlock);
            }
        }

        private void RebuildMatrices()
        {
            matrices.Clear();
            displayValues.Clear();
            scaleValues.Clear();
            provinceUnitCounts.Clear();

            if (logDebug)
                ArchonLogger.Log($"UnitVisualization: RebuildMatrices called, {trackedUnits.Count} tracked units", "starter_kit");

            // Count units per province
            foreach (var kvp in trackedUnits)
            {
                var provinceId = kvp.Value.provinceID;
                if (provinceId == 0) continue;

                if (!provinceUnitCounts.ContainsKey(provinceId))
                    provinceUnitCounts[provinceId] = 0;

                provinceUnitCounts[provinceId]++;
            }

            // Create one badge per province with units
            foreach (var kvp in provinceUnitCounts)
            {
                var provinceId = kvp.Key;
                var unitCount = kvp.Value;

                if (!centerLookup.TryGetProvinceCenter(provinceId, out Vector3 worldPos))
                {
                    if (logDebug)
                        ArchonLogger.LogWarning($"UnitVisualization: Failed to get center for province {provinceId}", "starter_kit");
                    continue;
                }

                // Position badge above map
                var badgePos = new Vector3(worldPos.x, unitHeight, worldPos.z);
                var matrix = Matrix4x4.TRS(badgePos, Quaternion.identity, Vector3.one);
                matrices.Add(matrix);

                // Clamp to 0-99 for atlas display
                displayValues.Add(Mathf.Min(unitCount, 99));
                scaleValues.Add(badgeScale);

                if (logDebug)
                    ArchonLogger.Log($"UnitVisualization: Badge at province {provinceId}, count={unitCount}, pos={badgePos}", "starter_kit");
            }

            if (logDebug)
                ArchonLogger.Log($"UnitVisualization: Rebuilt {matrices.Count} badges, material={badgeMaterial != null}, mesh={quadMesh != null}", "starter_kit");
        }

        void OnDestroy()
        {
            subscriptions?.Dispose();

            if (quadMesh != null)
                Destroy(quadMesh);
            if (badgeMaterial != null)
                Destroy(badgeMaterial);
        }
    }
}
