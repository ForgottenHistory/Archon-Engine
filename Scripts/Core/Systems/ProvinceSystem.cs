using UnityEngine;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using System.Collections.Generic;
using Core.Data;
using Core.Systems.Province;
using Utils;

namespace Core.Systems
{
    /// <summary>
    /// Read-only native province data for Burst jobs.
    /// Use this struct in IJob implementations for parallel algorithms.
    /// </summary>
    public struct NativeProvinceData
    {
        [ReadOnly] public NativeArray<ProvinceState> provinceStates;
        [ReadOnly] public ProvinceIndexMap idToIndex;
        [ReadOnly] public NativeList<ushort> activeProvinceIds;
        public int provinceCount;

        public bool IsCreated => provinceStates.IsCreated;

        /// <summary>
        /// Get province owner by province ID. Use in Burst jobs.
        /// Returns 0 (unowned) if province not found.
        /// </summary>
        public ushort GetProvinceOwner(ushort provinceId)
        {
            if (!idToIndex.TryGetValue(provinceId, out int index))
                return 0;
            return provinceStates[index].ownerID;
        }

        /// <summary>
        /// Get province ID at array index. Use in Burst jobs.
        /// </summary>
        public ushort GetProvinceIdAtIndex(int index)
        {
            if (index < 0 || index >= activeProvinceIds.Length)
                return 0;
            return activeProvinceIds[index];
        }
    }

    /// <summary>
    /// Single source of truth for all province data
    /// Owns the 8-byte ProvinceState array for deterministic simulation
    /// Manages province ownership, development, terrain, and flags
    /// Performance: Structure of Arrays design, Burst-compatible, zero allocations
    /// </summary>
    public class ProvinceSystem : MonoBehaviour, System.IDisposable
    {
        [Header("Configuration")]
        [SerializeField] private int initialCapacity = 100000;

        // Core components (refactored for better separation)
        private ProvinceDataManager dataManager;
        private ProvinceStateLoader stateLoader;
        private ProvinceHistoryDatabase historyDatabase;

        // Double-buffer snapshot for zero-blocking UI reads (Victoria 3 pattern)
        private GameStateSnapshot snapshot;

        // Native arrays (owned by this class, passed to components)
        private ProvinceIndexMap idToIndex;
        private NativeList<ushort> activeProvinceIds;

        // State
        private bool isInitialized;
        private EventBus eventBus;

        // Properties
        public int ProvinceCount => dataManager?.ProvinceCount ?? 0;

        /// <summary>
        /// A province changed owner: province, old owner, new owner. Called at once, inside the change. Game rules
        /// that react to ownership use this: ProvinceOwnershipChangedEvent is queued and delivered once per frame,
        /// after however many hours that frame ran, so it is for presentation only.
        /// </summary>
        public event System.Action<ushort, ushort, ushort> OwnerChanged;

        /// <summary>
        /// A province changed controller: province, old controller, new controller (0: back to the owner). Called at
        /// once, inside the change; ProvinceControllerChangedEvent is the queued one, for presentation.
        /// </summary>
        public event System.Action<ushort, ushort, ushort> ControllerChanged;
        public int Capacity => snapshot?.Capacity ?? 0;
        public bool IsInitialized => isInitialized;

        /// <summary>
        /// Clear all province data for hot reload.
        /// After calling this, re-run province loading phases to repopulate.
        /// </summary>
        public void ClearForReload()
        {
            if (!isInitialized) return;
            dataManager.Clear();
            ArchonLogger.Log("ProvinceSystem: Cleared for reload", "core_simulation");
        }

        /// <summary>
        /// Initialize the province system with event bus
        /// </summary>
        public void Initialize(EventBus eventBus)
        {
            this.eventBus = eventBus;

            // Initialize double-buffer snapshot (2x 8 bytes per province)
            snapshot = new GameStateSnapshot();
            snapshot.Initialize(initialCapacity);

            // Allocate native arrays with initial capacity
            idToIndex = new ProvinceIndexMap(Allocator.Persistent);
            activeProvinceIds = new NativeList<ushort>(initialCapacity, Allocator.Persistent);

            historyDatabase = new ProvinceHistoryDatabase();

            // Initialize components with references to snapshot's write buffer
            // ProvinceDataManager writes to simulation buffer, UI reads from UI buffer
            dataManager = new ProvinceDataManager(snapshot, idToIndex, activeProvinceIds, eventBus);
            dataManager.OwnerChanged = (p, a, b) => OwnerChanged?.Invoke(p, a, b);
            dataManager.ControllerChanged = (p, a, b) => ControllerChanged?.Invoke(p, a, b);
            stateLoader = new ProvinceStateLoader(dataManager, eventBus, historyDatabase);

            isInitialized = true;
            ArchonLogger.Log($"ProvinceSystem initialized with capacity {initialCapacity} (double-buffered: {initialCapacity * 8 * 2 / 1024}KB total)", "core_simulation");

            // Validate ProvinceState is exactly 8 bytes
            ValidateProvinceStateSize();
        }

        /// <summary>
        /// Initialize provinces from JSON5 + Burst loaded province states
        /// </summary>
        public void InitializeFromProvinceStates(ProvinceInitialStateLoadResult loadResult)
        {
            if (!isInitialized)
            {
                ArchonLogger.LogError("ProvinceSystem not initialized - call Initialize() first", "core_simulation");
                return;
            }

            if (!loadResult.IsSuccess)
            {
                ArchonLogger.LogError($"Cannot initialize from failed load result: {loadResult.ErrorMessage}", "core_simulation");
                return;
            }

            ArchonLogger.Log($"Initializing {loadResult.LoadedCount} provinces from JSON5 + Burst data", "core_simulation");

            // Clear existing data
            dataManager.Clear();

            // Process each loaded province
            for (int i = 0; i < loadResult.InitialStates.Length; i++)
            {
                var initialState = loadResult.InitialStates[i];

                if (!initialState.IsValid)
                    continue;

                ushort provinceId = (ushort)initialState.ProvinceID;

                // Add province to system with basic initialization
                dataManager.AddProvince(provinceId, initialState.Terrain);

                // Store the initial state for later reference linking
                // The actual ownership and other data will be applied after reference resolution
            }

            ArchonLogger.Log($"ProvinceSystem initialized with {ProvinceCount} provinces (ownership will be resolved in linking phase)", "core_simulation");

            // Emit initialization complete event
            eventBus?.Emit(new ProvinceSystemInitializedEvent
            {
                ProvinceCount = ProvinceCount
            });
        }

        /// <summary>
        /// Initialize empty province system for map-only mode
        /// No province data loaded - just renders the map texture
        /// </summary>
        public void InitializeEmpty()
        {
            if (!isInitialized)
            {
                ArchonLogger.LogError("ProvinceSystem not initialized - call Initialize() first", "core_simulation");
                return;
            }

            // Clear any existing data
            dataManager.Clear();

            ArchonLogger.Log("ProvinceSystem initialized empty (map-only mode)", "core_simulation");

            // Emit initialization complete event
            eventBus?.Emit(new ProvinceSystemInitializedEvent
            {
                ProvinceCount = 0
            });
        }

        /// <summary>
        /// Initialize provinces from definition.csv only (no history data)
        /// Creates provinces with default state (no owner, no development)
        /// </summary>
        public void InitializeFromDefinitions(System.Collections.Generic.List<Core.Loaders.DefinitionLoader.DefinitionEntry> definitions)
        {
            if (!isInitialized)
            {
                ArchonLogger.LogError("ProvinceSystem not initialized - call Initialize() first", "core_simulation");
                return;
            }

            ArchonLogger.Log($"Initializing {definitions.Count} provinces from definitions (no history)", "core_simulation");

            // Clear existing data
            dataManager.Clear();

            // Add each province with default state
            foreach (var def in definitions)
            {
                if (def.ProvinceID <= 0 || def.ProvinceID > ushort.MaxValue)
                    continue;

                ushort provinceId = (ushort)def.ProvinceID;

                // Add province with terrain 0 (grasslands) and no owner
                dataManager.AddProvince(provinceId, 0);
            }

            ArchonLogger.Log($"ProvinceSystem initialized with {ProvinceCount} provinces from definitions", "core_simulation");

            // Emit initialization complete event
            eventBus?.Emit(new ProvinceSystemInitializedEvent
            {
                ProvinceCount = ProvinceCount
            });
        }

        /// <summary>
        /// Apply initial states (ownership, terrain) from JSON5 data to already-registered provinces
        /// Called after InitializeFromDefinitions to set ownership for provinces that have history files
        /// </summary>
        public void ApplyInitialStates(ProvinceInitialStateLoadResult loadResult)
        {
            if (!isInitialized)
            {
                ArchonLogger.LogError("ProvinceSystem not initialized - call Initialize() first", "core_simulation");
                return;
            }

            if (!loadResult.IsSuccess)
            {
                ArchonLogger.LogWarning($"Cannot apply states from failed load result: {loadResult.ErrorMessage}", "core_simulation");
                return;
            }

            int appliedCount = 0;
            for (int i = 0; i < loadResult.InitialStates.Length; i++)
            {
                var initialState = loadResult.InitialStates[i];

                if (!initialState.IsValid)
                    continue;

                ushort provinceId = (ushort)initialState.ProvinceID;

                // Only apply to provinces that exist (were loaded from definition.csv)
                if (!dataManager.HasProvince(provinceId))
                {
                    ArchonLogger.LogWarning($"Cannot apply state to unregistered province {provinceId}", "core_simulation");
                    continue;
                }

                // Apply full province state (owner, controller, terrain, etc.)
                var state = initialState.ToProvinceState();
                dataManager.SetProvinceState(provinceId, state);

                // Store terrain override for Map layer (applied during terrain analysis)
                if (initialState.TerrainOverride.Length > 0)
                {
                    var gameState = GameState.Instance;
                    if (gameState != null)
                    {
                        gameState.ProvinceTerrainOverrides[provinceId] = initialState.TerrainOverride.ToString();
                    }
                }

                appliedCount++;
            }

            ArchonLogger.Log($"Applied initial state to {appliedCount} provinces", "core_simulation");
        }

        /// <summary>
        /// Add a single province to the system (for runtime colonization)
        /// </summary>
        public void AddProvince(ushort provinceId, ushort terrainType)
        {
            if (!isInitialized)
            {
                ArchonLogger.LogError("ProvinceSystem not initialized", "core_simulation");
                return;
            }

            dataManager.AddProvince(provinceId, terrainType);
        }


        // ===== DATA ACCESS OPERATIONS (delegated to ProvinceDataManager) =====

        public ushort GetProvinceOwner(ushort provinceId) { SimulationThread.CheckRead(); return dataManager.GetProvinceOwner(provinceId); }
        /// <summary>
        /// Goes up whenever any province's owner changes (SetProvinceOwner, initial load, save load). A system
        /// that caches something derived from owners (who may enter where, borders between countries) compares
        /// it with the value it cached at, instead of re-reading every owner. Not saved: only compare within a run.
        /// </summary>
        public int OwnershipVersion => dataManager.OwnershipVersion;
        /// <summary>
        /// Goes up whenever any province's controller changes (SetProvinceController, SetProvinceState, loads).
        /// The controller counterpart of OwnershipVersion: compare it to know whether a cached read of who
        /// controls what is still current. Not saved: only compare within a run.
        /// </summary>
        public int ControlVersion => dataManager.ControlVersion;
        public ushort GetProvinceController(ushort provinceId) { SimulationThread.CheckRead(); return dataManager.GetProvinceController(provinceId); }

        /// <summary>
        /// The tick the province's effective controller (its controller, else its owner) last changed; false when it
        /// hasn't since the game started. Changes before the first tick are the starting setup. Saved with the game.
        /// </summary>
        public bool TryGetControlChangeTick(ushort provinceId, out ulong tick) => dataManager.TryGetControlChangeTick(provinceId, out tick);

        /// <summary>The clock control changes are stamped with (GameState wires TimeManager.CurrentTick).</summary>
        public void SetTickSource(System.Func<ulong> tickSource) => dataManager.TickSource = tickSource;
        public void SetProvinceOwner(ushort provinceId, ushort newOwner) => dataManager.SetProvinceOwner(provinceId, newOwner);
        public void SetProvinceController(ushort provinceId, ushort newController) => dataManager.SetProvinceController(provinceId, newController);
        // REMOVED: GetProvinceDevelopment/SetProvinceDevelopment (game-specific - use HegemonProvinceSystem)
        public ushort GetProvinceTerrain(ushort provinceId) => dataManager.GetProvinceTerrain(provinceId);
        public void SetProvinceTerrain(ushort provinceId, ushort terrain) => dataManager.SetProvinceTerrain(provinceId, terrain);
        public ProvinceState GetProvinceState(ushort provinceId) => dataManager.GetProvinceState(provinceId);
        public void SetProvinceState(ushort provinceId, ProvinceState state) => dataManager.SetProvinceState(provinceId, state);
        public NativeArray<ushort> GetCountryProvinces(ushort countryId, Allocator allocator = Allocator.TempJob) => dataManager.GetCountryProvinces(countryId, allocator);
        public void GetCountryProvinces(ushort countryId, NativeList<ushort> resultBuffer) => dataManager.GetCountryProvinces(countryId, resultBuffer);
        public int GetProvinceCountForCountry(ushort countryId) => dataManager.GetProvinceCountForCountry(countryId);
        public NativeArray<ushort> GetAllProvinceIds(Allocator allocator = Allocator.TempJob) => dataManager.GetAllProvinceIds(allocator);
        public void FillOwnerBuffer(uint[] ownerBuffer) => dataManager.FillOwnerBuffer(ownerBuffer);
        public bool HasProvince(ushort provinceId) => dataManager.HasProvince(provinceId);

        /// <summary>
        /// Calculate checksum of all province states for network sync verification.
        /// Used by CommandProcessor for desync detection.
        /// </summary>
        public uint GetStateChecksum()
        {
            if (!isInitialized || snapshot == null)
                return 0;

            var buffer = snapshot.GetProvinceWriteBuffer();
            if (!buffer.IsCreated)
                return 0;

            uint checksum = 0;
            int count = ProvinceCount;

            for (int i = 0; i < count; i++)
            {
                checksum = checksum * 31 + (uint)buffer[i].GetHashCode();
            }

            checksum = checksum * 31 + (uint)count;
            return checksum;
        }

        // ===== LOADING OPERATIONS (delegated to ProvinceStateLoader) =====

        public void LoadProvinceInitialStates(string dataDirectory)
        {
            if (!isInitialized)
            {
                ArchonLogger.LogError("ProvinceSystem not initialized - call Initialize() first", "core_simulation");
                return;
            }
            stateLoader.LoadProvinceInitialStates(dataDirectory);
            dataManager.BumpOwnershipVersion();
        }

        public ProvinceInitialStateLoadResult LoadProvinceInitialStatesForLinking(string dataDirectory)
        {
            if (!isInitialized)
            {
                ArchonLogger.LogError("ProvinceSystem not initialized - call Initialize() first", "core_simulation");
                return ProvinceInitialStateLoadResult.Failure("ProvinceSystem not initialized");
            }
            return stateLoader.LoadProvinceInitialStatesForLinking(dataDirectory);
        }

        public void ApplyResolvedInitialStates(NativeArray<ProvinceInitialState> initialStates)
        {
            stateLoader.ApplyResolvedInitialStates(initialStates);
        }

        // ===== HISTORY OPERATIONS (delegated to ProvinceHistoryDatabase) =====

        public List<HistoricalEvent> GetRecentHistory(ushort provinceId, int maxEvents = 10) => historyDatabase.GetRecentEvents(provinceId, maxEvents);
        public ProvinceHistorySummary GetHistorySummary(ushort provinceId) => historyDatabase.GetHistorySummary(provinceId);
        public void AddHistoricalEvent(ushort provinceId, HistoricalEvent evt) => historyDatabase.AddEvent(provinceId, evt);
        public HistoryDatabaseStats GetHistoryStats() => historyDatabase.GetStats();

        /// <summary>
        /// Validate that ProvinceState is exactly 8 bytes
        /// </summary>
        private void ValidateProvinceStateSize()
        {
            int actualSize = UnsafeUtility.SizeOf<ProvinceState>();
            if (actualSize != 8)
            {
                ArchonLogger.LogError($"ProvinceState size validation failed: expected 8 bytes, got {actualSize} bytes", "core_simulation");
            }
            else
            {
                ArchonLogger.Log("ProvinceState size validation passed: 8 bytes", "core_simulation");
            }
        }

        /// <summary>
        /// Get read-only snapshot buffer for UI access (zero-blocking reads)
        /// UI should NEVER write to this buffer - it's one frame behind simulation
        /// </summary>
        public NativeArray<ProvinceState> GetUIReadBuffer()
        {
            if (!isInitialized || snapshot == null)
            {
                throw new System.InvalidOperationException("ProvinceSystem not initialized");
            }
            return snapshot.GetProvinceReadBuffer();
        }

        /// <summary>
        /// Get read-only native province data for Burst jobs.
        /// Returns a struct with read-only views of province data.
        /// </summary>
        public NativeProvinceData GetNativeData()
        {
            if (!isInitialized || snapshot == null)
            {
                throw new System.InvalidOperationException("ProvinceSystem not initialized");
            }
            return new NativeProvinceData
            {
                provinceStates = snapshot.GetProvinceWriteBuffer(),
                idToIndex = idToIndex,
                activeProvinceIds = activeProvinceIds,
                provinceCount = ProvinceCount
            };
        }

        /// <summary>
        /// Called by TimeManager after simulation tick completes
        /// Swaps write/read buffers so UI sees latest completed tick
        ///
        /// Uses DIRTY TRACKING for efficient partial copies:
        /// - Only copies provinces that were modified since last swap
        /// - O(dirty count) instead of O(total provinces)
        /// - Scales to 100k+ provinces without performance issues
        /// </summary>
        public void SwapBuffers()
        {
            if (!isInitialized || snapshot == null || dataManager == null)
            {
                return;
            }

            // Get dirty indices BEFORE swap (while they still reference the write buffer)
            using (var dirtyIndices = dataManager.GetDirtyIndices(Core.Systems.TempMemory.Allocator))
            {
                // Swap buffer pointers (O(1))
                snapshot.SwapBuffers();

                // Copy only dirty entries from new read buffer (was write) to new write buffer (was read)
                if (dirtyIndices.Length > 0)
                {
                    var readBuffer = snapshot.GetProvinceReadBuffer();   // Has fresh data (was old write)
                    var writeBuffer = snapshot.GetProvinceWriteBuffer(); // Has stale data (was old read)

                    for (int i = 0; i < dirtyIndices.Length; i++)
                    {
                        int index = dirtyIndices[i];
                        writeBuffer[index] = readBuffer[index];
                    }
                }

                // Clear dirty tracking for next tick
                dataManager.ClearDirty();
            }
        }

        /// <summary>
        /// Synchronize buffers after scenario loading
        /// Ensures both buffers have identical data to prevent first-tick empty buffer bug
        /// </summary>
        public void SyncBuffersAfterLoad()
        {
            if (!isInitialized || snapshot == null)
            {
                ArchonLogger.LogWarning("ProvinceSystem: Cannot sync buffers, not initialized", "core_simulation");
                return;
            }
            snapshot.SyncBuffersAfterLoad();
        }

        // ====================================================================
        // SAVE/LOAD SUPPORT
        // ====================================================================

        /// <summary>
        /// Save ProvinceSystem state to binary writer
        /// Serializes: capacity, province states, id mappings
        /// </summary>
        public void SaveState(System.IO.BinaryWriter writer)
        {
            if (!isInitialized)
            {
                ArchonLogger.LogError("ProvinceSystem: Cannot save state - not initialized", "core_simulation");
                return;
            }

            // Write capacity
            writer.Write(snapshot.Capacity);

            // Write province count
            writer.Write(ProvinceCount);

            // Write province states from write buffer (authoritative state)
            var writeBuffer = snapshot.GetProvinceWriteBuffer();
            Core.SaveLoad.SerializationHelper.WriteNativeArray(writer, writeBuffer);

            // Write idToIndex mapping
            writer.Write(idToIndex.Count);
            foreach (var kvp in idToIndex)
            {
                writer.Write(kvp.Key);   // provinceId (ushort)
                writer.Write(kvp.Value); // index (int)
            }

            // Write activeProvinceIds list
            writer.Write(activeProvinceIds.Length);
            for (int i = 0; i < activeProvinceIds.Length; i++)
            {
                writer.Write(activeProvinceIds[i]);
            }

            // Control change ticks, by array index (0: none since the start)
            var ticks = dataManager.ControlChangeTicks;
            writer.Write(ticks.Length);
            for (int i = 0; i < ticks.Length; i++) writer.Write(ticks[i]);

            ArchonLogger.Log($"ProvinceSystem: Saved {ProvinceCount} provinces ({snapshot.Capacity} capacity)", "core_simulation");
        }

        /// <summary>
        /// Load ProvinceSystem state from binary reader
        /// Restores: capacity, province states, id mappings
        /// Note: Must be called AFTER Initialize() but BEFORE any province operations
        /// </summary>
        public void LoadState(System.IO.BinaryReader reader)
        {
            if (!isInitialized)
            {
                ArchonLogger.LogError("ProvinceSystem: Cannot load state - not initialized", "core_simulation");
                return;
            }

            // Read capacity
            int savedCapacity = reader.ReadInt32();

            // Verify capacity matches (should match since we initialized with same capacity)
            if (savedCapacity != snapshot.Capacity)
            {
                ArchonLogger.LogWarning($"ProvinceSystem: Capacity mismatch (saved: {savedCapacity}, current: {snapshot.Capacity})", "core_simulation");
            }

            // Read province count
            int savedProvinceCount = reader.ReadInt32();

            // Clear existing data
            dataManager.Clear();
            idToIndex.Clear();
            activeProvinceIds.Clear();

            // Read province states into write buffer
            var writeBuffer = snapshot.GetProvinceWriteBuffer();
            Core.SaveLoad.SerializationHelper.ReadNativeArray(reader, writeBuffer);

            // Read idToIndex mapping
            int mappingCount = reader.ReadInt32();
            for (int i = 0; i < mappingCount; i++)
            {
                ushort provinceId = reader.ReadUInt16();
                int index = reader.ReadInt32();
                idToIndex.TryAdd(provinceId, index);
            }

            // Read activeProvinceIds list
            int activeCount = reader.ReadInt32();
            for (int i = 0; i < activeCount; i++)
            {
                ushort provinceId = reader.ReadUInt16();
                activeProvinceIds.Add(provinceId);
            }

            // Control change ticks, by array index
            int tickCount = reader.ReadInt32();
            var ticks = dataManager.ControlChangeTicks;
            for (int i = 0; i < tickCount; i++)
            {
                ulong t = reader.ReadUInt64();
                if (i < ticks.Length) ticks[i] = t;
            }

            // CRITICAL: Restore provinceCount (dataManager.Clear() set it to 0)
            // This must match activeProvinceIds.Length for GetAllProvinceIds() to work
            dataManager.RestoreProvinceCount(activeCount);

            // Sync both buffers so UI doesn't read stale data on first tick
            snapshot.SyncBuffersAfterLoad();

            // CRITICAL: Rebuild reverse owner index (provincesByOwner)
            // LoadState writes province data directly to the NativeArray buffer,
            // bypassing SetProvinceState which normally updates the reverse index.
            dataManager.RebuildOwnerIndex();
            dataManager.BumpOwnershipVersion();

            ArchonLogger.Log($"ProvinceSystem: Loaded {savedProvinceCount} provinces (capacity: {savedCapacity})", "core_simulation");
        }

        public void Dispose()
        {
            snapshot?.Dispose();
            dataManager?.Dispose();
            if (idToIndex.IsCreated) idToIndex.Dispose();
            if (activeProvinceIds.IsCreated) activeProvinceIds.Dispose();

            historyDatabase?.Dispose();

            isInitialized = false;
            ArchonLogger.Log("ProvinceSystem disposed", "core_simulation");
        }

        void OnDestroy()
        {
            Dispose();
        }

        #if UNITY_EDITOR
        [Header("Debug Info")]
        [SerializeField, ReadOnly] private int debugProvinceCount;
        [SerializeField, ReadOnly] private int debugMemoryUsageKB;
        [SerializeField, ReadOnly] private bool debugIsInitialized;

        void Update()
        {
            if (isInitialized)
            {
                debugProvinceCount = ProvinceCount;
                debugMemoryUsageKB = (ProvinceCount * 8) / 1024; // 8 bytes per province
                debugIsInitialized = isInitialized;
            }
        }
        #endif
    }

    // Province-related events moved to Province/ProvinceEvents.cs
}