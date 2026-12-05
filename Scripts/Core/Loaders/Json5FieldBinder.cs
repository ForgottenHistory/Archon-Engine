using System;
using System.Collections.Generic;
using System.Reflection;
using Core.Data;
using Newtonsoft.Json.Linq;

namespace Core.Loaders
{
    /// <summary>
    /// ENGINE LAYER: fills an object's public instance fields from a JSON5 object, key by field name. Made for
    /// tuning files (AI defines and the like): a GAME class holds the values with their defaults as field
    /// initialisers, and a data file overrides them without a recompile.
    ///
    /// Supported field types: int, long, bool, float, double, string, FixedPoint64, arrays of int, double and
    /// FixedPoint64, and nested classes (a JSON object binds into the field's existing instance).
    ///
    /// FixedPoint64 values are read exactly: the number's decimal text becomes a fraction (0.6 is 6/10), so a
    /// value in the file gives the same raw value as FixedPoint64.FromFraction with the same ratio in code. Going
    /// through a double instead can differ in the last bit.
    ///
    /// Reflection runs only when binding; callers read plain fields afterwards. Every mismatch (a key without a
    /// field, a field the file leaves out, a value of the wrong type) is added to <c>problems</c> and the field
    /// keeps its value: binding never throws on bad data.
    /// </summary>
    public static class Json5FieldBinder
    {
        /// <summary>Binds <paramref name="data"/> into <paramref name="target"/>'s public instance fields.
        /// <paramref name="problems"/> (may be null) collects what didn't match, each with its dotted path.
        /// <paramref name="partial"/>: the data is an override naming only some fields, so a field it leaves out is
        /// no problem.</summary>
        public static void Bind(JObject data, object target, List<string> problems, string path = "", bool partial = false)
        {
            if (data == null || target == null) return;
            var fields = new Dictionary<string, FieldInfo>(StringComparer.Ordinal);
            foreach (var f in target.GetType().GetFields(BindingFlags.Public | BindingFlags.Instance))
                if (!f.IsInitOnly && !f.IsLiteral) fields[f.Name] = f;

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in data.Properties())
            {
                string at = path.Length == 0 ? p.Name : path + "." + p.Name;
                if (!fields.TryGetValue(p.Name, out var field)) { problems?.Add($"{at}: no such field"); continue; }
                seen.Add(p.Name);
                if (!TryRead(p.Value, field, target, problems, at, partial)) problems?.Add($"{at}: expected {field.FieldType.Name}, got '{p.Value}'");
            }
            if (partial) return;
            foreach (var name in fields.Keys)
                if (!seen.Contains(name)) problems?.Add($"{(path.Length == 0 ? name : path + "." + name)}: not in the file (default kept)");
        }

        /// <summary>Every field of <paramref name="a"/> whose value differs from <paramref name="b"/>'s (same type),
        /// nested classes included, as "path: a (b)". For showing what a file changed from the built-in defaults.</summary>
        public static List<string> Differences(object a, object b, string path = "", List<string> into = null)
        {
            into = into ?? new List<string>();
            if (a == null || b == null || a.GetType() != b.GetType()) return into;
            foreach (var f in a.GetType().GetFields(BindingFlags.Public | BindingFlags.Instance))
            {
                if (f.IsLiteral) continue;
                string at = path.Length == 0 ? f.Name : path + "." + f.Name;
                object va = f.GetValue(a), vb = f.GetValue(b);
                if (IsNested(f.FieldType)) { Differences(va, vb, at, into); continue; }
                if (!SameValue(va, vb)) into.Add($"{at}: {Show(va)} ({Show(vb)})");
            }
            return into;
        }

        static bool IsNested(Type t) => t.IsClass && t != typeof(string) && !t.IsArray;

        static bool SameValue(object a, object b)
        {
            if (a is Array x && b is Array y)
            {
                if (x.Length != y.Length) return false;
                for (int i = 0; i < x.Length; i++) if (!Equals(x.GetValue(i), y.GetValue(i))) return false;
                return true;
            }
            return Equals(a, b);
        }

        static string Show(object v)
        {
            if (v is Array arr)
            {
                var parts = new List<string>();
                foreach (var e in arr) parts.Add(Show(e));
                return "[" + string.Join(", ", parts) + "]";
            }
            if (v is FixedPoint64 fp) return fp.ToDouble().ToString("0.######", System.Globalization.CultureInfo.InvariantCulture);
            if (v is IFormattable fmt) return fmt.ToString(null, System.Globalization.CultureInfo.InvariantCulture);
            return v?.ToString() ?? "null";
        }

        static bool TryRead(JToken token, FieldInfo field, object target, List<string> problems, string at, bool partial)
        {
            Type t = field.FieldType;
            if (IsNested(t))
            {
                if (!(token is JObject obj)) return false;
                object inner = field.GetValue(target);
                if (inner == null) { inner = Activator.CreateInstance(t); field.SetValue(target, inner); }
                Bind(obj, inner, problems, at, partial);
                return true;
            }
            if (t.IsArray)
            {
                if (!(token is JArray arr)) return false;
                Type e = t.GetElementType();
                var result = Array.CreateInstance(e, arr.Count);
                for (int i = 0; i < arr.Count; i++)
                {
                    if (!TryScalar(arr[i], e, out object v)) return false;
                    result.SetValue(v, i);
                }
                field.SetValue(target, result);
                return true;
            }
            if (!TryScalar(token, t, out object value)) return false;
            field.SetValue(target, value);
            return true;
        }

        static bool TryScalar(JToken token, Type t, out object value)
        {
            value = null;
            if (t == typeof(string)) { if (token.Type != JTokenType.String) return false; value = (string)token; return true; }
            if (t == typeof(bool)) { if (token.Type != JTokenType.Boolean) return false; value = (bool)token; return true; }
            if (token.Type != JTokenType.Integer && token.Type != JTokenType.Float) return false;
            if (t == typeof(int))
            {
                if (token.Type != JTokenType.Integer) return false;
                long l = (long)token;
                if (l < int.MinValue || l > int.MaxValue) return false;
                value = (int)l; return true;
            }
            if (t == typeof(long)) { if (token.Type != JTokenType.Integer) return false; value = (long)token; return true; }
            if (t == typeof(double)) { value = (double)token; return true; }
            if (t == typeof(float)) { value = (float)token; return true; }
            if (t == typeof(FixedPoint64)) return TryExact(token, out value);
            return false;
        }

        /// <summary>The number as an exact fraction of a power of ten, then FromFraction: the same raw value code
        /// gets from FromFraction with an equal ratio (truncation of the same rational).</summary>
        static bool TryExact(JToken token, out object value)
        {
            value = null;
            decimal d;
            try { d = token.Type == JTokenType.Integer ? (long)token : Convert.ToDecimal((double)token); } // 15 significant digits: the text as written
            catch (OverflowException) { return false; }
            long denominator = 1;
            while (d != decimal.Truncate(d))
            {
                if (denominator >= 1_000_000_000L) return false; // more than 9 decimals: beyond what tuning needs
                d *= 10; denominator *= 10;
            }
            if (d > int.MaxValue || d < int.MinValue) return false; // FromFraction shifts the numerator by 32 bits
            value = FixedPoint64.FromFraction((long)d, denominator);
            return true;
        }
    }
}
