using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text;
using UnityEngine.UIElements;
using UnityEngine.UIElements.Experimental;

namespace Utils
{
    /// <summary>
    /// ENGINE: the tokens game text may hold for UI Toolkit, expanded to rich text by <see cref="Expand"/> (one syntax
    /// for labels and tooltips, content and code):
    /// - {icon:NAME}: an inline icon (<see cref="TextIcons"/>), sized to the text; its words where icons can't draw.
    /// - {term:ID} or {term:ID|shown words}: a term (Discontent, Influence...) underlined, as a link. In a tooltip,
    ///   once the tooltip locks, hovering it opens the term's own tooltip (<see cref="TooltipLayer"/>, nested); in a
    ///   label made with <see cref="EnableTerms"/> hovering it shows the term's tooltip. Term texts are the game's
    ///   (<see cref="RegisterTerm"/>, from data), and may hold tokens themselves.
    /// Any other {token} is left as written (a game's own fillers may run before or after).
    /// </summary>
    public static class TextTokens
    {
        sealed class Term
        {
            public string Name;
            public Func<string> Text;
        }

        static readonly Dictionary<string, Term> terms = new Dictionary<string, Term>(StringComparer.OrdinalIgnoreCase);
        [ThreadStatic] static StringBuilder sb;

        /// <summary>How a term reads in text: {0} is its words. Default: underlined.</summary>
        public static string TermStyle = "<u>{0}</u>";

        /// <summary>The link id prefix of terms in rich text (&lt;link="term:ID"&gt;).</summary>
        public const string TermLink = "term:";

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset()
        {
            terms.Clear();
            TermStyle = "<u>{0}</u>";
        }

        /// <summary>Register (or replace) a term: its NAME as shown, and its tooltip TEXT (tokens allowed).</summary>
        public static void RegisterTerm(string id, string name, string text) => RegisterTerm(id, name, () => text);

        /// <summary>Register a term whose text is worked out when shown.</summary>
        public static void RegisterTerm(string id, string name, Func<string> text)
        {
            if (string.IsNullOrEmpty(id) || text == null) return;
            terms[id] = new Term { Name = string.IsNullOrEmpty(name) ? id : name, Text = text };
        }

        public static bool HasTerm(string id) => id != null && terms.ContainsKey(id);

        /// <summary>A term's name as shown (null when unknown).</summary>
        public static string TermName(string id) => id != null && terms.TryGetValue(id, out var t) ? t.Name : null;

        /// <summary>A term's tooltip text, not expanded (null when unknown).</summary>
        public static string TermText(string id) => id != null && terms.TryGetValue(id, out var t) ? t.Text() : null;

        /// <summary>The term id of a link id (&lt;link="term:ID"&gt;), or null.</summary>
        public static string TermOf(string linkId) =>
            linkId != null && linkId.StartsWith(TermLink, StringComparison.Ordinal) ? linkId.Substring(TermLink.Length) : null;

        /// <summary>Whether rich text holds a term link (a tooltip that can lock for them).</summary>
        public static bool HasTermLinks(string rich) => rich != null && rich.IndexOf("<link=\"" + TermLink, StringComparison.Ordinal) >= 0;

        /// <summary>The token for an icon, for code that builds text ("{icon:gold}").</summary>
        public static string Icon(string name) => "{icon:" + name + "}";

        /// <summary>The token for a term ("{term:discontent}", or with its own words).</summary>
        public static string TermToken(string id, string shown = null) => shown == null ? "{term:" + id + "}" : "{term:" + id + "|" + shown + "}";

        /// <summary>The text with its {icon:..} and {term:..} tokens as rich text; other braces untouched.</summary>
        public static string Expand(string text)
        {
            if (string.IsNullOrEmpty(text) || text.IndexOf('{') < 0) return text ?? "";
            var b = sb ??= new StringBuilder(256);
            b.Clear();
            int at = 0;
            while (at < text.Length)
            {
                int open = text.IndexOf('{', at);
                int close = open >= 0 ? text.IndexOf('}', open + 1) : -1;
                if (open < 0 || close < 0) { b.Append(text, at, text.Length - at); break; }
                b.Append(text, at, open - at);
                if (Match(text, open, "icon:"))
                    b.Append(TextIcons.Tag(text.Substring(open + 6, close - open - 6).Trim()));
                else if (Match(text, open, "term:"))
                {
                    string body = text.Substring(open + 6, close - open - 6);
                    int bar = body.IndexOf('|');
                    string id = (bar >= 0 ? body.Substring(0, bar) : body).Trim();
                    string shown = bar >= 0 ? body.Substring(bar + 1) : terms.TryGetValue(id, out var t) ? t.Name : id;
                    if (terms.ContainsKey(id))
                        b.Append("<link=\"").Append(TermLink).Append(id).Append("\">").Append(string.Format(TermStyle, shown)).Append("</link>");
                    else b.Append(shown);
                }
                else b.Append(text, open, close - open + 1);
                at = close + 1;
            }
            return b.ToString();
        }

        static bool Match(string text, int open, string key) => string.CompareOrdinal(text, open + 1, key, 0, key.Length) == 0;

        // ---- terms in ordinary labels ----------------------------------------------------------------------------

        static readonly ConditionalWeakTable<TextElement, string> hovered = new ConditionalWeakTable<TextElement, string>();

        /// <summary>Hovering a term link in LABEL shows the term's tooltip (instead of the label's own, if any,
        /// which BASE gives: null for none). The label must be picked (picking mode Position).</summary>
        public static void EnableTerms(TextElement label, Func<string> baseText = null)
        {
            if (label == null) return;
            label.pickingMode = PickingMode.Position;
            label.RegisterCallback<PointerOverLinkTagEvent>(e =>
            {
                hovered.Remove(label);
                string id = TermOf(e.linkID);
                if (id != null) hovered.Add(label, id);
            });
            label.RegisterCallback<PointerOutLinkTagEvent>(_ => hovered.Remove(label));
            label.RegisterCallback<PointerLeaveEvent>(_ => hovered.Remove(label));
            Tooltips.Set(label, () => hovered.TryGetValue(label, out var id) ? TermText(id) : baseText?.Invoke(), live: true);
        }
    }
}
