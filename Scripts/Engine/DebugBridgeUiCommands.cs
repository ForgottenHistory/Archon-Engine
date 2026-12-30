using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;
using UnityEngine.UIElements;

namespace Engine
{
    /// <summary>
    /// ENGINE: the debug bridge's UI commands (registered with the other built-ins by DebugBridge.Start).
    ///   click FX FY [right]   - click the UI Toolkit element at a screen fraction (0 0 = bottom left, as hover): a
    ///                           pointer down and up sent through its panel, so ClickEvent, buttons, toggles and
    ///                           pointer callbacks run as for the mouse; answers with what was hit
    ///   pick FX FY            - what is there (element, its name and classes, its document), without clicking
    ///   key NAME              - press a key (a KeyCode name: escape, space, b, f2, 1) for one frame, as the keyboard
    ///                           does for everything that reads hotkeys through KeyboardFocus; answers once it has run
    /// and, for the bridge's hover, <see cref="MovePointer"/>: a pointer move sent to the element there, so what reacts
    /// to the pointer itself (link tags in text: a term's own tooltip, PointerOverLinkTagEvent) does as for the mouse.
    /// The topmost document wins (highest sorting order whose panel picks an element there). Elements with picking mode
    /// Ignore are passed through, as the mouse would. Map clicks are not UI: the game's own commands do those.
    /// </summary>
    static class DebugBridgeUiCommands
    {
        static readonly List<UIDocument> documents = new List<UIDocument>();

        internal static void Register()
        {
            DebugBridge.Register("click",
                "click FX FY [right]: click the UI element at a screen fraction (0 0 = bottom left) through its panel, as the mouse does; answers with what was hit",
                r => Click(r, true));
            DebugBridge.Register("pick",
                "pick FX FY: the UI element at a screen fraction (0 0 = bottom left), without clicking",
                r => Click(r, false));
            DebugBridge.Register("key",
                "key NAME: press a key for one frame (a KeyCode name: escape, space, b, f2, 1; esc, +, - work too), as the keyboard does; answers when what listens to it has run",
                Key);
        }

        static void Key(DebugBridge.Request r)
        {
            if (r.Words.Length != 1 || !TryKey(r.Words[0], out var key))
            { r.Fail("key NAME (a KeyCode name: escape, space, b, f2, 1)"); return; }
            int asked = Time.frameCount;
            Utils.KeyboardFocus.Inject(key);
            // the press is the next frame; answer in the one after, when every reader has had it
            DebugBridge.Until(r, () =>
            {
                if (Time.frameCount <= asked + 1) return false;
                string held = Utils.KeyboardFocus.Typing ? " (a text field has the keyboard: hotkeys don't hear it)"
                    : Utils.KeyboardFocus.Blocked ? " (a modal window has the keyboard)" : "";
                r.Reply($"pressed {key}{held}");
                return true;
            });
        }

        static bool TryKey(string name, out KeyCode key)
        {
            switch (name.ToLowerInvariant())
            {
                case "esc": key = KeyCode.Escape; return true;
                case "enter": key = KeyCode.Return; return true;
                case "+": key = KeyCode.KeypadPlus; return true;
                case "-": key = KeyCode.Minus; return true;
            }
            if (name.Length == 1 && name[0] >= '0' && name[0] <= '9') { key = KeyCode.Alpha0 + (name[0] - '0'); return true; }
            // Enum.TryParse also takes numbers: only names count
            return Enum.TryParse(name, true, out key) && key != KeyCode.None && !char.IsDigit(name[0]) && name[0] != '-' && name[0] != '+';
        }

        static VisualElement hovered;

        /// <summary>Moves the UI pointer to a screen position (y up): a pointer move sent to the element there, and one
        /// at the same place to the element it was over before, so that one sees the pointer leave its links (UI
        /// Toolkit makes no leave events from an IMGUI event); null takes it away. Answers with what is there, or null.</summary>
        internal static string MovePointer(Vector2? screen)
        {
            VisualElement target = null;
            Vector2 pos = default;
            if (screen is Vector2 sp && Pick(sp, out target, out _, out _, out pos)) { }
            if (hovered != null && hovered != target && hovered.panel != null)
                Send(hovered, EventType.MouseMove, target != null ? pos : new Vector2(-10000f, -10000f), 0);
            hovered = target;
            if (target == null) return null;
            Send(target, EventType.MouseMove, pos, 0);
            return Describe(target);
        }

        static void Click(DebugBridge.Request r, bool click)
        {
            var a = r.Args.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (a.Length < 2 || !float.TryParse(a[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float fx)
                || !float.TryParse(a[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float fy))
            { r.Fail(click ? "click FX FY [right]" : "pick FX FY"); return; }
            int button = a.Length > 2 && a[2] == "right" ? 1 : 0;
            var screen = new Vector2(fx * Screen.width, fy * Screen.height);

            if (!Pick(screen, out var target, out var panel, out var doc, out var panelPos))
            { r.Reply($"no UI at {fx} {fy}"); return; }
            if (click)
            {
                Send(target, EventType.MouseDown, panelPos, button);
                Send(target, EventType.MouseUp, panelPos, button);
            }
            r.Reply($"{(click ? "clicked" : "found")} {Describe(target)} in {doc.name} (sorting {doc.sortingOrder})");
        }

        /// <summary>The topmost pickable element under a screen position (y up), over every UIDocument.</summary>
        static bool Pick(Vector2 screen, out VisualElement target, out IPanel panel, out UIDocument doc, out Vector2 panelPos)
        {
            target = null; panel = null; doc = null; panelPos = default;
            documents.Clear();
            documents.AddRange(UnityEngine.Object.FindObjectsByType<UIDocument>());
            documents.Sort((x, y) => y.sortingOrder.CompareTo(x.sortingOrder));
            // documents sharing panel settings share one panel: the first pick there is already the topmost
            var tried = new HashSet<IPanel>();
            foreach (var d in documents)
            {
                var root = d.rootVisualElement;
                var p = root?.panel;
                if (p == null || !d.isActiveAndEnabled || !tried.Add(p)) continue;
                // RuntimePanelUtils wants a screen position with y down
                var pos = RuntimePanelUtils.ScreenToPanel(p, new Vector2(screen.x, Screen.height - screen.y));
                var hit = p.Pick(pos);
                if (hit == null) continue;
                target = hit; panel = p; panelPos = pos;
                doc = Owner(hit, d);
                return true;
            }
            return false;
        }

        /// <summary>The document whose tree holds the element (several documents can share a panel).</summary>
        static UIDocument Owner(VisualElement e, UIDocument fallback)
        {
            foreach (var d in documents)
                if (d.rootVisualElement != null && d.rootVisualElement.Contains(e)) return d;
            return fallback;
        }

        /// <summary>A pointer event built from an IMGUI mouse event at the panel position, sent to the picked element: it
        /// trickles and bubbles through its parents, and the panel makes the ClickEvent from the down and up, as for
        /// real input.</summary>
        static void Send(VisualElement target, EventType type, Vector2 panelPos, int button)
        {
            var imgui = new Event { type = type, mousePosition = panelPos, button = button, clickCount = 1 };
            if (type == EventType.MouseMove)
                using (var e = PointerMoveEvent.GetPooled(imgui)) target.SendEvent(e);
            else if (type == EventType.MouseDown)
                using (var e = PointerDownEvent.GetPooled(imgui)) target.SendEvent(e);
            else
                using (var e = PointerUpEvent.GetPooled(imgui)) target.SendEvent(e);
        }

        static string Describe(VisualElement e)
        {
            var s = e.GetType().Name;
            if (!string.IsNullOrEmpty(e.name)) s += $" #{e.name}";
            foreach (var c in e.GetClasses()) s += "." + c;
            if (e is TextElement t && !string.IsNullOrEmpty(t.text)) s += $" \"{(t.text.Length > 40 ? t.text.Substring(0, 40) + "..." : t.text)}\"";
            return s;
        }
    }
}
