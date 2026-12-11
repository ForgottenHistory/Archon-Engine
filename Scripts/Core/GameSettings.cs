using UnityEngine;

namespace Core
{
    /// <summary>
    /// ScriptableObject configuration for game initialization and data loading.
    /// Access via GameSettings.Instance after initialization.
    /// </summary>
    [CreateAssetMenu(fileName = "GameSettings", menuName = "Archon/Game Settings", order = 1)]
    public class GameSettings : ScriptableObject
    {
        /// <summary>
        /// Static instance for easy access from anywhere.
        /// Set automatically when EngineInitializer loads settings.
        /// </summary>
        public static GameSettings Instance { get; private set; }

        /// <summary>
        /// Register this settings instance as the active one.
        /// Called by EngineInitializer during initialization.
        /// </summary>
        public void RegisterAsActive()
        {
            Instance = this;
            ArchonLogger.Level = LogLevel;
            ArchonLogger.Log("GameSettings: Registered as active instance", "core_simulation");
        }

        [Header("Data File Paths")]
        [Tooltip("Root data directory containing all game data (relative to project in Editor, StreamingAssets in build)")]
        [SerializeField]
        private string editorDataDirectory = "Assets/Archon-Engine/Template-Data";

        /// <summary>
        /// Gets the correct data directory path based on whether we're in Editor or build.
        /// In Editor: Uses editorDataDirectory (Assets/Archon-Engine/Template-Data)
        /// In Build: Uses StreamingAssets/Data
        /// </summary>
        public string DataDirectory
        {
            get
            {
#if UNITY_EDITOR
                return editorDataDirectory;
#else
                return System.IO.Path.Combine(Application.streamingAssetsPath, "Data");
#endif
            }
        }

        [Header("Scenario Start Date")]
        [Tooltip("Scenario start date: the game clock starts here (00:00) and dated province history is applied up to it. Years are astronomical: 0 = 1 BC, -279 = 280 BC")]
        [SerializeField] private bool hasStartDate = false;
        [Tooltip("Start year, astronomical (0 = 1 BC, -279 = 280 BC). Any year other than 0 counts as a start date even with Has Start Date off, so older settings keep theirs")]
        [SerializeField] private int startYear = 0;
        [SerializeField] private int startMonth = 1;
        [SerializeField] private int startDay = 1;

        /// <summary>True when the settings give a start date: the clock starts there and dated province history is
        /// applied up to it. Without one, the clock keeps TimeManager's own date and history is used as-is.</summary>
        public bool HasStartDate => hasStartDate || startYear != 0;
        /// <summary>Start year, astronomical (0 = 1 BC, negative = BC). Only meaningful when HasStartDate.</summary>
        public int StartYear => startYear;
        /// <summary>Start month (1-12).</summary>
        public int StartMonth => startMonth;
        /// <summary>Start day (1-30).</summary>
        public int StartDay => startDay;

        [Header("Loading Configuration")]
        [Tooltip("Enable parallel loading where possible")]
        public bool EnableParallelLoading = true;

        [Tooltip("Enable detailed validation of loaded data")]
        public bool EnableDataValidation = true;

        [Header("Error Handling")]
        [Tooltip("Continue loading with defaults if non-critical files are missing")]
        public bool UseGracefulDegradation = true;

        [Tooltip("Show detailed error messages to user")]
        public bool ShowDetailedErrors = true;

        [Tooltip("Retry failed operations this many times")]
        [Range(0, 5)]
        public int RetryAttempts = 1;

        [Header("Development Options")]
        [Tooltip("Enable memory leak detection")]
        public bool EnableMemoryLeakDetection = false;

        [Tooltip("Skip cache warming for faster iteration")]
        public bool SkipCacheWarming = false;

        [Tooltip("Editor: re-apply the visual style when its style data file (JSON5) is saved. Polls the file timestamp once per second.")]
        public bool WatchStyleDataFile = true;

        [Tooltip("Also watch the style data file in development builds (off by default; never active in release builds).")]
        public bool WatchStyleDataFileInDevelopmentBuilds = false;

        [Header("Logging")]
        [Tooltip("Global logging verbosity level for all systems")]
        public LogLevel LogLevel = LogLevel.Warnings;

        [Header("Map Rendering")]
        [Tooltip("Automatically update borders when ownership changes")]
        public bool AutoUpdateBorders = true;

        [Tooltip("Automatically update map mode textures")]
        public bool AutoUpdateMapModeTextures = true;

        [Tooltip("Delay between batched texture updates (seconds)")]
        [Range(0.05f, 1f)]
        public float TextureUpdateBatchDelay = 0.1f;

        /// <summary>
        /// Check if logging is enabled at the specified level.
        /// </summary>
        public bool ShouldLog(LogLevel level) => LogLevel >= level;

        // Inspector changes to the active settings apply to ArchonLogger right away (also in play mode)
        void OnValidate()
        {
            if (Instance == this) ArchonLogger.Level = LogLevel;
        }

        /// <summary>
        /// Validate that all required paths exist and are accessible
        /// </summary>
        public ValidationResult ValidatePaths()
        {
            var result = new ValidationResult();

            // Check data directory (critical)
            if (string.IsNullOrEmpty(DataDirectory))
            {
                result.AddError("Data directory is required");
                return result; // Can't check anything else without base directory
            }
            else if (!System.IO.Directory.Exists(DataDirectory))
            {
                result.AddError($"Data directory not found: {DataDirectory}");
                return result; // Can't check anything else without base directory
            }

            // Province image (critical) - PNG preferred, BMP fallback (matches ArchonEngine loading)
            var provincePngPath = System.IO.Path.Combine(DataDirectory, "map", "provinces.png");
            var provinceBmpPath = System.IO.Path.Combine(DataDirectory, "map", "provinces.bmp");
            if (!System.IO.File.Exists(provincePngPath) && !System.IO.File.Exists(provinceBmpPath))
            {
                result.AddError($"Province image not found: {provincePngPath} (or .bmp)");
            }

            // Check countries directory (critical)
            var countriesDirectory = System.IO.Path.Combine(DataDirectory, "common", "countries");
            if (!System.IO.Directory.Exists(countriesDirectory))
            {
                result.AddError($"Countries directory not found: {countriesDirectory}");
            }
            else
            {
                var countryFiles = System.IO.Directory.GetFiles(countriesDirectory, "*.json5");
                if (countryFiles.Length == 0)
                {
                    result.AddWarning($"No country files found in: {countriesDirectory}");
                }
            }

            // Check province definitions (optional)
            var provinceDefinitionsPath = System.IO.Path.Combine(DataDirectory, "map", "definition.csv");
            if (!System.IO.File.Exists(provinceDefinitionsPath))
            {
                result.AddWarning($"Province definitions file not found: {provinceDefinitionsPath}");
            }

            // Check scenarios directory (optional)
            var scenariosDirectory = System.IO.Path.Combine(DataDirectory, "history", "countries");
            if (!System.IO.Directory.Exists(scenariosDirectory))
            {
                result.AddWarning($"Scenarios directory not found: {scenariosDirectory}");
            }

            return result;
        }

        /// <summary>
        /// Result of path validation
        /// </summary>
        public struct ValidationResult
        {
            public System.Collections.Generic.List<string> Errors;
            public System.Collections.Generic.List<string> Warnings;

            public bool IsValid => Errors == null || Errors.Count == 0;
            public bool HasWarnings => Warnings != null && Warnings.Count > 0;

            public void AddError(string error)
            {
                if (Errors == null) Errors = new System.Collections.Generic.List<string>();
                Errors.Add(error);
            }

            public void AddWarning(string warning)
            {
                if (Warnings == null) Warnings = new System.Collections.Generic.List<string>();
                Warnings.Add(warning);
            }

            public string GetSummary()
            {
                var summary = "";
                if (Errors != null && Errors.Count > 0)
                {
                    summary += $"Errors: {string.Join(", ", Errors)}";
                }
                if (Warnings != null && Warnings.Count > 0)
                {
                    if (!string.IsNullOrEmpty(summary)) summary += " | ";
                    summary += $"Warnings: {string.Join(", ", Warnings)}";
                }
                return string.IsNullOrEmpty(summary) ? "All paths valid" : summary;
            }
        }

        /// <summary>
        /// Create default settings for testing
        /// </summary>
        public static GameSettings CreateDefault()
        {
            var settings = CreateInstance<GameSettings>();
            // Default values are already set in the field declarations
            return settings;
        }

        /// <summary>
        /// Log current configuration
        /// </summary>
        public void LogConfiguration()
        {
            ArchonLogger.Log($"GameSettings Configuration:", "core_simulation");
            ArchonLogger.Log($"  Data Directory: {DataDirectory}", "core_simulation");
            ArchonLogger.Log($"  Parallel Loading: {EnableParallelLoading}", "core_simulation");
            ArchonLogger.Log($"  Data Validation: {EnableDataValidation}", "core_simulation");
        }

    }
}