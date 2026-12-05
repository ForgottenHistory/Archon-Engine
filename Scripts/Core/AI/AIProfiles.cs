using System;
using System.Collections.Generic;
using System.IO;
using Core.Loaders;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Core.AI
{
    /// <summary>
    /// ENGINE LAYER: an AI's tuning values per country, in layers. GAME defines the values (<typeparamref name="T"/>,
    /// a class of public fields, nested classes for sections, as <see cref="Json5FieldBinder"/> binds) and the
    /// meaning of each layer; this holds them and settles one object per country.
    ///
    /// Layers, each over the one before:
    /// 1. the built-in values (T's field initialisers);
    /// 2. the base data (a tuning file, <see cref="SetBase"/>);
    /// 3. global layers by name, in the order first set (a difficulty preset, the player's settings...);
    /// 4. a country's own overrides.
    /// Layers 3 and 4 are overrides naming only the values they change, as JSON objects of the same shape as the
    /// base ({"Section": {"Field": value}}). They are the state worth saving (<see cref="Write"/>); the base comes
    /// from data and is not saved.
    ///
    /// Settled objects are rebuilt only when a layer changes (reflection then, never per read). A country without
    /// overrides shares the global object. Readers keep a field read: <c>For(country).Section.Field</c>.
    ///
    /// The acting country (<see cref="Act"/>): an AI system opens a scope for the country whose turn it is, and code
    /// below reads <see cref="Acting"/> without passing the country down. Outside any scope Acting is the global
    /// object. A scope is a plain static, not thread-local, so worker threads started inside one country's turn
    /// read that country's values; the caller must not open another scope while they run.
    ///
    /// Determinism: values are bound exactly (fixed-point from decimal text), and saved overrides are JSON text,
    /// so a loaded game settles the same objects. Change layers only between simulation steps (from a command).
    /// </summary>
    public sealed class AIProfiles<T> where T : class, new()
    {
        JObject baseData;
        readonly List<string> layerOrder = new List<string>();
        readonly Dictionary<string, JObject> layers = new Dictionary<string, JObject>(StringComparer.Ordinal);
        readonly SortedDictionary<ushort, JObject> countries = new SortedDictionary<ushort, JObject>();

        T builtIn, baseValues, global, acting;
        T[] byCountry = new T[0];

        public AIProfiles() => Rebuild();

        /// <summary>Changes with every rebuild: caches of derived values compare it.</summary>
        public int Version { get; private set; }

        /// <summary>T's own values (layer 1), for showing what the layers changed.</summary>
        public T BuiltIn => builtIn ?? (builtIn = new T());

        /// <summary>Built-in values and the base data, no layers: what the tuning file says.</summary>
        public T Base => baseValues;

        /// <summary>The values for countries without overrides: built-in, base and global layers.</summary>
        public T Global => global;

        /// <summary>The acting country's values (<see cref="Act"/>), the global ones outside a scope.</summary>
        public T Acting => acting ?? global;

        /// <summary>A country's values.</summary>
        public T For(ushort country) => country < byCountry.Length && byCountry[country] != null ? byCountry[country] : global;

        /// <summary>Opens the acting country's scope: <c>using (profiles.Act(country)) { ... }</c>. Scopes nest.</summary>
        public Scope Act(ushort country)
        {
            var previous = acting;
            acting = For(country);
            return new Scope(this, previous);
        }

        public readonly struct Scope : IDisposable
        {
            readonly AIProfiles<T> owner;
            readonly T previous;
            internal Scope(AIProfiles<T> owner, T previous) { this.owner = owner; this.previous = previous; }
            public void Dispose() { if (owner != null) owner.acting = previous; }
        }

        // ---- layers ----

        /// <summary>The base data (a whole tuning file; null: none). Returns what didn't bind.</summary>
        public List<string> SetBase(JObject data)
        {
            var problems = new List<string>();
            if (data != null) Json5FieldBinder.Bind(data, new T(), problems);
            baseData = data;
            Rebuild();
            return problems;
        }

        /// <summary>Global layer <paramref name="name"/>'s overrides (null or empty: removed). Nothing changes when
        /// they don't bind; the problems are returned.</summary>
        public List<string> SetLayer(string name, JObject overrides)
        {
            var problems = Check(overrides);
            if (problems.Count > 0) return problems;
            if (IsEmpty(overrides)) { layers.Remove(name); layerOrder.Remove(name); }
            else { if (!layers.ContainsKey(name)) layerOrder.Add(name); layers[name] = (JObject)overrides.DeepClone(); }
            Rebuild();
            return problems;
        }

        /// <summary>A country's overrides (null or empty: removed). Nothing changes when they don't bind.</summary>
        public List<string> SetCountry(ushort country, JObject overrides)
        {
            var problems = Check(overrides);
            if (problems.Count > 0) return problems;
            if (IsEmpty(overrides)) countries.Remove(country);
            else countries[country] = (JObject)overrides.DeepClone();
            Rebuild();
            return problems;
        }

        /// <summary>A copy of a global layer's overrides (null: none).</summary>
        public JObject Layer(string name) => layers.TryGetValue(name, out var o) ? (JObject)o.DeepClone() : null;

        /// <summary>A copy of a country's overrides (null: none).</summary>
        public JObject CountryOverrides(ushort country) => countries.TryGetValue(country, out var o) ? (JObject)o.DeepClone() : null;

        /// <summary>The global layers' names, in the order they apply.</summary>
        public IReadOnlyList<string> LayerNames => layerOrder;

        /// <summary>The countries with overrides, by id.</summary>
        public IEnumerable<ushort> CountriesWithOverrides => countries.Keys;

        /// <summary>Removes every layer and country override (a new game).</summary>
        public void Clear()
        {
            layers.Clear(); layerOrder.Clear(); countries.Clear();
            Rebuild();
        }

        // ---- override objects ----

        /// <summary><paramref name="overrides"/> with "Section.Field" set to <paramref name="value"/> (null: the
        /// value removed, and sections left empty with it). Returns a new object; the argument is not changed.</summary>
        public static JObject With(JObject overrides, string path, JToken value)
        {
            var result = overrides != null ? (JObject)overrides.DeepClone() : new JObject();
            string[] parts = path.Split('.');
            var stack = new List<JObject> { result };
            JObject at = result;
            for (int i = 0; i < parts.Length - 1; i++)
            {
                if (!(at[parts[i]] is JObject next))
                {
                    if (value == null) return result;
                    next = new JObject();
                    at[parts[i]] = next;
                }
                at = next;
                stack.Add(at);
            }
            if (value != null) { at[parts[parts.Length - 1]] = value.DeepClone(); return result; }
            at.Remove(parts[parts.Length - 1]);
            for (int i = stack.Count - 1; i > 0; i--)
                if (!stack[i].HasValues) stack[i - 1].Remove(parts[i - 1]);
            return result;
        }

        /// <summary>A value as written in a file or typed ("1.75", "true", "[0.7, 0.2]"): a JSON token, else a string.</summary>
        public static JToken ParseValue(string text)
        {
            try { return JToken.Parse(text); }
            catch (JsonReaderException) { return new JValue(text); }
        }

        // ---- saving ----

        /// <summary>Writes the global layers and country overrides (not the base: that is data).</summary>
        public void Write(BinaryWriter w)
        {
            w.Write(layerOrder.Count);
            foreach (string name in layerOrder) { w.Write(name); w.Write(layers[name].ToString(Formatting.None)); }
            w.Write(countries.Count);
            foreach (var kv in countries) { w.Write(kv.Key); w.Write(kv.Value.ToString(Formatting.None)); }
        }

        /// <summary>Replaces the global layers and country overrides with what <see cref="Write"/> wrote. Overrides
        /// that no longer bind (a renamed field) keep the parts that do; the problems are returned.</summary>
        public List<string> Read(BinaryReader r)
        {
            layers.Clear(); layerOrder.Clear(); countries.Clear();
            int n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                string name = r.ReadString();
                layerOrder.Add(name);
                layers[name] = JObject.Parse(r.ReadString());
            }
            n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                ushort c = r.ReadUInt16();
                countries[c] = JObject.Parse(r.ReadString());
            }
            var problems = new List<string>();
            foreach (string name in layerOrder) foreach (var p in Check(layers[name])) problems.Add($"layer {name}: {p}");
            foreach (var kv in countries) foreach (var p in Check(kv.Value)) problems.Add($"country {kv.Key}: {p}");
            Rebuild();
            return problems;
        }

        // ---- settling ----

        static bool IsEmpty(JObject o) => o == null || !o.HasValues;

        /// <summary>What wouldn't bind in an override object (an unknown key, a wrong type); empty when it all does.</summary>
        public static List<string> Check(JObject overrides)
        {
            var problems = new List<string>();
            if (overrides != null) Json5FieldBinder.Bind(overrides, new T(), problems, partial: true);
            return problems;
        }

        T Settle(JObject country, bool withLayers = true)
        {
            var t = new T();
            if (baseData != null) Json5FieldBinder.Bind(baseData, t, null);
            if (withLayers) foreach (string name in layerOrder) Json5FieldBinder.Bind(layers[name], t, null, partial: true);
            if (country != null) Json5FieldBinder.Bind(country, t, null, partial: true);
            return t;
        }

        void Rebuild()
        {
            baseValues = Settle(null, withLayers: false);
            global = layerOrder.Count == 0 ? baseValues : Settle(null);
            int size = 0;
            foreach (ushort c in countries.Keys) size = Math.Max(size, c + 1);
            var settled = new T[size];
            foreach (var kv in countries) settled[kv.Key] = Settle(kv.Value);
            byCountry = settled;
            acting = null; // a scope open across a rebuild would hold old values: rebuilds happen between steps
            Version++;
        }
    }
}
