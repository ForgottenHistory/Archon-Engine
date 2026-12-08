using UnityEngine;
using Unity.Collections;
using Core.Systems;
using Core.Queries;
using Core.Commands;
using Core.Registries;
using Core.Modifiers;
using Core.Resources;
using Core.Units;
using Core.Localization;
using Core.Diplomacy;
using System;
using System.Collections.Generic;

namespace Core
{
    /// <summary>
    /// Central hub for all game data access - follows hub-and-spoke architecture
    /// Provides unified access to all game systems without owning the data
    /// Performance: All queries should be &lt;0.01ms, zero allocations during gameplay
    ///
    /// ARCHITECTURE: Engine-Game Separation
    /// - Core systems (Provinces, Countries, Time) are owned by Engine
    /// - Game layer systems (Economy, Buildings, etc.) register themselves via RegisterGameSystem
    /// - Engine provides mechanism (registration), Game provides policy (specific systems)
    /// </summary>
    public class GameState : MonoBehaviour
    {
        [Header("Core Systems")]
        [SerializeField] private bool initializeOnAwake = true;

        // System References - These own the actual data
        public Systems.ProvinceSystem Provinces { get; private set; }
        public Systems.CountrySystem Countries { get; private set; }
        public TimeManager Time { get; private set; }
        public ModifierSystem Modifiers { get; private set; }
        public ResourceSystem Resources { get; private set; }
        public UnitSystem Units { get; private set; }

        /// <summary>
        /// Every unit layer, by layer number: [0] is Units, then those a game adds with CreateUnitLayer (fleets
        /// beside armies). See UnitSystem.Layer.
        /// </summary>
        public IReadOnlyList<UnitSystem> UnitLayers => unitLayers;
        private readonly List<UnitSystem> unitLayers = new List<UnitSystem>();

        /// <summary>
        /// Add a unit layer: a UnitSystem of its own (IDs, mappings, movement queue, save section "UnitSystem:" +
        /// name) whose events carry its layer number. Call it when the game sets up its systems, before a save
        /// is loaded; the same name returns the layer made before.
        /// </summary>
        public UnitSystem CreateUnitLayer(string name, int initialCapacity = 10000)
        {
            var existing = GetUnitLayer(name);
            if (existing != null) return existing;
            if (unitLayers.Count > byte.MaxValue)
                throw new System.InvalidOperationException("GameState: at most 256 unit layers");
            var layer = new UnitSystem(initialCapacity, EventBus, (byte)unitLayers.Count, name);
            unitLayers.Add(layer);
            return layer;
        }

        // The end of every game hour: each unit layer's movement steps (hourly, or on a new day's first hour)
        private void StepUnitLayers(ulong tick)
        {
            bool newDay = Time.CurrentHour == 0;
            for (int i = 0; i < unitLayers.Count; i++) unitLayers[i].StepHour(newDay);
        }

        /// <summary>The unit layer of that name, or null.</summary>
        public UnitSystem GetUnitLayer(string name)
        {
            foreach (var l in unitLayers)
                if (l.Name == name) return l;
            return null;
        }

        /// <summary>The unit layer of that number (an event's Layer), or null.</summary>
        public UnitSystem GetUnitLayer(byte layer) => layer < unitLayers.Count ? unitLayers[layer] : null;
        public AdjacencySystem Adjacencies { get; private set; }
        public PathfindingSystem Pathfinding { get; private set; }
        public DiplomacySystem Diplomacy { get; private set; }
        public Characters.CharacterSystem Characters { get; private set; }

        // Query Interfaces - These provide optimized data access
        public ProvinceQueries ProvinceQueries { get; private set; }
        public CountryQueries CountryQueries { get; private set; }

        // Registries - Static data lookups (definition ID → runtime ID, etc.)
        public GameRegistries Registries { get; private set; }

        // Core Infrastructure
        public EventBus EventBus { get; private set; }
        public CommandProcessor CommandProcessor { get; private set; }

        // Province terrain overrides from history files (populated during scenario loading)
        // Key: provinceID, Value: terrain category name (e.g., "desert", "forest")
        // Highest priority in terrain assignment: Province File > terrain.json5 > Auto-assign
        public Dictionary<ushort, string> ProvinceTerrainOverrides { get; } = new Dictionary<ushort, string>();

        // Game Layer System Registration (Engine mechanism, Game policy)
        // Engine doesn't know about specific Game layer types (EconomySystem, BuildingSystem, etc.)
        // Game layer systems register themselves so commands can access them
        private readonly Dictionary<Type, object> registeredGameSystems = new Dictionary<Type, object>();

        // State Management
        public bool IsInitialized { get; private set; }
        public bool IsLoading { get; private set; }
        public float LoadingProgress { get; private set; }

        /// <summary>
        /// Singleton access for global game state
        /// </summary>
        public static GameState Instance { get; private set; }

        void Awake()
        {
            // Singleton pattern
            if (Instance != null && Instance != this)
            {
                ArchonLogger.LogError("Multiple GameState instances detected! Destroying duplicate.", "core_simulation");
                Destroy(gameObject);
                return;
            }
            Instance = this;

            if (initializeOnAwake)
            {
                InitializeSystems();
            }
        }

        /// <summary>
        /// Set game registries (called by EngineInitializer during loading)
        /// </summary>
        public void SetRegistries(GameRegistries registries)
        {
            Registries = registries;
            ArchonLogger.Log("GameState: Registries set", "core_simulation");
        }

        /// <summary>
        /// Register a Game layer system for command access
        /// ARCHITECTURE: Engine provides mechanism (registration), Game provides policy (specific systems)
        /// Engine doesn't know about EconomySystem, BuildingSystem, etc. - they register themselves
        /// </summary>
        public void RegisterGameSystem<T>(T system) where T : class
        {
            if (system == null)
            {
                ArchonLogger.LogWarning($"GameState: Attempted to register null system of type {typeof(T).Name}", "core_simulation");
                return;
            }

            Type systemType = typeof(T);
            if (registeredGameSystems.ContainsKey(systemType))
            {
                ArchonLogger.LogWarning($"GameState: System {systemType.Name} already registered, replacing", "core_simulation");
            }

            registeredGameSystems[systemType] = system;
            ArchonLogger.Log($"GameState: Registered Game layer system {systemType.Name}", "core_simulation");
        }

        /// <summary>
        /// Get a registered Game layer system for command execution
        /// Returns null if system not registered (allows graceful degradation)
        /// </summary>
        public T GetGameSystem<T>() where T : class
        {
            Type systemType = typeof(T);
            if (registeredGameSystems.TryGetValue(systemType, out object system))
            {
                return system as T;
            }
            return null;
        }

        /// <summary>
        /// Check if a Game layer system is registered
        /// </summary>
        public bool HasGameSystem<T>() where T : class
        {
            return registeredGameSystems.ContainsKey(typeof(T));
        }

        /// <summary>
        /// Get all registered Game layer systems (for save/load)
        /// Returns only systems that inherit from GameSystem
        /// </summary>
        public IEnumerable<Core.Systems.GameSystem> GetAllRegisteredGameSystems()
        {
            foreach (var kvp in registeredGameSystems)
            {
                if (kvp.Value is Core.Systems.GameSystem gameSystem)
                {
                    yield return gameSystem;
                }
            }
        }

        /// <summary>
        /// Initialize all core systems in correct dependency order
        /// </summary>
        public void InitializeSystems()
        {
            if (IsInitialized)
            {
                ArchonLogger.LogWarning("GameState already initialized", "core_simulation");
                return;
            }

            ArchonLogger.Log("Initializing GameState systems...", "core_simulation");

            // 1. Core infrastructure first
            EventBus = new EventBus();
            Time = GetComponent<TimeManager>() ?? gameObject.AddComponent<TimeManager>();

            // 2. Data owner systems
            Provinces = GetComponent<Systems.ProvinceSystem>() ?? gameObject.AddComponent<Systems.ProvinceSystem>();
            Countries = GetComponent<Systems.CountrySystem>() ?? gameObject.AddComponent<Systems.CountrySystem>();

            // 3. Modifier system (Engine infrastructure for Game layer modifiers)
            // TODO: Get province/country counts from ProvinceSystem/CountrySystem after they're initialized
            Modifiers = new ModifierSystem(maxCountries: 4096, maxProvinces: 65536);

            // 4. Resource system (Engine infrastructure for Game layer resources)
            // Note: Resource registration happens in Game layer initialization (GameSystemInitializer)
            Resources = new ResourceSystem();

            // 5. Unit system (Engine infrastructure for Game layer units)
            Units = new UnitSystem(initialCapacity: 10000, eventBus: EventBus);
            unitLayers.Clear();
            unitLayers.Add(Units);

            // 6. Adjacency system (Populated during map initialization)
            Adjacencies = new AdjacencySystem();

            // 7. Pathfinding system (Initialized after AdjacencySystem is populated)
            Pathfinding = new PathfindingSystem();

            // 8. Diplomacy system
            Diplomacy = GetComponent<DiplomacySystem>() ?? gameObject.AddComponent<DiplomacySystem>();

            // 8b. Characters (rulers, generals, advisors: the game fills it)
            Characters = new Characters.CharacterSystem(EventBus);

            // 9. Query interfaces
            ProvinceQueries = new ProvinceQueries(Provinces, Countries, Adjacencies, Registries?.Provinces);
            CountryQueries = new CountryQueries(Countries, Provinces, Adjacencies);

            // 10. Command processor (for multiplayer command execution)
            CommandProcessor = new CommandProcessor(this);

            // 11. Initialize systems
            Provinces.Initialize(EventBus);
            Countries.Initialize(EventBus);
            Time.Initialize(EventBus, Provinces); // Pass ProvinceSystem for buffer swapping
            Time.AfterHour -= StepUnitLayers;
            Time.AfterHour += StepUnitLayers; // movement steps in order with the hour, not per frame
            Provinces.SetTickSource(() => Time.CurrentTick); // control changes remember their tick
            Diplomacy.Initialize(); // Initialize DiplomacySystem NativeCollections

            // 12. Wire ModifierSystem to ProvinceSystem reverse index for efficient dirty tracking
            // Without this, MarkCountryProvincesDirty marks all 65k provinces dirty
            Modifiers.SetCountryProvincesLookup((countryId, buffer) => Provinces.GetCountryProvinces(countryId, buffer));

            IsInitialized = true;
            ArchonLogger.Log("GameState initialization complete", "core_simulation");

            // Emit initialization complete event
            EventBus.Emit(new GameStateInitializedEvent());
        }

        /// <summary>
        /// Unified command execution - all game state changes go through here
        /// Provides validation, event emission, and multiplayer sync
        /// </summary>
        public bool TryExecuteCommand<T>(T command) where T : ICommand
        {
            if (!IsInitialized)
            {
                ArchonLogger.LogError("Cannot execute command - GameState not initialized", "core_simulation");
                return false;
            }

            // Route through CommandProcessor without message allocation
            return CommandProcessor.SubmitCommand(command);
        }

        /// <summary>
        /// Execute a command with detailed result message (for console/UI feedback).
        /// In multiplayer, routes through CommandProcessor for network synchronization.
        /// </summary>
        public bool TryExecuteCommand<T>(T command, out string resultMessage) where T : ICommand
        {
            if (!IsInitialized)
            {
                resultMessage = "GameState not initialized";
                ArchonLogger.LogError("Cannot execute command - GameState not initialized", "core_simulation");
                return false;
            }

            // Route through CommandProcessor for network-aware execution
            return CommandProcessor.SubmitCommand(command, out resultMessage);
        }

        /// <summary>
        /// Get basic province information - most common query
        /// </summary>
        public ushort GetProvinceOwner(ushort provinceId)
        {
            return ProvinceQueries.GetOwner(provinceId);
        }

        /// <summary>
        /// Get basic country information - most common query
        /// </summary>
        public Color32 GetCountryColor(ushort countryId)
        {
            return CountryQueries.GetColor(countryId);
        }

        /// <summary>
        /// Complex cross-system query - get all provinces owned by a country
        /// </summary>
        public NativeArray<ushort> GetCountryProvinces(ushort countryId)
        {
            return ProvinceQueries.GetCountryProvinces(countryId);
        }

        // REMOVED: GetCountryTotalDevelopment()
        // Development is game-specific - use Game layer queries instead

        void OnDestroy()
        {
            if (Instance == this)
            {
                // Clean up ENGINE layer systems
                CommandProcessor?.Dispose();
                CountryQueries?.Dispose();  // Dispose NativeList<ushort> neighborBuffer
                Adjacencies?.Dispose();     // Dispose NativeParallelMultiHashMap
                Provinces?.Dispose();
                Countries?.Dispose();
                Modifiers?.Dispose();
                Resources?.Shutdown();
                foreach (var layer in unitLayers) layer?.Dispose(); // Units is layer 0
                unitLayers.Clear();
                Pathfinding?.Dispose();  // Dispose NativeList<ushort> neighborBuffer
                Diplomacy?.Shutdown();   // Dispose DiplomacySystem NativeCollections
                EventBus?.Dispose();
                LocalizationManager.Shutdown();

                // Clean up GAME layer systems (AISystem, EconomySystem, etc.)
                if (registeredGameSystems != null)
                {
                    foreach (var system in registeredGameSystems.Values)
                    {
                        if (system is System.IDisposable disposable)
                        {
                            disposable.Dispose();
                        }
                    }
                    registeredGameSystems.Clear();
                }

                Instance = null;
            }
        }

        /// <summary>
        /// Process events every frame (frame-coherent batching)
        /// </summary>
        void Update()
        {
            if (!IsInitialized)
                return;

            // Process all queued events (a frame that did not wait for the simulation leaves them for one that has
            // the game state: handlers read it)
            if (!Systems.SimulationThread.IsStateAvailable) return;
            EventBus?.ProcessEvents();

            #if UNITY_EDITOR
            // Update debug info
            debugProvinceCount = Provinces?.ProvinceCount ?? 0;
            debugCountryCount = Countries?.CountryCount ?? 0;
            debugEventBusActive = EventBus?.IsActive ?? false;
            #endif
        }

        #if UNITY_EDITOR
        [Header("Debug Info")]
        [SerializeField, ReadOnly] private int debugProvinceCount;
        [SerializeField, ReadOnly] private int debugCountryCount;
        [SerializeField, ReadOnly] private bool debugEventBusActive;
        #endif
    }

    /// <summary>
    /// Core events for GameState lifecycle
    /// </summary>
    public struct GameStateInitializedEvent : IGameEvent
    {
        public float TimeStamp { get; set; }
    }

    public struct CommandExecutedEvent : IGameEvent
    {
        public System.Type CommandType;
        public bool IsSuccess;
        public string Error;
        public float TimeStamp { get; set; }
    }

    /// <summary>
    /// ReadOnly attribute for inspector display
    /// </summary>
    public class ReadOnlyAttribute : PropertyAttribute { }

    #if UNITY_EDITOR
    [UnityEditor.CustomPropertyDrawer(typeof(ReadOnlyAttribute))]
    public class ReadOnlyDrawer : UnityEditor.PropertyDrawer
    {
        public override void OnGUI(Rect position, UnityEditor.SerializedProperty property, GUIContent label)
        {
            GUI.enabled = false;
            UnityEditor.EditorGUI.PropertyField(position, property, label, true);
            GUI.enabled = true;
        }
    }
    #endif
}