using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Core.Diagnostics
{
    /// <summary>
    /// ENGINE: what each part of the game costs, cheap enough to stay on. The engine times its own seams, so every
    /// system is measured without a line of code in it:
    ///   simulation  each handler of the hourly, daily, weekly, monthly and yearly ticks (TimeManager), and the hour
    ///   main        each event bus handler (EventBus), each hand-off (SimulationThread.PostToMain), and how long a
    ///               frame waited for the simulation
    /// A system that wants its insides told apart wraps them: <code>using (PerfMeter.Sample("Strata.Form")) ...</code>
    /// Costs two clock reads a call while <see cref="Enabled"/>, one field read otherwise. Reads no game state and never
    /// changes any. PerformanceSource writes what it gathers to a session recording.
    /// </summary>
    public static class PerfMeter
    {
        /// <summary>One measured part. Written by the thread that runs it, read and cleared while that thread is idle.</summary>
        public sealed class Slot
        {
            public readonly string Name;
            /// <summary>Runs in the simulation's hours (else on the main thread, inside a frame).</summary>
            public readonly bool Simulation;
            /// <summary>Stopwatch ticks and calls since the last Clear, and the longest single call.</summary>
            public long Ticks, Longest;
            public int Calls;
            /// <summary>Stopwatch ticks in the current hour (simulation) or frame (main).</summary>
            public long Recent;

            internal Slot(string name, bool simulation) { Name = name; Simulation = simulation; }

            public void Add(long ticks)
            {
                Interlocked.Add(ref Ticks, ticks);
                Interlocked.Increment(ref Calls);
                Recent += ticks;
                if (ticks > Longest) Longest = ticks;
            }

            public void Clear() { Ticks = 0; Longest = 0; Calls = 0; }
        }

        /// <summary>Measure. Whoever reads the figures turns it on (PerformanceSource while it records).</summary>
        public static bool Enabled { get; set; }

        /// <summary>First thing in every frame, before the simulation is joined (main thread).</summary>
        public static event Action FrameStarted;

        /// <summary>An hour has run (on the thread that ran it): what it took. The simulation slots' Recent hold the
        /// hour's parts until the next hour starts.</summary>
        public static event Action<long> HourDone;

        static readonly Dictionary<string, Slot> simulation = new Dictionary<string, Slot>();
        static readonly Dictionary<string, Slot> main = new Dictionary<string, Slot>();
        static readonly List<Slot> simulationList = new List<Slot>(), mainList = new List<Slot>();
        static readonly ConditionalWeakTable<Delegate, string> aliases = new ConditionalWeakTable<Delegate, string>();

        public static readonly double MsPerTick = 1000.0 / Stopwatch.Frequency;

        /// <summary>The frame's wait for hours still running (input that needs the state, the bridge, a save).</summary>
        public static readonly Slot Wait = Get("wait for the simulation", false);
        /// <summary>A whole hour, everything in it.</summary>
        public static readonly Slot Hour = Get("the hour", true);

        public static Slot Get(string name, bool inSimulation)
        {
            var map = inSimulation ? simulation : main;
            lock (map)
            {
                if (map.TryGetValue(name, out var slot)) return slot;
                map[name] = slot = new Slot(name, inSimulation);
                (inSimulation ? simulationList : mainList).Add(slot);
                return slot;
            }
        }

        /// <summary>The slots of one side, copied into the list (cleared first).</summary>
        public static void Slots(bool inSimulation, List<Slot> into)
        {
            var map = inSimulation ? simulation : main;
            into.Clear();
            lock (map) into.AddRange(inSimulation ? simulationList : mainList);
        }

        /// <summary>Times a stretch of code under a name, on whichever side it runs: using (PerfMeter.Sample("X")).
        /// The name is a constant: the figures of a part stay together, and nothing is built per call.</summary>
        public static Timing Sample(string name) =>
            Enabled ? new Timing(Get(name, Systems.SimulationThread.IsSimulationThread)) : default;

        public readonly struct Timing : IDisposable
        {
            readonly Slot slot;
            readonly long since;
            internal Timing(Slot slot) { this.slot = slot; since = Stopwatch.GetTimestamp(); }
            public void Dispose() => slot?.Add(Stopwatch.GetTimestamp() - since);
        }

        /// <summary>A handler that only wraps another (a helper's closure) is measured under the other's name.</summary>
        public static void Alias(Delegate wrapper, Delegate inner)
        {
            if (wrapper == null || inner == null) return;
            aliases.Remove(wrapper);
            aliases.Add(wrapper, Owner(inner));
        }

        /// <summary>The class a delegate's code is written in, closures and coroutines counted as their class's.</summary>
        public static string Owner(Delegate d)
        {
            if (aliases.TryGetValue(d, out string known)) return known;
            var type = d.Method.DeclaringType;
            if (type == null) return d.Method.Name;
            while (type.DeclaringType != null && type.Name.StartsWith("<")) type = type.DeclaringType;
            return type.Name;
        }

        internal static void OnFrameStarted()
        {
            if (!Enabled) return;
            FrameStarted?.Invoke();
            lock (main) for (int i = 0; i < mainList.Count; i++) mainList[i].Recent = 0;
        }

        internal static long HourStarted()
        {
            if (!Enabled) return 0;
            lock (simulation) for (int i = 0; i < simulationList.Count; i++) simulationList[i].Recent = 0;
            return Stopwatch.GetTimestamp();
        }

        internal static void HourEnded(long since)
        {
            if (since == 0 || !Enabled) return;
            long took = Stopwatch.GetTimestamp() - since;
            Hour.Add(took);
            HourDone?.Invoke(took);
        }
    }

    /// <summary>Raises a tick event handler by handler, each one timed under its class and the cadence ("daily
    /// HegemonArmies"). In order and with the same exceptions as raising the event itself; the handler list is taken
    /// again only when it changes.</summary>
    public sealed class PerfChain
    {
        readonly string cadence;
        Action<int> chain;
        Action<int>[] handlers;
        PerfMeter.Slot[] slots;

        public PerfChain(string cadence) => this.cadence = cadence;

        public void Invoke(Action<int> raised, int value)
        {
            if (raised == null) return;
            if (!PerfMeter.Enabled) { raised(value); return; }
            if (!ReferenceEquals(raised, chain)) Read(raised);
            var run = handlers;             // a handler may add another while it runs: from the next tick on
            var into = slots;
            for (int i = 0; i < run.Length; i++)
            {
                long since = Stopwatch.GetTimestamp();
                run[i](value);
                into[i].Add(Stopwatch.GetTimestamp() - since);
            }
        }

        void Read(Action<int> raised)
        {
            chain = raised;
            var list = raised.GetInvocationList();
            handlers = new Action<int>[list.Length];
            slots = new PerfMeter.Slot[list.Length];
            for (int i = 0; i < list.Length; i++)
            {
                handlers[i] = (Action<int>)list[i];
                slots[i] = PerfMeter.Get($"{cadence} {PerfMeter.Owner(list[i])}", true);
            }
        }
    }
}
