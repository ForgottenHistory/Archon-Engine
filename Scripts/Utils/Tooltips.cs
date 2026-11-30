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
    /// GAME policy plugs in through <see cref="Format"/> (its text markup to rich text) and <see cref="WorldText"/>;
    /// the look is the game's stylesheet, passed to <see cref="TooltipLayer.Create"/>.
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

        /// <summary>The tooltip when the pointer is over no UI: given the pointer's screen position (pixels, origin
        /// bottom left, as Input.mousePosition), the text, or null/empty for none. Shown after the layer's world delay
        /// and kept up to date while it stays up.</summary>
        public static Func<Vector2, string> WorldText;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset()
        {
            Format = null;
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
    /// ENGINE: draws <see cref="Tooltips"/> on top of a runtime panel: one label in its own UI document, sorted over
    /// the others that share the panel settings (documents with the same PanelSettings share one panel, so one layer
    /// serves them all; a game with several PanelSettings makes a layer for each).
    ///
    /// Behaviour: the tooltip shows after <see cref="Delay"/> of hovering (moving on to another tooltip while one is
    /// up shows the next at once), follows the pointer, flips to the pointer's other side at the panel's edges, and
    /// hides while a mouse button is held. Delays and refreshes are presentation throttles, so they run in real time.
    /// </summary>
    public sealed class TooltipLayer : MonoBehaviour
    {
        /// <summary>Seconds of hovering a UI element before its tooltip shows.</summary>
        public float Delay = 0.2f;
        /// <summary>Seconds of resting over the world (no UI) before <see cref="Tooltips.WorldText"/> shows.</summary>
        public float WorldDelay = 0.5f;
        /// <summary>How often a live tooltip (and the world one) is worked out again while it stays up.</summary>
        public float RefreshSeconds = 0.25f;
        /// <summary>The tooltip's corner from the pointer, in panel pixels.</summary>
        public Vector2 Offset = new Vector2(18f, 18f);
        /// <summary>How far the pointer may move over the world before the world tooltip starts its delay again.</summary>
        public float WorldMoveTolerance = 4f;

        /// <summary>The layer's root (full screen, never picked): for the game's font and stylesheets.</summary>
        public VisualElement Root { get; private set; }
        /// <summary>The tooltip label (class "archon-tooltip" and the game's class).</summary>
        public Label Label { get; private set; }

        UIDocument document;
        VisualElement owner;          // the element whose tooltip is up or waiting (null: none, or the world's)
        Func<string> ownerText;
        bool ownerLive, world, shown;
        float hoverStart, nextRefresh;
        Vector2 worldAnchor;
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

            Label = new Label { pickingMode = PickingMode.Ignore, enableRichText = true };
            Label.AddToClassList("archon-tooltip");
            if (!string.IsNullOrEmpty(cls)) Label.AddToClassList(cls);
            Label.style.position = Position.Absolute;
            if (style == null)
            {
                Label.style.maxWidth = 380;
                Label.style.paddingLeft = Label.style.paddingRight = 9;
                Label.style.paddingTop = Label.style.paddingBottom = 6;
                Label.style.backgroundColor = new Color(0.06f, 0.06f, 0.055f, 0.95f);
                Label.style.borderLeftWidth = Label.style.borderRightWidth = Label.style.borderTopWidth = Label.style.borderBottomWidth = 1;
                var border = new Color(0.43f, 0.39f, 0.31f);
                Label.style.borderLeftColor = Label.style.borderRightColor = Label.style.borderTopColor = Label.style.borderBottomColor = border;
                Label.style.color = new Color(0.95f, 0.94f, 0.9f);
                Label.style.fontSize = 14;
                Label.style.whiteSpace = WhiteSpace.Normal;
            }
            Label.style.display = DisplayStyle.None;
            Root.Add(Label);
        }

        void Update()
        {
            var panel = Root?.panel;
            if (panel == null) return;
            Vector2 mouse = Input.mousePosition;
            bool inside = mouse.x >= 0 && mouse.y >= 0 && mouse.x < Screen.width && mouse.y < Screen.height;
            if (!inside || Input.GetMouseButton(0) || Input.GetMouseButton(1) || Input.GetMouseButton(2))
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
                    Hide();
                }
                if (owner == null || now - hoverStart < Delay) return;
                if (!shown || (ownerLive && now >= nextRefresh))
                {
                    Show(ownerText != null ? ownerText() : owner.tooltip);
                    nextRefresh = now + RefreshSeconds;
                }
            }
            else
            {
                // over the world (no UI): the game's world tooltip, once the pointer rests
                if (!world)
                {
                    Hide();
                    owner = null; world = true;
                    worldAnchor = mouse;
                    hoverStart = now;
                }
                else if (!shown && ((Vector2)mouse - worldAnchor).sqrMagnitude > WorldMoveTolerance * WorldMoveTolerance)
                {
                    worldAnchor = mouse;   // still moving: the delay starts again where it rests
                    hoverStart = now;
                }
                if (Tooltips.WorldText == null || now - hoverStart < WorldDelay) return;
                if (!shown || now >= nextRefresh)
                {
                    Show(Tooltips.WorldText(mouse));
                    nextRefresh = now + RefreshSeconds;
                }
            }
            if (shown) Place(at);
        }

        void Show(string raw)
        {
            if (string.IsNullOrEmpty(raw)) { Hide(); return; }
            string formatted = Tooltips.Format != null ? Tooltips.Format(raw) : raw;
            if (!shown)
            {
                shown = true;
                Label.style.display = DisplayStyle.Flex;
                Label.style.visibility = Visibility.Hidden;   // until laid out, so it never shows at the wrong place
                revealFrame = Time.frameCount + 1;
            }
            if (formatted != text)
            {
                text = formatted;
                Label.text = formatted;
                if (Label.style.visibility == Visibility.Hidden) revealFrame = Time.frameCount + 1;
            }
            Label.BringToFront();
        }

        void Hide()
        {
            if (!shown) return;
            shown = false;
            text = null;
            Label.style.display = DisplayStyle.None;
        }

        void Place(Vector2 at)
        {
            Rect area = Root.layout;
            Vector2 size = Label.layout.size;
            if (float.IsNaN(size.x) || float.IsNaN(area.width)) return;
            float x = at.x + Offset.x, y = at.y + Offset.y;
            if (x + size.x > area.width) x = at.x - size.x - 4f;     // no room on the right: the pointer's left
            if (y + size.y > area.height) y = at.y - size.y - 4f;    // no room below: above the pointer
            Label.style.left = Mathf.Max(0f, x);
            Label.style.top = Mathf.Max(0f, y);
            if (Time.frameCount >= revealFrame) Label.style.visibility = Visibility.Visible;
        }
    }
}
