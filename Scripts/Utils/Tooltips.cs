using System;
using System.Runtime.CompilerServices;
using UnityEngine;
using UnityEngine.UIElements;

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
    /// Inline icons: formatted text may hold <see cref="IconStart"/> name <see cref="IconEnd"/>; the layer draws
    /// <see cref="Icon"/>(name) there at the texture's size, in the line (text without icons is one label).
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
    /// ENGINE: draws <see cref="Tooltips"/> on top of a runtime panel: one box in its own UI document, sorted over
    /// the others that share the panel settings (documents with the same PanelSettings share one panel, so one layer
    /// serves them all; a game with several PanelSettings makes a layer for each).
    ///
    /// Behaviour: the tooltip shows after <see cref="Delay"/> of hovering (moving on to another tooltip while one is
    /// up shows the next at once), follows the pointer, flips to the pointer's other side at the panel's edges, and
    /// hides while a mouse button is held. Delays and refreshes are presentation throttles, so they run in real time.
    ///
    /// Structure: <see cref="Box"/> (class "archon-tooltip" and the game's: the background, padding, width and the
    /// inherited font) holds <see cref="Label"/> for one line of plain text, else a row per line ("archon-tooltip-row")
    /// of text runs ("archon-tooltip-text") and images ("archon-tooltip-icon"), a run's open colour tags carried over
    /// an icon. A line per row lets the game's stylesheet set the line spacing (UI Toolkit has no line height): the
    /// runs' vertical margins. Without a stylesheet runs and rows have no margins.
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
        /// <summary>Test aid: the pointer's screen position used instead of the mouse's (null: the mouse).</summary>
        public static Vector2? PointerOverride;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetOverride() => PointerOverride = null;
        /// <summary>How often a live tooltip (and the world one) is worked out again while it stays up.</summary>
        public float RefreshSeconds = 0.25f;
        /// <summary>The tooltip's corner from the pointer, in panel pixels.</summary>
        public Vector2 Offset = new Vector2(18f, 18f);
        /// <summary>How far the pointer may move over the world and still count as resting (for the delayed part).</summary>
        public float WorldMoveTolerance = 4f;

        /// <summary>The layer's root (full screen, never picked): for the game's font and stylesheets.</summary>
        public VisualElement Root { get; private set; }
        /// <summary>The tooltip's box (class "archon-tooltip" and the game's class).</summary>
        public VisualElement Box { get; private set; }
        /// <summary>The text of a tooltip without icons (class "archon-tooltip-text").</summary>
        public Label Label { get; private set; }

        VisualElement rows;           // the lines of a tooltip with icons or several lines
        bool plainStyle;              // no game stylesheet: runs get no margins inline

        UIDocument document;
        VisualElement owner;          // the element whose tooltip is up or waiting (null: none, or the world's)
        Func<string> ownerText;
        bool ownerLive, world, shown;
        float hoverStart, nextRefresh;
        Vector2 worldAnchor, worldLast;
        float moreStart;              // when the pointer came to rest on what the tooltip shows (for the delayed part)
        string raw;                   // the text last given to Show, before cutting and formatting
        bool moreHidden;              // raw has a delayed part not shown yet
        string text;
        int revealFrame = -1;         // the label shows from this frame on, once laid out at its new size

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

            Box = new VisualElement { pickingMode = PickingMode.Ignore };
            Box.AddToClassList("archon-tooltip");
            if (!string.IsNullOrEmpty(cls)) Box.AddToClassList(cls);
            Box.style.position = Position.Absolute;
            if (style == null)
            {
                Box.style.maxWidth = 380;
                Box.style.paddingLeft = Box.style.paddingRight = 9;
                Box.style.paddingTop = Box.style.paddingBottom = 6;
                Box.style.backgroundColor = new Color(0.06f, 0.06f, 0.055f, 0.95f);
                Box.style.borderLeftWidth = Box.style.borderRightWidth = Box.style.borderTopWidth = Box.style.borderBottomWidth = 1;
                var border = new Color(0.43f, 0.39f, 0.31f);
                Box.style.borderLeftColor = Box.style.borderRightColor = Box.style.borderTopColor = Box.style.borderBottomColor = border;
                Box.style.color = new Color(0.95f, 0.94f, 0.9f);
                Box.style.fontSize = 14;
                Box.style.whiteSpace = WhiteSpace.Normal;
            }
            Label = TextRun("");
            plainStyle = style == null;
            if (plainStyle) Zero(Label);
            Box.Add(Label);
            rows = new VisualElement { pickingMode = PickingMode.Ignore };
            rows.style.display = DisplayStyle.None;
            Box.Add(rows);
            Box.style.display = DisplayStyle.None;
            Root.Add(Box);
        }

        void Update()
        {
            var panel = Root?.panel;
            if (panel == null) return;
            Vector2 mouse = PointerOverride ?? (Vector2)Input.mousePosition;
            bool inside = mouse.x >= 0 && mouse.y >= 0 && mouse.x < Screen.width && mouse.y < Screen.height;
            if (!inside || PointerOverride == null && (Input.GetMouseButton(0) || Input.GetMouseButton(1) || Input.GetMouseButton(2)))
            {
                Hide();
                owner = null; world = false;
                return;
            }

            Vector2 at = RuntimePanelUtils.ScreenToPanel(panel, new Vector2(mouse.x, Screen.height - mouse.y));
            var picked = panel.Pick(at);
            float now = Time.unscaledTime;

            if (picked != null)
            {
                var found = Tooltips.Owner(picked, out var fn, out bool live);
                if (found != owner || world)
                {
                    // a new element: wait for the delay, unless a tooltip is already up (then show the next at once)
                    bool wasShown = shown && !world;
                    owner = found; ownerText = fn; ownerLive = live; world = false;
                    hoverStart = wasShown ? now - Delay : now;
                    moreStart = now;
                    Hide();
                }
                if (owner == null || now - hoverStart < Delay) return;
                if (!Tooltips.MayRead) return;
                if (!shown || (ownerLive && now >= nextRefresh))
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
                if (!shown || now >= nextRefresh || mouse != worldLast)
                {
                    worldLast = mouse;
                    Show(Tooltips.WorldText(mouse));
                    nextRefresh = now + RefreshSeconds;
                }
            }
            if (shown && moreHidden && now - moreStart >= MoreDelay) Show(raw);
            if (shown) Place(at);
        }

        void Show(string given)
        {
            if (string.IsNullOrEmpty(given)) { Hide(); return; }
            raw = given;
            int more = given.IndexOf(Tooltips.MoreMark);
            moreHidden = more >= 0 && Time.unscaledTime - moreStart < MoreDelay;
            if (more >= 0)
                given = moreHidden ? given.Substring(0, more).TrimEnd('\n') : given.Remove(more, 1);
            string formatted = Tooltips.Format != null ? Tooltips.Format(given) : given;
            if (!shown)
            {
                shown = true;
                Box.style.display = DisplayStyle.Flex;
                Box.style.visibility = Visibility.Hidden;     // until laid out, so it never shows at the wrong place
                revealFrame = Time.frameCount + 1;
            }
            if (formatted != text)
            {
                text = formatted;
                SetText(formatted);
                if (Box.style.visibility == Visibility.Hidden) revealFrame = Time.frameCount + 1;
            }
            Box.BringToFront();
        }

        void Hide()
        {
            if (!shown) return;
            shown = false;
            text = raw = null;
            moreHidden = false;
            Box.style.display = DisplayStyle.None;
        }

        // ---- inline icons -----------------------------------------------------------------------------------

        void SetText(string formatted)
        {
            // Every text as rows of runs: a lone label in the absolutely placed box is measured at its full width and
            // runs out past the box's max-width instead of wrapping; a run in a row shrinks to the box and wraps. The
            // plain label stays for the default style's one-liners (no style sheet: no max-width to wrap at).
            bool icons = !plainStyle || formatted.IndexOf(Tooltips.IconStart) >= 0 || formatted.IndexOf('\n') >= 0
                         || formatted.IndexOf(Tooltips.HeadMark) >= 0;
            Label.style.display = icons ? DisplayStyle.None : DisplayStyle.Flex;
            rows.style.display = icons ? DisplayStyle.Flex : DisplayStyle.None;
            if (!icons) { Label.text = formatted; return; }
            Label.text = "";
            rows.Clear();
            var open = new System.Collections.Generic.List<string>();   // colour tags open where a run starts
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
                int at = 0;
                while (at <= line.Length)
                {
                    int start = line.IndexOf(Tooltips.IconStart, at);
                    int end = start >= 0 ? line.IndexOf(Tooltips.IconEnd, start + 1) : -1;
                    if (start < 0 || end < 0) { AddRun(row, line.Substring(at), open); break; }
                    AddRun(row, line.Substring(at, start - at), open);
                    AddIcon(row, line.Substring(start + 1, end - start - 1));
                    at = end + 1;
                }
                if (row.childCount == 0) AddRun(row, " ", open);   // an empty line keeps its height
                if (head && Tooltips.HeadRun != null)
                    foreach (var child in row.Children()) if (child is Label run) Tooltips.HeadRun(run);
                rows.Add(row);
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
        void AddRun(VisualElement row, string run, System.Collections.Generic.List<string> open)
        {
            if (run.Length == 0) return;
            string prefix = string.Concat(open);
            Track(run, open);
            // a label drops the spaces at its ends: keep them (indents, the gap before an icon) as no-break spaces
            int lead = 0, trail = 0;
            while (lead < run.Length && run[lead] == ' ') lead++;
            while (trail < run.Length - lead && run[run.Length - 1 - trail] == ' ') trail++;
            if (lead > 0 || trail > 0)
                run = new string('\u00A0', lead) + run.Substring(lead, run.Length - lead - trail) + new string('\u00A0', trail);
            var label = TextRun(prefix + run);
            label.style.flexShrink = 1;
            label.style.minWidth = 0;
            label.style.whiteSpace = WhiteSpace.Normal;
            row.Add(label);
        }

        static void Track(string run, System.Collections.Generic.List<string> open)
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

        void AddIcon(VisualElement row, string name)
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
            float over = Mathf.Max(0f, size.y - Box.resolvedStyle.fontSize) / 2f;
            icon.style.marginTop = icon.style.marginBottom = -Mathf.Floor(over);
            if (size.y < Box.resolvedStyle.fontSize) icon.style.alignSelf = Align.Center;
            row.Add(icon);
        }

        void Place(Vector2 at)
        {
            Rect area = Root.layout;
            Vector2 size = Box.layout.size;
            if (float.IsNaN(size.x) || float.IsNaN(area.width)) return;
            float x = at.x + Offset.x, y = at.y + Offset.y;
            if (x + size.x > area.width) x = at.x - size.x - 4f;     // no room on the right: the pointer's left
            if (y + size.y > area.height) y = at.y - size.y - 4f;    // no room below: above the pointer
            Box.style.left = Mathf.Max(0f, x);
            Box.style.top = Mathf.Max(0f, y);
            if (Time.frameCount >= revealFrame) Box.style.visibility = Visibility.Visible;
        }
    }
}
