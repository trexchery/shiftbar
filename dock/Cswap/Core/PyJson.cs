// JSON read and written exactly as Python's json module does, over JsonNode: key order kept, a repeated key
// keeps its first place and its last value, floats stay floats (1.0), whole numbers of any size survive,
// NaN and Infinity pass, ensure_ascii by default. No reflection.
//
// Read values with the extension methods below (Str, Num, Int, Bool, Truthy): JsonValue.GetValue<int>()
// and friends throw when the stored number type differs.
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Cswap;

/// <summary>json.JSONDecodeError, with Python's text.</summary>
internal sealed class JsonError(string message, string text, int position) : ValueError(Describe(message, text, position))
{
    private static string Describe(string message, string text, int position)
    {
        var at = Math.Min(position, text.Length);
        var line = 1 + text.AsSpan(0, at).Count('\n');
        var column = at - (at == 0 ? -1 : text.LastIndexOf('\n', at - 1));
        return $"{message}: line {line} column {column} (char {position})";
    }
}

internal static class PyJson
{
    private const int MaxDepth = 900; // Python gives up around its recursion limit

    /// <summary>json.loads. "null" gives a null node.</summary>
    public static JsonNode? Parse(string text)
    {
        var reader = new Reader(text);
        if (text.Length > 0 && text[0] == '﻿') throw new JsonError("Unexpected UTF-8 BOM (decode using utf-8-sig)", text, 0);
        reader.Space();
        var node = reader.Value(0);
        reader.Space();
        if (reader.At < text.Length) throw new JsonError("Extra data", text, reader.At);
        return node;
    }

    public static bool TryParse(string? text, out JsonNode? node)
    {
        node = null;
        if (text is null) return false;
        try { node = Parse(text); return true; }
        catch (JsonError) { return false; }
    }

    /// <summary>json.loads of a text that must hold an object; null when it holds something else or nothing.</summary>
    public static JsonObject? ParseObject(string? text) => TryParse(text, out var n) ? n as JsonObject : null;

    /// <summary>
    /// json.dumps. Without an indent the separators are ", " and ": " (Python's default); compact gives
    /// "," and ":" as separators=(",", ":").
    /// </summary>
    public static string Dumps(JsonNode? node, int? indent = null, bool compact = false, bool ensureAscii = true,
        bool sortKeys = false)
    {
        var sb = new StringBuilder();
        Write(sb, node, indent, compact, ensureAscii, sortKeys, 0);
        return sb.ToString();
    }

    public static JsonObject Obj(params (string Key, JsonNode? Value)[] items)
    {
        var o = new JsonObject();
        foreach (var (k, v) in items) o[k] = v;
        return o;
    }

    /// <summary>A list. (JsonArray.Add("text") picks the generic, reflection-based overload: use this.)</summary>
    public static JsonArray Arr(IEnumerable<JsonNode?> items) => new([.. items]);
    public static JsonArray Strings(IEnumerable<string?> items) => new([.. items.Select(s => (JsonNode?)s)]);
    public static JsonArray Numbers(IEnumerable<long> items) => new([.. items.Select(n => (JsonNode?)n)]);

    // ---- reading values ----------------------------------------------------------------------

    public static string? Str(this JsonNode? node) => node is JsonValue v && v.TryGetValue(out string? s) ? s : null;

    public static bool? Bool(this JsonNode? node)
    {
        if (node is not JsonValue v) return null;
        if (v.TryGetValue(out bool b)) return b;
        return null;
    }

    /// <summary>A number (never a bool) as double; null otherwise.</summary>
    public static double? Num(this JsonNode? node)
    {
        if (node is not JsonValue v) return null;
        if (v.TryGetValue(out double d)) return d;
        if (v.TryGetValue(out long l)) return l;
        if (v.TryGetValue(out int i)) return i;
        if (v.TryGetValue(out float f)) return f;
        if (v.TryGetValue(out decimal m)) return (double)m;
        if (v.TryGetValue(out uint ui)) return ui;
        if (v.TryGetValue(out ulong ul)) return ul;
        if (v.TryGetValue(out short sh)) return sh;
        if (v.TryGetValue(out byte by)) return by;
        if (v.TryGetValue(out JsonElement e) && e.ValueKind == JsonValueKind.Number)
            return double.Parse(e.GetRawText(), CultureInfo.InvariantCulture);
        return null;
    }

    /// <summary>A Python int (not a float, not a bool) that fits in a long.</summary>
    public static long? Int(this JsonNode? node)
    {
        if (node is not JsonValue v) return null;
        if (v.TryGetValue(out long l)) return l;
        if (v.TryGetValue(out int i)) return i;
        if (v.TryGetValue(out uint ui)) return ui;
        if (v.TryGetValue(out short sh)) return sh;
        if (v.TryGetValue(out byte by)) return by;
        if (v.TryGetValue(out ulong ul)) return ul <= long.MaxValue ? (long)ul : null;
        if (v.TryGetValue(out JsonElement e) && e.ValueKind == JsonValueKind.Number)
            return long.TryParse(e.GetRawText(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ? n : null;
        return null;
    }

    public static bool IsNumber(this JsonNode? node) => node.Num() is not null;
    public static bool IsInt(this JsonNode? node) =>
        node.Int() is not null || (node is JsonValue v && v.TryGetValue(out JsonElement e) && IsWhole(e));

    private static bool IsWhole(JsonElement e) =>
        e.ValueKind == JsonValueKind.Number && e.GetRawText().AsSpan().IndexOfAny('.', 'e', 'E') < 0;

    /// <summary>Python's truth value of a parsed value.</summary>
    public static bool Truthy(this JsonNode? node) => node switch
    {
        null => false,
        JsonObject o => o.Count > 0,
        JsonArray a => a.Count > 0,
        _ when node.Str() is { } s => s.Length > 0,
        _ when node.Bool() is { } b => b,
        _ => node.Num() is not { } n || n != 0,
    };

    /// <summary>dict.get: null when the node is no object or lacks the key.</summary>
    public static JsonNode? Get(this JsonNode? node, string key) =>
        node is JsonObject o && o.TryGetPropertyValue(key, out var v) ? v : null;

    public static bool Has(this JsonNode? node, string key) => node is JsonObject o && o.ContainsKey(key);

    /// <summary>dict.setdefault for a nested object.</summary>
    public static JsonNode? SetDefault(this JsonObject o, string key, JsonNode? value)
    {
        if (o.TryGetPropertyValue(key, out var existing)) return existing;
        o[key] = value;
        return value;
    }

    /// <summary>copy.deepcopy (a JsonNode cannot sit in two trees).</summary>
    public static T? Clone<T>(this T? node) where T : JsonNode => (T?)node?.DeepClone();

    /// <summary>Python's ==, with 1 == 1.0.</summary>
    public static bool Same(JsonNode? a, JsonNode? b)
    {
        switch (a)
        {
            case null: return b is null;
            case JsonObject x:
                return b is JsonObject y && x.Count == y.Count &&
                       x.All(p => y.TryGetPropertyValue(p.Key, out var other) && Same(p.Value, other));
            case JsonArray x:
                return b is JsonArray z && x.Count == z.Count && !x.Where((t, i) => !Same(t, z[i])).Any();
            default:
                if (a.Str() is { } s) return b.Str() == s;
                double? p1 = a.Bool() is { } ab ? (ab ? 1 : 0) : a.Num();
                double? p2 = b.Bool() is { } bb ? (bb ? 1 : 0) : b.Num();
                return p1 is not null && p1 == p2;
        }
    }

    // ---- writing ----------------------------------------------------------------------------

    private static void Write(StringBuilder sb, JsonNode? node, int? indent, bool compact, bool ascii, bool sort, int level)
    {
        switch (node)
        {
            case null:
                sb.Append("null");
                return;
            case JsonObject o:
            {
                if (o.Count == 0) { sb.Append("{}"); return; }
                sb.Append('{');
                var first = true;
                IEnumerable<KeyValuePair<string, JsonNode?>> items = sort ? o.OrderBy(p => p.Key, CodePointOrder.Instance) : o;
                foreach (var (key, value) in items)
                {
                    Separate(sb, indent, compact, level + 1, ref first);
                    WriteString(sb, key, ascii);
                    sb.Append(compact ? ":" : ": ");
                    Write(sb, value, indent, compact, ascii, sort, level + 1);
                }
                NewLine(sb, indent, level);
                sb.Append('}');
                return;
            }
            case JsonArray a:
            {
                if (a.Count == 0) { sb.Append("[]"); return; }
                sb.Append('[');
                var first = true;
                foreach (var item in a)
                {
                    Separate(sb, indent, compact, level + 1, ref first);
                    Write(sb, item, indent, compact, ascii, sort, level + 1);
                }
                NewLine(sb, indent, level);
                sb.Append(']');
                return;
            }
        }
        var v = (JsonValue)node;
        if (v.TryGetValue(out string? s)) WriteString(sb, s!, ascii);
        else if (v.TryGetValue(out bool b)) sb.Append(b ? "true" : "false");
        else if (v.TryGetValue(out JsonElement e))
        {
            var raw = e.GetRawText();
            if (e.ValueKind != JsonValueKind.Number) sb.Append(raw);
            else if (IsWhole(e)) sb.Append(raw == "-0" ? "0" : raw);
            else sb.Append(Float(double.Parse(raw, CultureInfo.InvariantCulture)));
        }
        else if (v.TryGetValue(out double d)) sb.Append(Float(d));
        else if (v.TryGetValue(out float f)) sb.Append(Float(f));
        else if (v.TryGetValue(out decimal m)) sb.Append(Float((double)m));
        else if (v.TryGetValue(out BigInteger big)) sb.Append(big.ToString(CultureInfo.InvariantCulture));
        else if (v.Int() is { } n) sb.Append(n.ToString(CultureInfo.InvariantCulture));
        else if (v.TryGetValue(out ulong ul)) sb.Append(ul.ToString(CultureInfo.InvariantCulture));
        else if (v.TryGetValue(out char c)) WriteString(sb, c.ToString(), ascii);
        else throw new InvalidOperationException("A value of a type JSON output does not know");
    }

    private static string Float(double d) =>
        double.IsNaN(d) ? "NaN" : double.IsPositiveInfinity(d) ? "Infinity" : double.IsNegativeInfinity(d) ? "-Infinity" : PyCompat.Repr(d);

    private static void Separate(StringBuilder sb, int? indent, bool compact, int level, ref bool first)
    {
        if (!first) sb.Append(compact || indent is not null ? "," : ", ");
        first = false;
        NewLine(sb, indent, level);
    }

    private static void NewLine(StringBuilder sb, int? indent, int level)
    {
        if (indent is { } n) sb.Append('\n').Append(' ', n * level);
    }

    private static void WriteString(StringBuilder sb, string s, bool ascii)
    {
        sb.Append('"');
        foreach (var c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                default:
                    if (c < 0x20 || (ascii && c > 0x7e)) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    else sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
    }

    private ref struct Reader(string text)
    {
        private readonly string _text = text;
        public int At;

        public void Space()
        {
            while (At < _text.Length && _text[At] is ' ' or '\t' or '\n' or '\r') At++;
        }

        private bool Take(string word)
        {
            if (string.CompareOrdinal(_text, At, word, 0, word.Length) != 0 || At + word.Length > _text.Length) return false;
            At += word.Length;
            return true;
        }

        public JsonNode? Value(int depth)
        {
            if (At >= _text.Length) throw new JsonError("Expecting value", _text, At);
            if (depth > MaxDepth) throw new JsonError("Nested too deeply", _text, At);
            var c = _text[At];
            if (c == '"') return JsonValue.Create(String());
            if (c == '{') return Object(depth);
            if (c == '[') return Array(depth);
            if (Take("null")) return null;
            if (Take("true")) return JsonValue.Create(true);
            if (Take("false")) return JsonValue.Create(false);
            if (Take("NaN")) return JsonValue.Create(double.NaN);
            if (Take("Infinity")) return JsonValue.Create(double.PositiveInfinity);
            if (Take("-Infinity")) return JsonValue.Create(double.NegativeInfinity);
            return Number();
        }

        private JsonObject Object(int depth)
        {
            At++;
            var o = new JsonObject();
            Space();
            if (At < _text.Length && _text[At] == '}') { At++; return o; }
            while (true)
            {
                if (At >= _text.Length || _text[At] != '"') throw new JsonError("Expecting property name enclosed in double quotes", _text, At);
                var key = String();
                Space();
                if (At >= _text.Length || _text[At] != ':') throw new JsonError("Expecting ':' delimiter", _text, At);
                At++;
                Space();
                o[key] = Value(depth + 1);
                Space();
                if (At < _text.Length && _text[At] == '}') { At++; return o; }
                if (At >= _text.Length || _text[At] != ',') throw new JsonError("Expecting ',' delimiter", _text, At);
                var comma = At++;
                Space();
                if (At < _text.Length && _text[At] == '}') throw new JsonError("Illegal trailing comma before end of object", _text, comma);
            }
        }

        private JsonArray Array(int depth)
        {
            At++;
            var a = new JsonArray();
            Space();
            if (At < _text.Length && _text[At] == ']') { At++; return a; }
            while (true)
            {
                a.Add((JsonNode?)Value(depth + 1));
                Space();
                if (At < _text.Length && _text[At] == ']') { At++; return a; }
                if (At >= _text.Length || _text[At] != ',') throw new JsonError("Expecting ',' delimiter", _text, At);
                var comma = At++;
                Space();
                if (At < _text.Length && _text[At] == ']') throw new JsonError("Illegal trailing comma before end of array", _text, comma);
            }
        }

        private JsonNode Number()
        {
            var start = At;
            var whole = true;
            if (At < _text.Length && _text[At] == '-') At++;
            if (At >= _text.Length || !char.IsAsciiDigit(_text[At])) throw new JsonError("Expecting value", _text, start);
            if (_text[At] == '0') At++;
            else while (At < _text.Length && char.IsAsciiDigit(_text[At])) At++;
            if (At + 1 < _text.Length && _text[At] == '.' && char.IsAsciiDigit(_text[At + 1]))
            {
                whole = false;
                for (At += 1; At < _text.Length && char.IsAsciiDigit(_text[At]); At++) { }
            }
            if (At < _text.Length && _text[At] is 'e' or 'E')
            {
                var mark = At + 1;
                if (mark < _text.Length && _text[mark] is '+' or '-') mark++;
                if (mark < _text.Length && char.IsAsciiDigit(_text[mark]))
                {
                    whole = false;
                    for (At = mark; At < _text.Length && char.IsAsciiDigit(_text[At]); At++) { }
                }
            }
            var raw = _text.AsSpan(start, At - start);
            if (!whole) return JsonValue.Create(double.Parse(raw, NumberStyles.Float, CultureInfo.InvariantCulture));
            if (long.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l)) return JsonValue.Create(l);
            if (raw.Length > 4300) throw new JsonError("Integer too long", _text, start);
            using var document = JsonDocument.Parse(raw.ToString());
            return JsonValue.Create(document.RootElement.Clone())!;
        }

        private string String()
        {
            var start = At++;
            var sb = new StringBuilder();
            while (true)
            {
                if (At >= _text.Length) throw new JsonError("Unterminated string starting at", _text, start);
                var c = _text[At++];
                if (c == '"') return sb.ToString();
                if (c < 0x20) throw new JsonError("Invalid control character at", _text, At - 1);
                if (c != '\\') { sb.Append(c); continue; }
                if (At >= _text.Length) throw new JsonError("Unterminated string starting at", _text, start);
                var e = _text[At++];
                switch (e)
                {
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case '/': sb.Append('/'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'u':
                        if (At + 4 > _text.Length ||
                            !ushort.TryParse(_text.AsSpan(At, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var u))
                            throw new JsonError("Invalid \\uXXXX escape", _text, At - 1);
                        sb.Append((char)u);
                        At += 4;
                        break;
                    default: throw new JsonError("Invalid \\escape", _text, At - 2);
                }
            }
        }
    }
}

/// <summary>The order Python sorts strings in (by code point, not UTF-16 unit).</summary>
internal sealed class CodePointOrder : IComparer<string>
{
    public static readonly CodePointOrder Instance = new();
    public int Compare(string? a, string? b)
    {
        var x = a!.EnumerateRunes().GetEnumerator();
        var y = b!.EnumerateRunes().GetEnumerator();
        while (true)
        {
            var hx = x.MoveNext();
            var hy = y.MoveNext();
            if (!hx || !hy) return hx.CompareTo(hy);
            var c = x.Current.Value.CompareTo(y.Current.Value);
            if (c != 0) return c;
        }
    }
}
