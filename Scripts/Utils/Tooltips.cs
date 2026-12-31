using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using UnityEngine;
using UnityEngine.UIElements;
using UnityEngine.UIElements.Experimental;

namespace Utils
{
    /// <summary>
    /// ENGINE: tooltips for runtime UI Toolkit panels. UI Toolkit shows an element's <c>tooltip</c> only in Editor
    /// windows, so runtime UI needs its own. A <see cref="TooltipLayer"/> draws them; this class says what to draw.
    ///
    /// The text under the pointer comes from the nearest element (the picked one, then its parents) that has either
    /// - a text function set with <see cref="Set"/> (worked out when the tooltip shows; live ones again while it
    ///   stays up), or
    /// - a plain <c>tooltip</c> string (UXML <c>tooltip="..."</c> or <c>element.tooltip = ...</c>).
    /// Elements are found by picking, so only elements with <c>picking-mode="Position"</c> (the default) and their
    /// parents can show one. When the pointer is over no UI at all, <see cref="WorldText"/> may give one (the map).
    ///
    /// GAME policy plugs in through <see cref="Format"/> (its text markup to rich text), <see cref="Icon"/> (inline
    /// images) and <see cref="WorldText"/>; the look is the game's stylesheet, passed to <see cref="TooltipLayer.Create"/>.
    ///
    /// Pictures: formatted text may hold <see cref="IconStart"/> name <see cref="IconEnd"/>; the layer draws
    /// <see cref="Icon"/>(name) there at the texture's size, in the line (meters, bars). Icons the size of the text
    /// are <see cref="TextIcons"/> sprites inside the text itself, the same in tooltips and labels
    /// (<see cref="TextTokens"/>: {icon:NAME}; set <see cref="Format"/> to <see cref="TextTokens.Expand"/>).
    ///
    /// Terms (nested tooltips): {term:ID} in the text is an underlined link. A tooltip whose text holds one locks after
    /// <see cref="TooltipLayer.LockDelay"/> (a bar fills across its top; a middle click locks at once): it stays while
    /// the pointer moves onto it, and hovering a term there opens the term's own tooltip beside it, which can lock and
    /// nest again. Leaving them all (past <see cref="TooltipLayer.LeaveGrace"/>) or clicking elsewhere closes them.
    ///
    /// More: what follows <see cref="MoreMark"/> in a tooltip's text (before formatting) shows only once the pointer
    /// has stayed <see cref="TooltipLayer.MoreDelay"/> on the element, or rested over the world: extra detail and
    /// hints that would crowd the tooltip at a glance. The line break before the mark is dropped with it.
    /// </summary>
    public static class Tooltips
    {
        sealed class Entry
        {
            public Func<string> Text;
            public bool Live;
        }

        static readonly ConditionalWeakTable<VisualElement, Entry> entries = new ConditionalWeakTable<VisualElement, Entry>();

        /// <summary>Turns a tooltip's text into the label's rich text (the game's markup). Null: shown as is.</summary>
        public static Func<string, string> Format;

        /// <summary>Marks an inline icon in formatted text: IconStart, the icon's name, IconEnd.</summary>
        public const char IconStart = '\uE000', IconEnd = '\uE001';

        /// <summary>Marks where a tooltip's delayed part starts (raw text, see the class notes).</summary>
        public const char MoreMark = '\uE002';

        /// <summary>Starts a heading line in formatted text: the line's row gets the class "archon-tooltip-head" and its
        /// text runs go through <see cref="HeadRun"/> (a game sets a heading font there, say, over a prose body).</summary>
        public const char HeadMark = '\uE003';

        /// <summary>Styles each text run of a heading line (<see cref="HeadMark"/>); null: styled by USS alone.</summary>
        public static Action<Label> HeadRun;

        /// <summary>Called with each tooltip box as it is made (the first, then one per nested depth), for looks a
        /// style sheet can't give (a sprite loaded at runtime). Set it before <see cref="TooltipLayer.Create"/>.</summary>
        public static Action<VisualElement> BoxMade;

        /// <summary>The texture of an inline icon by name (null: left out).</summary>
        public static Func<string, Texture2D> Icon;

        /// <summary>The size an inline icon is drawn at, in panel pixels, by name and texture (null, or a zero size:
        /// the texture's own).</summary>
        public static Func<string, Texture2D, Vector2> IconSize;

        /// <summary>The marked form of an icon, for Format to put in the text.</summary>
        public static string IconMark(string name) => IconStart + name + IconEnd;

        /// <summary>The tooltip when the pointer is over no UI: given the pointer's screen position (pixels, origin
        /// bottom left, as Input.mousePosition), the text, or null/empty for none. Shown after the layer's world delay
        /// and worked out again as the pointer moves (it follows the pointer) and while it stays up.</summary>
        public static Func<Vector2, string> WorldText;

        /// <summary>The GAME says whether tooltip text may be worked out this frame (text functions read game
        /// state; a game whose simulation runs on its own thread says no while it runs). A tooltip already shown
        /// stays as it is meanwhile. Unset: always.</summary>
        public static Func<bool> MayReadNow;
        internal static bool MayRead => MayReadNow == null || MayReadNow();

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset()
        {
            Format = null;
            BoxMade = null;
            Icon = null;
            IconSize = null;
            WorldText = null;
        }

        /// <summary>Give the element a tooltip worked out when it shows (TEXT returns null or "" for none). A LIVE one
        /// is worked out again while it stays up, for figures that change; otherwise once per showing.</summary>
        public static void Set(VisualElement element, Func<string> text, bool live = false)
        {
            if (element == null) return;
            entries.Remove(element);
            if (text != null) entries.Add(element, new Entry { Text = text, Live = live });
        }

        /// <summary>Take the element's text function off (its plain tooltip string stays).</summary>
        public static void Clear(VisualElement element)
        {
            if (element != null) entries.Remove(element);
        }

        /// <summary>The element from PICKED up that owns a tooltip, and its text function (null for a plain string).</summary>
        internal static VisualElement Owner(VisualElement picked, out Func<string> text, out bool live)
        {
            for (var e = picked; e != null; e = e.parent)
            {
                if (entries.TryGetValue(e, out var entry)) { text = entry.Text; live = entry.Live; return e; }
                if (!string.IsNullOrEmpty(e.tooltip)) { text = null; live = true; return e; }  // re-read: cheap, may change
            }
            text = null;
            live = false;
            return null;
        }
    }


    /// <summary>
    /// ENGINE: draws <see cref="Tooltips"/> on top of a runtime panel: boxes in its own UI document, sorted over
    /// the others that share the panel settings (documents with the same PanelSettings share one panel, so one layer
    /// serves them all; a game with several PanelSettings makes a layer for each).
    ///
    /// Behaviour: the tooltip shows after <see cref="Delay"/> of hovering (moving on to another tooltip while one is
    /// up shows the next at once), follows the pointer, flips to the pointer's other side at the panel's edges, and
    /// hides while a mouse button is held (a middle click on one with terms locks it instead). Delays and refreshes are presentation throttles, so they
    /// run in real time.
    ///
    /// Nested tooltips (terms): a tooltip whose text holds term links (<see cref="TextTokens"/> {term:..}) locks after
    /// <see cref="LockDelay"/> (a thin bar, class "archon-tooltip-lock", fills across its top meanwhile; a middle click
    /// locks at once). A locked tooltip stays where it is and can be pointed at; hovering a term in it opens the
    /// term's tooltip beside the pointer after <see cref="TermDelay"/>, which may lock in turn, and so on. Moving off a
    /// box closes the boxes opened from it; moving off every box (and the element that owns the first) for
    /// <see cref="LeaveGrace"/> closes them all. A left or right click outside them closes them too.
    ///
    /// Structure: <see cref="Box"/> (class "archon-tooltip" and the game's: the background, padding, width and the
    /// inherited font) holds <see cref="Label"/> for one line of plain text, else a row per line ("archon-tooltip-row")
    /// of text runs ("archon-tooltip-text") and images ("archon-tooltip-icon"), a run's open colour tags carried over
    /// an icon. A line per row lets the game's stylesheet set the line spacing (UI Toolkit has no line height): the
    /// runs' vertical margins. Without a stylesheet runs and rows have no margins. Nested boxes are built the same way
    /// and also have the class "archon-tooltip-nested".
    /// </summary>
    public sealed class TooltipLayer : MonoBehaviour
    {
        /// <summary>Seconds of hovering a UI element before its tooltip shows.</summary>
        public float Delay = 0.2f;
        /// <summary>Seconds over the world (no UI) before <see cref="Tooltips.WorldText"/> shows; it then follows
        /// the pointer, worked out again where it moves.</summary>
        public float WorldDelay = 0.5f;
        /// <summary>Seconds on an element, or resting over the world, before a tooltip's part after
        /// <see cref="Tooltips.MoreMark"/> shows.</summary>
        public float MoreDelay = 1f;
        /// <summary>Seconds a tooltip with term links stays up before it locks (can be pointed at).</summary>
        public float LockDelay = 0.9f;
        /// <summary>Seconds on a term in a locked tooltip before its own tooltip opens.</summary>
        public float TermDelay = 0.12f;
        /// <summary>Seconds the pointer may be off every locked box before they all close.</summary>
        public float LeaveGrace = 0.3f;
        /// <summary>Test aid: the pointer's screen position used instead of the mouse's (null: the mouse).</summary>
        public static Vector2? PointerOverride;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetOverride() => PointerOverride = null;
        /// <summary>How often a live tooltip (and the world one) is worked out again while it stays up.</summary>
        public float RefreshSeconds = 0.25f;
        /// <summary>The tooltip's corner from the pointer, in panel pixels.</summary>
        public Vector2 Offset = new Vector2(18f, 18f);
        /// <summary>A tooltip that opens upwards clears an element up to this tall, by ClearGap (panel pixels).</summary>
        public float ClearHeight = 64f, ClearGap = 6f;
        /// <summary>How far the pointer may move over the world and still count as resting (for the delayed part).</summary>
        public float WorldMoveTolerance = 4f;

        /// <summary>The layer's root (full screen, never picked): for the game's font and stylesheets.</summary>
        public VisualElement Root { get; private set; }
        /// <summary>The first tooltip's box (class "archon-tooltip" and the game's class).</summary>
        public VisualElement Box => levels.Count > 0 ? levels[0].Box : null;
        /// <summary>The first tooltip's text without icons (class "archon-tooltip-text").</summary>
        public Label Label => levels.Count > 0 ? levels[0].Label : null;

        /// <summary>True while a tooltip is locked (the game may keep its own hover reactions quiet).</summary>
        public bool IsLocked => levels.Count > 0 && levels[0].Shown && levels[0].Locked;

        /// <summary>One box: the first tooltip (level 0) or a term's, opened from the level under it.</summary>
        sealed class Level
        {
            public int Index;
            public VisualElement Box, Rows, Bar;
            public Label Label;
            public bool Shown, Locked, HasLinks;
            public string Text;               // the formatted text shown
            public string Term;               // a nested box: the term it explains
            public float ShownAt;
            public int RevealFrame = -1;
            public Vector2 Anchor;            // a nested box: the pointer where it was opened
            public string HoverLink;          // a term link under the pointer in this box (locked boxes only)
            public float HoverStart;
        }

        readonly List<Level> levels = new List<Level>();
        bool plainStyle;              // no game stylesheet: runs get no margins inline
        string cls;

        UIDocument document;
        VisualElement owner;          // the element whose tooltip is up or waiting (null: none, or the world's)
        Func<string> ownerText;
        bool ownerLive, world;
        float hoverStart, nextRefresh, lastInside;
        Vector2 worldAnchor, worldLast;
        float moreStart;              // when the pointer came to rest on what the tooltip shows (for the delayed part)
        string raw;                   // the text last given to Show, before cutting and formatting
        bool moreHidden;              // raw has a delayed part not shown yet

        /// <summary>Make the layer: a UI document on SETTINGS at SORTING order (over every other screen). STYLE and
        /// CLASS are the game's look for the label; without a stylesheet a plain dark box is used.</summary>
        public static TooltipLayer Create(PanelSettings settings, int sorting, StyleSheet style = null, string cls = null)
        {
            var go = new GameObject("TooltipLayer");
            DontDestroyOnLoad(go);
            var layer = go.AddComponent<TooltipLayer>();
            layer.document = go.AddComponent<UIDocument>();
            layer.document.panelSettings = settings;
            layer.document.sortingOrder = sorting;
            layer.Build(style, cls);
            return layer;
        }

        void Build(StyleSheet style, string cls)
        {
            Root = document.rootVisualElement;
            Root.pickingMode = PickingMode.Ignore;
            Root.style.position = Position.Absolute;
            Root.style.left = 0; Root.style.top = 0; Root.style.right = 0; Root.style.bottom = 0;
            if (style != null) Root.styleSheets.Add(style);
            plainStyle = style == null;
            this.cls = cls;
            NewLevel();
        }

        Level NewLevel()
        {
            var l = new Level { Index = levels.Count };
            l.Box = new VisualElement { pickingMode = PickingMode.Ignore };
            l.Box.AddToClassList("archon-tooltip");
            if (l.Index > 0) l.Box.AddToClassList("archon-tooltip-nested");
            if (!string.IsNullOrEmpty(cls)) l.Box.AddToClassList(cls);
            l.Box.style.position = Position.Absolute;
            if (plainStyle)
            {
                l.Box.style.maxWidth = 380;
                l.Box.style.paddingLeft = l.Box.style.paddingRight = 9;
                l.Box.style.paddingTop = l.Box.style.paddingBottom = 6;
                l.Box.style.backgroundColor = new Color(0.06f, 0.06f, 0.055f, 0.95f);
                l.Box.style.borderLeftWidth = l.Box.style.borderRightWidth = l.Box.style.borderTopWidth = l.Box.style.borderBottomWidth = 1;
                var border = new Color(0.43f, 0.39f, 0.31f);
                l.Box.style.borderLeftColor = l.Box.style.borderRightColor = l.Box.style.borderTopColor = l.Box.style.borderBottomColor = border;
                l.Box.style.color = new Color(0.95f, 0.94f, 0.9f);
                l.Box.style.fontSize = 14;
                l.Box.style.whiteSpace = WhiteSpace.Normal;
            }
            l.Label = TextRun("");
            l.Box.Add(l.Label);
            l.Rows = new VisualElement { pickingMode = PickingMode.Ignore };
            l.Rows.style.display = DisplayStyle.None;
            l.Box.Add(l.Rows);
            // the lock bar: fills across the top while a tooltip with terms waits to lock
            l.Bar = new VisualElement { pickingMode = PickingMode.Ignore };
            l.Bar.AddToClassList("archon-tooltip-lock");
            l.Bar.style.position = Position.Absolute;
            l.Bar.style.left = 0; l.Bar.style.top = 0; l.Bar.style.height = 2;
            if (plainStyle) l.Bar.style.backgroundColor = new Color(0.89f, 0.76f, 0.48f);
            l.Bar.style.width = Length.Percent(0);
            l.Bar.style.display = DisplayStyle.None;
            l.Box.Add(l.Bar);
            l.Box.style.display = DisplayStyle.None;
            Tooltips.BoxMade?.Invoke(l.Box);
            Root.Add(l.Box);
            levels.Add(l);
            return l;
        }

        Level First => levels[0];

        void Update()
        {
            var panel = Root?.panel;
            if (panel == null) return;
            Vector2 mouse = PointerOverride ?? (Vector2)Input.mousePosition;
            bool inside = mouse.x >= 0 && mouse.y >= 0 && mouse.x < Screen.width && mouse.y < Screen.height;
            bool pressed = PointerOverride == null && (Input.GetMouseButton(0) || Input.GetMouseButton(1));
            Vector2 at = RuntimePanelUtils.ScreenToPanel(panel, new Vector2(mouse.x, Screen.height - mouse.y));
            var picked = inside ? panel.Pick(at) : null;
            float now = Time.unscaledTime;

            // a middle click locks the topmost box at once, when it holds terms; otherwise the button hides the tooltip
            // like the others (a map is dragged with it)
            if (PointerOverride == null && Input.GetMouseButtonDown(2))
            {
                var top = Top();
                if (top != null && !top.Locked && top.HasLinks) Lock(top);
            }

            if (First.Shown && First.Locked)
            {
                Nested(picked, at, now, pressed);
                return;
            }
            if (!inside || pressed || PointerOverride == null && Input.GetMouseButton(2))
            {
                Hide();
                owner = null; world = false;
                return;
            }

            if (picked != null)
            {
                var found = Tooltips.Owner(picked, out var fn, out bool live);
                if (found != owner || world)
                {
                    // a new element: wait for the delay, unless a tooltip is already up (then show the next at once)
                    bool wasShown = First.Shown && !world;
                    owner = found; ownerText = fn; ownerLive = live; world = false;
                    hoverStart = wasShown ? now - Delay : now;
                    moreStart = now;
                    Hide();
                }
                if (owner == null || now - hoverStart < Delay) return;
                if (!Tooltips.MayRead) return;
                if (!First.Shown || (ownerLive && now >= nextRefresh))
                {
                    Show(ownerText != null ? ownerText() : owner.tooltip);
                    nextRefresh = now + RefreshSeconds;
                }
            }
            else
            {
                // over the world (no UI): the game's world tooltip, following the pointer
                if (!world)
                {
                    Hide();
                    owner = null; world = true;
                    worldAnchor = worldLast = mouse;
                    hoverStart = moreStart = now;
                }
                else if ((mouse - worldAnchor).sqrMagnitude > WorldMoveTolerance * WorldMoveTolerance)
                {
                    worldAnchor = mouse;   // moving: the delayed part waits until the pointer rests again
                    moreStart = now;
                }
                if (Tooltips.WorldText == null || now - hoverStart < WorldDelay || !Tooltips.MayRead) return;
                if (!First.Shown || now >= nextRefresh || mouse != worldLast)
                {
                    worldLast = mouse;
                    Show(Tooltips.WorldText(mouse));
                    nextRefresh = now + RefreshSeconds;
                }
            }
            if (First.Shown && moreHidden && now - moreStart >= MoreDelay) Show(raw);
            if (First.Shown)
            {
                Place(First, at);
                LockProgress(First, now);
            }
        }

        // ---- locked and nested boxes ------------------------------------------------------------------------

        Level Top()
        {
            for (int i = levels.Count - 1; i >= 0; i--) if (levels[i].Shown) return levels[i];
            return null;
        }

        /// <summary>The deepest shown box the picked element is in, or -1.</summary>
        int LevelUnder(VisualElement picked)
        {
            for (var e = picked; e != null; e = e.parent)
                for (int i = levels.Count - 1; i >= 0; i--)
                    if (levels[i].Shown && levels[i].Box == e) return i;
            return -1;
        }

        void Nested(VisualElement picked, Vector2 at, float now, bool pressed)
        {
            int over = LevelUnder(picked);
            if (pressed && over < 0) { Hide(); owner = null; world = false; return; }
            if (over >= 0)
            {
                lastInside = now;
                var l = levels[over];
                // boxes opened from deeper than this one close; the one opened from this box stays while its term is hovered
                for (int k = levels.Count - 1; k > over; k--)
                {
                    if (!levels[k].Shown) continue;
                    bool keep = k == over + 1 && l.HoverLink != null && levels[k].Term == l.HoverLink;
                    if (!keep) Close(k);
                }
                // a term hovered long enough opens its own box
                if (l.Locked && l.HoverLink != null && now - l.HoverStart >= TermDelay
                    && (over + 1 >= levels.Count || !levels[over + 1].Shown) && Tooltips.MayRead)
                    OpenTerm(over + 1, l.HoverLink, at);
            }
            else if (picked != null && !world && owner != null && Tooltips.Owner(picked, out _, out _) == owner)
            {
                lastInside = now;     // back on the element that owns the first box: it stays, the rest close
                for (int k = levels.Count - 1; k > 0; k--) if (levels[k].Shown) Close(k);
            }
            else if (now - lastInside > LeaveGrace)
            {
                Hide();
                owner = null; world = false;
                return;
            }
            for (int k = 1; k < levels.Count; k++)
                if (levels[k].Shown)
                {
                    LockProgress(levels[k], now);
                    if (!levels[k].Locked || levels[k].Box.style.visibility == Visibility.Hidden) Place(levels[k], levels[k].Anchor);
                }
        }

        void OpenTerm(int index, string term, Vector2 anchor)
        {
            string text = TextTokens.TermText(term);
            if (string.IsNullOrEmpty(text)) return;
            while (levels.Count <= index) NewLevel();
            var l = levels[index];
            l.Term = term;
            l.Anchor = anchor;
            ShowLevel(l, Tooltips.Format != null ? Tooltips.Format(text) : text);
        }

        void Lock(Level l)
        {
            l.Locked = true;
            l.Bar.style.width = Length.Percent(100);
            SetPicking(l, true);
            if (l.Index == 0) lastInside = Time.unscaledTime;
        }

        void LockProgress(Level l, float now)
        {
            if (l.Locked || !l.HasLinks) return;
            float t = Mathf.Clamp01((now - l.ShownAt) / Mathf.Max(0.01f, LockDelay));
            l.Bar.style.width = Length.Percent(t * 100f);
            if (t >= 1f) Lock(l);
        }

        /// <summary>A locked box is picked (it can be pointed at and its terms hovered); otherwise it lets the pointer
        /// through to what is under it.</summary>
        static void SetPicking(Level l, bool on)
        {
            var mode = on ? PickingMode.Position : PickingMode.Ignore;
            l.Box.pickingMode = mode;
            l.Box.Query<Label>().ForEach(x => x.pickingMode = mode);
        }

        void Close(int index)
        {
            var l = levels[index];
            if (!l.Shown) return;
            l.Shown = false;
            l.Locked = false;
            l.Text = null;
            l.HoverLink = null;
            l.Term = null;
            SetPicking(l, false);
            l.Bar.style.display = DisplayStyle.None;
            l.Box.style.display = DisplayStyle.None;
        }

        // ---- the first box --------------------------------------------------------------------------------------

        void Show(string given)
        {
            if (string.IsNullOrEmpty(given)) { Hide(); return; }
            raw = given;
            int more = given.IndexOf(Tooltips.MoreMark);
            moreHidden = more >= 0 && Time.unscaledTime - moreStart < MoreDelay;
            if (more >= 0)
                given = moreHidden ? given.Substring(0, more).TrimEnd('\n') : given.Remove(more, 1);
            string formatted = Tooltips.Format != null ? Tooltips.Format(given) : given;
            ShowLevel(First, formatted);
        }

        void ShowLevel(Level l, string formatted)
        {
            if (!l.Shown)
            {
                l.Shown = true;
                l.Locked = false;
                l.ShownAt = Time.unscaledTime;
                l.Box.style.display = DisplayStyle.Flex;
                l.Box.style.visibility = Visibility.Hidden;     // until laid out, so it never shows at the wrong place
                l.RevealFrame = Time.frameCount + 1;
            }
            if (formatted != l.Text)
            {
                l.Text = formatted;
                SetText(l, formatted);
                l.HasLinks = TextTokens.HasTermLinks(formatted);
                l.Bar.style.display = l.HasLinks ? DisplayStyle.Flex : DisplayStyle.None;
                if (!l.Locked) l.Bar.style.width = Length.Percent(0);
                if (l.Locked) SetPicking(l, true);
                if (l.Box.style.visibility == Visibility.Hidden) l.RevealFrame = Time.frameCount + 1;
            }
            l.Box.BringToFront();
        }

        void Hide()
        {
            for (int k = levels.Count - 1; k >= 0; k--) Close(k);
            raw = null;
            moreHidden = false;
        }

        // ---- inline icons -----------------------------------------------------------------------------------

        void SetText(Level l, string formatted)
        {
            // Every text as rows of runs: a lone label in the absolutely placed box is measured at its full width and
            // runs out past the box's max-width instead of wrapping; a run in a row shrinks to the box and wraps. The
            // plain label stays for the default style's one-liners (no style sheet: no max-width to wrap at).
            bool icons = !plainStyle || formatted.IndexOf(Tooltips.IconStart) >= 0 || formatted.IndexOf('\n') >= 0
                         || formatted.IndexOf(Tooltips.HeadMark) >= 0;
            l.Label.style.display = icons ? DisplayStyle.None : DisplayStyle.Flex;
            l.Rows.style.display = icons ? DisplayStyle.Flex : DisplayStyle.None;
            if (!icons) { l.Label.text = formatted; return; }
            l.Label.text = "";
            l.Rows.Clear();
            var open = new List<string>();   // colour tags open where a run starts
            foreach (string given in formatted.Split('\n'))
            {
                string line = given;
                int mark = line.IndexOf(Tooltips.HeadMark);   // anywhere in the line (a colour tag may come first)
                bool head = mark >= 0;
                if (head) line = line.Remove(mark, 1);
                var row = new VisualElement { pickingMode = PickingMode.Ignore };
                row.style.flexDirection = FlexDirection.Row;
                row.style.flexWrap = Wrap.NoWrap;   // a long run wraps inside itself, beside the icon before it
                row.style.alignItems = Align.FlexStart;   // an icon stays on the first line of a wrapped run
                row.AddToClassList("archon-tooltip-row");
                if (head) row.AddToClassList("archon-tooltip-head");
                if (head && l.Rows.childCount == 0 && formatted.IndexOf('\n') >= 0) row.AddToClassList("archon-tooltip-title");   // over the rest
                int at = 0;
                while (at <= line.Length)
                {
                    int start = line.IndexOf(Tooltips.IconStart, at);
                    int end = start >= 0 ? line.IndexOf(Tooltips.IconEnd, start + 1) : -1;
                    if (start < 0 || end < 0) { AddRun(l, row, line.Substring(at), open); break; }
                    AddRun(l, row, line.Substring(at, start - at), open);
                    AddIcon(l, row, line.Substring(start + 1, end - start - 1));
                    at = end + 1;
                }
                if (row.childCount == 0) AddRun(l, row, " ", open);   // an empty line keeps its height
                if (head && Tooltips.HeadRun != null)
                    foreach (var child in row.Children()) if (child is Label run) Tooltips.HeadRun(run);
                l.Rows.Add(row);
            }
        }

        Label TextRun(string text)
        {
            var label = new Label(text) { pickingMode = PickingMode.Ignore, enableRichText = true };
            label.AddToClassList("archon-tooltip-text");
            if (plainStyle) Zero(label);
            return label;
        }

        static void Zero(VisualElement e)
        {
            e.style.marginLeft = e.style.marginRight = e.style.marginTop = e.style.marginBottom = 0;
            e.style.paddingLeft = e.style.paddingRight = e.style.paddingTop = e.style.paddingBottom = 0;
        }

        // a run of rich text, opening the colour tags still open before it and noting those it leaves open
        void AddRun(Level l, VisualElement row, string run, List<string> open)
        {
            if (run.Length == 0) return;
            string prefix = string.Concat(open);
            Track(run, open);
            // a label drops the spaces at its ends: keep them (indents, the gap before an icon) as no-break spaces
            int lead = 0, trail = 0;
            while (lead < run.Length && run[lead] == ' ') lead++;
            while (trail < run.Length - lead && run[run.Length - 1 - trail] == ' ') trail++;
            if (lead > 0 || trail > 0)
                run = new string(' ', lead) + run.Substring(lead, run.Length - lead - trail) + new string(' ', trail);
            var label = TextRun(prefix + run);
            label.style.flexShrink = 1;
            label.style.minWidth = 0;
            label.style.whiteSpace = WhiteSpace.Normal;
            // a run that shrinks beside an icon is measured one line tall at its full width; once laid out, measure it
            // at the width it got and grow it to fit, so its wrapped lines push the next row down instead of over it
            label.RegisterCallback<GeometryChangedEvent>(_ => FitWrapped(label));
            if (run.IndexOf("<link=", StringComparison.Ordinal) >= 0)
            {
                // a term: hovered in a locked box, it opens its own tooltip (Nested)
                label.RegisterCallback<PointerOverLinkTagEvent>(e =>
                {
                    string term = TextTokens.TermOf(e.linkID);
                    if (term == null) return;
                    l.HoverLink = term;
                    l.HoverStart = Time.unscaledTime;
                });
                label.RegisterCallback<PointerOutLinkTagEvent>(_ => l.HoverLink = null);
                label.RegisterCallback<PointerLeaveEvent>(_ => l.HoverLink = null);
            }
            row.Add(label);
        }

        static void FitWrapped(Label label)
        {
            float width = label.contentRect.width;
            if (width <= 0f || string.IsNullOrEmpty(label.text)) return;
            // a pixel to spare: the width is the text's own rounded, and a hair too little would count a second line
            float need = label.MeasureTextSize(label.text, width + 1f, VisualElement.MeasureMode.Exactly,
                                               0f, VisualElement.MeasureMode.Undefined).y;
            if (need <= label.contentRect.height + 0.5f) return;
            var s = label.resolvedStyle;
            label.style.minHeight = need + s.paddingTop + s.paddingBottom + s.borderTopWidth + s.borderBottomWidth;
        }

        static void Track(string run, List<string> open)
        {
            for (int i = run.IndexOf('<'); i >= 0; i = run.IndexOf('<', i + 1))
            {
                if (string.CompareOrdinal(run, i, "</color>", 0, 8) == 0) { if (open.Count > 0) open.RemoveAt(open.Count - 1); }
                else if (string.CompareOrdinal(run, i, "<color=", 0, 7) == 0)
                {
                    int close = run.IndexOf('>', i);
                    if (close > i) open.Add(run.Substring(i, close - i + 1));
                }
            }
        }

        void AddIcon(Level l, VisualElement row, string name)
        {
            var tex = Tooltips.Icon?.Invoke(name);
            if (tex == null) return;
            var icon = new VisualElement { pickingMode = PickingMode.Ignore };
            icon.style.backgroundImage = new StyleBackground(tex);
            Vector2 size = Tooltips.IconSize?.Invoke(name, tex) ?? Vector2.zero;
            if (size.x <= 0f || size.y <= 0f) size = new Vector2(tex.width, tex.height);
            icon.style.width = size.x;
            icon.style.height = size.y;
            icon.style.flexShrink = 0;
            icon.AddToClassList("archon-tooltip-icon");
            // taller than the text: overlap the lines around rather than push them apart; smaller: centred on the line
            float font = l.Box.resolvedStyle.fontSize;
            float over = Mathf.Max(0f, size.y - font) / 2f;
            icon.style.marginTop = icon.style.marginBottom = -Mathf.Floor(over);
            if (size.y < font) icon.style.alignSelf = Align.Center;
            row.Add(icon);
        }

        void Place(Level l, Vector2 at)
        {
            Rect area = Root.layout;
            Vector2 size = l.Box.layout.size;
            if (float.IsNaN(size.x) || float.IsNaN(area.width)) return;
            float x = at.x + Offset.x, y = at.y + Offset.y;
            if (x + size.x > area.width) x = at.x - size.x - 4f;     // no room on the right: the pointer's left
            if (y + size.y > area.height)                            // no room below: above the pointer
            {
                float top = at.y;
                // and above a small element (a button in a row at the screen's edge), so its neighbours stay in view
                if (l.Index == 0 && owner != null && owner.worldBound.height <= ClearHeight) top = Mathf.Min(top, owner.worldBound.yMin - ClearGap);
                y = top - size.y - 4f;
            }
            l.Box.style.left = Mathf.Max(0f, x);
            l.Box.style.top = Mathf.Max(0f, y);
            if (Time.frameCount >= l.RevealFrame) l.Box.style.visibility = Visibility.Visible;
        }
    }
}
