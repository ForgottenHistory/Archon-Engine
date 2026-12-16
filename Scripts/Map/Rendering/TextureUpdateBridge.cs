using UnityEngine;
using UnityEngine.Rendering;
using System.Collections.Generic;
using Core;
using Core.Systems;
using Map.Province;

namespace Map.Rendering
{
    /// <summary>
    /// Simple bridge component that listens to province change events
    /// and updates textures via MapTexturePopulator.
    /// Replaces the complex SimulationTextureUpdater with a lightweight event-driven approach.
    ///
    /// Configuration comes from GameSettings - no Inspector assignments needed.
    /// </summary>
    public class TextureUpdateBridge : MonoBehaviour
    {
        // Logging and timing from GameSettings
        private bool LogUpdates => GameSettings.Instance?.ShouldLog(LogLevel.Debug) ?? false;
        private float BatchUpdateDelay => GameSettings.Instance?.TextureUpdateBatchDelay ?? 0.1f;

        // References
        private GameState gameState;
        private MapTextureManager textureManager;
        private MapTexturePopulator texturePopulator;
        private ProvinceMapping provinceMapping;
        private OwnerTextureDispatcher ownerTextureDispatcher;
        // Profiler markers (a normal capture shows them): which part of an ownership batch costs the frame
        static readonly Unity.Profiling.ProfilerMarker OwnerMarker = new Unity.Profiling.ProfilerMarker("Map.texture_update.owner");
        static readonly Unity.Profiling.ProfilerMarker BordersMarker = new Unity.Profiling.ProfilerMarker("Map.texture_update.borders");
        private BorderComputeDispatcher borderDispatcher;

        // Batching for performance
        private HashSet<ushort> pendingProvinceUpdates = new HashSet<ushort>();
        private float lastBatchTime;
        private bool isInitialized = false;

        /// <summary>
        /// Initialize the bridge with required components.
        /// </summary>
        public void Initialize(
            GameState gameState,
            MapTextureManager textureManager,
            MapTexturePopulator texturePopulator,
            ProvinceMapping provinceMapping,
            OwnerTextureDispatcher ownerDispatcher = null,
            BorderComputeDispatcher borderDispatcher = null)
        {
            this.gameState = gameState;
            this.textureManager = textureManager;
            this.texturePopulator = texturePopulator;
            this.provinceMapping = provinceMapping;
            this.ownerTextureDispatcher = ownerDispatcher;
            this.borderDispatcher = borderDispatcher;

            if (gameState?.EventBus != null)
            {
                // Subscribe to province ownership changes
                gameState.EventBus.Subscribe<ProvinceOwnershipChangedEvent>(OnProvinceOwnershipChanged);

                isInitialized = true;

                if (LogUpdates)
                {
                    ArchonLogger.Log("TextureUpdateBridge: Initialized and subscribed to province events", "map_rendering");
                }
            }
            else
            {
                ArchonLogger.LogError("TextureUpdateBridge: GameState or EventBus not available", "map_rendering");
            }
        }

        void Update()
        {
            // Process batched updates
            if (isInitialized && pendingProvinceUpdates.Count > 0 && global::Core.Systems.SimulationThread.IsStateAvailable &&
                Time.time - lastBatchTime > BatchUpdateDelay)
            {
                ProcessPendingUpdates();
            }
        }

        /// <summary>
        /// Handle province ownership change events
        /// </summary>
        private void OnProvinceOwnershipChanged(ProvinceOwnershipChangedEvent ownershipEvent)
        {
            if (!isInitialized) return;

            // Add to batch for performance
            pendingProvinceUpdates.Add(ownershipEvent.ProvinceId);
            lastBatchTime = Time.time;

            if (LogUpdates)
            {
                ArchonLogger.Log($"TextureUpdateBridge: Province {ownershipEvent.ProvinceId} ownership changed: {ownershipEvent.OldOwner} → {ownershipEvent.NewOwner}", "map_rendering");
            }
        }

        /// <summary>
        /// Process all pending province updates in a batch: the owner texture for the changed provinces, then their
        /// borders. Work goes through command buffers on the graphics queue, in order: the owner texture is written
        /// before anything that reads it runs (the indexed border pass, and border renderers that regenerate the
        /// border distance field at once, which map mode shaders use for colour along country borders).
        /// No CPU texture is applied here (Texture2D.Apply forces a GPU sync).
        /// </summary>
        private void ProcessPendingUpdates()
        {
            if (pendingProvinceUpdates.Count == 0) return;

            var startTime = Time.realtimeSinceStartup;

            var changedProvinces = new ushort[pendingProvinceUpdates.Count];
            pendingProvinceUpdates.CopyTo(changedProvinces);

            var cmd = new CommandBuffer { name = "ProvinceTextureUpdate" };

            // Owner texture, incrementally (only changed provinces); submitted now, so that whatever reads it
            // after (borders, the distance field) sees the new owners
            if (ownerTextureDispatcher != null && gameState?.ProvinceQueries != null)
            {
                using (OwnerMarker.Auto())
                    ownerTextureDispatcher.UpdateOwnerTexture(gameState.ProvinceQueries, changedProvinces, cmd);
                Graphics.ExecuteCommandBuffer(cmd);
                cmd.Clear();
            }

            // Borders, incrementally (only pixels of changed provinces + neighbors)
            if (borderDispatcher != null)
            {
                using (BordersMarker.Auto())
                    borderDispatcher.DetectBordersIndexed(changedProvinces, cmd);
                Graphics.ExecuteCommandBuffer(cmd);
            }
            cmd.Release();

            // Clear the batch
            pendingProvinceUpdates.Clear();

            var updateTime = (Time.realtimeSinceStartup - startTime) * 1000f;

            if (LogUpdates)
            {
                ArchonLogger.Log($"TextureUpdateBridge: Updated {changedProvinces.Length} provinces in {updateTime:F2}ms", "map_rendering");
            }
        }

        /// <summary>
        /// Force immediate update of all pending changes
        /// </summary>
        public void ForceUpdate()
        {
            if (pendingProvinceUpdates.Count > 0)
            {
                ProcessPendingUpdates();
            }
        }

        void OnDestroy()
        {
            // Unsubscribe from events
            if (gameState?.EventBus != null)
            {
                gameState.EventBus.Unsubscribe<ProvinceOwnershipChangedEvent>(OnProvinceOwnershipChanged);
            }
        }
    }
}