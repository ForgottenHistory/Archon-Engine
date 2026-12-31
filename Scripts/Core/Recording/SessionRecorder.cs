using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using Core.Commands;
using UnityEngine;

namespace Core.Recording
{
    /// <summary>
    /// What a recording captures and where it goes. Everything is opt-in: the game decides whether to
    /// record at all, when to start, and which sources to add.
    /// </summary>
    public sealed class RecordingOptions
    {
        /// <summary>Folder that holds the recordings (one subfolder each).</summary>
        public string Root;
        /// <summary>This recording's folder name; it should sort by time (start it with a timestamp).</summary>
        public string Name;
        /// <summary>Recordings to keep under Root, this one included; older ones are deleted. 0 keeps all.</summary>
        public int Keep = 12;
        /// <summary>A recording of at least this many game hours counts as a long one (0: none does). Short ones, test
        /// runs mostly, then never push a long one out: the newest Keep short ones stay, and the newest KeepLong long ones.</summary>
        public ulong LongHours = 0;
        public int KeepLong = 8;
        /// <summary>Every successfully executed command, with its public fields and properties (commands.tsv).</summary>
        public bool Commands = true;
        /// <summary>Warnings, errors and exceptions from the Unity log (log.tsv).</summary>
        public bool Log = true;
        /// <summary>Decisions and why, from SessionRecorder.Note (notes.tsv).</summary>
        public bool Notes = true;
        /// <summary>Extra entries for meta.json (player, scenario, build, ...).</summary>
        public readonly Dictionary<string, string> Meta = new Dictionary<string, string>();
    }

    /// <summary>
    /// A part of the game state written to a recording. Begin declares its tables (and may write the
    /// starting state); Record is called on every SessionRecorder.Record, which the game calls when its
    /// tick is complete. Sources only read state.
    /// </summary>
    public interface IRecordingSource
    {
        void Begin(SessionRecorder recorder);
        void Record(SessionRecorder recorder);
    }

    /// <summary>One tab-separated file of a recording. Time tables start every row with tick and date.</summary>
    public sealed class RecordingTable
    {
        readonly SessionRecorder owner;
        readonly StreamWriter writer;
        readonly bool timed;

        internal RecordingTable(SessionRecorder owner, StreamWriter writer, bool timed)
        {
            this.owner = owner;
            this.writer = writer;
            this.timed = timed;
        }

        /// <summary>Write a row: the fields already joined with tabs (see SessionRecorder.Clean for free text).</summary>
        public void Row(string fields)
        {
            if (owner.Stopped) return;
            if (timed)
            {
                writer.Write(owner.Tick);
                writer.Write('\t');
                writer.Write(owner.Date);
                writer.Write('\t');
            }
            writer.WriteLine(fields);
        }

        internal void Flush() => writer.Flush();
        internal void Close() => writer.Dispose();
    }

    /// <summary>
    /// ENGINE: records a play session as tab-separated files that a person or a tool can read afterwards.
    /// A mechanism only: nothing records unless the game calls Start, and the game chooses the tables.
    ///
    /// Layout: Root/Name/ with meta.json, countries.tsv (id, tag), and one .tsv per table. Time tables
    /// start with tick (TimeManager.CurrentTick) and date (YYYY-MM-DD HH). Built in, each optional:
    /// commands.tsv (via CommandProcessor.CommandExecuted, inside the tick that ran the command),
    /// log.tsv (warnings and errors) and notes.tsv (Note: decisions and why). Add sources for the rest,
    /// e.g. ProvinceControlSource, or the game's own.
    ///
    /// Recording only reads state, so it never affects determinism. Writes are buffered and flushed
    /// once per game day and on Stop.
    ///
    /// Cost: every source's Record, the daily flush and the built-in rows (notes, commands, log) are
    /// timed, and once a game week notes.tsv gets a row (system "recording", kind "cost") with the
    /// milliseconds each took that week, most first, so a recording shows what recording itself costs.
    /// </summary>
    public sealed class SessionRecorder : IDisposable
    {
        /// <summary>The recording in progress, null when none.</summary>
        public static SessionRecorder Current { get; private set; }

        /// <summary>True while a recording is open with notes on: callers can skip building note text.</summary>
        public static bool IsRecording => Current != null && Current.notes != null;

        public GameState GameState { get; }
        public string Directory { get; }
        public bool Stopped { get; private set; }

        readonly RecordingOptions options;
        readonly Dictionary<string, RecordingTable> tables = new Dictionary<string, RecordingTable>();
        readonly List<IRecordingSource> sources = new List<IRecordingSource>();
        readonly Dictionary<ushort, string> tags = new Dictionary<ushort, string>();
        readonly RecordingTable commands, log, notes;
        ulong lastFlushDay = ulong.MaxValue;
        [System.ThreadStatic] static bool inLog;
        readonly object logLock = new object();
        // cost: Stopwatch ticks this week per source (by type name) and for the built-in parts
        readonly Dictionary<string, long> cost = new Dictionary<string, long>();
        ulong costWeek = ulong.MaxValue;
        // Date, formatted once per tick (every timed row writes it)
        ulong dateTick = ulong.MaxValue;
        string date;

        /// <summary>Start recording (stops the previous one). Returns null when the folder can't be created.</summary>
        public static SessionRecorder Start(GameState gameState, RecordingOptions options)
        {
            Current?.Stop();
            try
            {
                Current = new SessionRecorder(gameState, options);
            }
            catch (Exception e)
            {
                ArchonLogger.LogWarning($"SessionRecorder: cannot start a recording in {options?.Root}: {e.Message}", "core_recording");
                Current = null;
            }
            return Current;
        }

        SessionRecorder(GameState gameState, RecordingOptions options)
        {
            if (gameState == null) throw new ArgumentNullException(nameof(gameState));
            if (string.IsNullOrEmpty(options?.Root) || string.IsNullOrEmpty(options.Name))
                throw new ArgumentException("RecordingOptions needs Root and Name");
            GameState = gameState;
            this.options = options;
            System.IO.Directory.CreateDirectory(options.Root);
            Prune(options);
            Directory = Path.Combine(options.Root, options.Name);
            System.IO.Directory.CreateDirectory(Directory);

            startTick = Tick;
            WriteMeta();
            var countries = Table("countries", "id\ttag", timed: false);
            var ids = gameState.Countries.GetAllCountryIds(Core.Systems.TempMemory.Allocator);
            var sorted = new List<ushort>(ids);
            ids.Dispose();
            sorted.Sort();
            foreach (ushort c in sorted) if (c != 0) countries.Row($"{c}\t{Tag(c)}");

            if (options.Commands)
            {
                commands = Table("commands", "command\tfields");
                gameState.CommandProcessor.CommandExecuted += OnCommand;
            }
            if (options.Log)
            {
                log = Table("log", "level\tmessage\twhere");
                Application.logMessageReceivedThreaded += OnLog; // the simulation thread's warnings and errors too
            }
            if (options.Notes)
                notes = Table("notes", "system\tkind\tcountry\tunit\tprovince\ttarget\ttext");
            ArchonLogger.Log($"SessionRecorder: recording to {Directory}", "core_recording");
        }

        public ulong Tick => GameState.Time.CurrentTick;

        /// <summary>The current game time as YYYY-MM-DD HH (formatted once per tick).</summary>
        public string Date
        {
            get
            {
                ulong tick = Tick;
                // a log line from the main thread while the simulation runs takes the date last worked out
                if (date != null && !Systems.SimulationThread.IsStateAvailable) return date;
                if (tick != dateTick || date == null)
                {
                    var t = GameState.Time.GetCurrentGameTime();
                    date = $"{t.Year:0000}-{t.Month:00}-{t.Day:00} {t.Hour:00}";
                    dateTick = tick;
                }
                return date;
            }
        }

        void Spent(string part, long since)
        {
            long t = System.Diagnostics.Stopwatch.GetTimestamp() - since;
            cost[part] = cost.TryGetValue(part, out long c) ? c + t : t;
        }

        /// <summary>Once a game week: the week's cost per part as a note (recording / cost).</summary>
        void ReportCost()
        {
            ulong week = Tick / (24 * 7);
            if (week == costWeek) return;
            bool first = costWeek == ulong.MaxValue;
            costWeek = week;
            if (first || cost.Count == 0) { cost.Clear(); return; }
            var list = new List<KeyValuePair<string, long>>(cost);
            list.Sort((a, b) => b.Value.CompareTo(a.Value));
            double f = 1000.0 / System.Diagnostics.Stopwatch.Frequency, total = 0;
            foreach (var kv in list) total += kv.Value * f;
            var sb = new StringBuilder($"{total:0.0} ms this week:");
            foreach (var kv in list) sb.Append($" {kv.Key} {kv.Value * f:0.0}");
            cost.Clear();
            Note("recording", "cost", 0, 0, 0, 0, sb.ToString());
        }

        /// <summary>A table (created on first use). Time tables start with tick and date; columns lists the rest.</summary>
        public RecordingTable Table(string name, string columns, bool timed = true)
        {
            if (tables.TryGetValue(name, out var table)) return table;
            var writer = new StreamWriter(Path.Combine(Directory, name + ".tsv"), false, new UTF8Encoding(false)) { NewLine = "\n" };
            writer.WriteLine(timed ? "tick\tdate\t" + columns : columns);
            table = new RecordingTable(this, writer, timed);
            tables[name] = table;
            return table;
        }

        /// <summary>Add a source: Begin now, Record on every Record call.</summary>
        public void Add(IRecordingSource source)
        {
            if (Stopped || source == null) return;
            sources.Add(source);
            try { source.Begin(this); }
            catch (Exception e) { ArchonLogger.LogError($"SessionRecorder: {source.GetType().Name}.Begin failed - {e.Message}", "core_recording"); }
        }

        /// <summary>Let every source write this tick. Call when the game's tick is complete.</summary>
        public void Record()
        {
            if (Stopped) return;
            ReportCost();
            foreach (var s in sources)
            {
                long started = System.Diagnostics.Stopwatch.GetTimestamp();
                try { s.Record(this); }
                catch (Exception e) { ArchonLogger.LogError($"SessionRecorder: {s.GetType().Name}.Record failed - {e.Message}", "core_recording"); }
                Spent(s.GetType().Name, started);
            }
            ulong day = Tick / 24;
            if (day != lastFlushDay)
            {
                lastFlushDay = day;
                MarkLong();
                long started = System.Diagnostics.Stopwatch.GetTimestamp();
                Flush();
                Spent("flush", started);
            }
        }

        /// <summary>A decision and why (notes.tsv). Zeros where a column doesn't apply. No-op when not recording.</summary>
        public static void Note(string system, string kind, ushort country, ushort unit, ushort province, ushort target, string text)
        {
            var r = Current;
            if (r == null || r.notes == null) return;
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            r.notes.Row($"{Clean(system)}\t{Clean(kind)}\t{r.Tag(country)}\t{unit}\t{province}\t{target}\t{Clean(text)}");
            r.Spent("notes", started);
        }

        public void Flush()
        {
            foreach (var t in tables.Values)
            {
                try { t.Flush(); } catch { /* best effort */ }
            }
        }

        public void Stop()
        {
            if (Stopped) return;
            foreach (var s in sources)
            {
                try { (s as IDisposable)?.Dispose(); }
                catch (Exception e) { ArchonLogger.LogWarning($"SessionRecorder: {s.GetType().Name}.Dispose - {e.Message}", "core_recording"); }
            }
            Stopped = true;
            if (commands != null && GameState.CommandProcessor != null) GameState.CommandProcessor.CommandExecuted -= OnCommand;
            if (log != null) Application.logMessageReceivedThreaded -= OnLog;
            foreach (var t in tables.Values)
            {
                try { t.Close(); } catch { /* closing anyway */ }
            }
            if (Current == this) Current = null;
        }

        public void Dispose() => Stop();

        /// <summary>The country's tag, or its id when it has none; "-" for 0.</summary>
        public string Tag(ushort country)
        {
            if (country == 0) return "-";
            if (!tags.TryGetValue(country, out string tag))
            {
                tag = GameState.Countries.GetCountryTag(country);
                tags[country] = tag = string.IsNullOrEmpty(tag) ? country.ToString() : tag;
            }
            return tag;
        }

        /// <summary>Free text made safe for a field: no tabs or line breaks.</summary>
        public static string Clean(string s) => s == null ? "" : s.Replace('\t', ' ').Replace('\n', ' ').Replace('\r', ' ');

        /// <summary>Ids (or anything) joined with commas, empty for none.</summary>
        public static string Join<T>(IEnumerable<T> items) => items == null ? "" : string.Join(",", items);

        // --- built in ------------------------------------------------------------------------------

        void WriteMeta()
        {
            var sb = new StringBuilder("{\n");
            void Entry(string k, string v) => sb.Append($"  \"{Escape(k)}\": \"{Escape(v)}\",\n");
            foreach (var kv in options.Meta) Entry(kv.Key, kv.Value);
            Entry("start", Date);
            Entry("recorded", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            sb.Append($"  \"start_tick\": {Tick}\n}}\n");
            File.WriteAllText(Path.Combine(Directory, "meta.json"), sb.ToString());
        }

        static string Escape(string s) => (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"");

        const string LongMark = "long";      // an empty file in a long recording's folder
        ulong startTick;
        bool markedLong;

        /// <summary>Marks the folder once the recording is long enough to be kept as a long one.</summary>
        void MarkLong()
        {
            if (markedLong || options.LongHours == 0 || Tick < startTick + options.LongHours) return;
            markedLong = true;
            try { File.WriteAllText(Path.Combine(Directory, LongMark), ""); } catch { /* best effort */ }
        }

        static void Prune(RecordingOptions options)
        {
            if (options.Keep <= 0) return;
            var dirs = new List<string>(System.IO.Directory.GetDirectories(options.Root));
            dirs.Sort(StringComparer.Ordinal);
            int shortLeft = options.Keep - 1, longLeft = options.KeepLong;      // the new one is the first short one
            for (int i = dirs.Count - 1; i >= 0; i--)
            {
                bool isLong = options.LongHours > 0 && File.Exists(Path.Combine(dirs[i], LongMark));
                if ((isLong ? longLeft-- : shortLeft--) > 0) continue;
                try { System.IO.Directory.Delete(dirs[i], true); } catch { /* in use: next time */ }
            }
        }

        void OnCommand(ICommand command)
        {
            if (Stopped) return;
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            commands.Row($"{command.GetType().Name}\t{Clean(Fields(command))}");
            Spent("commands", started);
        }

        // a command type's fields and properties, looked up once (commands come by the hundred in an hour)
        static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, (FieldInfo[] Fields, PropertyInfo[] Properties)> members =
            new System.Collections.Concurrent.ConcurrentDictionary<Type, (FieldInfo[], PropertyInfo[])>();

        static string Fields(object o)
        {
            var sb = new StringBuilder();
            var (fields, properties) = members.GetOrAdd(o.GetType(), t => (t.GetFields(BindingFlags.Public | BindingFlags.Instance),
                Array.FindAll(t.GetProperties(BindingFlags.Public | BindingFlags.Instance),
                    p => p.CanRead && p.GetIndexParameters().Length == 0 && p.Name != "EstimatedNetworkSize")));
            foreach (var f in fields)
            {
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(f.Name).Append('=').Append(Value(f.GetValue(o)));
                if (sb.Length > 4000) return sb.ToString();
            }
            foreach (var p in properties)
            {
                object v;
                try { v = p.GetValue(o); } catch { continue; }
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(p.Name).Append('=').Append(Value(v));
                if (sb.Length > 4000) break;
            }
            return sb.ToString();
        }

        static string Value(object v)
        {
            if (v == null) return "null";
            if (v is string s) return s;
            if (v is IEnumerable e)
            {
                var parts = new List<string>();
                foreach (var x in e)
                {
                    parts.Add(x?.ToString() ?? "null");
                    if (parts.Count >= 200) { parts.Add("..."); break; }
                }
                return string.Join(",", parts);
            }
            return v.ToString();
        }

        void OnLog(string message, string stack, LogType type)
        {
            if (Stopped || inLog || type == LogType.Log) return;
            inLog = true; // a failure while writing must not recurse
            try
            {
                string where = "";
                if (!string.IsNullOrEmpty(stack))
                {
                    int nl = stack.IndexOf('\n');
                    where = nl > 0 ? stack.Substring(0, nl) : stack;
                }
                lock (logLock) log.Row($"{type}\t{Clean(message)}\t{Clean(where)}"); // any thread may log
            }
            finally { inLog = false; }
        }
    }

    /// <summary>
    /// Built-in source: every province whose controller or owner changed since the last Record
    /// (control.tsv: province, from, to = controller, falling back to the owner when there is none;
    /// owner = the owner now). Optionally limited to some provinces (e.g. land only).
    /// Compares every included province each Record, reading the province state array directly by index
    /// (looked up once in Begin): per-province GetProvinceOwner/GetProvinceController calls were two hash
    /// lookups each, about 20,000 an hour on a 10,000-province map. Not event-driven on purpose: the
    /// EventBus delivers once per frame, which at high speed is several ticks late, and rows are per tick.
    /// Skipped while ProvinceSystem's OwnershipVersion and ControlVersion haven't moved (most hours).
    /// </summary>
    public sealed class ProvinceControlSource : IRecordingSource
    {
        readonly Func<ushort, bool> include;
        ushort[] provinces;
        int[] stateIndex;               // each included province's index in the province state array
        ushort[] controller, owner;
        RecordingTable table;
        int ownershipVersion = -1, controlVersion = -1;

        public ProvinceControlSource(Func<ushort, bool> include = null) => this.include = include;

        public void Begin(SessionRecorder r)
        {
            table = r.Table("control", "province\tfrom\tto\towner");
            var ids = r.GameState.Provinces.GetAllProvinceIds(Core.Systems.TempMemory.Allocator);
            var list = new List<ushort>(ids.Length);
            int max = 0;
            foreach (ushort id in ids)
            {
                max = Math.Max(max, id);
                if (id != 0 && (include == null || include(id))) list.Add(id);
            }
            ids.Dispose();
            list.Sort();
            provinces = list.ToArray();
            controller = new ushort[max + 1];
            owner = new ushort[max + 1];
            var data = r.GameState.Provinces.GetNativeData();
            var kept = new List<ushort>(list.Count);
            var index = new List<int>(list.Count);
            foreach (ushort id in provinces)
            {
                if (!data.idToIndex.TryGetValue(id, out int i)) continue;
                kept.Add(id);
                index.Add(i);
                var s = data.provinceStates[i];
                owner[id] = s.ownerID;
                controller[id] = s.controllerID != 0 ? s.controllerID : s.ownerID;
            }
            provinces = kept.ToArray();
            stateIndex = index.ToArray();
        }

        public void Record(SessionRecorder r)
        {
            var provinceSystem = r.GameState.Provinces;
            if (provinceSystem.OwnershipVersion == ownershipVersion && provinceSystem.ControlVersion == controlVersion) return;
            ownershipVersion = provinceSystem.OwnershipVersion;
            controlVersion = provinceSystem.ControlVersion;
            var states = provinceSystem.GetNativeData().provinceStates; // the current tick's states
            for (int k = 0; k < provinces.Length; k++)
            {
                ushort id = provinces[k];
                var s = states[stateIndex[k]];
                ushort o = s.ownerID;
                ushort c = s.controllerID != 0 ? s.controllerID : o;
                if (c == controller[id] && o == owner[id]) continue;
                table.Row($"{id}\t{r.Tag(controller[id])}\t{r.Tag(c)}\t{r.Tag(o)}");
                controller[id] = c;
                owner[id] = o;
            }
        }
    }
}
