// Lossless JSON for scene records (scene replay 설계 3판 2.1, 2.9): strings are written with full escaping and read
// back to the same text, numbers are kept as their text (JNum) so nothing passes through a runtime's float parser,
// object keys keep their order on writing and are read into ordinal dictionaries. No Unity, no reflection.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

public static class AISceneJson
{
    /// <summary>A number as written (read back without float conversion).</summary>
    public sealed class JNum { public readonly string Text; public JNum(string t) { Text = t; } public override string ToString() => Text; }

    public static void Str(StringBuilder sb, string s)
    {
        sb.Append('"');
        if (s != null)
            foreach (char ch in s)
            {
                switch (ch)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (ch < 0x20 || ch == (char)0x2028 || ch == (char)0x2029) sb.Append("\\u").Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
                        else sb.Append(ch);
                        break;
                }
            }
        sb.Append('"');
    }
    public static string Str(string s) { var sb = new StringBuilder(); Str(sb, s); return sb.ToString(); }
    public static void Num(StringBuilder sb, long v) => sb.Append(v.ToString(CultureInfo.InvariantCulture));
    public static void Num(StringBuilder sb, float v) => sb.Append(JsonNumber(AIFmt.Raw(v)));
    public static void Num(StringBuilder sb, double v) => sb.Append(JsonNumber(AIFmt.Raw(v)));
    // NaN / infinities are not JSON numbers: written as strings (read back by AsFloat)
    static string JsonNumber(string raw) => raw == "NaN" || raw == "Infinity" || raw == "-Infinity" ? "\"" + raw + "\"" : raw;

    // ---- reading

    public static object Parse(string text)
    {
        int i = 0;
        object v = Val(text, ref i);
        Ws(text, ref i);
        if (i != text.Length) throw new FormatException("scene json: text after the value at " + i);
        return v;
    }

    static void Ws(string t, ref int i) { while (i < t.Length && (t[i] == ' ' || t[i] == '\t' || t[i] == '\n' || t[i] == '\r')) i++; }

    static object Val(string t, ref int i)
    {
        Ws(t, ref i);
        if (i >= t.Length) throw new FormatException("scene json: unexpected end");
        char c = t[i];
        if (c == '{')
        {
            var o = new Dictionary<string, object>(StringComparer.Ordinal);
            i++; Ws(t, ref i);
            if (i < t.Length && t[i] == '}') { i++; return o; }
            while (true)
            {
                Ws(t, ref i);
                string k = StrVal(t, ref i);
                Ws(t, ref i);
                if (i >= t.Length || t[i] != ':') throw new FormatException("scene json: ':' expected at " + i);
                i++;
                o[k] = Val(t, ref i);
                Ws(t, ref i);
                if (i < t.Length && t[i] == ',') { i++; continue; }
                if (i < t.Length && t[i] == '}') { i++; return o; }
                throw new FormatException("scene json: ',' or '}' expected at " + i);
            }
        }
        if (c == '[')
        {
            var l = new List<object>();
            i++; Ws(t, ref i);
            if (i < t.Length && t[i] == ']') { i++; return l; }
            while (true)
            {
                l.Add(Val(t, ref i));
                Ws(t, ref i);
                if (i < t.Length && t[i] == ',') { i++; continue; }
                if (i < t.Length && t[i] == ']') { i++; return l; }
                throw new FormatException("scene json: ',' or ']' expected at " + i);
            }
        }
        if (c == '"') return StrVal(t, ref i);
        if (Match(t, ref i, "true")) return true;
        if (Match(t, ref i, "false")) return false;
        if (Match(t, ref i, "null")) return null;
        int s = i;
        while (i < t.Length && (char.IsDigit(t[i]) || t[i] == '-' || t[i] == '+' || t[i] == '.' || t[i] == 'e' || t[i] == 'E')) i++;
        if (i == s) throw new FormatException("scene json: value expected at " + i);
        return new JNum(t.Substring(s, i - s));
    }

    static bool Match(string t, ref int i, string w)
    {
        if (string.CompareOrdinal(t, i, w, 0, w.Length) != 0) return false;
        i += w.Length; return true;
    }

    static string StrVal(string t, ref int i)
    {
        if (i >= t.Length || t[i] != '"') throw new FormatException("scene json: string expected at " + i);
        i++;
        var sb = new StringBuilder();
        while (true)
        {
            if (i >= t.Length) throw new FormatException("scene json: unterminated string");
            char c = t[i++];
            if (c == '"') return sb.ToString();
            if (c != '\\') { sb.Append(c); continue; }
            char e = t[i++];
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
                case 'u': sb.Append((char)int.Parse(t.Substring(i, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture)); i += 4; break;
                default: throw new FormatException("scene json: bad escape at " + i);
            }
        }
    }

    // ---- accessors (missing or wrong type: the default)
    public static string GetS(Dictionary<string, object> o, string k, string def = "") => o != null && o.TryGetValue(k, out var v) && v is string s ? s : def;
    public static long GetL(Dictionary<string, object> o, string k, long def = 0) => o != null && o.TryGetValue(k, out var v) && v is JNum n ? long.Parse(n.Text, CultureInfo.InvariantCulture) : def;
    public static int GetI(Dictionary<string, object> o, string k, int def = 0) => (int)GetL(o, k, def);
    public static bool GetB(Dictionary<string, object> o, string k, bool def = false) => o != null && o.TryGetValue(k, out var v) && v is bool b ? b : def;
    public static float GetF(Dictionary<string, object> o, string k, float def = 0f) => o != null && o.TryGetValue(k, out var v) ? AsFloat(v, def) : def;
    public static Dictionary<string, object> GetO(Dictionary<string, object> o, string k) => o != null && o.TryGetValue(k, out var v) ? v as Dictionary<string, object> : null;
    public static List<object> GetA(Dictionary<string, object> o, string k) => o != null && o.TryGetValue(k, out var v) ? v as List<object> : null;
    public static int AsInt(object v) => v is JNum n ? int.Parse(n.Text, CultureInfo.InvariantCulture) : 0;
    public static float AsFloat(object v, float def = 0f) => v is JNum n ? AIFmt.ParseRaw(n.Text) : v is string s ? AIFmt.ParseRaw(s) : def;
}
