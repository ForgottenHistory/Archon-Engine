using System;
using System.IO;
using System.Text;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

/// <summary>
/// File-based logging system that captures all ArchonLogger.Log messages
///
/// Subsystem-based routing creates separate log files by architecture layer:
///
/// CORE LAYER (Archon-Engine deterministic simulation):
///   - core_simulation.log      -> ProvinceSystem, CountrySystem, state changes
///   - core_commands.log         -> CommandProcessor, command execution, validation
///   - core_time.log             -> TimeManager, tick events, time progression
///   - core_data_loading.log     -> All loaders (Scenario, Province, Country, Burst)
///   - core_data_linking.log     -> CrossReferenceBuilder, ReferenceResolver
///   - core_saveload.log         -> SaveManager, serialization, load/save
///   - core_events.log           -> EventBus, event dispatching (optional)
///
/// MAP LAYER (GPU-accelerated presentation):
///   - map_rendering.log         -> MapRenderer, texture updates, GPU operations
///   - map_textures.log          -> MapTextureManager, texture sets, palette
///   - map_initialization.log    -> MapInitializer, system setup
///   - map_interaction.log       -> ProvinceSelector, mouse input, selection
///   - map_modes.log             -> MapModeManager, mode switching
///
/// GAME LAYER (Hegemon-specific gameplay):
///   - game_hegemon.log          -> General gameplay (economy, buildings, units)
///   - game_ui.log               -> UI interactions, panels, tooltips
///   - game_systems.log          -> EconomySystem, BuildingConstructionSystem, etc.
///
/// Usage:
///   ArchonLogger.Log("Province 123 owner changed", "core_simulation");
///   ArchonLogger.Log("Border texture updated", "map_rendering");
///   ArchonLogger.LogGameUI("Tooltip displayed for province 456");
/// </summary>
public class FileLogger : MonoBehaviour
{
        private static FileLogger instance;
        private static bool isQuitting = false;

        public static bool IsQuitting => isQuitting;

        // Logging is called from other threads too (the simulation thread), where Unity's own state can't be asked
        private static int mainThreadId;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void CaptureMainThread() => mainThreadId = System.Threading.Thread.CurrentThread.ManagedThreadId;

        private static bool OnMainThread => mainThreadId == 0 || System.Threading.Thread.CurrentThread.ManagedThreadId == mainThreadId;

        /// <summary>Application.isPlaying, on any thread: off the main thread, whether the logger exists.</summary>
        public static bool IsPlaying => OnMainThread ? Application.isPlaying : !ReferenceEquals(instance, null) && !isQuitting;

        /// <summary>The logger, made on first use. Off the main thread only an existing one is returned (a
        /// GameObject can't be made there); writing through it is safe on any thread.</summary>
        public static FileLogger Instance
        {
            get
            {
                if (!OnMainThread) return isQuitting ? null : instance;
                if (instance == null && !isQuitting && Application.isPlaying)
                {
                    GameObject go = new GameObject("FileLogger");
                    instance = go.AddComponent<FileLogger>();
                    DontDestroyOnLoad(go);
                }
                return instance;
            }
        }

        [Header("Settings")]
        public bool enableFileLogging = true;
        public bool includeTimestamps = true;  // Always include timestamps for better debugging
        public bool includeStackTrace = false;
        public int maxLogFileSize = 10485760; // 10MB
        public string logFileName = "generic.log";

        [Header("Log Filters")]
        public bool logInfo = true;
        public bool logWarnings = true;
        public bool logErrors = true;
        public bool logExceptions = true;

        [Header("Performance")]
        public bool useAsyncWrite = true;
        public float flushInterval = 1f; // Flush to disk every second

        private string logFilePath;
        private StreamWriter logWriter;
        private Queue<string> pendingLogs = new Queue<string>();

        // System-based logging
        private Dictionary<string, StreamWriter> systemLogWriters = new Dictionary<string, StreamWriter>();
        private Dictionary<string, Queue<string>> systemPendingLogs = new Dictionary<string, Queue<string>>();
        private object logLock = new object();
        private float lastFlushTime;
        private bool isInitialized = false;

        void Awake()
        {
            if (instance != null && instance != this)
            {
                Destroy(gameObject);
                return;
            }

            instance = this;
            DontDestroyOnLoad(gameObject);
            Initialize();
        }

        void Initialize()
        {
            if (isInitialized) return;

            // Create logs directory in project root (NOT inside Assets/ - Unity tries to import them!)
            // Application.dataPath = "D:/Project/Assets", we want "D:/Project/Logs"
            string projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            string logsDir = Path.Combine(projectRoot, "Logs");
            if (!Directory.Exists(logsDir))
            {
                Directory.CreateDirectory(logsDir);
            }

            // Setup log file paths (overwrite existing for testing)
            logFilePath = Path.Combine(logsDir, logFileName);

            // Create or open main log file (overwrite existing)
            try
            {
                logWriter = new StreamWriter(logFilePath, false, Encoding.UTF8); // false = overwrite
                logWriter.AutoFlush = !useAsyncWrite;

                WriteHeader();

                // Disable Unity's log message received event - we use direct logging now
                // Application.logMessageReceived += HandleLog;

                isInitialized = true;
                // Use Unity's Debug.Log directly to avoid infinite recursion during initialization
                Debug.Log($"FileLogger initialized. Main log: {logFilePath}");
            }
            catch (Exception e)
            {
                ArchonLogger.LogError($"Failed to initialize FileLogger: {e.Message}", "core_simulation");
            }
        }

        void WriteHeader()
        {
            logWriter.WriteLine("========================================");
            logWriter.WriteLine($"Archon Complete Log - {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            logWriter.WriteLine($"Unity Version: {Application.unityVersion}");
            logWriter.WriteLine($"Platform: {Application.platform}");
            logWriter.WriteLine($"Map: {UnityEngine.SceneManagement.SceneManager.GetActiveScene().name}");
            logWriter.WriteLine("========================================");
            logWriter.WriteLine();
        }

        /// <summary>
        /// Initialize a system-specific log file
        /// </summary>
        private void InitializeSystemLog(string systemName)
        {
            if (systemLogWriters.ContainsKey(systemName)) return;

            string systemLogPath = Path.Combine(Path.GetDirectoryName(logFilePath), $"{systemName}.log");

            try
            {
                var writer = new StreamWriter(systemLogPath, false, Encoding.UTF8); // false = overwrite
                writer.AutoFlush = !useAsyncWrite;

                // Write system-specific header
                writer.WriteLine("========================================");
                writer.WriteLine($"Archon {systemName} Log - {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
                writer.WriteLine($"System-specific logging for {systemName}");
                writer.WriteLine("========================================");
                writer.WriteLine();

                systemLogWriters[systemName] = writer;
                systemPendingLogs[systemName] = new Queue<string>();

                Debug.Log($"Initialized system log for {systemName}: {systemLogPath}");
            }
            catch (Exception e)
            {
                Debug.LogError($"Failed to initialize system log for {systemName}: {e.Message}");
            }
        }

        /// <summary>
        /// Log a message to both main log and system-specific log
        /// </summary>
        public void WriteSystemLog(string message, string systemName = null, LogType logType = LogType.Log)
        {
            if (!enableFileLogging || !isInitialized) return;

            // Filter based on log type
            bool shouldLog = logType switch
            {
                LogType.Log => logInfo,
                LogType.Warning => logWarnings,
                LogType.Error => logErrors,
                LogType.Exception => logExceptions,
                LogType.Assert => logErrors,
                _ => true
            };

            if (!shouldLog) return;

            // Format log entry
            string timestamp = DateTime.Now.ToString("HH:mm:ss.fff");
            string logEntry = $"[{timestamp}] [{logType}] {message}";

            if (useAsyncWrite)
            {
                lock (logLock)
                {
                    // Only add to main log if no system is specified
                    if (string.IsNullOrEmpty(systemName))
                    {
                        pendingLogs.Enqueue(logEntry);
                    }
                    else
                    {
                        // Add to system-specific log only
                        if (!systemPendingLogs.ContainsKey(systemName))
                        {
                            InitializeSystemLog(systemName);
                        }
                        systemPendingLogs[systemName].Enqueue(logEntry);
                    }
                }
            }
            else
            {
                if (string.IsNullOrEmpty(systemName))
                {
                    WriteToFile(logEntry);
                }
                else
                {
                    WriteToSystemFile(logEntry, systemName);
                }
            }
        }

        void Update()
        {
            if (!useAsyncWrite || !isInitialized) return;

            // Flush pending logs periodically
            if (Time.time - lastFlushTime > flushInterval)
            {
                FlushPendingLogs();
                lastFlushTime = Time.time;
            }
        }

        void FlushPendingLogs()
        {
            if (pendingLogs.Count == 0 && systemPendingLogs.Values.All(q => q.Count == 0)) return;

            List<string> logsToWrite = new List<string>();
            Dictionary<string, List<string>> systemLogsToWrite = new Dictionary<string, List<string>>();

            lock (logLock)
            {
                // Collect main logs
                while (pendingLogs.Count > 0)
                {
                    logsToWrite.Add(pendingLogs.Dequeue());
                }

                // Collect system logs
                foreach (var kvp in systemPendingLogs)
                {
                    string systemName = kvp.Key;
                    var logs = new List<string>();
                    while (kvp.Value.Count > 0)
                    {
                        logs.Add(kvp.Value.Dequeue());
                    }
                    if (logs.Count > 0)
                    {
                        systemLogsToWrite[systemName] = logs;
                    }
                }
            }

            // Write to main log
            foreach (string log in logsToWrite)
            {
                WriteToFile(log);
            }

            // Write to system logs
            foreach (var kvp in systemLogsToWrite)
            {
                string systemName = kvp.Key;
                foreach (string log in kvp.Value)
                {
                    WriteToSystemFile(log, systemName);
                }
            }

            // Flush all writers
            if (logWriter != null) logWriter.Flush();
            foreach (var writer in systemLogWriters.Values)
            {
                writer?.Flush();
            }
        }

        void WriteToFile(string logEntry)
        {
            if (logWriter == null) return;

            try
            {
                logWriter.WriteLine(logEntry);

                // Check file size and rotate if necessary
                if (logWriter.BaseStream.Length > maxLogFileSize)
                {
                    RotateLogFile();
                }
            }
            catch (Exception e)
            {
                // Can't use ArchonLogger.LogError here as it would create infinite loop
                Console.WriteLine($"Failed to write to log file: {e.Message}");
            }
        }

        void WriteToSystemFile(string logEntry, string systemName)
        {
            if (!systemLogWriters.ContainsKey(systemName))
            {
                InitializeSystemLog(systemName);
            }

            var writer = systemLogWriters[systemName];
            if (writer == null) return;

            try
            {
                writer.WriteLine(logEntry);
            }
            catch (Exception e)
            {
                Console.WriteLine($"Failed to write to {systemName} log file: {e.Message}");
            }
        }

        void RotateLogFile()
        {
            try
            {
                logWriter.Close();

                // Archive current log
                string archivePath = logFilePath.Replace(".log", "_archived.log");
                if (File.Exists(archivePath))
                {
                    File.Delete(archivePath);
                }
                File.Move(logFilePath, archivePath);

                // Create new log file
                logWriter = new StreamWriter(logFilePath, true, Encoding.UTF8);
                logWriter.AutoFlush = !useAsyncWrite;
                WriteHeader();
            }
            catch (Exception e)
            {
                Console.WriteLine($"Failed to rotate log file: {e.Message}");
            }
        }

        /// <summary>
        /// Direct logging method that bypasses Unity's logging system
        /// </summary>
        public void WriteLogDirect(string message, string systemName = null, LogType logType = LogType.Log)
        {
            WriteSystemLog(message, systemName, logType);
        }

        /// <summary>
        /// Log a separator line for visual grouping.
        /// </summary>
        /// <param name="title">Optional title to include in separator.</param>
        public void LogSeparator(string title = null)
        {
            if (string.IsNullOrEmpty(title))
            {
                WriteLogDirect("----------------------------------------");
            }
            else
            {
                WriteLogDirect($"---------- {title} ----------");
            }
        }

        /// <summary>
        /// Log a section header for visual separation.
        /// </summary>
        /// <param name="sectionName">Name of the section.</param>
        public void LogSection(string sectionName)
        {
            WriteLogDirect($"\n========== {sectionName} ==========\n");
        }

        /// <summary>
        /// Get the full path to the main log file.
        /// </summary>
        public string GetLogFilePath()
        {
            return logFilePath;
        }

        /// <summary>
        /// Open the log file in the system's default text editor.
        /// </summary>
        public void OpenLogFile()
        {
            if (!string.IsNullOrEmpty(logFilePath) && File.Exists(logFilePath))
            {
                Application.OpenURL($"file:///{logFilePath}");
            }
        }

        /// <summary>
        /// Delete and recreate the log file, clearing all previous entries.
        /// </summary>
        public void ClearLogFile()
        {
            if (logWriter != null)
            {
                logWriter.Close();
                logWriter = null;
            }

            if (File.Exists(logFilePath))
            {
                File.Delete(logFilePath);
            }

            // Recreate log file
            logWriter = new StreamWriter(logFilePath, true, Encoding.UTF8);
            logWriter.AutoFlush = !useAsyncWrite;
            WriteHeader();
        }

        void OnDestroy()
        {
            if (instance == this)
            {
                FlushPendingLogs();

                try
                {
                    // Close main log
                    if (logWriter != null)
                    {
                        logWriter.WriteLine("\n========== Session Ended ==========");
                        logWriter.Close();
                        logWriter = null;
                    }

                    // Close all system logs
                    foreach (var kvp in systemLogWriters)
                    {
                        var writer = kvp.Value;
                        if (writer != null)
                        {
                            writer.WriteLine("\n========== Session Ended ==========");
                            writer.Close();
                        }
                    }
                    systemLogWriters.Clear();
                    systemPendingLogs.Clear();
                }
                catch (Exception e)
                {
                    // Ignore cleanup errors during shutdown
                    Console.WriteLine($"FileLogger cleanup warning: {e.Message}");
                }

                instance = null;
                isInitialized = false;
            }
        }

        void OnApplicationPause(bool pauseStatus)
        {
            if (pauseStatus)
            {
                FlushPendingLogs();
            }
        }

        void OnApplicationFocus(bool hasFocus)
        {
            if (!hasFocus)
            {
                FlushPendingLogs();
            }
        }

        void OnApplicationQuit()
        {
            isQuitting = true;
            FlushPendingLogs();

            if (logWriter != null)
            {
                logWriter.WriteLine($"\n[{DateTime.Now:HH:mm:ss}] Application quit");
                logWriter.Close();
            }
        }
    }

