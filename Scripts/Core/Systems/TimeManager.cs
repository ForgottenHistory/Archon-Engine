using UnityEngine;
using System;
using Core.Data;
using UnityEngine.LowLevel;
using UnityEngine.PlayerLoop;

namespace Core.Systems
{
    /// <summary>
    /// Deterministic time manager for multiplayer-ready simulation
    /// Uses fixed-point math and tick-based progression to ensure identical behavior across all clients
    ///
    /// CRITICAL ARCHITECTURE REQUIREMENTS:
    /// - Fixed-point accumulator (NO float drift)
    /// - Real Earth calendar (365 days, no leap years for determinism)
    /// - Tick counter for command synchronization
    /// - Exact fraction speed multipliers
    /// - NO Time.time dependencies (non-deterministic)
    /// - ICalendar abstraction for custom calendars
    ///
    /// See: Assets/Docs/Engine/time-system-architecture.md
    /// </summary>
    public class TimeManager : MonoBehaviour
    {
        // Calendar system (default = real Earth calendar)
        private ICalendar calendar;

        // Performance: Max ticks per frame to prevent death spiral
        // If frame takes too long, defer ticks to next frame rather than piling on more work
        // This is the Paradox approach - game time slows down rather than collapsing
        private const int MAX_TICKS_PER_FRAME = 4;

        [Header("Game Configuration")]
        [SerializeField] private int startYear = 1444;
        [SerializeField] private int startMonth = 11;
        [SerializeField] private int startDay = 11;
        [SerializeField] private bool autoStart = true;

        [Header("Speed Configuration")]
        [SerializeField] private int initialSpeed = 0; // 0=paused, 1+=speed multiplier (default paused)

        [Header("Threading")]
        [SerializeField] private SimulationThreadMode threadMode = SimulationThreadMode.Inline;

        // The thread the hours run on when the mode is not Inline (made on first use)
        private SimulationThread simulationThread;
        private Action runPendingTicks;
        private float pendingDelta;

        /// <summary>Where the hours run: inside the frame, or on the simulation thread
        /// (Docs/Planning/simulation-thread.md). What an hour does is the same in every mode.</summary>
        public SimulationThreadMode ThreadMode
        {
            get => threadMode;
            set
            {
                JoinWindow(); // hours of the old mode still running
                windowDue = false;
                threadMode = value;
                if (value == SimulationThreadMode.Inline)
                {
                    simulationThread?.Dispose();
                    simulationThread = null;
                }
            }
        }

        /// <summary>Runs simulation work where the hours run and waits for it: at once in Inline mode, on the
        /// simulation thread otherwise.</summary>
        private void RunSimulation(Action work)
        {
            if (threadMode == SimulationThreadMode.Inline) { work(); return; }
            JoinWindow();
            if (simulationThread == null) simulationThread = new SimulationThread();
            simulationThread.Run(work);
        }

        // ---- Window mode: the hours run while the main thread renders ----

        private static TimeManager windowOwner;   // the time manager the player loop steps call
        private Action runWindowTicks;
        private bool windowDue;                   // this frame's Update found the clock running
        private volatile bool windowClosing;      // the main thread is at the join: finish this hour, start no other
        private float windowDelta;                // the real time the hours out were started with
        private long windowStarted;               // Stopwatch timestamp of their start

        /// <summary>Free mode: this frame has input that game code will act on (a click, a key, a drag), so it must
        /// have the game state: the frame waits for the hour. The GAME sets it; asked after input is read.</summary>
        public static Func<bool> SyncWanted;

        /// <summary>Free mode: how long hours run back to back before the simulation stops for a frame to read
        /// the game state, in real seconds. 0: after every hour. Larger: fewer stops (more game hours a second
        /// when the hours cost more than the frames allow), and the state drawn is that much older.</summary>
        public float FreeSyncSeconds { get; set; } = 0.02f;

        private bool Threaded => threadMode == SimulationThreadMode.Window || threadMode == SimulationThreadMode.Free;

        private struct SimulationSync { }
        private struct SimulationJoin { }
        private struct SimulationBegin { }

        /// <summary>Two steps in Unity's player loop: the join first thing in a frame (before input, scripts and
        /// UI), the start when scripts and UI are done and only rendering and presenting are left.</summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void InstallWindowSteps()
        {
            windowOwner = null;
            var loop = PlayerLoop.GetCurrentPlayerLoop();
            bool changed = false;
            for (int i = 0; i < loop.subSystemList.Length; i++)
            {
                var phase = loop.subSystemList[i];
                if (phase.subSystemList == null) continue;
                if (phase.type == typeof(UnityEngine.PlayerLoop.Initialization) && Array.FindIndex(phase.subSystemList, s => s.type == typeof(SimulationJoin)) < 0)
                {
                    phase.subSystemList = Inserted(phase.subSystemList, 0, typeof(SimulationJoin), () => { Diagnostics.PerfMeter.OnFrameStarted(); windowOwner?.FrameStart(); });
                    changed = true;
                }
                if (phase.type == typeof(PreUpdate) && Array.FindIndex(phase.subSystemList, s => s.type == typeof(SimulationSync)) < 0)
                {
                    // after EarlyUpdate has read the input, before anything acts on it
                    phase.subSystemList = Inserted(phase.subSystemList, 0, typeof(SimulationSync), () => windowOwner?.SyncForInput());
                    changed = true;
                }
                if (phase.type == typeof(PostLateUpdate) && Array.FindIndex(phase.subSystemList, s => s.type == typeof(SimulationBegin)) < 0)
                {
                    int render = Array.FindIndex(phase.subSystemList, s => s.type == typeof(PostLateUpdate.FinishFrameRendering));
                    if (render < 0) render = phase.subSystemList.Length;
                    phase.subSystemList = Inserted(phase.subSystemList, render, typeof(SimulationBegin), () => windowOwner?.BeginWindow());
                    changed = true;
                }
                loop.subSystemList[i] = phase;
            }
            if (changed) PlayerLoop.SetPlayerLoop(loop);
        }

        private static PlayerLoopSystem[] Inserted(PlayerLoopSystem[] list, int at, Type type, PlayerLoopSystem.UpdateFunction step)
        {
            var grown = new PlayerLoopSystem[list.Length + 1];
            Array.Copy(list, 0, grown, 0, at);
            grown[at] = new PlayerLoopSystem { type = type, updateDelegate = step };
            Array.Copy(list, at, grown, at + 1, list.Length - at);
            return grown;
        }

        /// <summary>Scripts and UI are done for this frame: the hours start.</summary>
        private void BeginWindow()
        {
            if (!Threaded || !windowDue) return;
            windowDue = false;
            if (simulationThread == null) simulationThread = new SimulationThread();
            if (simulationThread.IsBusy) return;
            windowClosing = false;
            windowDelta = pendingDelta;
            pendingDelta = 0f;
            windowStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            if (runWindowTicks == null) runWindowTicks = () => ProcessTimeTicks(windowDelta, true);
            simulationThread.Begin(runWindowTicks);
        }

        /// <summary>First step of a frame. Window mode joins. Free mode joins only hours that are done; hours
        /// still running go on, asked to stop at the next hour once they have run FreeSyncSeconds.</summary>
        private void FrameStart()
        {
            if (simulationThread == null || !simulationThread.IsBusy) return;
            if (threadMode == SimulationThreadMode.Free && !simulationThread.IsDone)
            {
                double ran = (System.Diagnostics.Stopwatch.GetTimestamp() - windowStarted) / (double)System.Diagnostics.Stopwatch.Frequency;
                if (ran >= FreeSyncSeconds) windowClosing = true;
                return;
            }
            JoinWindow();
        }

        /// <summary>Free mode, after the frame's input is read: input the game acts on needs the game state.</summary>
        private void SyncForInput()
        {
            if (threadMode != SimulationThreadMode.Free || simulationThread == null || !simulationThread.IsBusy) return;
            if (SyncWanted != null && SyncWanted()) JoinWindow();
        }

        /// <summary>No hours are out, or those out are done and wait to be joined: a frame starting now has the state.</summary>
        public bool HoursAreDone => simulationThread == null || simulationThread.IsDone;

        /// <summary>Wait for hours that are out, so the caller may read game state and submit commands for the
        /// rest of this frame (the debug bridge, a save). Does nothing when none are.</summary>
        public void JoinNow() => JoinWindow();

        /// <summary>A new frame: the simulation finishes the hour it is in and the main thread has the game state
        /// again, with the hand-offs of those hours run. Does nothing when no hours are out.</summary>
        private void JoinWindow()
        {
            if (simulationThread == null || !simulationThread.IsBusy) return;
            windowClosing = true;
            try { simulationThread.Join(); }
            catch (Exception e) { Debug.LogException(e); }
            provinceSystem?.SwapBuffers();
        }

        void OnDestroy()
        {
            JoinWindow();
            if (windowOwner == this) windowOwner = null;
            simulationThread?.Dispose();
            simulationThread = null;
        }

        // Current game time (deterministic)
        private int hour = 0;
        private int day = 1;
        private int month = 1;
        private int year = 1444;

        // Speed control (deterministic fixed-point)
        private int gameSpeed = 0; // Actual multiplier (0=paused, 1=1x, 2=2x, etc.)
        private FixedPoint64 accumulator = FixedPoint64.Zero;
        private FixedPoint64 hoursPerSecond = FixedPoint64.FromInt(24);

        /// <summary>Game hours that pass per real second at speed 1 (default 24 = a day per second). Games tune the pace here.</summary>
        public float BaseHoursPerSecond => hoursPerSecond.ToFloat();

        /// <summary>Sets <see cref="BaseHoursPerSecond"/>.</summary>
        public void SetBaseHoursPerSecond(float hours) => hoursPerSecond = FixedPoint64.FromFloat(Mathf.Max(0.1f, hours));

        // Tick counter for command synchronization (CRITICAL for multiplayer)
        private ulong currentTick = 0;

        // State
        private bool isPaused = false;
        private bool isInitialized = false;

        // Event bus reference
        private EventBus eventBus;

        // ProvinceSystem reference for buffer swapping (zero-blocking UI pattern)
        private ProvinceSystem provinceSystem;

        // Update delegates (layered update frequencies)
        public event Action<int> OnHourlyTick;
        public event Action<int> OnDailyTick;
        public event Action<int> OnWeeklyTick;
        public event Action<int> OnMonthlyTick;
        public event Action<int> OnYearlyTick;
        public event Action<int> OnSpeedChanged;
        public event Action<bool> OnPauseStateChanged;

        /// <summary>
        /// Engine state that steps with game time (unit movement), called at the end of every hour, after that
        /// hour's OnHourlyTick and, when the hour ends a day, the day's (and week's, month's) ticks. Synchronous, so
        /// it runs once per hour in order however many hours a frame advances; the queued tick events are only
        /// delivered once per frame and must not drive simulation state. The argument is the tick.
        /// </summary>
        public event Action<ulong> AfterHour;

        // Properties
        public int CurrentYear => year;
        public int CurrentMonth => month;
        public int CurrentDay => day;
        public int CurrentHour => hour;
        public ulong CurrentTick => currentTick;
        public int GameSpeed => gameSpeed;
        public bool IsPaused => isPaused;
        public bool IsInitialized => isInitialized;

        /// <summary>
        /// Active calendar for date formatting and validation.
        /// Default is StandardCalendar (real Earth calendar, 365 days).
        /// GAME layer can provide custom calendars via Initialize().
        /// </summary>
        public ICalendar Calendar => calendar;

        /// <summary>
        /// Initialize the time manager with event bus and optional calendar.
        /// </summary>
        /// <param name="eventBus">Event bus for time events</param>
        /// <param name="provinceSystem">Optional province system for buffer swapping</param>
        /// <param name="customCalendar">Optional custom calendar (default: StandardCalendar)</param>
        public void Initialize(EventBus eventBus, ProvinceSystem provinceSystem = null, ICalendar customCalendar = null)
        {
            this.eventBus = eventBus;
            this.provinceSystem = provinceSystem;
            windowOwner = this;
#if UNITY_EDITOR
            SimulationThread.MenuTarget = this;
#endif

            // Set up calendar (default to StandardCalendar if not provided)
            calendar = customCalendar ?? new StandardCalendar();

            // Set start date (validated against calendar): the fields on this component; a game's
            // GameSettings start date replaces it (ApplyStartDate, here or from EngineInitializer)
            var startDate = calendar.ClampToValidDate(startYear, startMonth, startDay, 0);
            year = startDate.Year;
            month = startDate.Month;
            day = startDate.Day;
            hour = startDate.Hour;

            gameSpeed = initialSpeed;
            accumulator = FixedPoint64.Zero;
            currentTick = 0;
            isPaused = (gameSpeed == 0);

            isInitialized = true;
            ApplyStartDate(GameSettings.Instance); // when the settings are registered already

            ArchonLogger.Log($"TimeManager initialized - Starting date: {GetCurrentGameTime()}, Speed: {gameSpeed}", "core_time");

            if (autoStart && !isPaused)
            {
                StartTime();
            }
        }

        readonly System.Collections.Generic.List<Func<bool>> holds = new System.Collections.Generic.List<Func<bool>>();

        /// <summary>Holds the clock while the predicate returns true, whatever the pause state and speed: no hour
        /// passes. For set-up spread over frames that writes start state (content loading): without a hold, time
        /// started early (a key, a tool) would apply that state on a later day, and a save made before it would lack
        /// it. The pause state is left as it is, so the clock simply runs once every hold has let go.</summary>
        public void AddHold(Func<bool> holding)
        {
            if (holding != null) holds.Add(holding);
        }

        public void RemoveHold(Func<bool> holding) => holds.Remove(holding);

        /// <summary>Some hold keeps the clock still (AddHold).</summary>
        public bool IsHeld
        {
            get
            {
                for (int i = 0; i < holds.Count; i++) if (holds[i]()) return true;
                return false;
            }
        }

        void Update()
        {
            if (!isInitialized) return;
            if (threadMode == SimulationThreadMode.Window) JoinWindow(); // the frame's first step has done it; here for a mode switched mid-frame
            if (Threaded && simulationThread != null && simulationThread.IsBusy)
            {
                // Free mode, hours still out: this frame's time goes to the next hours
                if (!isPaused) pendingDelta += Time.deltaTime;
                return;
            }
            if (isPaused || IsHeld) { pendingDelta = 0f; return; }
            if (Threaded)
            {
                pendingDelta += Time.deltaTime; // read here: Unity's Time is the main thread's
                windowDue = true;               // the hours start when this frame's scripts and UI are done (BeginWindow)
                return;                         // buffers are swapped at the join
            }
            pendingDelta = Time.deltaTime;
            if (runPendingTicks == null) runPendingTicks = () => ProcessTimeTicks(pendingDelta, false);
            RunSimulation(runPendingTicks);

            // Swap double-buffers after all simulation updates complete
            // This ensures UI reads from completed tick (zero-blocking pattern)
            provinceSystem?.SwapBuffers();
        }

        /// <summary>
        /// Process time progression using deterministic fixed-point math
        /// Inline: capped to MAX_TICKS_PER_FRAME to prevent a death spiral at high speeds. A window: until it closes.
        /// </summary>
        private void ProcessTimeTicks(float realDeltaTime, bool window)
        {
            // Convert real-time to game time (deterministic)
            FixedPoint64 speedMultiplier = GetSpeedMultiplier();
            FixedPoint64 gameTimeDelta = FixedPoint64.FromFloat(realDeltaTime) * speedMultiplier * hoursPerSecond;

            accumulator += gameTimeDelta;

            // Process full hours. Inline (on the main thread) at most MAX_TICKS_PER_FRAME a frame, so a slow hour can't
            // spiral; a window (Window/Free modes) runs what is due until the main thread closes it, so the clock follows
            // the cost of an hour, not the frame rate. Leftover accumulator carries to the next frame.
            int ticksProcessed = 0, cap = window ? int.MaxValue : MAX_TICKS_PER_FRAME;
            while (accumulator >= FixedPoint64.One && ticksProcessed < cap)
            {
                accumulator -= FixedPoint64.One;
                AdvanceHour();
                ticksProcessed++;
                if (window && windowClosing) break; // the next frame has begun: the hours left wait for the next window
            }

            // A window that could not run the hours due keeps one frame's worth at most: the clock slows instead of
            // owing hours it would run in a burst later
            if (window)
            {
                var most = FixedPoint64.FromInt(MAX_TICKS_PER_FRAME);
                if (accumulator > most) accumulator = most;
            }
        }

        /// <summary>
        /// Get deterministic speed multiplier (exact fractions)
        /// </summary>
        private FixedPoint64 GetSpeedMultiplier()
        {
            if (gameSpeed <= 0)
                return FixedPoint64.Zero;

            return FixedPoint64.FromInt(gameSpeed);
        }

        /// <summary>
        /// Advance game time by one hour
        /// </summary>
        private void AdvanceHour()
        {
            long measured = Diagnostics.PerfMeter.HourStarted();
            hour++;
            currentTick++;

            // Emit hourly event
            hourlyChain.Invoke(OnHourlyTick, hour);
            eventBus?.Emit(new HourlyTickEvent { GameTime = GetCurrentGameTime(), Tick = currentTick });

            if (hour >= calendar.HoursPerDay)
            {
                hour = 0;
                AdvanceDay();
            }

            AfterHour?.Invoke(currentTick);
            Diagnostics.PerfMeter.HourEnded(measured);
        }

        // Each tick's handlers, timed one by one while PerfMeter is on
        private readonly Diagnostics.PerfChain hourlyChain = new Diagnostics.PerfChain("hourly");
        private readonly Diagnostics.PerfChain dailyChain = new Diagnostics.PerfChain("daily");
        private readonly Diagnostics.PerfChain weeklyChain = new Diagnostics.PerfChain("weekly");
        private readonly Diagnostics.PerfChain monthlyChain = new Diagnostics.PerfChain("monthly");
        private readonly Diagnostics.PerfChain yearlyChain = new Diagnostics.PerfChain("yearly");

        /// <summary>
        /// Advance game time by one day
        /// </summary>
        private void AdvanceDay()
        {
            day++;

            // Emit daily event
            dailyChain.Invoke(OnDailyTick, day);
            eventBus?.Emit(new DailyTickEvent { GameTime = GetCurrentGameTime(), Tick = currentTick });

            // Weekly event (every 7 days)
            if (day % 7 == 0)
            {
                weeklyChain.Invoke(OnWeeklyTick, day / 7);
                eventBus?.Emit(new WeeklyTickEvent { GameTime = GetCurrentGameTime(), Tick = currentTick });
            }

            // Check if we need to advance to next month (uses calendar for variable month lengths)
            if (day > calendar.GetDaysInMonth(month))
            {
                day = 1;
                AdvanceMonth();
            }
        }

        /// <summary>
        /// Advance game time by one month
        /// </summary>
        private void AdvanceMonth()
        {
            month++;

            // Roll the year over first, so the monthly tick never sees a month past the year's last
            bool newYear = month > calendar.MonthsPerYear;
            if (newYear)
            {
                month = 1;
                year++;
            }

            // Emit monthly event
            monthlyChain.Invoke(OnMonthlyTick, month);
            eventBus?.Emit(new MonthlyTickEvent { GameTime = GetCurrentGameTime(), Tick = currentTick });

            // Emit yearly event (after the month, as before)
            if (newYear)
            {
                yearlyChain.Invoke(OnYearlyTick, year);
                eventBus?.Emit(new YearlyTickEvent { GameTime = GetCurrentGameTime(), Tick = currentTick });
            }
        }

        /// <summary>
        /// Start time progression
        /// </summary>
        public void StartTime()
        {
            if (isPaused)
            {
                isPaused = false;
                OnPauseStateChanged?.Invoke(false);
                eventBus?.Emit(new TimeStateChangedEvent { IsPaused = false, GameSpeed = gameSpeed });
                ArchonLogger.Log("Time progression started", "core_time");
            }
        }

        /// <summary>
        /// Pause time progression
        /// </summary>
        public void PauseTime()
        {
            if (!isPaused)
            {
                isPaused = true;
                OnPauseStateChanged?.Invoke(true);
                eventBus?.Emit(new TimeStateChangedEvent { IsPaused = true, GameSpeed = gameSpeed });
                ArchonLogger.Log("Time progression paused", "core_time");
            }
        }

        /// <summary>
        /// Toggle pause state
        /// </summary>
        public void TogglePause()
        {
            if (isPaused)
                StartTime();
            else
                PauseTime();
        }

        /// <summary>
        /// Set game speed (0=paused, 1+=speed multiplier)
        /// </summary>
        public void SetSpeed(int multiplier)
        {
            if (multiplier < 0)
            {
                ArchonLogger.LogWarning($"Invalid speed: {multiplier} (must be >= 0)", "core_time");
                return;
            }

            int oldSpeed = gameSpeed;
            gameSpeed = multiplier;

            // CRITICAL: Reset accumulator when speed decreases to prevent "momentum"
            // Without this, switching from 100x to 1x would continue at high speed
            // until the old accumulator drains
            if (multiplier < oldSpeed)
            {
                // Clamp accumulator to at most 1 tick worth to ensure immediate response
                if (accumulator > FixedPoint64.One)
                {
                    accumulator = FixedPoint64.FromFloat(0.5f); // Keep partial progress
                }
            }

            // Speed 0 means paused
            if (multiplier == 0)
            {
                PauseTime();
            }
            else if (oldSpeed == 0)
            {
                StartTime();
            }

            OnSpeedChanged?.Invoke(gameSpeed);
            eventBus?.Emit(new TimeStateChangedEvent { IsPaused = isPaused, GameSpeed = gameSpeed });

            ArchonLogger.Log($"Game speed changed to {gameSpeed}x", "core_time");
        }

        /// <summary>
        /// Start the clock at the scenario start date of these settings (00:00), so the clock and the
        /// province history filter agree. No-op when the settings have no start date (HasStartDate off), or
        /// once time has run (a loaded save keeps its own date).
        /// </summary>
        public void ApplyStartDate(GameSettings settings)
        {
            if (settings == null || !settings.HasStartDate || calendar == null || currentTick != 0) return;
            SetGameTime(settings.StartYear, settings.StartMonth, settings.StartDay, 0);
        }

        /// <summary>
        /// Set specific game date (for loading saves, scenarios)
        /// </summary>
        public void SetGameTime(int newYear, int newMonth, int newDay, int newHour = 0)
        {
            // Use calendar to validate and clamp the date
            var validDate = calendar.ClampToValidDate(newYear, newMonth, newDay, newHour);
            year = validDate.Year;
            month = validDate.Month;
            day = validDate.Day;
            hour = validDate.Hour;

            accumulator = FixedPoint64.Zero;

            eventBus?.Emit(new TimeChangedEvent { GameTime = GetCurrentGameTime() });
            ArchonLogger.Log($"Game time set to: {GetCurrentGameTime()}", "core_time");
        }

        /// <summary>
        /// Set specific tick (for multiplayer synchronization)
        /// </summary>
        public void SetCurrentTick(ulong newTick)
        {
            currentTick = newTick;
        }

        /// <summary>
        /// Synchronize to specific tick (for multiplayer)
        /// Advances time until we reach the target tick
        /// </summary>
        public void SynchronizeToTick(ulong targetTick)
        {
            if (targetTick < currentTick)
            {
                ArchonLogger.LogWarning($"Cannot synchronize backwards: current={currentTick}, target={targetTick}", "core_time");
                return;
            }

            RunSimulation(() =>
            {
                while (currentTick < targetTick)
                {
                    AdvanceHour();
                }
            });

            ArchonLogger.Log($"Synchronized to tick {currentTick}", "core_time");
        }

        /// <summary>
        /// Get current game time as struct
        /// </summary>
        public GameTime GetCurrentGameTime()
        {
            SimulationThread.CheckRead();
            return new GameTime
            {
                Year = year,
                Month = month,
                Day = day,
                Hour = hour
            };
        }

        /// <summary>
        /// Get formatted date string using active calendar.
        /// Example: "11 November 1444 AD"
        /// </summary>
        public string GetFormattedDate()
        {
            return calendar.FormatDate(GetCurrentGameTime());
        }

        /// <summary>
        /// Get compact formatted date string using active calendar.
        /// Example: "11 Nov 1444"
        /// </summary>
        public string GetFormattedDateCompact()
        {
            return calendar.FormatDateCompact(GetCurrentGameTime());
        }

        /// <summary>
        /// Get the name of the current month from the calendar.
        /// </summary>
        public string GetCurrentMonthName()
        {
            return calendar.GetMonthName(month);
        }

        /// <summary>
        /// Calculate total hours between start date and current game time.
        /// Uses proper month lengths via GameTime.ToTotalHours().
        /// </summary>
        public long CalculateTotalTicks(int fromYear, int fromMonth, int fromDay)
        {
            var fromTime = GameTime.Create(fromYear, fromMonth, fromDay, 0);
            var currentTime = GetCurrentGameTime();
            return currentTime.ToTotalHours() - fromTime.ToTotalHours();
        }

        // ====================================================================
        // SAVE/LOAD SUPPORT
        // ====================================================================

        /// <summary>
        /// Get current accumulator value for save/load
        /// </summary>
        public FixedPoint64 GetAccumulator()
        {
            return accumulator;
        }

        /// <summary>
        /// Load complete TimeManager state from save file
        /// Restores all internal state without triggering events
        /// </summary>
        public void LoadState(ulong tick, int newYear, int newMonth, int newDay, int newHour, int speedLevel, bool paused, FixedPoint64 newAccumulator)
        {
            currentTick = tick;
            year = newYear;
            month = newMonth;
            day = newDay;
            hour = newHour;
            gameSpeed = speedLevel;
            isPaused = paused;
            accumulator = newAccumulator;

            ArchonLogger.Log($"TimeManager state loaded: {GetCurrentGameTime()}, Tick: {currentTick}, Speed: {gameSpeed}, Paused: {isPaused}", "core_time");
        }

        // Old OnGUI debug UI removed - replaced by Game.DebugTools.TimeDebugPanel (UI Toolkit)
        // See: Assets/Game/Debug/TimeDebugPanel.cs
    }

    /// <summary>
    /// Represents a point in game time (deterministic calendar).
    /// Supports real Earth calendar (365 days, variable month lengths).
    /// All operations are deterministic for multiplayer compatibility.
    /// </summary>
    [System.Serializable]
    public struct GameTime : System.IComparable<GameTime>, System.IEquatable<GameTime>
    {
        public int Year;
        public int Month;  // 1-12
        public int Day;    // 1-31 (depends on month)
        public int Hour;   // 0-23

        // === Factory Methods ===

        /// <summary>
        /// Create a GameTime with specified components.
        /// </summary>
        public static GameTime Create(int year, int month, int day, int hour = 0)
        {
            return new GameTime { Year = year, Month = month, Day = day, Hour = hour };
        }

        /// <summary>
        /// Create GameTime from total hours since year 0.
        /// Inverse of ToTotalHours().
        /// </summary>
        public static GameTime FromTotalHours(long totalHours)
        {
            int hoursPerDay = CalendarConstants.HOURS_PER_DAY;
            int hoursPerYear = CalendarConstants.HOURS_PER_YEAR;

            // Handle negative years
            int year = (int)(totalHours / hoursPerYear);
            long remainingHours = totalHours % hoursPerYear;

            if (remainingHours < 0)
            {
                year--;
                remainingHours += hoursPerYear;
            }

            // Convert remaining hours to day of year
            int dayOfYear = (int)(remainingHours / hoursPerDay);
            int hour = (int)(remainingHours % hoursPerDay);

            // Convert day of year to month and day
            int month = 1;
            int day = dayOfYear + 1; // Days are 1-indexed

            for (int m = 1; m <= 12; m++)
            {
                int daysInMonth = CalendarConstants.DAYS_IN_MONTH[m];
                if (day <= daysInMonth)
                {
                    month = m;
                    break;
                }
                day -= daysInMonth;
            }

            return new GameTime { Year = year, Month = month, Day = day, Hour = hour };
        }

        // === Conversion ===

        /// <summary>
        /// Convert to total hours since year 0.
        /// Uses real month lengths (365-day year).
        /// </summary>
        public long ToTotalHours()
        {
            int hoursPerDay = CalendarConstants.HOURS_PER_DAY;
            int hoursPerYear = CalendarConstants.HOURS_PER_YEAR;

            long totalHours = (long)Year * hoursPerYear;

            // Add hours for complete months
            if (Month >= 1 && Month <= 12)
            {
                totalHours += CalendarConstants.DAYS_BEFORE_MONTH[Month] * hoursPerDay;
            }

            // Add hours for days (days are 1-indexed)
            totalHours += (Day - 1) * hoursPerDay;

            // Add hours
            totalHours += Hour;

            return totalHours;
        }

        // === Comparison Operators ===

        public static bool operator ==(GameTime a, GameTime b)
        {
            return a.Year == b.Year && a.Month == b.Month && a.Day == b.Day && a.Hour == b.Hour;
        }

        public static bool operator !=(GameTime a, GameTime b)
        {
            return !(a == b);
        }

        public static bool operator <(GameTime a, GameTime b)
        {
            return a.CompareTo(b) < 0;
        }

        public static bool operator >(GameTime a, GameTime b)
        {
            return a.CompareTo(b) > 0;
        }

        public static bool operator <=(GameTime a, GameTime b)
        {
            return a.CompareTo(b) <= 0;
        }

        public static bool operator >=(GameTime a, GameTime b)
        {
            return a.CompareTo(b) >= 0;
        }

        public int CompareTo(GameTime other)
        {
            // Compare year first (most significant)
            if (Year != other.Year) return Year.CompareTo(other.Year);
            if (Month != other.Month) return Month.CompareTo(other.Month);
            if (Day != other.Day) return Day.CompareTo(other.Day);
            return Hour.CompareTo(other.Hour);
        }

        // === Arithmetic Operations ===

        /// <summary>
        /// Add hours (negative to subtract). Returns normalized GameTime.
        /// </summary>
        public GameTime AddHours(int hours)
        {
            return FromTotalHours(ToTotalHours() + hours);
        }

        /// <summary>
        /// Add days (negative to subtract). Returns normalized GameTime.
        /// </summary>
        public GameTime AddDays(int days)
        {
            return FromTotalHours(ToTotalHours() + days * CalendarConstants.HOURS_PER_DAY);
        }

        /// <summary>
        /// Add months (negative to subtract). Day is clamped if necessary.
        /// </summary>
        public GameTime AddMonths(int months)
        {
            int newMonth = Month + months;
            int newYear = Year;

            // Handle month overflow/underflow
            while (newMonth > 12)
            {
                newMonth -= 12;
                newYear++;
            }
            while (newMonth < 1)
            {
                newMonth += 12;
                newYear--;
            }

            // Clamp day to valid range for new month
            int maxDay = CalendarConstants.DAYS_IN_MONTH[newMonth];
            int newDay = Day > maxDay ? maxDay : Day;

            return new GameTime { Year = newYear, Month = newMonth, Day = newDay, Hour = Hour };
        }

        /// <summary>
        /// Add years (negative to subtract).
        /// </summary>
        public GameTime AddYears(int years)
        {
            return new GameTime { Year = Year + years, Month = Month, Day = Day, Hour = Hour };
        }

        // === Duration Calculations ===

        /// <summary>
        /// Calculate hours between this and another GameTime (signed).
        /// Positive if other is later, negative if other is earlier.
        /// </summary>
        public long HoursBetween(GameTime other)
        {
            return other.ToTotalHours() - ToTotalHours();
        }

        /// <summary>
        /// Calculate days between this and another GameTime (signed, rounded down).
        /// </summary>
        public int DaysBetween(GameTime other)
        {
            return (int)(HoursBetween(other) / CalendarConstants.HOURS_PER_DAY);
        }

        // === Equality ===

        public override bool Equals(object obj)
        {
            return obj is GameTime time && this == time;
        }

        public bool Equals(GameTime other)
        {
            return this == other;
        }

        public override int GetHashCode()
        {
            return Year * 1000000 + Month * 10000 + Day * 100 + Hour;
        }

        // === Formatting ===

        public override string ToString()
        {
            return $"{Year}.{Month:D2}.{Day:D2} {Hour:D2}:00";
        }

        /// <summary>
        /// Format using specified calendar.
        /// </summary>
        public string ToString(ICalendar calendar)
        {
            return calendar.FormatDate(this);
        }

        /// <summary>
        /// Format compact using specified calendar.
        /// </summary>
        public string ToCompactString(ICalendar calendar)
        {
            return calendar.FormatDateCompact(this);
        }
    }
}
