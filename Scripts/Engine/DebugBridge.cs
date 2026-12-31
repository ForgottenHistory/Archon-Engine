using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Core;
using UnityEngine;

namespace Engine
{
    /// <summary>
    /// ENGINE: a local command line into a running game, for tools and coding agents to test the game while it plays
    /// (Docs/Engine/debug-bridge.md). A client sends one line of text (a command and its arguments) to 127.0.0.1 on
    /// <see cref="Port"/> and gets one line back: JSON {"ok": true|false, "text": "..."}. A connection may send
    /// several lines. The Python client is Tools~/bridge/bridge.py.
    ///
    /// - Editor and development builds only: <see cref="Start"/> does nothing in a release build.
    /// - Commands run on the main thread between frames, in order. A handler answers through its
    ///   <see cref="Request"/> at once or later (advance answers when the days have passed, screenshot when the file is
    ///   written); a request unanswered after <see cref="Timeout"/> fails.
    /// - The GAME starts it (DebugBridge.Start, from its startup) and registers its own commands
    ///   (DebugBridge.Register). Built in: help, ping, time, pause, speed, advance, log, screenshot,
    ///   lookat (DebugBridgeMapCommands), click, pick and key (DebugBridgeUiCommands).
    /// - Commands that change game state should go through the game's commands or run between ticks, like player
    ///   input: the bridge is a player at a keyboard, not a second simulation.
    /// </summary>
    public static class DebugBridge
    {
        public const int DefaultPort = 47115;
        public static int Port { get; private set; } = DefaultPort;
        public static float Timeout = 600f;    // seconds a request may wait for its answer
        public static bool IsRunning => listener != null;

        /// <summary>A command's call: its arguments, and its answer (Reply / Fail, once).</summary>
        public sealed class Request
        {
            public readonly string Command;
            public readonly string Args;           // the rest of the line after the command, trimmed
            public readonly string[] Words;        // Args split on spaces
            internal readonly ManualResetEventSlim Done = new ManualResetEventSlim(false);
            internal bool Ok;
            internal string Text;
            internal float Started;

            internal Request(string command, string args)
            {
                Command = command;
                Args = args;
                Words = args.Length == 0 ? Array.Empty<string>() : args.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            }

            public bool Answered => Done.IsSet;
            // answered on the main thread (handlers run there): plain text is made here, where the game's term and
            // name tables may be read safely
            public void Reply(string text) { if (Done.IsSet) return; Ok = true; Text = Shown(text); Done.Set(); }
            public void Fail(string text) { if (Done.IsSet) return; Ok = false; Text = Shown(text); Done.Set(); }
            static string Shown(string text) => RichText ? text ?? "" : Plain(text ?? "");
        }

        sealed class Entry { public string Help; public Action<Request> Handler; }

        // the game's explanations of a pause (AddPauseReason): advance and time name what stopped the clock
        static readonly List<Func<string>> pauseReasons = new List<Func<string>>();

        /// <summary>Replies go out as plain text (rich text tags, icon marks and term tokens taken out) unless a client
        /// asked for rich text (richtext on). Plain is the default: a tool reads the words, not the markup.</summary>
        public static bool RichText;
        // the game's own markup to take out of plain replies (AddTextFilter), run after the built-in ones
        static readonly List<Func<string, string>> textFilters = new List<Func<string, string>>();

        static readonly Dictionary<string, Entry> commands = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        static readonly ConcurrentQueue<Request> queue = new ConcurrentQueue<Request>();
        static readonly List<Request> waiting = new List<Request>();
        static TcpListener listener;
        static Thread thread;
        static Pump pump;

        // the log's last lines (log command), from any thread
        const int LogKeep = 400;
        static readonly Queue<(string type, string text)> logLines = new Queue<(string, string)>();

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset()
        {
            Stop();
            commands.Clear();
            while (queue.TryDequeue(out _)) { }
            waiting.Clear();
            pauseReasons.Clear();
            textFilters.Clear();
            RichText = false;
            lock (logLines) logLines.Clear();
        }

        /// <summary>Add a filter for plain replies: the game's own markup (beyond Unity rich text tags, the tooltip
        /// layer's icon marks and TextTokens' {icon:} and {term:} tokens, which the bridge takes out itself) turned
        /// into words or removed. Runs on the main thread, as the reply is given.</summary>
        public static void AddTextFilter(Func<string, string> filter)
        {
            if (filter != null && !textFilters.Contains(filter)) textFilters.Add(filter);
        }

        static readonly System.Text.RegularExpressions.Regex RichTag =
            new System.Text.RegularExpressions.Regex(@"</?(?:color|b|i|u|s|size|sup|sub|link|mark|alpha|font|style|align|indent|line-height|nobr|noparse|voffset|cspace|mspace|width|margin|pos|space|sprite|br|lowercase|uppercase|smallcaps)(?:[= ][^<>]*)?>",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);
        static readonly System.Text.RegularExpressions.Regex TermToken =
            new System.Text.RegularExpressions.Regex(@"\{term:([^|}]+)(?:\|([^}]*))?\}", System.Text.RegularExpressions.RegexOptions.Compiled);
        static readonly System.Text.RegularExpressions.Regex IconToken =
            new System.Text.RegularExpressions.Regex(@"\{icon:[^}]*\}\s?", System.Text.RegularExpressions.RegexOptions.Compiled);

        /// <summary>A reply as plain text: rich text tags out, icon marks out, terms as their shown words.</summary>
        public static string Plain(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            foreach (var f in textFilters)
            {
                try { text = f(text); }
                catch (Exception) { }
            }
            text = RichTag.Replace(text, "");
            text = TermToken.Replace(text, m => m.Groups[2].Success ? m.Groups[2].Value : (Utils.TextTokens.HasTerm(m.Groups[1].Value) ? TermName(m.Groups[1].Value) : m.Groups[1].Value));
            text = IconToken.Replace(text, "");
            var sb = new StringBuilder(text.Length);
            bool inIcon = false;
            foreach (char c in text)
            {
                if (c == Utils.Tooltips.IconStart) { inIcon = true; continue; }
                if (c == Utils.Tooltips.IconEnd) { inIcon = false; continue; }
                if (!inIcon) sb.Append(c);
            }
            return sb.ToString();
        }

        static string TermName(string id) => Utils.TextTokens.TermName(id) ?? id;

        /// <summary>Register a command (case-insensitive name). The handler runs on the main thread and answers
        /// through the request. A later registration of the same name replaces the earlier.</summary>
        public static void Register(string name, string help, Action<Request> handler) =>
            commands[name] = new Entry { Help = help, Handler = handler };

        /// <summary>Add an explanation of why the game may be paused: called on the main thread with the game state
        /// available, it returns a short line (such as "event open: #3 bad_harvest, answer with choose 3 N") or
        /// null when it holds nothing up. advance stops when something pauses the clock early and answers with
        /// these lines, and time lists them, so a client never waits on a clock the game stopped.</summary>
        public static void AddPauseReason(Func<string> reason)
        {
            if (reason != null && !pauseReasons.Contains(reason)) pauseReasons.Add(reason);
        }

        static string PauseReasons()
        {
            var lines = new List<string>();
            foreach (var reason in pauseReasons)
            {
                string line;
                try { line = reason(); }
                catch (Exception e) { line = $"({e.GetType().Name} asking why: {e.Message})"; }
                if (!string.IsNullOrEmpty(line)) lines.Add(line);
            }
            return lines.Count == 0 ? "" : "\n  " + string.Join("\n  ", lines);
        }

        /// <summary>Start listening (editor and development builds; a second call does nothing).</summary>
        public static void Start(int port = DefaultPort)
        {
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            if (listener != null) return;
            RegisterBuiltIns();
            Port = port;
            try
            {
                listener = new TcpListener(IPAddress.Loopback, port);
                listener.Start();
            }
            catch (SocketException e)
            {
                listener = null;
                ArchonLogger.LogWarning($"DebugBridge: can't listen on 127.0.0.1:{port} ({e.Message})", "engine_bridge");
                return;
            }
            Application.logMessageReceivedThreaded += OnLog;
            Application.quitting += Stop;          // in the editor: leaving play mode
            // keep running while the window (the editor) isn't focused: the client is another program
            Application.runInBackground = true;
            var go = new GameObject("DebugBridge") { hideFlags = HideFlags.HideAndDontSave };
            UnityEngine.Object.DontDestroyOnLoad(go);
            pump = go.AddComponent<Pump>();
            thread = new Thread(Listen) { IsBackground = true, Name = "DebugBridge" };
            thread.Start();
            ArchonLogger.Log($"DebugBridge: listening on 127.0.0.1:{port}", "engine_bridge");
#endif
        }

        public static void Stop()
        {
            if (listener == null) return;
            Application.logMessageReceivedThreaded -= OnLog;
            Application.quitting -= Stop;
            try { listener.Stop(); } catch (SocketException) { }
            listener = null;
            if (pump != null) UnityEngine.Object.Destroy(pump.gameObject);
            pump = null;
            foreach (var r in waiting) r.Fail("the bridge stopped");
            waiting.Clear();
            while (queue.TryDequeue(out var q)) q.Fail("the bridge stopped");
        }

        // ---- the listener thread: read lines, queue them, write the answers ----

        static void Listen()
        {
            var l = listener;
            while (l != null && listener == l)
            {
                TcpClient client;
                try { client = l.AcceptTcpClient(); }
                catch (Exception) { return; }      // stopped
                var t = new Thread(() => Serve(client)) { IsBackground = true, Name = "DebugBridge client" };
                t.Start();
            }
        }

        static void Serve(TcpClient client)
        {
            using (client)
            using (var stream = client.GetStream())
            using (var reader = new StreamReader(stream, new UTF8Encoding(false)))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" })
            {
                try
                {
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        line = line.Trim();
                        if (line.Length == 0) continue;
                        int space = line.IndexOf(' ');
                        var request = space < 0 ? new Request(line, "") : new Request(line.Substring(0, space), line.Substring(space + 1).Trim());
                        queue.Enqueue(request);
                        request.Done.Wait();
                        writer.WriteLine(Json(request.Ok, request.Text));
                    }
                }
                catch (IOException) { }            // the client went away
                catch (ObjectDisposedException) { }
            }
        }

        // ---- the main thread: run queued commands, time out the waiting ones ----

        sealed class Pump : MonoBehaviour
        {
            void Update() => RunQueued();
            void OnDestroy() { if (pump == this) pump = null; }
        }

        static void RunQueued()
        {
            if (!queue.IsEmpty) TimeOrNull()?.JoinNow(); // commands read and change game state
            while (queue.TryDequeue(out var r))
            {
                r.Started = Time.realtimeSinceStartup;
                if (!commands.TryGetValue(r.Command, out var entry))
                {
                    r.Fail($"unknown command '{r.Command}' (help lists them)");
                    continue;
                }
                try { entry.Handler(r); }
                catch (Exception e) { r.Fail($"{e.GetType().Name}: {e.Message}"); }
                if (!r.Answered) waiting.Add(r);
            }
            for (int i = waiting.Count - 1; i >= 0; i--)
            {
                var r = waiting[i];
                if (r.Answered) { waiting.RemoveAt(i); continue; }
                if (Time.realtimeSinceStartup - r.Started > Timeout) { r.Fail("timed out"); waiting.RemoveAt(i); }
            }
        }

        /// <summary>Run an action each frame until it returns true (a handler that answers later: advance).</summary>
        public static void Until(Request request, Func<bool> done)
        {
            if (pump == null) { request.Fail("the bridge is not running"); return; }
            pump.StartCoroutine(Wait(request, done));
        }

        static System.Collections.IEnumerator Wait(Request request, Func<bool> done)
        {
            while (!request.Answered)
            {
                if (!Core.Systems.SimulationThread.IsStateAvailable) { yield return null; continue; } // hours are out: ask in a frame that has the game state
                bool finished;
                try { finished = done(); }
                catch (Exception e) { request.Fail($"{e.GetType().Name}: {e.Message}"); yield break; }
                if (finished) yield break;
                yield return null;
            }
        }

        /// <summary>
        /// The game view to a PNG, read at the end of a frame. ScreenCapture.CaptureScreenshot isn't used: it is carried out
        /// later, by whichever editor view draws next, and logs an error (which may pause Play) when that one is small.
        /// </summary>
        static System.Collections.IEnumerator Screenshot(Request r, string path, float settle)
        {
#if UNITY_EDITOR
            // no frames run while the editor is paused: answer at once instead of leaving the caller waiting
            void OnPause(UnityEditor.PauseState state)
            {
                if (state == UnityEditor.PauseState.Paused && !r.Answered) r.Fail("no screenshot: Unity was paused (an error in the console?)");
            }
            UnityEditor.EditorApplication.pauseStateChanged += OnPause;
            try
            {
#endif
            // panels slide and fade in (UI transitions, a camera easing in): wait for them so the picture shows
            // the layout a click would hit
            float shootAt = Time.realtimeSinceStartup + settle;
            float until = shootAt + 10f;
            var endOfFrame = new WaitForEndOfFrame();
            while (!r.Answered)
            {
                yield return endOfFrame;
                if (r.Answered) yield break;
                if (Time.realtimeSinceStartup < shootAt) continue;
                var target = RenderTexture.active;
                if (target != null && (target.width < Screen.width || target.height < Screen.height))
                {
                    // another view's target: reading the screen from it would log an error
                    if (Time.realtimeSinceStartup > until) r.Fail($"no screenshot: the game view isn't drawn (target {target.width}x{target.height}, screen {Screen.width}x{Screen.height})");
                    continue;
                }
                var texture = ScreenCapture.CaptureScreenshotAsTexture();
                if (texture == null) { r.Fail("no screenshot: Unity gave no picture"); yield break; }
                try { File.WriteAllBytes(path, texture.EncodeToPNG()); r.Reply(path); }
                catch (Exception e) { r.Fail($"{e.GetType().Name}: {e.Message}"); }
                finally { UnityEngine.Object.Destroy(texture); }
            }
#if UNITY_EDITOR
            }
            finally { UnityEditor.EditorApplication.pauseStateChanged -= OnPause; }
#endif
        }

        // ---- built-in commands ----

        static void RegisterBuiltIns()
        {
            Register("help", "the commands", r =>
            {
                var names = new List<string>(commands.Keys);
                names.Sort(StringComparer.OrdinalIgnoreCase);
                var sb = new StringBuilder();
                foreach (string n in names) sb.Append(n).Append(" - ").Append(commands[n].Help).Append('\n');
                r.Reply(sb.ToString().TrimEnd());
            });
            Register("ping", "answers pong", r => r.Reply("pong"));
            Register("richtext", "richtext [on|off]: replies with the game's markup (rich text tags, icons, terms) or as plain text (the default)", r =>
            {
                if (r.Words.Length > 0) RichText = r.Words[0].Equals("on", StringComparison.OrdinalIgnoreCase);
                r.Reply(RichText ? "rich text" : "plain text");
            });
            Register("time", "the date, tick, speed and whether paused", r =>
            {
                var time = TimeOrNull();
                if (time == null) { r.Fail("no game running"); return; }
                r.Reply($"{time.GetFormattedDate()} tick {time.CurrentTick} speed {time.GameSpeed} {(time.IsPaused ? "paused" : "running")}"
                        + (time.IsPaused ? PauseReasons() : ""));
            });
            Register("pause", "pause time", r =>
            {
                var time = TimeOrNull();
                if (time == null) { r.Fail("no game running"); return; }
                time.PauseTime();
                r.Reply(time.GetFormattedDate());
            });
            Register("speed", "speed N: the time multiplier (0 pauses), and run", r =>
            {
                var time = TimeOrNull();
                if (time == null) { r.Fail("no game running"); return; }
                if (r.Words.Length == 0 || !int.TryParse(r.Words[0], out int speed)) { r.Fail("speed N"); return; }
                time.SetSpeed(speed);
                if (speed > 0) time.StartTime();
                r.Reply($"speed {time.GameSpeed}");
            });
            Register("simthread", "simthread [inline|blocking|window|free]: where the hours run (the time manager's thread mode), or set it", r =>
            {
                var time = TimeOrNull();
                if (time == null) { r.Fail("no game running"); return; }
                if (r.Words.Length > 0)
                {
                    if (!System.Enum.TryParse(r.Words[0], true, out Core.Systems.SimulationThreadMode mode)) { r.Fail("simthread [inline|blocking|window|free]"); return; }
                    time.ThreadMode = mode;
                }
                r.Reply(time.ThreadMode.ToString().ToLowerInvariant());
            });
            Register("advance", "advance N [hours] [xSPEED]: run N days (or hours) at top speed (default x" + AdvanceSpeed + "), then pause; answers when done, or early when the game pauses itself (an event), saying why", r =>
            {
                var time = TimeOrNull();
                if (time == null) { r.Fail("no game running"); return; }
                if (r.Words.Length == 0 || !int.TryParse(r.Words[0], out int n) || n <= 0) { r.Fail("advance N [hours]"); return; }
                bool hours = false;
                int advanceSpeed = AdvanceSpeed;
                for (int w = 1; w < r.Words.Length; w++)
                {
                    if (r.Words[w].StartsWith("hour", StringComparison.OrdinalIgnoreCase)) hours = true;
                    else if (r.Words[w].Length > 1 && (r.Words[w][0] == 'x' || r.Words[w][0] == 'X')
                             && int.TryParse(r.Words[w].Substring(1), out int sp) && sp > 0) advanceSpeed = sp;
                    else { r.Fail("advance N [hours] [xSPEED]"); return; }
                }
                ulong target = time.CurrentTick + (ulong)(hours ? n : n * 24);
                int speedBefore = time.GameSpeed;
                time.SetSpeed(advanceSpeed);
                time.StartTime();
                Until(r, () =>
                {
                    if (time.CurrentTick < target && time.IsPaused)
                    {
                        // the game stopped the clock itself (an event waiting for an answer): don't wait for a date
                        // that will never come; restore the speed so the next run goes as before
                        time.SetSpeed(speedBefore > 0 ? speedBefore : 1);
                        time.PauseTime();
                        ulong left = target - time.CurrentTick;
                        r.Reply($"{time.GetFormattedDate()} tick {time.CurrentTick}: stopped early, the game paused "
                                + $"({(hours ? left + " hours" : (left + 23) / 24 + " days")} short){PauseReasons()}");
                        return true;
                    }
                    if (time.CurrentTick < target) return false;
                    time.PauseTime();
                    time.SetSpeed(speedBefore > 0 ? speedBefore : 1);
                    time.PauseTime();
                    r.Reply($"{time.GetFormattedDate()} tick {time.CurrentTick}");
                    return true;
                });
            });
            Register("perf", "perf: how the game has run since the recording's last row (this game month at most): frame times, stutters, the simulation's hours, the dearest parts", r =>
            {
                var source = Core.Recording.PerformanceSource.Current;
                if (source == null) { r.Fail("nothing records performance"); return; }
                r.Reply(source.Summary());
            });
            Register("log", "log [N] [all|warnings|errors]: the log's last N lines (default 30 warnings and errors)", r =>
            {
                int n = 30;
                string which = "warnings";
                foreach (string w in r.Words)
                {
                    if (int.TryParse(w, out int k)) n = k;
                    else which = w.ToLowerInvariant();
                }
                var lines = new List<string>();
                lock (logLines)
                    foreach (var (type, text) in logLines)
                    {
                        bool error = type == "Error" || type == "Exception" || type == "Assert";
                        if (which == "errors" && !error) continue;
                        if (which == "warnings" && !error && type != "Warning") continue;
                        lines.Add($"[{type}] {text}");
                    }
                if (lines.Count > n) lines.RemoveRange(0, lines.Count - n);
                r.Reply(lines.Count == 0 ? "(nothing)" : string.Join("\n", lines));
            });
            Register("screenshot", "screenshot [path] [now]: the game view to a PNG (default Temp/bridge_screenshot.png), taken once panels opened just before have settled (" + SettleSeconds + " s; now: at once); answers with the path", r =>
            {
                var words = new List<string>(r.Words);
                bool now = words.Remove("now");
                string path = words.Count > 0 ? string.Join(" ", words) : Path.Combine(Application.dataPath, "..", "Temp", "bridge_screenshot.png");
                path = Path.GetFullPath(path);
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                if (File.Exists(path)) File.Delete(path);
                if (pump == null) { r.Fail("the bridge is not running"); return; }
                pump.StartCoroutine(Screenshot(r, path, now ? 0f : SettleSeconds));
            });
            Register("hover", "hover [FX FY | off]: the pointer at a screen fraction (0 0 = bottom left) instead of the mouse, for a screenshot of a tooltip: the tooltip layer's pointer, and a pointer move to the UI element there (links in its text, such as terms, open their own tooltip); off gives it back", r =>
            {
                var a = r.Args.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (a.Length == 0) { r.Reply(Utils.TooltipLayer.PointerOverride is Vector2 p ? $"pointer at {p.x / Screen.width:0.###} {p.y / Screen.height:0.###}" : "the mouse"); return; }
                if (a[0] == "off") { Utils.TooltipLayer.PointerOverride = null; DebugBridgeUiCommands.MovePointer(null); r.Reply("the mouse"); return; }
                if (a.Length < 2 || !float.TryParse(a[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float fx)
                    || !float.TryParse(a[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float fy))
                { r.Fail("hover FX FY | off"); return; }
                var at = new Vector2(fx * Screen.width, fy * Screen.height);
                Utils.TooltipLayer.PointerOverride = at;
                string over = DebugBridgeUiCommands.MovePointer(at);
                r.Reply(over != null ? $"pointer at {fx} {fy}, over {over}" : $"pointer at {fx} {fy}");
            });
            DebugBridgeMapCommands.Register();
            DebugBridgeUiCommands.Register();
        }

        /// <summary>Seconds a screenshot waits for UI transitions to end (screenshot ... now skips it).</summary>
        public static float SettleSeconds = 0.6f;

        /// <summary>The time multiplier advance runs at (the game sets its top speed).</summary>
        public static int AdvanceSpeed = 500;

        static Core.Systems.TimeManager TimeOrNull()
        {
            var engine = ArchonEngine.Instance;
            return engine != null && engine.GameState != null ? engine.GameState.Time : null;
        }

        static void OnLog(string text, string stack, LogType type)
        {
            lock (logLines)
            {
                logLines.Enqueue((type.ToString(), type == LogType.Exception ? text + "\n" + FirstLines(stack, 4) : text));
                while (logLines.Count > LogKeep) logLines.Dequeue();
            }
        }

        static string FirstLines(string s, int n)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var parts = s.Split('\n');
            return string.Join("\n", parts, 0, Math.Min(n, parts.Length)).TrimEnd();
        }

        static string Json(bool ok, string text)
        {
            var sb = new StringBuilder(text.Length + 24);
            sb.Append("{\"ok\":").Append(ok ? "true" : "false").Append(",\"text\":\"");
            foreach (char c in text)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            return sb.Append("\"}").ToString();
        }
    }
}
