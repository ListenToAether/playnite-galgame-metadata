using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace GalgameMetadata.Shared
{
    /// <summary>
    /// Minimal dependency-free JSON reader. Parses into a tree of JsonValue nodes.
    /// Strict grammar with bounded nesting depth so malformed or deeply nested payloads
    /// can never cause an unrecoverable StackOverflowException in the host process.
    /// </summary>
    public sealed class JsonValue
    {
        public enum JsonKind { Null, Bool, Number, String, Array, Object }

        /// <summary>Maximum container nesting depth accepted by the parser.</summary>
        public const int MaxDepth = 128;

        public JsonKind NodeType { get; private set; }
        public bool BoolValue { get; private set; }
        public double NumberValue { get; private set; }
        public string StringValue { get; private set; }
        public List<JsonValue> Array { get; private set; }
        public Dictionary<string, JsonValue> Object { get; private set; }

        public static readonly JsonValue Null = new JsonValue { NodeType = JsonKind.Null };

        private JsonValue() { }

        public bool IsNull { get { return NodeType == JsonKind.Null; } }
        public bool IsObject { get { return NodeType == JsonKind.Object; } }
        public bool IsArray { get { return NodeType == JsonKind.Array; } }
        public bool IsString { get { return NodeType == JsonKind.String; } }

        public JsonValue this[string key]
        {
            get
            {
                JsonValue v;
                if (NodeType == JsonKind.Object && Object != null && key != null && Object.TryGetValue(key, out v)) return v;
                return Null;
            }
        }

        public JsonValue this[int index]
        {
            get
            {
                if (NodeType == JsonKind.Array && Array != null && index >= 0 && index < Array.Count) return Array[index];
                return Null;
            }
        }

        public int Count
        {
            get
            {
                if (NodeType == JsonKind.Array) return Array == null ? 0 : Array.Count;
                if (NodeType == JsonKind.Object) return Object == null ? 0 : Object.Count;
                return 0;
            }
        }

        public IEnumerable<JsonValue> Items
        {
            get
            {
                if (NodeType == JsonKind.Array && Array != null) return Array;
                return new JsonValue[0];
            }
        }

        public IEnumerable<KeyValuePair<string, JsonValue>> Properties
        {
            get
            {
                if (NodeType == JsonKind.Object && Object != null) return Object;
                return new KeyValuePair<string, JsonValue>[0];
            }
        }

        /// <summary>String form of a scalar; null for arrays/objects/null.</summary>
        public string AsString
        {
            get
            {
                switch (NodeType)
                {
                    case JsonKind.String: return StringValue;
                    case JsonKind.Number: return NumberValue.ToString(CultureInfo.InvariantCulture);
                    case JsonKind.Bool: return BoolValue ? "true" : "false";
                    default: return null;
                }
            }
        }

        public string AsTrimmedString
        {
            get
            {
                var s = AsString;
                if (s == null) return null;
                s = s.Trim();
                return s.Length == 0 ? null : s;
            }
        }

        public double? AsNumber
        {
            get
            {
                if (NodeType == JsonKind.Number) return NumberValue;
                if (NodeType == JsonKind.String)
                {
                    double d;
                    if (double.TryParse(StringValue, NumberStyles.Float, CultureInfo.InvariantCulture, out d) &&
                        !double.IsNaN(d) && !double.IsInfinity(d))
                        return d;
                }
                return null;
            }
        }

        public int? AsInt
        {
            get
            {
                var d = AsNumber;
                if (!d.HasValue || double.IsNaN(d.Value) || double.IsInfinity(d.Value)) return null;
                if (d.Value > int.MaxValue || d.Value < int.MinValue) return null;
                return (int)Math.Round(d.Value);
            }
        }

        public bool? AsBool
        {
            get
            {
                if (NodeType == JsonKind.Bool) return BoolValue;
                if (NodeType == JsonKind.Number) return NumberValue != 0;
                if (NodeType == JsonKind.String)
                {
                    var s = StringValue.Trim().ToLowerInvariant();
                    if (s == "true" || s == "1" || s == "yes") return true;
                    if (s == "false" || s == "0" || s == "no") return false;
                }
                return null;
            }
        }

        public static JsonValue Parse(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                throw new FormatException("JSON text is empty.");
            int pos = 0;
            if (text[0] == '\uFEFF') pos = 1;
            SkipWhitespace(text, ref pos);
            if (pos >= text.Length)
                throw new FormatException("JSON text contains no value.");
            var value = ParseValue(text, ref pos, 0);
            SkipWhitespace(text, ref pos);
            if (pos < text.Length)
                throw new FormatException("Unexpected trailing characters after JSON value at position " + pos + ".");
            return value ?? Null;
        }

        public static bool TryParse(string text, out JsonValue value)
        {
            try
            {
                value = Parse(text);
                return true;
            }
            catch (Exception)
            {
                value = Null;
                return false;
            }
        }

        private static JsonValue ParseValue(string s, ref int pos, int depth)
        {
            if (depth > MaxDepth)
                throw new FormatException("JSON nesting depth exceeds the limit of " + MaxDepth + ".");
            SkipWhitespace(s, ref pos);
            if (pos >= s.Length)
                throw new FormatException("Unexpected end of JSON input.");
            char c = s[pos];
            switch (c)
            {
                case '{': return ParseObject(s, ref pos, depth);
                case '[': return ParseArray(s, ref pos, depth);
                case '"': return String(ParseString(s, ref pos));
                case 't':
                    Expect(s, ref pos, "true");
                    return new JsonValue { NodeType = JsonKind.Bool, BoolValue = true };
                case 'f':
                    Expect(s, ref pos, "false");
                    return new JsonValue { NodeType = JsonKind.Bool, BoolValue = false };
                case 'n':
                    Expect(s, ref pos, "null");
                    return Null;
                default:
                    if (c == '-' || (c >= '0' && c <= '9'))
                        return ParseNumber(s, ref pos);
                    throw new FormatException("Unexpected character '" + c + "' at position " + pos + ".");
            }
        }

        private static JsonValue ParseObject(string s, ref int pos, int depth)
        {
            var obj = new JsonValue { NodeType = JsonKind.Object, Object = new Dictionary<string, JsonValue>(StringComparer.OrdinalIgnoreCase) };
            pos++; // {
            SkipWhitespace(s, ref pos);
            if (pos < s.Length && s[pos] == '}')
            {
                pos++;
                return obj;
            }
            while (true)
            {
                SkipWhitespace(s, ref pos);
                if (pos >= s.Length || s[pos] != '"')
                    throw new FormatException("Expected string property name at position " + pos + ".");
                string key = ParseString(s, ref pos);
                SkipWhitespace(s, ref pos);
                if (pos >= s.Length || s[pos] != ':')
                    throw new FormatException("Expected ':' after property name at position " + pos + ".");
                pos++;
                JsonValue val = ParseValue(s, ref pos, depth + 1);
                obj.Object[key] = val ?? Null;
                SkipWhitespace(s, ref pos);
                if (pos >= s.Length)
                    throw new FormatException("Unterminated JSON object.");
                if (s[pos] == '}')
                {
                    pos++;
                    return obj;
                }
                if (s[pos] != ',')
                    throw new FormatException("Expected ',' or '}' in object at position " + pos + ".");
                pos++;
            }
        }

        private static JsonValue ParseArray(string s, ref int pos, int depth)
        {
            var arr = new JsonValue { NodeType = JsonKind.Array, Array = new List<JsonValue>() };
            pos++; // [
            SkipWhitespace(s, ref pos);
            if (pos < s.Length && s[pos] == ']')
            {
                pos++;
                return arr;
            }
            while (true)
            {
                JsonValue val = ParseValue(s, ref pos, depth + 1);
                arr.Array.Add(val ?? Null);
                SkipWhitespace(s, ref pos);
                if (pos >= s.Length)
                    throw new FormatException("Unterminated JSON array.");
                if (s[pos] == ']')
                {
                    pos++;
                    return arr;
                }
                if (s[pos] != ',')
                    throw new FormatException("Expected ',' or ']' in array at position " + pos + ".");
                pos++;
            }
        }

        private static string ParseString(string s, ref int pos)
        {
            var sb = new StringBuilder();
            pos++; // opening quote
            while (pos < s.Length)
            {
                char c = s[pos++];
                if (c == '"') return sb.ToString();
                if (c < 0x20)
                    throw new FormatException("Unescaped control character in JSON string at position " + (pos - 1) + ".");
                if (c != '\\') { sb.Append(c); continue; }
                if (pos >= s.Length) break;
                char e = s[pos++];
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
                        if (pos + 4 > s.Length)
                            throw new FormatException("Incomplete \\u escape in JSON string.");
                        int code;
                        if (!int.TryParse(s.Substring(pos, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out code))
                            throw new FormatException("Invalid hex digits in \\u escape at position " + pos + ".");
                        sb.Append((char)code);
                        pos += 4;
                        break;
                    default:
                        throw new FormatException("Invalid escape character '\\" + e + "' in JSON string.");
                }
            }
            throw new FormatException("Unterminated JSON string.");
        }

        private static JsonValue ParseNumber(string s, ref int pos)
        {
            int start = pos;
            if (pos < s.Length && s[pos] == '-') pos++;

            if (pos >= s.Length) throw new FormatException("Invalid number at end of input.");
            if (s[pos] == '0')
            {
                pos++;
                if (pos < s.Length && s[pos] >= '0' && s[pos] <= '9')
                    throw new FormatException("Leading zeros are not allowed in JSON numbers.");
            }
            else if (s[pos] >= '1' && s[pos] <= '9')
            {
                while (pos < s.Length && s[pos] >= '0' && s[pos] <= '9') pos++;
            }
            else
            {
                throw new FormatException("Invalid number at position " + start + ".");
            }

            if (pos < s.Length && s[pos] == '.')
            {
                pos++;
                int fracStart = pos;
                while (pos < s.Length && s[pos] >= '0' && s[pos] <= '9') pos++;
                if (pos == fracStart) throw new FormatException("Expected digits after decimal point.");
            }

            if (pos < s.Length && (s[pos] == 'e' || s[pos] == 'E'))
            {
                pos++;
                if (pos < s.Length && (s[pos] == '+' || s[pos] == '-')) pos++;
                int expStart = pos;
                while (pos < s.Length && s[pos] >= '0' && s[pos] <= '9') pos++;
                if (pos == expStart) throw new FormatException("Expected digits in exponent.");
            }

            double d;
            if (!double.TryParse(s.Substring(start, pos - start), NumberStyles.Float, CultureInfo.InvariantCulture, out d) ||
                double.IsNaN(d) || double.IsInfinity(d))
                throw new FormatException("Number out of range or not parseable at position " + start + ".");

            return new JsonValue { NodeType = JsonKind.Number, NumberValue = d };
        }

        private static void Expect(string s, ref int pos, string literal)
        {
            if (pos + literal.Length <= s.Length && string.CompareOrdinal(s, pos, literal, 0, literal.Length) == 0)
                pos += literal.Length;
            else
                throw new FormatException("Invalid literal at position " + pos + ", expected '" + literal + "'.");
        }

        private static void SkipWhitespace(string s, ref int pos)
        {
            while (pos < s.Length)
            {
                char c = s[pos];
                if (c == ' ' || c == '\t' || c == '\r' || c == '\n') pos++;
                else break;
            }
        }

        private static JsonValue String(string v)
        {
            return new JsonValue { NodeType = JsonKind.String, StringValue = v ?? string.Empty };
        }
    }

    /// <summary>Dotted-path helpers over JsonValue, tolerant of missing data.</summary>
    public static class J
    {
        public static JsonValue Get(JsonValue root, string path)
        {
            if (root == null) return JsonValue.Null;
            if (string.IsNullOrEmpty(path)) return root;
            var node = root;
            foreach (var part in path.Split('.'))
            {
                if (part.Length == 0) continue;
                if (node == null) return JsonValue.Null;
                int idx;
                // Only treat numeric path segments as array indices when the current node IS an array;
                // objects with numeric string keys (e.g. "2024") must be looked up by key.
                if (node.NodeType == JsonValue.JsonKind.Array && int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out idx))
                    node = node[idx];
                else
                    node = node[part];
                if (node == null) return JsonValue.Null;
            }
            return node;
        }

        public static string Str(JsonValue root, string path)
        {
            return Get(root, path).AsTrimmedString;
        }

        public static string Str(JsonValue node)
        {
            return node == null ? null : node.AsTrimmedString;
        }

        public static int? Int(JsonValue root, string path)
        {
            return Get(root, path).AsInt;
        }

        public static double? Num(JsonValue root, string path)
        {
            return Get(root, path).AsNumber;
        }

        public static bool? Bool(JsonValue root, string path)
        {
            return Get(root, path).AsBool;
        }

        public static IEnumerable<JsonValue> Arr(JsonValue root, string path)
        {
            return Get(root, path).Items;
        }

        public static bool Has(JsonValue root, string path)
        {
            var v = Get(root, path);
            return v != null && !v.IsNull;
        }

        /// <summary>Returns the first non-empty string among the given dotted paths.</summary>
        public static string FirstStr(JsonValue root, params string[] paths)
        {
            foreach (var p in paths)
            {
                var v = Str(root, p);
                if (!string.IsNullOrEmpty(v)) return v;
            }
            return null;
        }

        public static List<string> StrList(JsonValue root, string path)
        {
            var list = new List<string>();
            foreach (var item in Arr(root, path))
            {
                var s = item.AsTrimmedString;
                if (!string.IsNullOrEmpty(s)) list.Add(s);
            }
            return list;
        }

        /// <summary>Collects a string field from every object inside the array at <paramref name="path"/>.</summary>
        public static List<string> StrListOf(JsonValue root, string path, string field)
        {
            var list = new List<string>();
            foreach (var item in Arr(root, path))
            {
                var s = item[field].AsTrimmedString;
                if (!string.IsNullOrEmpty(s) && !list.Contains(s)) list.Add(s);
            }
            return list;
        }
    }
}
