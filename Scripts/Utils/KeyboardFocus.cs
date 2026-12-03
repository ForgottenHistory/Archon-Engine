using UnityEngine;
using UnityEngine.UIElements;

namespace Utils
{
    /// <summary>
    /// ENGINE: keyboard shortcuts that stand aside while the player types. Hotkeys read keys through KeyDown / Key
    /// instead of UnityEngine.Input; both say no while a UI Toolkit text field has keyboard focus, so typing a name
    /// doesn't pause the game, move the camera or open screens. Checked once a frame (the UI documents are
    /// looked up again every couple of seconds).
    /// Consume: the first handler of a key press can take it, so KeyDown says no to every later reader that frame.
    /// A popup that should close before the screen under it reads Escape early (DefaultExecutionOrder) and consumes it.
    /// Block: a modal window (a pause menu) takes every hotkey while it is up; KeyDown and Key say no to everyone, and
    /// the window reads its own keys with Input directly.
    /// </summary>
    public static class KeyboardFocus
    {
        static int checkedFrame = -1;
        static bool typing;
        static UIDocument[] documents;
        static float documentsTime = float.NegativeInfinity;
        static int consumedFrame = -1;
        static readonly System.Collections.Generic.HashSet<KeyCode> consumed = new System.Collections.Generic.HashSet<KeyCode>();
        static readonly System.Collections.Generic.HashSet<object> blockers = new System.Collections.Generic.HashSet<object>();
        const float DocumentsRefreshSeconds = 2f; // presentation throttle: real time

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset()
        {
            checkedFrame = -1;
            typing = false;
            documents = null;
            documentsTime = float.NegativeInfinity;
            consumedFrame = -1;
            consumed.Clear();
            blockers.Clear();
        }

        /// <summary>A modal window takes every hotkey until Unblock with the same owner.</summary>
        public static void Block(object owner) => blockers.Add(owner);

        public static void Unblock(object owner) => blockers.Remove(owner);

        /// <summary>A modal window holds the hotkeys (KeyDown and Key say no).</summary>
        public static bool Blocked => blockers.Count > 0;

        /// <summary>A UI Toolkit text field has keyboard focus (the player is typing).</summary>
        public static bool Typing
        {
            get
            {
                if (checkedFrame != Time.frameCount)
                {
                    checkedFrame = Time.frameCount;
                    typing = FindFocusedText();
                }
                return typing;
            }
        }

        /// <summary>Input.GetKeyDown, except while typing, while a modal window blocks hotkeys, or once a handler
        /// consumed the press this frame.</summary>
        public static bool KeyDown(KeyCode key) => !Typing && !Blocked && !IsConsumed(key) && Input.GetKeyDown(key);

        /// <summary>This frame's press of the key is handled: KeyDown says no to everyone else until the next frame.</summary>
        public static void Consume(KeyCode key)
        {
            if (consumedFrame != Time.frameCount) { consumedFrame = Time.frameCount; consumed.Clear(); }
            consumed.Add(key);
        }

        /// <summary>A handler took this frame's press of the key.</summary>
        public static bool IsConsumed(KeyCode key) => consumedFrame == Time.frameCount && consumed.Contains(key);

        /// <summary>Input.GetKey, except while typing or while a modal window blocks hotkeys.</summary>
        public static bool Key(KeyCode key) => !Typing && !Blocked && Input.GetKey(key);

        static bool FindFocusedText()
        {
            if (documents == null || Time.unscaledTime - documentsTime > DocumentsRefreshSeconds)
            {
                documents = Object.FindObjectsByType<UIDocument>();
                documentsTime = Time.unscaledTime;
            }
            foreach (var doc in documents)
            {
                if (doc == null || doc.rootVisualElement?.panel == null) continue;
                for (var e = doc.rootVisualElement.panel.focusController?.focusedElement as VisualElement; e != null; e = e.parent)
                    if (e is TextField) return true;
            }
            return false;
        }
    }
}
