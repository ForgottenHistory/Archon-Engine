using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using UnityEngine.TextCore;
using UnityEngine.TextCore.Text;
using UnityEngine.UIElements;

namespace Utils
{
    /// <summary>
    /// ENGINE: icons inside UI Toolkit text, for any label or tooltip (rich text's &lt;sprite name="..."&gt;), from
    /// textures the game gives at runtime: no sprite asset made in the editor.
    ///
    /// The game registers its icons by name (<see cref="Register"/>: a texture, the words that stand in for it where
    /// icons can't be drawn) and attaches them to its panel settings once (<see cref="Attach"/>). The icons are packed
    /// into one atlas, each scaled to <see cref="CellHeight"/> px tall (aspect kept), and made into a TextCore sprite
    /// asset that becomes the panel text settings' default sprite asset (one set before stays as its fallback). Text then
    /// names an icon with <see cref="Tag"/>, or with the token {icon:name} expanded by <see cref="TextTokens.Expand"/>.
    ///
    /// Size and place: an icon is drawn the height of the text's font size, its foot a little under the baseline,
    /// so it sits in the line like a capital letter with a descender. <c>tint</c> icons take the text's colour.
    ///
    /// Runtime-built sprite assets have no public setter for their atlas and face info, so those two are set by
    /// reflection (kept for IL2CPP by link.xml). When that fails <see cref="Ready"/> stays false and
    /// <see cref="TextTokens"/> writes each icon's words instead: text degrades to words, never to nothing.
    /// Registering after <see cref="Attach"/> rebuilds the atlas (text already shown updates when it next changes).
    /// </summary>
    public static class TextIcons
    {
        /// <summary>The atlas cell height in px: icons are scaled to it (sharp up to twice the 1080p size).</summary>
        public const int CellHeight = 32;
        /// <summary>The share of an icon above the baseline (the rest hangs under it, as a descender).</summary>
        public const float Rise = 0.8f;
        const int Padding = 2;
        const uint FirstUnicode = 0xE100;   // private use: icons are looked up by name, but each needs its own code
        public const string AssetName = "ArchonTextIcons";

        sealed class Icon
        {
            public string Name;
            public Texture2D Texture;
            public string Words;
            public bool Tint;
        }

        static readonly Dictionary<string, Icon> icons = new Dictionary<string, Icon>(StringComparer.Ordinal);
        static readonly List<PanelSettings> attached = new List<PanelSettings>();
        static SpriteAsset asset;
        static Texture2D atlas;
        static Material material;
        static bool dirty, warned;

        /// <summary>True once the sprite asset is built and attached: icons draw in text.</summary>
        public static bool Ready { get; private set; }

        /// <summary>Turn the sprite path off (icons fall back to their words), e.g. to compare or if a platform
        /// draws them wrong.</summary>
        public static bool Enabled = true;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset()
        {
            icons.Clear();
            attached.Clear();
            asset = null; atlas = null; material = null;
            dirty = warned = false;
            Ready = false;
            Enabled = true;
        }

        /// <summary>Register (or replace) an icon. WORDS stand in for it where icons can't be drawn ("gold").
        /// TINT: drawn in the text's colour (a monochrome glyph), else in its own colours.</summary>
        public static void Register(string name, Texture2D texture, string words = null, bool tint = false)
        {
            if (string.IsNullOrEmpty(name) || texture == null) return;
            icons[name] = new Icon { Name = name, Texture = texture, Words = words ?? name, Tint = tint };
            dirty = true;
            if (attached.Count > 0) Rebuild();
        }

        public static bool Has(string name) => name != null && icons.ContainsKey(name);

        /// <summary>The words that stand in for an icon (its name when none were given; "" when unknown).</summary>
        public static string Words(string name) => name != null && icons.TryGetValue(name, out var i) ? i.Words : "";

        /// <summary>The rich text for an icon: the sprite tag when icons draw, else its words; "" when unknown.</summary>
        public static string Tag(string name)
        {
            if (name == null || !icons.TryGetValue(name, out var i)) return "";
            if (!Ready || !Enabled) return i.Words;
            return i.Tint ? $"<sprite name=\"{name}\" tint=1>" : $"<sprite name=\"{name}\">";
        }

        /// <summary>Make the icons available to every UI document on SETTINGS (call once the game's icons are
        /// registered; again for other panel settings).</summary>
        public static void Attach(PanelSettings settings)
        {
            if (settings == null) return;
            if (!attached.Contains(settings)) attached.Add(settings);
            if (asset == null || dirty) Rebuild();
            else Install(settings);
        }

        static void Rebuild()
        {
            dirty = false;
            Ready = false;
            if (icons.Count == 0) return;
            try
            {
                Build();
                foreach (var s in attached) Install(s);
                Ready = asset != null;
                ArchonLogger.Log($"TextIcons: {icons.Count} icons in a {atlas.width}x{atlas.height} atlas, attached to {attached.Count} panel settings", "core_ui");
            }
            catch (Exception ex)
            {
                Ready = false;
                if (!warned) ArchonLogger.LogWarning($"TextIcons: could not build the sprite asset ({ex.GetType().Name}: {ex.Message}); icons show as words", "core_ui");
                warned = true;
            }
        }

        // ---- the atlas and the sprite asset ------------------------------------------------------------------

        static void Build()
        {
            var list = new List<Icon>(icons.Values);
            list.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
            var cells = new Texture2D[list.Count];
            for (int i = 0; i < list.Count; i++) cells[i] = Cell(list[i].Texture);

            var packed = new Texture2D(4, 4, TextureFormat.RGBA32, false)
            {
                name = AssetName + " Atlas", filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp,
                hideFlags = HideFlags.DontSave,
            };
            Rect[] uv = packed.PackTextures(cells, Padding, 2048, false);
            foreach (var c in cells) UnityEngine.Object.Destroy(c);
            if (uv == null || uv.Length != cells.Length) throw new InvalidOperationException("the icons did not fit a 2048 atlas");

            var sa = ScriptableObject.CreateInstance<SpriteAsset>();
            sa.name = AssetName;
            sa.hideFlags = HideFlags.DontSave;
            sa.hashCode = Hash(AssetName);
            SetInternal(sa, "spriteSheet", "m_SpriteAtlasTexture", packed);
            // the sprite's height is the font size: point size = the cell, ascent the part above the baseline
            var face = new FaceInfo
            {
                pointSize = CellHeight, scale = 1f, lineHeight = CellHeight, baseline = 0f,
                ascentLine = CellHeight * Rise, descentLine = -CellHeight * (1f - Rise),
                capLine = CellHeight * Rise, meanLine = CellHeight * Rise * 0.6f,
            };
            SetInternal(sa, "faceInfo", "m_FaceInfo", face);
            TrySetField(sa, typeof(UnityEngine.TextCore.Text.TextAsset), "m_Version", "1.1.0");

            var mat = new Material(Shader.Find("UI/Default") ?? Shader.Find("Sprites/Default") ?? Shader.Find("Hidden/Internal-Colored"))
            {
                name = AssetName + " Material", mainTexture = packed, hideFlags = HideFlags.DontSave,
            };
            sa.material = mat;
            sa.materialHashCode = Hash(mat.name);

            for (int i = 0; i < list.Count; i++)
            {
                var r = uv[i];
                int x = Mathf.RoundToInt(r.x * packed.width), y = Mathf.RoundToInt(r.y * packed.height);
                int w = Mathf.RoundToInt(r.width * packed.width), h = Mathf.RoundToInt(r.height * packed.height);
                float rise = h * Rise;
                var metrics = new GlyphMetrics(w, h, w * 0.06f, rise, w * 1.12f);   // a little air on both sides
                var glyph = new SpriteGlyph((uint)i, metrics, new GlyphRect(x, y, w, h), 1f, 0);
                sa.spriteGlyphTable.Add(glyph);
                var character = new SpriteCharacter(FirstUnicode + (uint)i, sa, glyph) { name = list[i].Name };
                sa.spriteCharacterTable.Add(character);
            }
            sa.UpdateLookupTables();

            if (asset != null) UnityEngine.Object.Destroy(asset);
            if (atlas != null) UnityEngine.Object.Destroy(atlas);
            if (material != null) UnityEngine.Object.Destroy(material);
            asset = sa;
            atlas = packed;
            material = mat;
        }

        /// <summary>The panel settings' text settings take the sprite asset: as the default sprite asset when they
        /// have none, else as a fallback. Settings without text settings get a runtime copy of Unity's default.</summary>
        static void Install(PanelSettings settings)
        {
            var ts = settings.textSettings;
            if (ts == null)
            {
                var def = typeof(PanelTextSettings).GetProperty("defaultPanelTextSettings", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)?.GetValue(null) as PanelTextSettings;
                ts = def != null ? UnityEngine.Object.Instantiate(def) : ScriptableObject.CreateInstance<PanelTextSettings>();
                ts.name = "ArchonPanelTextSettings";
                ts.hideFlags = HideFlags.DontSave;
                settings.textSettings = ts;
                Created[settings] = ts;
            }
            // ours becomes the default; one the game had before stays as our fallback
            var old = ts.defaultSpriteAsset;
            if (old != null && old != asset && old.name != AssetName)
            {
                Previous[settings] = old;
                asset.fallbackSpriteAssets ??= new List<SpriteAsset>();
                if (!asset.fallbackSpriteAssets.Contains(old)) asset.fallbackSpriteAssets.Add(old);
            }
            ts.defaultSpriteAsset = asset;
        }

        /// <summary>Text settings made here, per panel settings: taken off again when the application quits, so the
        /// editor's panel settings asset never keeps a reference to a runtime object.</summary>
        static readonly Dictionary<PanelSettings, PanelTextSettings> Created = new Dictionary<PanelSettings, PanelTextSettings>();
        static readonly Dictionary<PanelSettings, SpriteAsset> Previous = new Dictionary<PanelSettings, SpriteAsset>();

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void HookQuit()
        {
            Application.quitting -= Detach;
            Application.quitting += Detach;
        }

        static void Detach()
        {
            foreach (var kv in Created) if (kv.Key != null && kv.Key.textSettings == kv.Value) kv.Key.textSettings = null;
            Created.Clear();
            foreach (var s in attached)
            {
                var ts = s != null ? s.textSettings : null;
                if (ts == null) continue;
                if (ts.defaultSpriteAsset == asset) ts.defaultSpriteAsset = Previous.TryGetValue(s, out var p) ? p : null;
            }
            Previous.Clear();
        }

        /// <summary>The texture redrawn at the cell height (aspect kept) by area averaging, premultiplied so edges
        /// don't darken; readable or not (a GPU copy first when it isn't).</summary>
        static Texture2D Cell(Texture2D src)
        {
            int h = CellHeight, w = Mathf.Max(1, Mathf.RoundToInt(src.width * (float)CellHeight / src.height));
            Color32[] s = Readable(src, out int sw, out int sh);
            var d = new Color32[w * h];
            float fx = (float)sw / w, fy = (float)sh / h;
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int x0 = Mathf.FloorToInt(x * fx), x1 = Mathf.Max(x0 + 1, Mathf.CeilToInt((x + 1) * fx));
                    int y0 = Mathf.FloorToInt(y * fy), y1 = Mathf.Max(y0 + 1, Mathf.CeilToInt((y + 1) * fy));
                    float r = 0, g = 0, b = 0, a = 0; int n = 0;
                    for (int yy = y0; yy < y1 && yy < sh; yy++)
                        for (int xx = x0; xx < x1 && xx < sw; xx++)
                        {
                            var c = s[yy * sw + xx];
                            float ca = c.a / 255f;
                            r += c.r * ca; g += c.g * ca; b += c.b * ca; a += c.a; n++;
                        }
                    if (n == 0 || a <= 0f) { d[y * w + x] = new Color32(0, 0, 0, 0); continue; }
                    float alpha = a / n, k = 255f / a;
                    d[y * w + x] = new Color32((byte)Mathf.Clamp(r * k, 0, 255), (byte)Mathf.Clamp(g * k, 0, 255), (byte)Mathf.Clamp(b * k, 0, 255), (byte)Mathf.Clamp(alpha, 0, 255));
                }
            var t = new Texture2D(w, h, TextureFormat.RGBA32, false) { hideFlags = HideFlags.DontSave };
            t.SetPixels32(d);
            t.Apply(false, false);
            return t;
        }

        static Color32[] Readable(Texture2D src, out int w, out int h)
        {
            w = src.width; h = src.height;
            if (src.isReadable) return src.GetPixels32();
            var rt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            var prev = RenderTexture.active;
            Graphics.Blit(src, rt);
            RenderTexture.active = rt;
            var copy = new Texture2D(w, h, TextureFormat.RGBA32, false);
            copy.ReadPixels(new Rect(0, 0, w, h), 0, 0);
            copy.Apply(false, false);
            RenderTexture.active = prev;
            RenderTexture.ReleaseTemporary(rt);
            var px = copy.GetPixels32();
            UnityEngine.Object.Destroy(copy);
            return px;
        }

        // ---- reflection for what runtime sprite assets can't set publicly ---------------------------------------

        const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        static void SetInternal(object target, string property, string field, object value)
        {
            var p = target.GetType().GetProperty(property, Any);
            var set = p?.GetSetMethod(true);
            if (set != null) { set.Invoke(target, new[] { value }); return; }
            for (var t = target.GetType(); t != null; t = t.BaseType)
            {
                var f = t.GetField(field, Any);
                if (f != null) { f.SetValue(target, value); return; }
            }
            throw new MissingMemberException(target.GetType().Name, property);
        }

        static void TrySetField(object target, Type type, string field, object value)
        {
            var f = type.GetField(field, Any);
            if (f != null && f.GetValue(target) == null) f.SetValue(target, value);
        }

        /// <summary>TextCore's case-insensitive name hash (as its asset lookups compute it).</summary>
        static int Hash(string s)
        {
            int hash = 0;
            foreach (char ch in s) hash = ((hash << 5) + hash) ^ char.ToUpperInvariant(ch);
            return hash;
        }
    }
}
