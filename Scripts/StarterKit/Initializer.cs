using UnityEngine;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Core;
using Core.Modifiers;
using Engine;
using Core.SaveLoad;
using Core.Systems;
using Map.Core;
using Map.Interaction;
using Map.MapModes;
using Map.Province;
using StarterKit.MapModes;

namespace StarterKit
{
    /// <summary>
    /// GAME layer initializer for StarterKit.
    /// Waits for ArchonEngine to initialize, then creates game-specific systems.
    ///
    /// Access via Initializer.Instance for commands and other systems.
    /// Access ENGINE via ArchonEngine.Instance.
    /// </summary>
    public class Initializer : MonoBehaviour
    {
        #region Static Instance

        /// <summary>
        /// Static instance for easy access from commands.
        /// Set on Awake, cleared on OnDestroy.
        /// </summary>
        public static Initializer Instance { get; private set; }

        #endregion

        #region Serialized Fields

        [Header("UI Components")]
        [SerializeField] private CountrySelectionUI countrySelectionUI;
        [SerializeField] private ResourceBarUI resourceBarUI;
        [SerializeField] private TimeUI timeUI;
        [SerializeField] private ProvinceInfoUI provinceInfoUI;
        [SerializeField] private UnitInfoUI unitInfoUI;
        [SerializeField] private BuildingInfoUI buildingInfoUI;
        [SerializeField] private LedgerUI ledgerUI;
        [SerializeField] private ToolbarUI toolbarUI;
        [SerializeField] private DiplomacyPanel diplomacyPanel;

        [Header("Visualization")]
        [SerializeField] private UnitVisualization unitVisualization;

        [Header("Editor Tools")]
        [SerializeField] private ProvinceTerrainEditorUI terrainEditorUI;

        [Header("Network")]
        [SerializeField] private LobbyUI lobbyUI;
        [SerializeField] private NetworkInitializer networkInitializer;
        [SerializeField] private bool enableMultiplayer = true;

        [Header("Configuration")]
        [SerializeField] private bool initializeOnStart = true;
        [SerializeField] private bool logProgress = false;

        [Tooltip("Where the hours run (Docs/Engine/simulation-thread.md). Free: on the simulation thread, frames don't wait for them. Multiplayer sessions switch to Inline.")]
        [SerializeField] private Core.Systems.SimulationThreadMode simulationThread = Core.Systems.SimulationThreadMode.Free;

        /// <summary>A game built on the StarterKit's initializer chooses the thread mode itself (set before the
        /// scene loads): the initializer then leaves the time manager's mode and the free mode hooks alone.</summary>
        public static bool GameSetsThreadMode;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetThreadModeOwner() => GameSetsThreadMode = false;

        [Header("Demo Systems")]
        [Tooltip("Gold, income and the resource bar. A game with its own economy turns this off.")]
        [SerializeField] private bool enableEconomy = true;
        [Tooltip("Farms and other buildings with their modifiers. Needs the economy.")]
        [SerializeField] private bool enableBuildings = true;
        [Tooltip("The demo AI that builds farms for non-player countries. Needs buildings and the economy.")]
        [SerializeField] private bool enableAI = true;
        [Tooltip("Ownership history per province (cold data demo, shown in the province panel).")]
        [SerializeField] private bool enableProvinceHistory = true;

        #endregion

        #region Private Fields & Public Properties

        // Owned systems (plain classes)
        private PlayerState playerState;
        private ModifierSystem modifierSystem;
        private EconomySystem economySystem;
        private UnitSystem unitSystem;
        private BuildingSystem buildingSystem;
        private AISystem aiSystem;
        private ProvinceHistorySystem provinceHistorySystem;

        // Map modes (GAME layer extends ENGINE map modes)
        private FarmDensityMapMode farmDensityMapMode;
        private TerrainCostMapMode terrainCostMapMode;
        private MapModeManager mapModeManager;

        private bool isInitialized;

        /// <summary>True when all StarterKit systems are initialized and ready.</summary>
        public bool IsInitialized => isInitialized;

        /// <summary>Player state tracking which country the player controls.</summary>
        public PlayerState PlayerState => playerState;

        /// <summary>Economy system for gold, income, and resource management.</summary>
        public EconomySystem EconomySystem => economySystem;

        /// <summary>Unit system for creating, moving, and managing military units.</summary>
        public UnitSystem UnitSystem => unitSystem;

        /// <summary>Building system for constructing and managing province improvements.</summary>
        public BuildingSystem BuildingSystem => buildingSystem;

        /// <summary>AI system for non-player country decision making.</summary>
        public AISystem AISystem => aiSystem;

        /// <summary>Network initializer for multiplayer state queries.</summary>
        public NetworkInitializer NetworkInitializer => networkInitializer;

        #endregion

        #region Unity Lifecycle

        void Awake()
        {
            Instance = this;
        }

        void Start()
        {
            if (initializeOnStart)
            {
                StartCoroutine(InitializeSequence());
            }
        }

        void OnDestroy()
        {
            aiSystem?.Dispose();
            buildingSystem?.Dispose();
            unitSystem?.Dispose();
            economySystem?.Dispose();
            modifierSystem?.Dispose();
            provinceHistorySystem?.Dispose();

            if (Instance == this)
                Instance = null;
        }

        public void StartInitialization()
        {
            if (!isInitialized)
            {
                StartCoroutine(InitializeSequence());
            }
        }

        #endregion

        #region Initialization Sequence

        private IEnumerator InitializeSequence()
        {
            if (logProgress)
                ArchonLogger.Log("=== Starting StarterKit initialization ===", "starter_kit");

            // Find UI references if not assigned
            if (countrySelectionUI == null)
                countrySelectionUI = FindAnyObjectByType<CountrySelectionUI>();
            if (resourceBarUI == null)
                resourceBarUI = FindAnyObjectByType<ResourceBarUI>();
            if (timeUI == null)
                timeUI = FindAnyObjectByType<TimeUI>();
            if (provinceInfoUI == null)
                provinceInfoUI = FindAnyObjectByType<ProvinceInfoUI>();
            if (unitInfoUI == null)
                unitInfoUI = FindAnyObjectByType<UnitInfoUI>();
            if (buildingInfoUI == null)
                buildingInfoUI = FindAnyObjectByType<BuildingInfoUI>();
            if (ledgerUI == null)
                ledgerUI = FindAnyObjectByType<LedgerUI>();
            if (toolbarUI == null)
                toolbarUI = FindAnyObjectByType<ToolbarUI>();
            if (unitVisualization == null)
                unitVisualization = FindAnyObjectByType<UnitVisualization>();
            if (terrainEditorUI == null)
                terrainEditorUI = FindAnyObjectByType<ProvinceTerrainEditorUI>();
            if (lobbyUI == null)
                lobbyUI = FindAnyObjectByType<LobbyUI>();
            if (networkInitializer == null)
                networkInitializer = FindAnyObjectByType<NetworkInitializer>();

            // Wait for ArchonEngine to initialize
            if (logProgress)
                ArchonLogger.Log("Waiting for ArchonEngine...", "starter_kit");

            var engine = ArchonEngine.Instance;
            if (engine == null)
            {
                ArchonLogger.LogError("Initializer: ArchonEngine not found!", "starter_kit");
                yield break;
            }

            while (!engine.IsInitialized)
            {
                yield return null;
            }

            if (logProgress)
                ArchonLogger.Log("ArchonEngine ready", "starter_kit");

            // Access ENGINE systems via facade
            var gameState = engine.GameState;
            var timeManager = engine.TimeManager;
            if (!GameSetsThreadMode && timeManager != null)
            {
                timeManager.ThreadMode = Core.Systems.SimulationThread.EditorChoice(simulationThread);
                // Free mode: a frame the player acts in (a click, a key, a drag) waits for the hour that is out, and
                // tooltip text is worked out only in frames that have the game state
                Core.Systems.TimeManager.SyncWanted = () => Input.anyKeyDown || global::Utils.KeyboardFocus.AnyInjected || Input.GetMouseButton(0) || Input.GetMouseButton(1)
                    || Input.GetMouseButtonUp(0) || Input.GetMouseButtonUp(1);
                global::Utils.Tooltips.MayReadNow = () => Core.Systems.SimulationThread.IsStateAvailable;
            }
            var selector = engine.ProvinceSelector;
            var highlighter = engine.ProvinceHighlighter;
            var saveManager = engine.SaveManager;
            mapModeManager = engine.MapModeManager;

            // Register StarterKit commands for network synchronization
            // Order must be identical on all clients!
            RegisterNetworkCommands(gameState);

            // Scan province adjacencies (required for colonization neighbor check)
            yield return ScanProvinceAdjacencies(gameState);

            // Create player state
            if (logProgress)
                ArchonLogger.Log("Creating player state...", "starter_kit");

            playerState = new PlayerState(gameState, logProgress);

            yield return null;

            // Create modifier system (for building bonuses)
            if (logProgress)
                ArchonLogger.Log("Creating modifier system...", "starter_kit");

            modifierSystem = new ModifierSystem();

            yield return null;

            // Create economy system
            if (enableEconomy)
            {
                if (logProgress)
                    ArchonLogger.Log("Creating economy system...", "starter_kit");

                economySystem = new EconomySystem(gameState, playerState, modifierSystem, logProgress);

                yield return null;
            }

            // Create unit system
            if (logProgress)
                ArchonLogger.Log("Creating unit system...", "starter_kit");

            unitSystem = new UnitSystem(gameState, playerState, logProgress);
            var unitsPath = System.IO.Path.Combine(GameSettings.Instance.DataDirectory, "units");
            unitSystem.LoadUnitTypes(unitsPath);

            yield return null;

            // Create building system
            if (enableBuildings && economySystem != null)
            {
                if (logProgress)
                    ArchonLogger.Log("Creating building system...", "starter_kit");

                buildingSystem = new BuildingSystem(gameState, playerState, economySystem, modifierSystem, logProgress);
                var buildingsPath = System.IO.Path.Combine(GameSettings.Instance.DataDirectory, "common", "buildings");
                buildingSystem.LoadBuildingTypes(buildingsPath);

                yield return null;
            }

            // Create AI system
            if (enableAI && buildingSystem != null && economySystem != null)
            {
                if (logProgress)
                    ArchonLogger.Log("Creating AI system...", "starter_kit");

                aiSystem = new AISystem(gameState, playerState, buildingSystem, economySystem, logProgress);

                yield return null;
            }

            // Create province history system (Pattern 4: Hot/Cold Data Separation demo)
            // This tracks ownership changes as COLD DATA - only accessed when viewing province details
            if (enableProvinceHistory)
            {
                if (logProgress)
                    ArchonLogger.Log("Creating province history system (cold data storage)...", "starter_kit");

                provinceHistorySystem = new ProvinceHistorySystem(gameState, logProgress);

                yield return null;
            }

            // Register custom map modes (GAME layer extends ENGINE map modes)
            yield return RegisterMapModes(gameState);

            // Hook up SaveManager for StarterKit systems
            SetupSaveManager(gameState, saveManager);

            yield return null;

            // Initialize toolbar UI
            if (logProgress)
                ArchonLogger.Log("Initializing toolbar UI...", "starter_kit");

            if (toolbarUI != null)
            {
                toolbarUI.Initialize(gameState, ledgerUI, saveManager);
            }

            yield return null;

            // Initialize resource bar UI
            if (logProgress)
                ArchonLogger.Log("Initializing resource bar UI...", "starter_kit");

            if (resourceBarUI != null)
                resourceBarUI.Initialize(economySystem, playerState, gameState);

            yield return null;

            // Initialize time UI
            if (logProgress)
                ArchonLogger.Log("Initializing time UI...", "starter_kit");

            if (timeUI != null && timeManager != null)
            {
                timeUI.Initialize(gameState, timeManager);
                gameState.EventBus.Subscribe<PlayerCountrySelectedEvent>(evt => timeUI.Show());
            }

            yield return null;

            // Province info UI and Unit info UI - initialize after country is selected
            // Subscribe to initialize UIs after country selection
            gameState.EventBus.Subscribe<PlayerCountrySelectedEvent>(evt =>
                {
                    // Re-enable province selection now that game has started
                    if (selector != null)
                    {
                        selector.SelectionEnabled = true;
                    }

                    // Initialize diplomacy panel first (so it can be passed to other UIs)
                    if (diplomacyPanel != null)
                    {
                        if (logProgress)
                            ArchonLogger.Log("Initializing diplomacy panel (post country selection)...", "starter_kit");

                        diplomacyPanel.Initialize(gameState, playerState, economySystem);
                    }

                    if (provinceInfoUI != null)
                    {
                        if (logProgress)
                            ArchonLogger.Log("Initializing province info UI (post country selection)...", "starter_kit");

                        provinceInfoUI.Initialize(gameState, selector, highlighter, economySystem, playerState, provinceHistorySystem, diplomacyPanel);
                    }

                    if (unitInfoUI != null && unitSystem != null)
                    {
                        if (logProgress)
                            ArchonLogger.Log("Initializing unit info UI (post country selection)...", "starter_kit");

                        unitInfoUI.Initialize(gameState, unitSystem, selector, economySystem);
                    }

                    if (buildingInfoUI != null && buildingSystem != null)
                    {
                        if (logProgress)
                            ArchonLogger.Log("Initializing building info UI (post country selection)...", "starter_kit");

                        buildingInfoUI.Initialize(gameState, buildingSystem, selector);
                    }

                    if (unitVisualization != null && unitSystem != null)
                    {
                        if (logProgress)
                            ArchonLogger.Log("Initializing unit visualization (post country selection)...", "starter_kit");

                        unitVisualization.Initialize(gameState, unitSystem);
                    }

                    if (ledgerUI != null)
                    {
                        if (logProgress)
                            ArchonLogger.Log("Initializing ledger UI (post country selection)...", "starter_kit");

                        ledgerUI.Initialize(gameState, economySystem, unitSystem, playerState);
                    }
                });

            yield return null;

            // Initialize country selection UI (but don't show yet if multiplayer)
            if (logProgress)
                ArchonLogger.Log("Initializing country selection UI...", "starter_kit");

            if (countrySelectionUI != null)
            {
                countrySelectionUI.Initialize(gameState, playerState);
                RegisterPlayCommand(gameState);
            }

            yield return null;

            // Initialize terrain editor UI (available from main menu)
            if (terrainEditorUI != null)
            {
                if (logProgress)
                    ArchonLogger.Log("Initializing terrain editor UI...", "starter_kit");

                terrainEditorUI.Initialize(gameState);
            }

            yield return null;

            // Initialize network components and lobby UI
            if (enableMultiplayer)
            {
                if (logProgress)
                    ArchonLogger.Log("Initializing network components...", "starter_kit");

                if (lobbyUI != null)
                {
                    lobbyUI.Initialize(gameState);
                    lobbyUI.SetTerrainEditor(terrainEditorUI);
                }

                if (networkInitializer != null)
                    networkInitializer.Initialize(gameState, lobbyUI, countrySelectionUI);

                // Hide country selection, show lobby instead
                if (countrySelectionUI != null)
                    countrySelectionUI.Hide();

                if (lobbyUI != null)
                    lobbyUI.Show();
            }

            isInitialized = true;

            if (logProgress)
                ArchonLogger.Log("=== StarterKit initialization complete ===", "starter_kit");
        }

        #endregion

        #region Debug Bridge

        /// <summary>Debug bridge `play TAG`: start as a country through the country picker (its Start button), or
        /// take a country over while observing. `observe`: start without a country (the picker's Observe).</summary>
        private void RegisterPlayCommand(GameState gameState)
        {
            DebugBridge.Register("play", "play TAG: start the game as a country (the country picker's Start), or take one over while observing", r =>
            {
                if (r.Words.Length < 1) { r.Fail("play TAG"); return; }
                if (playerState != null && playerState.HasPlayerCountry) { r.Fail("already playing a country"); return; }
                string tag = r.Words[0].ToUpperInvariant();
                ushort id = gameState.Countries.GetCountryIdFromTag(tag);
                if (id == 0) { r.Fail($"no country {tag}"); return; }
                if (playerState != null && playerState.IsObserver)
                {
                    playerState.SetPlayerCountry(id);
                    gameState.EventBus.Emit(new PlayerCountrySelectedEvent { CountryId = id, TimeStamp = Time.time });
                }
                else if (countrySelectionUI == null || !countrySelectionUI.StartAs(id)) { r.Fail("the country picker is not ready"); return; }
                r.Reply($"playing {tag} (country {id})");
            });
            DebugBridge.Register("observe", "observe: start the game without a country, every country the AI's (the country picker's Observe)", r =>
            {
                if (playerState != null && playerState.HasStarted) { r.Fail("the game has started"); return; }
                if (countrySelectionUI == null || !countrySelectionUI.StartObserving()) { r.Fail("the country picker is not ready"); return; }
                r.Reply("observing");
            });
        }

        #endregion

        #region Save/Load Setup

        /// <summary>
        /// Hook up SaveManager callbacks for StarterKit systems
        /// </summary>
        private void SetupSaveManager(GameState gameState, SaveManager saveManager)
        {
            if (saveManager == null)
            {
                if (logProgress)
                    ArchonLogger.LogWarning("Initializer: SaveManager not available - save/load disabled", "starter_kit");
                return;
            }

            if (logProgress)
                ArchonLogger.Log("Setting up SaveManager hooks...", "starter_kit");

            // Hook up PlayerState serialization
            saveManager.OnSerializePlayerState = () =>
            {
                using (var ms = new MemoryStream())
                using (var writer = new BinaryWriter(ms))
                {
                    // PlayerState
                    byte[] playerData = playerState?.Serialize();
                    writer.Write(playerData?.Length ?? 0);
                    if (playerData != null) writer.Write(playerData);

                    // EconomySystem
                    byte[] economyData = economySystem?.Serialize();
                    writer.Write(economyData?.Length ?? 0);
                    if (economyData != null) writer.Write(economyData);

                    // BuildingSystem
                    byte[] buildingData = buildingSystem?.Serialize();
                    writer.Write(buildingData?.Length ?? 0);
                    if (buildingData != null) writer.Write(buildingData);

                    return ms.ToArray();
                }
            };

            saveManager.OnDeserializePlayerState = (data) =>
            {
                if (data == null || data.Length == 0)
                {
                    ArchonLogger.LogWarning("Initializer: OnDeserializePlayerState called with null/empty data", "starter_kit");
                    return;
                }

                ArchonLogger.Log($"Initializer: Deserializing PlayerState blob ({data.Length} bytes)", "starter_kit");

                using (var ms = new MemoryStream(data))
                using (var reader = new BinaryReader(ms))
                {
                    // PlayerState
                    int playerLen = reader.ReadInt32();
                    ArchonLogger.Log($"Initializer: PlayerState segment: {playerLen} bytes", "starter_kit");
                    if (playerLen > 0)
                    {
                        byte[] playerData = reader.ReadBytes(playerLen);
                        playerState?.Deserialize(playerData);
                    }

                    // EconomySystem
                    int economyLen = reader.ReadInt32();
                    ArchonLogger.Log($"Initializer: EconomySystem segment: {economyLen} bytes, economySystem={economySystem != null}", "starter_kit");
                    if (economyLen > 0)
                    {
                        byte[] economyData = reader.ReadBytes(economyLen);
                        if (economySystem != null)
                        {
                            economySystem.Deserialize(economyData);
                            ArchonLogger.Log("Initializer: EconomySystem.Deserialize() completed", "starter_kit");
                        }
                        else
                        {
                            ArchonLogger.LogError("Initializer: economySystem is NULL, cannot deserialize!", "starter_kit");
                        }
                    }

                    // BuildingSystem
                    int buildingLen = reader.ReadInt32();
                    ArchonLogger.Log($"Initializer: BuildingSystem segment: {buildingLen} bytes", "starter_kit");
                    if (buildingLen > 0)
                    {
                        byte[] buildingData = reader.ReadBytes(buildingLen);
                        buildingSystem?.Deserialize(buildingData);
                    }
                }
            };

            // Hook up post-load finalization (refresh UI, etc.)
            saveManager.OnPostLoadFinalize = () =>
            {
                if (logProgress)
                    ArchonLogger.Log("Initializer: Post-load finalization...", "starter_kit");

                // Pause game on load
                var timeManager = gameState.GetComponent<TimeManager>();
                timeManager?.PauseTime();

                // Clear stale history from previous session
                provinceHistorySystem?.ClearHistory();

                // CRITICAL: Refresh all map visuals from loaded state
                ArchonEngine.Instance?.RefreshAllVisuals();

                // Refresh resource bar UI
                resourceBarUI?.RefreshDisplay();

                // Refresh ledger if visible
                if (ledgerUI != null && ledgerUI.IsVisible)
                    ledgerUI.Show(); // This refreshes the data via OnShow()

                if (logProgress)
                    ArchonLogger.Log("Initializer: Post-load finalization complete", "starter_kit");
            };

            if (logProgress)
                ArchonLogger.Log("SaveManager hooks configured (F6=Save, F7=Load)", "starter_kit");
        }

        #endregion

        #region Map Mode Registration

        /// <summary>
        /// Register custom map modes with the ENGINE's MapModeManager.
        /// Demonstrates: GAME layer (StarterKit) extends ENGINE (Map.MapModes) with custom visualization.
        /// </summary>
        private IEnumerator RegisterMapModes(GameState gameState)
        {
            if (mapModeManager == null)
            {
                if (logProgress)
                    ArchonLogger.LogWarning("Initializer: MapModeManager not available - skipping map mode registration", "starter_kit");
                yield break;
            }

            // Check if MapModeManager is initialized
            if (!mapModeManager.IsInitialized)
            {
                // Initialize MapModeManager if not already done
                // ENGINE provides mechanism, GAME controls when to initialize
                var engine = ArchonEngine.Instance;
                if (engine.ProvinceMapping != null && engine.MapMaterial != null)
                {
                    mapModeManager.Initialize(gameState, engine.MapMaterial, engine.ProvinceMapping, buildingSystem);

                    if (logProgress)
                        ArchonLogger.Log("Initializer: MapModeManager initialized", "starter_kit");
                }
                else
                {
                    ArchonLogger.LogWarning("Initializer: Cannot initialize MapModeManager - missing dependencies", "starter_kit");
                    yield break;
                }
            }

            yield return null;

            // Create and register Farm Density map mode
            if (buildingSystem != null && mapModeManager != null)
            {
                farmDensityMapMode = new FarmDensityMapMode(buildingSystem, mapModeManager);
                mapModeManager.RegisterHandler(MapMode.Economic, farmDensityMapMode);

                gameState.EventBus.Subscribe<BuildingConstructedEvent>(evt =>
                {
                    farmDensityMapMode?.MarkDirty();
                });
                gameState.EventBus.Subscribe<Core.Systems.ProvinceOwnershipChangedEvent>(evt =>
                {
                    farmDensityMapMode?.MarkDirty();
                });

                if (logProgress)
                    ArchonLogger.Log("Initializer: FarmDensityMapMode registered", "starter_kit");
            }

            // Register terrain visual map mode (shows actual terrain colors from blend maps)
            if (mapModeManager != null)
            {
                var terrainVisualMapMode = new TerrainVisualMapMode();
                mapModeManager.RegisterHandler(MapMode.Terrain, terrainVisualMapMode);

                if (logProgress)
                    ArchonLogger.Log("Initializer: TerrainVisualMapMode registered", "starter_kit");
            }

            // Create and register Terrain Movement Cost map mode on a separate slot
            // Demonstrates: ENGINE terrain costs visualized by GAME layer
            if (gameState.Registries?.Terrains != null && mapModeManager != null)
            {
                terrainCostMapMode = new TerrainCostMapMode(gameState, mapModeManager);
                mapModeManager.RegisterHandler(MapMode.StrategicView, terrainCostMapMode);

                if (logProgress)
                    ArchonLogger.Log("Initializer: TerrainCostMapMode registered (StrategicView slot)", "starter_kit");
            }

            yield return null;
        }

        /// <summary>
        /// Set the current map mode. Called by ToolbarUI.
        /// </summary>
        public void SetMapMode(MapMode mode)
        {
            mapModeManager?.SetMapMode(mode);
        }

        /// <summary>
        /// Get the current map mode.
        /// </summary>
        public MapMode GetCurrentMapMode()
        {
            return mapModeManager?.CurrentMode ?? MapMode.Political;
        }

        #endregion

        #region Province Adjacency Scanning

        /// <summary>
        /// Scan province adjacencies using FastAdjacencyScanner
        /// Populates GameState.Adjacencies with border data for colonization neighbor checks
        /// </summary>
        private IEnumerator ScanProvinceAdjacencies(GameState gameState)
        {
            // Skip scan if already initialized by ArchonEngine, but still set up GAME layer cost calculator
            if (gameState.Adjacencies.IsInitialized)
            {
                if (logProgress)
                    ArchonLogger.Log("Adjacencies already initialized by ArchonEngine - skipping scan", "starter_kit");

                // Set up terrain-based movement costs (GAME layer policy)
                // ENGINE initialized pathfinding with uniform costs, GAME adds terrain policy
                SetupTerrainCostCalculator(gameState);
                yield break;
            }

            if (logProgress)
                ArchonLogger.Log("Scanning province adjacencies...", "starter_kit");

            var engine = ArchonEngine.Instance;
            if (engine.ProvinceMapping == null)
            {
                ArchonLogger.LogWarning("Initializer: ProvinceMapping not found - skipping adjacency scan", "starter_kit");
                yield break;
            }

            // Get the province color texture
            var provinceMapTexture = engine.TextureManager?.ProvinceColorTexture;
            if (provinceMapTexture == null)
            {
                ArchonLogger.LogWarning("Initializer: ProvinceColorTexture not found - skipping adjacency scan", "starter_kit");
                yield break;
            }

            // Create FastAdjacencyScanner
            GameObject scannerObj = new GameObject("FastAdjacencyScanner_Temp");
            var scanner = scannerObj.AddComponent<FastAdjacencyScanner>();
            scanner.provinceMap = provinceMapTexture;
            scanner.ignoreDiagonals = false;
            scanner.blackThreshold = 10f;
            scanner.showDebugInfo = logProgress;

            yield return null;

            // Run scan
            var scanResult = scanner.ScanForAdjacencies();

            if (scanResult == null)
            {
                ArchonLogger.LogWarning("Initializer: Province adjacency scan failed", "starter_kit");
                Object.Destroy(scannerObj);
                yield break;
            }

            // Convert color adjacencies to ID adjacencies
            var colorToIdMap = new Dictionary<Color32, int>(new Color32Comparer());

            // Build color → ID map from ProvinceMapping
            var allProvinces = engine.ProvinceMapping.GetAllProvinces();
            foreach (var kvp in allProvinces)
            {
                ushort provinceId = kvp.Key;
                Color32 color = kvp.Value.IdentifierColor;
                colorToIdMap[color] = provinceId;
            }

            scanner.ConvertToIdAdjacencies(colorToIdMap);

            // Populate GameState.Adjacencies
            gameState.Adjacencies.SetAdjacencies(scanner.IdAdjacencies);
            gameState.Adjacencies.ApplyOverrides(Core.Loaders.AdjacencyOverrideLoader.Load(GameSettings.Instance.DataDirectory));

            if (logProgress)
                ArchonLogger.Log(gameState.Adjacencies.GetStatistics(), "starter_kit");

            // Initialize pathfinding system now that adjacencies are ready
            if (gameState.Pathfinding != null && gameState.Adjacencies.IsInitialized)
            {
                gameState.Pathfinding.Initialize(gameState.Adjacencies);

                if (logProgress)
                    ArchonLogger.Log("Initializer: PathfindingSystem initialized", "starter_kit");
            }

            // Set up terrain-based movement costs (GAME layer policy)
            SetupTerrainCostCalculator(gameState);

            // Cleanup
            Object.Destroy(scannerObj);

            yield return null;
        }

        /// <summary>
        /// Set up terrain-based movement cost calculator (GAME layer policy).
        /// ENGINE provides uniform costs, GAME adds terrain policy (land units can't cross water).
        /// </summary>
        private void SetupTerrainCostCalculator(GameState gameState)
        {
            if (gameState.Pathfinding == null || !gameState.Pathfinding.IsInitialized)
            {
                ArchonLogger.LogWarning("Initializer: Pathfinding not initialized - cannot set terrain costs", "starter_kit");
                return;
            }

            if (gameState.Registries?.Terrains == null || gameState.Registries.Terrains.Count == 0)
            {
                if (logProgress)
                    ArchonLogger.Log("Initializer: No terrain data - using uniform movement costs", "starter_kit");
                return;
            }

            var terrainCalculator = new TerrainMovementCostCalculator(
                gameState.Provinces,
                gameState.Registries.Terrains);
            var landUnitCalculator = new LandUnitCostCalculator(terrainCalculator);
            gameState.Pathfinding.SetDefaultCostCalculator(landUnitCalculator);

            if (logProgress)
                ArchonLogger.Log("Initializer: Terrain-based pathfinding enabled", "starter_kit");
        }

        #endregion

        #region Network Command Registration

        /// <summary>
        /// Auto-discover and register all commands in StarterKit.Commands namespace.
        /// Uses reflection to find all classes extending BaseCommand with parameterless constructor.
        /// Sorted alphabetically by full name for deterministic order across all clients.
        /// </summary>
        private void RegisterNetworkCommands(GameState gameState)
        {
            var processor = gameState.CommandProcessor;
            if (processor == null)
            {
                ArchonLogger.LogWarning("Initializer: CommandProcessor not available - commands won't sync", "starter_kit");
                return;
            }

            // Find all command types in StarterKit.Commands namespace
            var assembly = typeof(Initializer).Assembly;
            var commandTypes = assembly.GetTypes()
                .Where(t => t.Namespace == "StarterKit.Commands"
                         && typeof(Core.Commands.BaseCommand).IsAssignableFrom(t)
                         && !t.IsAbstract
                         && t.GetConstructor(System.Type.EmptyTypes) != null)
                .OrderBy(t => t.FullName) // Alphabetical for deterministic order
                .ToList();

            // Register each command type via reflection
            var registerMethod = typeof(Core.Commands.CommandProcessor)
                .GetMethod("RegisterCommandType");

            int count = 0;
            foreach (var commandType in commandTypes)
            {
                var genericMethod = registerMethod.MakeGenericMethod(commandType);
                genericMethod.Invoke(processor, null);
                count++;
            }

            if (logProgress)
                ArchonLogger.Log($"Initializer: Auto-registered {count} commands for network sync", "starter_kit");
        }

        #endregion
    }
}
