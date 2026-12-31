using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Core.Diagnostics;
using Unity.Profiling;
using Unity.Profiling.LowLevel.Unsafe;
using UnityEngine;

namespace Core.Recording
{
    /// <summary>
    /// Built-in source: how the game ran, so a session that lagged says when it began, how badly and what cost the time.
    /// Every frame counts, not only those that end a tick. Tables:
    ///   perf.tsv       a row a game month (and at least every 30 s of play, so a paused game shows too): frames and
    ///                  their times, stutters, game hours and what they cost, garbage collections, memory, object counts,
    ///                  the draw calls, and the game's own counts (Counts)
    ///   perf_parts.tsv the same stretches, part by part (PerfMeter's slots and Unity's own markers): calls, total and
    ///                  longest milliseconds. side: sim (the simulation's hours), main (our code inside frames, by event
    ///                  handler and hand-off), unity (profiler markers: each script's Update, layout, rendering, GC)
    ///   stutters.tsv   every frame over StutterMs (at most a few a second): what that frame spent its time on
    ///   slow_hours.tsv every simulation hour over SlowHourMs: its largest parts
    /// Read with Tools~/recording/perf.py. Frame times are Stopwatch times from frame start to frame start, so they
    /// include vsync, the editor's own work (EditorLoop) and everything else the player waits for.
    /// </summary>
    public sealed class PerformanceSource : IRecordingSource, IDisposable
    {
        /// <summary>A frame longer than this is a stutter (stutters.tsv).</summary>
        public double StutterMs = 50;
        /// <summary>An hour longer than this gets a row in slow_hours.tsv.</summary>
        public double SlowHourMs = 30;
        /// <summary>Keep Unity's profiler on while recording: without it there are no per-script markers and the draw
        /// calls and batches read zero. It costs a little itself. Set before Begin; the old state returns on Dispose.</summary>
        public bool UseProfiler = true;
        bool profilerWasOn;
        /// <summary>The game's own counts beside each row of perf.tsv: a name and how to read it (called while the
        /// game state may be read): armies, wars, events waiting. What grows with the lag points at its cause.</summary>
        public readonly List<(string Name, Func<long> Read)> Counts = new List<(string, Func<long>)>();

        /// <summary>The source of the recording in progress (for a debug command), null when none.</summary>
        public static PerformanceSource Current { get; private set; }

        const double SliceSeconds = 30;
        const int Buckets = 4000;                 // frame time histogram, a quarter millisecond each: to a second
        const double BucketMs = 0.25;
        const int MaxStuttersPerMinute = 120;

        // Unity's markers worth having whatever they cost; every script's Update, LateUpdate and FixedUpdate is added
        static readonly HashSet<string> Markers = new HashSet<string>
        {
            "EditorLoop", "GC.Collect", "BehaviourUpdate", "LateBehaviourUpdate", "FixedBehaviourUpdate", "CoroutinesDelayedCalls",
            "UIElementsUpdatePanels", "UIElements.UpdatePanels", "UIR.DrawChain", "Update.ScriptRunBehaviourUpdate",
            "PreLateUpdate.ScriptRunBehaviourLateUpdate", "Initialization.PlayerUpdateTime", "TimeUpdate.WaitForLastPresentationAndUpdateTime",
            "PostLateUpdate.FinishFrameRendering", "PostLateUpdate.UpdateAllRenderers", "PostLateUpdate.PlayerUpdateCanvases",
            "Gfx.WaitForPresentOnGfxThread", "Gfx.WaitForGfxCommandsFromMainThread", "Gfx.WaitForRenderThread", "WaitForJobGroupID",
            "Inl_UniversalRenderTotal", "RenderPipelineManager.DoRenderLoop_Internal()", "Mesh.SetVertexBufferData", "Physics.Simulate",
        };

        static readonly (string Column, string Counter)[] Counters =
        {
            ("gc_used_mb", "GC Used Memory"), ("gc_heap_mb", "GC Reserved Memory"), ("native_mb", "Total Used Memory"),
            ("gfx_mb", "Gfx Used Memory"), ("system_mb", "System Used Memory"),
            ("objects", "Object Count"), ("meshes", "Mesh Count"), ("textures", "Texture Count"), ("materials", "Material Count"),
            ("draw_calls", "Draw Calls Count"), ("batches", "Batches Count"),
        };

        sealed class Marker
        {
            public string Name;
            public ProfilerRecorder Recorder;
            public long Ns, Longest;
            public int Calls;
            public long Last;
        }

        SessionRecorder recorder;
        RecordingTable perf, parts, stutters, slowHours;
        readonly List<Marker> markers = new List<Marker>();
        readonly HashSet<string> known = new HashSet<string>();
        readonly ProfilerRecorder[] counters = new ProfilerRecorder[Counters.Length];
        readonly int[] histogram = new int[Buckets + 1];
        readonly List<PerfMeter.Slot> slots = new List<PerfMeter.Slot>();
        readonly List<PerfMeter.Slot> hourSlots = new List<PerfMeter.Slot>();
        readonly List<(string Name, double Ms)> top = new List<(string, double)>();
        readonly StringBuilder sb = new StringBuilder(512), hourText = new StringBuilder(256);

        long frameAt, sliceAt;
        int frames, over33, over50, over100, over250;
        double frameSum, frameMax, runningMs;
        ulong sliceTick;
        int lastMonth = int.MinValue, collections, stuttersThisMinute;
        long minuteAt, lastGcUsed, allocated;
        bool wasEnabled;

        public void Begin(SessionRecorder r)
        {
            recorder = r;
            Current = this;
            profilerWasOn = UnityEngine.Profiling.Profiler.enabled;
            if (UseProfiler) UnityEngine.Profiling.Profiler.enabled = true;
            var names = new StringBuilder();
            foreach (var c in Counters) names.Append('\t').Append(c.Column);
            foreach (var c in Counts) names.Append('\t').Append(c.Name);
            perf = r.Table("perf", "real_s\tspeed\tpaused_s\tframes\tfps\tp50\tp95\tp99\tmax\tover33\tover50\tover100\tover250" +
                                   "\thours\thour_ms\thour_max\thours_per_s\thours_per_s_asked\twait_ms\twait_max\tgc_count\talloc_mb" + names);
            parts = r.Table("perf_parts", "side\tpart\tcalls\tms\tmax");
            stutters = r.Table("stutters", "ms\tgc\tspeed\tparts");
            slowHours = r.Table("slow_hours", "ms\tparts");
            for (int i = 0; i < Counters.Length; i++) counters[i] = Counter(Counters[i].Counter);
            FindMarkers();
            var t = r.GameState.Time;
            hoursMonth = lastFrameMonth = t.CurrentYear * 12 + t.CurrentMonth;
            hoursDay = lastFrameDay = (int)(r.Tick / 24);
            wasEnabled = PerfMeter.Enabled;
            PerfMeter.Enabled = true;
            ClearSlots();
            PerfMeter.FrameStarted += OnFrame;
            PerfMeter.HourDone += OnHour;
            StartSlice();
        }

        public void Dispose()
        {
            PerfMeter.FrameStarted -= OnFrame;
            PerfMeter.HourDone -= OnHour;
            PerfMeter.Enabled = wasEnabled;
            if (UseProfiler) UnityEngine.Profiling.Profiler.enabled = profilerWasOn;
            foreach (var m in markers) m.Recorder.Dispose();
            markers.Clear();
            for (int i = 0; i < counters.Length; i++) if (counters[i].Valid) counters[i].Dispose();
            if (Current == this) Current = null;
        }

        static ProfilerRecorder Counter(string name)
        {
            foreach (var c in new[] { ProfilerCategory.Memory, ProfilerCategory.Render })
            {
                var p = ProfilerRecorder.StartNew(c, name, 1);
                if (p.Valid) return p;
                p.Dispose();
            }
            return default;
        }

        readonly List<ProfilerRecorderHandle> handles = new List<ProfilerRecorderHandle>();
        int handlesKnown = -1;

        /// <summary>Unity's markers appear as they are first used, so they are looked for again with every row.</summary>
        void FindMarkers()
        {
            handles.Clear();
            ProfilerRecorderHandle.GetAvailable(handles);
            // describing thousands of them takes 10 ms and more: only when there are new ones
            if (handles.Count == handlesKnown) return;
            handlesKnown = handles.Count;
            foreach (var h in handles)
            {
                var d = ProfilerRecorderHandle.GetDescription(h);
                if (d.UnitType != ProfilerMarkerDataUnit.TimeNanoseconds || known.Contains(d.Name)) continue;
                bool script = d.Name.EndsWith("Update()", StringComparison.Ordinal) || d.Name.EndsWith("Update() [Invoke]", StringComparison.Ordinal)
                              || d.Name.StartsWith("Map.", StringComparison.Ordinal);
                if (!script && !Markers.Contains(d.Name)) continue;
                known.Add(d.Name);
                markers.Add(new Marker
                {
                    Name = d.Name,
                    Recorder = new ProfilerRecorder(h, 1, ProfilerRecorderOptions.StartImmediately | ProfilerRecorderOptions.WrapAroundWhenCapacityReached
                                                          | ProfilerRecorderOptions.SumAllSamplesInFrame),
                });
            }
        }

        void ClearSlots()
        {
            PerfMeter.Slots(false, slots); foreach (var s in slots) s.Clear();
            PerfMeter.Slots(true, slots); foreach (var s in slots) s.Clear();
        }

        void StartSlice()
        {
            sliceAt = Stopwatch.GetTimestamp();
            Array.Clear(histogram, 0, histogram.Length);
            frames = over33 = over50 = over100 = over250 = 0;
            frameSum = frameMax = runningMs = 0;
            allocated = 0;
            collections = GC.CollectionCount(0);
            sliceTick = recorder.Tick;
        }

        // ---- every frame (main thread, first thing): the frame that just ended ----

        void OnFrame()
        {
            long now = Stopwatch.GetTimestamp(), before = frameAt;
            frameAt = now;
            if (before == 0 || recorder.Stopped) return;
            double ms = (now - before) * PerfMeter.MsPerTick;
            frames++;
            frameSum += ms;
            frameKind.Add(now - before);
            NextFrameKind();
            if (ms > frameMax) frameMax = ms;
            histogram[Math.Min(Buckets, (int)(ms / BucketMs))]++;
            if (ms > 33.4) over33++;
            if (ms > 50) over50++;
            if (ms > 100) over100++;
            if (ms > 250) over250++;
            var time = recorder.GameState.Time;
            if (!time.IsPaused) runningMs += ms;

            long used = counters[0].Valid ? counters[0].LastValue : 0;
            bool collected = lastGcUsed > 0 && used < lastGcUsed;
            if (used > lastGcUsed && lastGcUsed > 0) allocated += used - lastGcUsed;
            lastGcUsed = used;

            for (int i = 0; i < markers.Count; i++)
            {
                var m = markers[i];
                long ns = m.Recorder.LastValue;
                m.Last = ns;
                if (ns <= 0) continue;
                m.Ns += ns;
                m.Calls++;
                if (ns > m.Longest) m.Longest = ns;
            }
            if (ms > StutterMs) Stutter(ms, collected, now);
        }

        void Stutter(double ms, bool collected, long now)
        {
            if ((now - minuteAt) * PerfMeter.MsPerTick > 60000) { minuteAt = now; stuttersThisMinute = 0; }
            if (++stuttersThisMinute > MaxStuttersPerMinute) return;
            top.Clear();
            foreach (var m in markers) if (m.Last > 1000000) top.Add((m.Name, m.Last / 1e6));
            PerfMeter.Slots(false, slots);
            foreach (var s in slots) if (!Whole(s) && s.Recent * PerfMeter.MsPerTick > 1) top.Add((s.Name, s.Recent * PerfMeter.MsPerTick));
            sb.Clear();
            Top(sb, top, 12);
            stutters.Row(string.Format(CultureInfo.InvariantCulture, "{0:0.0}\t{1}\t{2}\t{3}", ms, collected ? 1 : 0,
                recorder.GameState.Time.IsPaused ? 0 : recorder.GameState.Time.GameSpeed, sb));
        }

        static void Top(StringBuilder into, List<(string Name, double Ms)> list, int count)
        {
            list.Sort((a, b) => b.Ms.CompareTo(a.Ms));
            for (int i = 0; i < list.Count && i < count; i++)
                into.Append(i > 0 ? "; " : "").Append(list[i].Name).Append(' ').Append(list[i].Ms.ToString("0.0", CultureInfo.InvariantCulture));
        }

        // ---- every simulation hour, on the thread that ran it ----

        readonly List<(string Name, double Ms)> hourTop = new List<(string, double)>();

        // The hours apart by what they carry: a month's change, a day's, neither. And the first frame to show each
        // change, which redraws what it moved.
        static readonly PerfMeter.Slot MonthHour = PerfMeter.Get("hour: month change", true), DayHour = PerfMeter.Get("hour: day change", true),
            PlainHour = PerfMeter.Get("hour: ordinary", true);
        static readonly PerfMeter.Slot MonthFrame = PerfMeter.Get("frame: after a month change", false), DayFrame = PerfMeter.Get("frame: after a day change", false),
            PlainFrame = PerfMeter.Get("frame: the rest", false);
        static bool Whole(PerfMeter.Slot s) => s == PerfMeter.Hour || s == MonthHour || s == DayHour || s == PlainHour
                                               || s == MonthFrame || s == DayFrame || s == PlainFrame;
        int lastFrameMonth = int.MinValue, lastFrameDay = int.MinValue;
        volatile int hoursMonth, hoursDay;
        PerfMeter.Slot frameKind = PlainFrame;

        /// <summary>What the frame now starting shows first: a month's change, a day's, or neither. Changes count from
        /// the frame that has the state again (Free mode), so the hand-offs and redraws of the change fall in it.</summary>
        void NextFrameKind()
        {
            var time = recorder.GameState.Time;
            frameKind = PlainFrame;
            if (!time.HoursAreDone) return;
            if (hoursMonth != lastFrameMonth) frameKind = MonthFrame;
            else if (hoursDay != lastFrameDay) frameKind = DayFrame;
            lastFrameMonth = hoursMonth;
            lastFrameDay = hoursDay;
        }

        void OnHour(long took)
        {
            var time = recorder.GameState.Time;
            int day = (int)(recorder.Tick / 24), month = time.CurrentYear * 12 + time.CurrentMonth;
            (month != hoursMonth ? MonthHour : day != hoursDay ? DayHour : PlainHour).Add(took);
            hoursMonth = month;
            hoursDay = day;
            double ms = took * PerfMeter.MsPerTick;
            if (ms < SlowHourMs || recorder.Stopped) return;
            PerfMeter.Slots(true, hourSlots);
            hourTop.Clear();
            foreach (var s in hourSlots) if (!Whole(s) && s.Recent * PerfMeter.MsPerTick > 0.5) hourTop.Add((s.Name, s.Recent * PerfMeter.MsPerTick));
            hourText.Clear();
            Top(hourText, hourTop, 12);
            slowHours.Row(string.Format(CultureInfo.InvariantCulture, "{0:0.0}\t{1}", ms, hourText));
        }

        // ---- the rows ----

        /// <summary>Called when a tick is complete: a row once the game month has changed.</summary>
        public void Record(SessionRecorder r)
        {
            var time = r.GameState.Time;
            int month = time.CurrentYear * 12 + time.CurrentMonth;
            if (lastMonth == int.MinValue) { lastMonth = month; return; }
            if (month == lastMonth && (Stopwatch.GetTimestamp() - sliceAt) * PerfMeter.MsPerTick < SliceSeconds * 1000) return;
            lastMonth = month;
            Write();
        }

        double Percentile(double share)
        {
            int want = (int)Math.Ceiling(frames * share), seen = 0;
            for (int i = 0; i <= Buckets; i++)
            {
                seen += histogram[i];
                if (seen >= want) return i == Buckets ? frameMax : (i + 1) * BucketMs;
            }
            return frameMax;
        }

        static string N(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);

        void Write()
        {
            if (frames == 0) { StartSlice(); return; }
            sb.Clear();
            Row(sb, '\t');
            perf.Row(sb.ToString());

            PerfMeter.Slots(true, slots);
            foreach (var s in slots) Part("sim", s.Name, s.Calls, s.Ticks * PerfMeter.MsPerTick, s.Longest * PerfMeter.MsPerTick);
            PerfMeter.Slots(false, slots);
            foreach (var s in slots) Part("main", s.Name, s.Calls, s.Ticks * PerfMeter.MsPerTick, s.Longest * PerfMeter.MsPerTick);
            foreach (var m in markers)
            {
                Part("unity", m.Name, m.Calls, m.Ns / 1e6, m.Longest / 1e6);
                m.Ns = m.Longest = 0;
                m.Calls = 0;
            }
            ClearSlots();
            FindMarkers();
            StartSlice();
        }

        void Part(string side, string name, int calls, double ms, double longest)
        {
            if (calls == 0 || (ms < 0.5 && longest < 0.5)) return;
            parts.Row($"{side}\t{name}\t{calls}\t{N(ms)}\t{N(longest)}");
        }

        void Row(StringBuilder into, char tab)
        {
            var time = recorder.GameState.Time;
            double seconds = (Stopwatch.GetTimestamp() - sliceAt) * PerfMeter.MsPerTick / 1000, running = runningMs / 1000;
            var hour = PerfMeter.Hour;
            var wait = PerfMeter.Wait;
            ulong hours = recorder.Tick - sliceTick;
            into.Append(N(seconds)).Append(tab).Append(time.GameSpeed).Append(tab).Append(N(Math.Max(0, frameSum / 1000 - running))).Append(tab)
                .Append(frames).Append(tab).Append(N(1000.0 * frames / Math.Max(1, frameSum))).Append(tab)
                .Append(N(Percentile(0.5))).Append(tab).Append(N(Percentile(0.95))).Append(tab).Append(N(Percentile(0.99))).Append(tab).Append(N(frameMax)).Append(tab)
                .Append(over33).Append(tab).Append(over50).Append(tab).Append(over100).Append(tab).Append(over250).Append(tab)
                .Append(hours).Append(tab).Append(N(hour.Calls > 0 ? hour.Ticks * PerfMeter.MsPerTick / hour.Calls : 0)).Append(tab)
                .Append(N(hour.Longest * PerfMeter.MsPerTick)).Append(tab)
                .Append(N(running > 0 ? hours / running : 0)).Append(tab).Append(N(time.GameSpeed * time.BaseHoursPerSecond)).Append(tab)
                .Append(N(wait.Ticks * PerfMeter.MsPerTick)).Append(tab).Append(N(wait.Longest * PerfMeter.MsPerTick)).Append(tab)
                .Append(GC.CollectionCount(0) - collections).Append(tab).Append(N(allocated / 1048576.0));
            for (int i = 0; i < counters.Length; i++)
            {
                double v = counters[i].Valid ? counters[i].LastValue : 0;
                into.Append(tab).Append(N(Counters[i].Column.EndsWith("_mb") ? v / 1048576.0 : v));
            }
            foreach (var c in Counts)
            {
                long v = 0;
                try { v = c.Read(); } catch { /* a system not up yet */ }
                into.Append(tab).Append(v);
            }
        }

        /// <summary>The stretch since the last row in words, for a debug command. Read while the simulation is idle.</summary>
        public string Summary()
        {
            if (frames == 0) return "no frames yet";
            var time = recorder.GameState.Time;
            var hour = PerfMeter.Hour;
            double seconds = (Stopwatch.GetTimestamp() - sliceAt) * PerfMeter.MsPerTick / 1000;
            var text = new StringBuilder();
            text.Append(string.Format(CultureInfo.InvariantCulture,
                "the last {0:0.0} s: {1} frames, {2:0} fps; a frame {3:0.0} ms (median), {4:0.0} (one in 20), {5:0.0} (one in 100), {6:0.0} at worst; {7} over 50 ms, {8} over 100\n",
                seconds, frames, 1000.0 * frames / frameSum, Percentile(0.5), Percentile(0.95), Percentile(0.99), frameMax, over50, over100));
            text.Append(string.Format(CultureInfo.InvariantCulture, "speed {0}: {1} hours, {2:0.00} ms each, the longest {3:0.0} ms; frames waited {4:0.0} ms for them; heap {5:0} MB, {6} collections",
                time.GameSpeed, hour.Calls, hour.Calls > 0 ? hour.Ticks * PerfMeter.MsPerTick / hour.Calls : 0, hour.Longest * PerfMeter.MsPerTick,
                PerfMeter.Wait.Ticks * PerfMeter.MsPerTick, lastGcUsed / 1048576.0, GC.CollectionCount(0) - collections));
            foreach (var s in new[] { MonthHour, DayHour, PlainHour, MonthFrame, DayFrame, PlainFrame })
                if (s.Calls > 0) text.Append(string.Format(CultureInfo.InvariantCulture, "\n{0}: {1}, {2:0.0} ms each, at worst {3:0.0}",
                    s.Name, s.Calls, s.Ticks * PerfMeter.MsPerTick / s.Calls, s.Longest * PerfMeter.MsPerTick));
            var list = new List<(string, double)>();
            var from = new List<PerfMeter.Slot>();
            PerfMeter.Slots(true, from);
            foreach (var s in from) if (!Whole(s) && s.Ticks > 0) list.Add((s.Name, s.Ticks * PerfMeter.MsPerTick));
            Top(text.Append("\nsimulation, ms: "), list, 10);
            list.Clear();
            PerfMeter.Slots(false, from);
            foreach (var s in from) if (!Whole(s) && s.Ticks > 0) list.Add((s.Name, s.Ticks * PerfMeter.MsPerTick / frames));
            foreach (var m in markers) if (m.Ns > 0) list.Add((m.Name, m.Ns / 1e6 / frames));
            Top(text.Append("\nframes, ms a frame: "), list, 14);
            return text.ToString();
        }
    }
}
