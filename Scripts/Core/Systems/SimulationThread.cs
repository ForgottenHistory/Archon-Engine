using System;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Threading;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Profiling;

namespace Core.Systems
{
    /// <summary>Where the time manager runs the game hours.</summary>
    public enum SimulationThreadMode
    {
        /// <summary>On the main thread, inside the frame.</summary>
        Inline = 0,

        /// <summary>On the simulation thread, while the main thread waits for it. Costs the same as Inline and
        /// nothing runs at the same time, so the only thing that can differ is a simulation call into an API that
        /// only works on the main thread: it throws, with the call's stack. The mode that finds those calls.</summary>
        Blocking = 1,

        /// <summary>On the simulation thread, while the main thread renders: the hours start when the frame's
        /// scripts and UI are done and are joined at the start of the next frame, before any game code runs. So
        /// presentation code still only ever runs while the simulation is idle. At the join the simulation
        /// finishes the hour it is in and leaves the rest for the next window: a frame waits for one hour at
        /// most, and when the hours cost more than the frames allow, the game clock slows, not the frames.</summary>
        Window = 2,

        /// <summary>On the simulation thread, and frames do not wait for it. A frame that finds the hours still
        /// running draws what it has and reads no game state (<see cref="SimulationThread.IsStateAvailable"/> is
        /// false: per-frame readers skip their reads); a frame that finds them done reads as always and starts
        /// the next hours. A frame with input the game acts on waits for the hour, so what the player does
        /// still shows at once. The frame rate no longer follows the cost of an hour.</summary>
        Free = 3,
    }

    /// <summary>
    /// The thread the simulation's hours run on (Docs/Planning/simulation-thread.md). One thread, fed one piece of
    /// work at a time, so the order of everything in an hour is the order it has on the main thread.
    /// </summary>
    public sealed class SimulationThread : IDisposable
    {
        [ThreadStatic] private static bool onSimulationThread;
        [ThreadStatic] private static SimulationThread current;
        private static int mainThreadId;

        /// <summary>The simulation thread's scratch memory, as TempMemory hands it out (only on that thread).</summary>
        internal static Allocator ScratchAllocator => current.scratch.Allocator.ToAllocator;

        /// <summary>
        /// Hand-off: presentation work the simulation triggers (redraw the counters, refresh a map mode). On the
        /// simulation thread it is kept and run on the main thread, in order, once the work that posted it is
        /// done, so it sees whole hours. Anywhere else it runs at once (the simulation is inside the frame).
        /// Simulation code never calls presentation directly: Unity's objects and Time belong to the main thread.
        /// </summary>
        public static void PostToMain(Action presentation)
        {
            if (presentation == null) return;
            if (onSimulationThread) current.handOffs.Add(presentation);
            else presentation();
        }

        // Written by the simulation thread during its work, read by the main thread after it: never both at once
        private readonly System.Collections.Generic.List<Action> handOffs = new System.Collections.Generic.List<Action>();

        private void RunHandOffs()
        {
            for (int i = 0; i < handOffs.Count; i++) // by index: a hand-off runs on the main thread and adds none
            {
                long since = Diagnostics.PerfMeter.Enabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                try { handOffs[i](); }
                catch (Exception e) { Debug.LogException(e); }
                if (since != 0) HandOffSlot(handOffs[i]).Add(System.Diagnostics.Stopwatch.GetTimestamp() - since);
            }
            handOffs.Clear();
        }

        // Hand-offs are measured by class (PerfMeter); a closure is a new delegate each time but its method is the same
        private readonly System.Collections.Generic.Dictionary<System.Reflection.MethodInfo, Diagnostics.PerfMeter.Slot> handOffSlots =
            new System.Collections.Generic.Dictionary<System.Reflection.MethodInfo, Diagnostics.PerfMeter.Slot>();

        private Diagnostics.PerfMeter.Slot HandOffSlot(Action handOff)
        {
            if (!handOffSlots.TryGetValue(handOff.Method, out var slot))
                handOffSlots[handOff.Method] = slot = Diagnostics.PerfMeter.Get("hand-off " + Diagnostics.PerfMeter.Owner(handOff), false);
            return slot;
        }

        // Scratch memory of this thread (TempMemory): taken back after each piece of work
        private const int ScratchBlockBytes = 1024 * 1024;
        private AllocatorHelper<RewindableAllocator> scratch;

        /// <summary>The calling code runs on a simulation thread.</summary>
        public static bool IsSimulationThread => onSimulationThread;

        /// <summary>The calling code runs on Unity's main thread.</summary>
        public static bool IsMainThread => Thread.CurrentThread.ManagedThreadId == mainThreadId;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void CaptureMainThread() => mainThreadId = Thread.CurrentThread.ManagedThreadId;

        // Lua recursion and deep trigger trees run here: as much stack as a main thread has at least
        private const int StackBytes = 16 * 1024 * 1024;

        private readonly Thread thread;
        private readonly ManualResetEventSlim workReady = new ManualResetEventSlim(false);
        private readonly ManualResetEventSlim workDone = new ManualResetEventSlim(false);
        private readonly CultureInfo culture;
        private readonly CultureInfo uiCulture;
        private Action work;
        private ExceptionDispatchInfo failure;
        private volatile bool stopping;

        /// <summary>Create it on the main thread: the simulation thread takes that thread's culture, so text and
        /// number formatting are the same on both.</summary>
        public SimulationThread()
        {
            if (mainThreadId == 0) mainThreadId = Thread.CurrentThread.ManagedThreadId; // edit mode tests
            culture = Thread.CurrentThread.CurrentCulture;
            uiCulture = Thread.CurrentThread.CurrentUICulture;
            thread = new Thread(Loop, StackBytes) { Name = "Simulation", IsBackground = true };
            thread.Start();
        }

        private static volatile bool anyBusy;
        private volatile bool busy;

        /// <summary>Work handed over with Begin has not been joined yet.</summary>
        public bool IsBusy => busy;

        /// <summary>A simulation thread is working and the main thread has not joined it: game state is changing
        /// and must not be read or written from the main thread.</summary>
        public static bool IsSimulationRunning => anyBusy;

        /// <summary>Game state may be read and commands submitted here and now: always on the simulation thread,
        /// on the main thread whenever no hours are out. False only in frames of Free mode that did not wait for
        /// the simulation: presentation then keeps drawing what it read last.</summary>
        public static bool IsStateAvailable => !anyBusy || onSimulationThread;

        /// <summary>The work handed over has finished (Join returns at once).</summary>
        public bool IsDone => !busy || workDone.IsSet;

        /// <summary>Debug check inside accessors of game state: logs an error, once per calling place, when the
        /// main thread reads while the simulation runs. The caller's chain is in the message. Costs a field read
        /// when the simulation is idle.</summary>
        public static void CheckRead()
        {
            if (!anyBusy || onSimulationThread || !IsMainThread) return;
            var trace = new System.Diagnostics.StackTrace(1, false);
            var chain = new System.Text.StringBuilder();
            for (int i = 0; i < trace.FrameCount && i < 6; i++)
            {
                var method = trace.GetFrame(i).GetMethod();
                if (method == null) continue;
                if (chain.Length > 0) chain.Append(" < ");
                chain.Append(method.DeclaringType != null ? method.DeclaringType.Name : "?").Append('.').Append(method.Name);
            }
            string key = chain.ToString();
            lock (reportedOverlaps) { if (!reportedOverlaps.Add(key)) return; }
            Debug.LogError("SimulationThread: game state read on the main thread while the simulation runs: " + key);
        }

        private static readonly System.Collections.Generic.HashSet<string> reportedOverlaps = new System.Collections.Generic.HashSet<string>();

        /// <summary>Debug check for main-thread code that touches game state: logs an error (once per place) when
        /// the simulation is running at that moment. Costs a field read when it is not.</summary>
        public static void AssertIdle(string what)
        {
            if (!anyBusy || onSimulationThread) return;
            lock (reportedOverlaps) { if (!reportedOverlaps.Add(what)) return; }
            Debug.LogError($"SimulationThread: {what} on the main thread while the simulation runs. Game state is only the main thread's between Join and Begin.");
        }

        // ---- The editor's override: menu Archon > Simulation Thread, remembered per machine ----

        /// <summary>The mode a game should start in: its own choice, unless the editor's menu Archon > Simulation
        /// Thread names one (a comparison when something looks like a threading fault). A game passes its choice
        /// through this where it sets <see cref="TimeManager.ThreadMode"/>. Outside the editor: the game's choice.</summary>
        public static SimulationThreadMode EditorChoice(SimulationThreadMode gameChoice)
        {
#if UNITY_EDITOR
            int chosen = UnityEditor.EditorPrefs.GetInt(MenuPref, -1);
            if (chosen >= 0) return (SimulationThreadMode)chosen;
#endif
            return gameChoice;
        }

#if UNITY_EDITOR
        private const string MenuPref = "Archon.SimulationThread.Mode";
        private const string MenuRoot = "Archon/Simulation Thread/";

        /// <summary>The time manager a menu choice applies to at once in Play (set by the time manager).</summary>
        internal static TimeManager MenuTarget;

        private static void Choose(int mode)
        {
            UnityEditor.EditorPrefs.SetInt(MenuPref, mode);
            if (mode >= 0 && Application.isPlaying && MenuTarget != null) MenuTarget.ThreadMode = (SimulationThreadMode)mode;
            Debug.Log(mode < 0 ? "Simulation thread: the game's own choice, from the next Play" : $"Simulation thread: {(SimulationThreadMode)mode}");
        }

        private static bool Checked(string item, int mode)
        {
            UnityEditor.Menu.SetChecked(MenuRoot + item, UnityEditor.EditorPrefs.GetInt(MenuPref, -1) == mode);
            return true;
        }

        [UnityEditor.MenuItem(MenuRoot + "Game's Choice", false, 0)] private static void ChooseGame() => Choose(-1);
        [UnityEditor.MenuItem(MenuRoot + "Game's Choice", true)] private static bool CheckGame() => Checked("Game's Choice", -1);
        [UnityEditor.MenuItem(MenuRoot + "Inline (hours inside the frame)", false, 20)] private static void ChooseInline() => Choose((int)SimulationThreadMode.Inline);
        [UnityEditor.MenuItem(MenuRoot + "Inline (hours inside the frame)", true)] private static bool CheckInline() => Checked("Inline (hours inside the frame)", (int)SimulationThreadMode.Inline);
        [UnityEditor.MenuItem(MenuRoot + "Window (frames wait for one hour)", false, 21)] private static void ChooseWindow() => Choose((int)SimulationThreadMode.Window);
        [UnityEditor.MenuItem(MenuRoot + "Window (frames wait for one hour)", true)] private static bool CheckWindow() => Checked("Window (frames wait for one hour)", (int)SimulationThreadMode.Window);
        [UnityEditor.MenuItem(MenuRoot + "Free (frames don't wait)", false, 22)] private static void ChooseFree() => Choose((int)SimulationThreadMode.Free);
        [UnityEditor.MenuItem(MenuRoot + "Free (frames don't wait)", true)] private static bool CheckFree() => Checked("Free (frames don't wait)", (int)SimulationThreadMode.Free);
#endif

        /// <summary>Run the work on the simulation thread and wait for it. An exception it throws is thrown here
        /// again, with its stack. Called on the simulation thread itself, the work runs at once.</summary>
        public void Run(Action action)
        {
            if (action == null) return;
            if (onSimulationThread || stopping) { action(); return; }
            Begin(action);
            Join();
        }

        /// <summary>Hand the work to the simulation thread and return at once. Nothing else can be handed over
        /// until Join; until then game state belongs to the simulation thread.</summary>
        public void Begin(Action action)
        {
            if (action == null) return;
            if (busy) throw new InvalidOperationException("SimulationThread.Begin: the last work has not been joined");
            if (stopping) { action(); return; }
            failure = null;
            work = action;
            workDone.Reset();
            busy = true;
            anyBusy = true;
            workReady.Set();
        }

        /// <summary>Wait for the work Begin handed over, then run the hand-offs it posted. An exception the work
        /// threw is thrown here again, with its stack. Does nothing when no work is out.</summary>
        public void Join()
        {
            if (!busy) return;
            if (!workDone.IsSet && Diagnostics.PerfMeter.Enabled && !onSimulationThread)
            {
                long since = System.Diagnostics.Stopwatch.GetTimestamp();
                workDone.Wait();
                Diagnostics.PerfMeter.Wait.Add(System.Diagnostics.Stopwatch.GetTimestamp() - since);
            }
            else workDone.Wait();
            work = null;
            busy = false;
            anyBusy = false;
            RunHandOffs();

            var thrown = failure;
            failure = null;
            thrown?.Throw();
        }

        private void Loop()
        {
            onSimulationThread = true;
            current = this;
            scratch = new AllocatorHelper<RewindableAllocator>(Allocator.Persistent);
            scratch.Allocator.Initialize(ScratchBlockBytes);
            Thread.CurrentThread.CurrentCulture = culture;
            Thread.CurrentThread.CurrentUICulture = uiCulture;
            Profiler.BeginThreadProfiling("Archon", "Simulation");
            try
            {
                while (true)
                {
                    workReady.Wait();
                    workReady.Reset();
                    if (stopping) break;
                    try { work?.Invoke(); }
                    catch (Exception e) { failure = ExceptionDispatchInfo.Capture(e); }
                    scratch.Allocator.Rewind();
                    workDone.Set();
                }
            }
            finally
            {
                scratch.Allocator.Dispose();
                scratch.Dispose();
                current = null;
                Profiler.EndThreadProfiling();
                workDone.Set(); // nobody is left waiting on a thread that ended
            }
        }

        /// <summary>Ends the thread (after the work it is running, if any).</summary>
        public void Dispose()
        {
            if (stopping) return;
            stopping = true;
            workReady.Set();
            if (!onSimulationThread) thread.Join(2000);
        }
    }
}
