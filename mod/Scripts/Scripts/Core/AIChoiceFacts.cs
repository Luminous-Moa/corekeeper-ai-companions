// The facts of one choice (scene replay 설계 3판 2.2, 2.6): what a Core generator (Gen.X, S0b on) decides a choice is,
// from which a Core renderer (Render.X) writes its words and the game's factory (AIChoiceFactory) makes the
// AICandidate the body runs. Only facts: kind, key, target entity, tile and named values; never a ready sentence
// (a sentence made elsewhere goes through the scene's prose list). Named values are kept as canonical text so a scene
// keeps them exactly and Core reads them back the same on every runtime: int as decimal, float as AIFmt.Raw, bool as
// 1/0. This is the S0 frame; the first area that fills it is the common controls (S0b).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

public sealed class ChoiceFacts
{
    public string Kind = "", Key = "";
    public EntRef Ent;
    public int TileX, TileY;
    // ordinal order, so the scene text does not depend on insertion order
    public readonly SortedDictionary<string, string> Values = new SortedDictionary<string, string>(StringComparer.Ordinal);

    public ChoiceFacts Set(string name, int v) { Values[name] = v.ToString(CultureInfo.InvariantCulture); return this; }
    public ChoiceFacts Set(string name, float v) { Values[name] = AIFmt.Raw(v); return this; }
    public ChoiceFacts Set(string name, bool v) { Values[name] = v ? "1" : "0"; return this; }
    public ChoiceFacts Set(string name, string v) { Values[name] = v ?? ""; return this; }

    public bool Has(string name) => Values.ContainsKey(name);
    public int Int(string name, int def = 0) => Values.TryGetValue(name, out var s) ? int.Parse(s, CultureInfo.InvariantCulture) : def;
    public float Float(string name, float def = 0f) => Values.TryGetValue(name, out var s) ? AIFmt.ParseRaw(s) : def;
    public bool Bool(string name, bool def = false) => Values.TryGetValue(name, out var s) ? s == "1" : def;
    public string Str(string name, string def = "") => Values.TryGetValue(name, out var s) ? s : def;

    /// <summary>One JSON object: {"kind":..,"key":..,"ent":"i:v","tile":[x,y],"v":{..}} (keys in ordinal order).</summary>
    public void WriteJson(StringBuilder sb)
    {
        sb.Append("{\"kind\":"); AISceneJson.Str(sb, Kind);
        sb.Append(",\"key\":"); AISceneJson.Str(sb, Key);
        if (!Ent.IsNull) { sb.Append(",\"ent\":"); AISceneJson.Str(sb, Ent.ToString()); }
        sb.Append(",\"tile\":[").Append(TileX.ToString(CultureInfo.InvariantCulture)).Append(',').Append(TileY.ToString(CultureInfo.InvariantCulture)).Append(']');
        if (Values.Count > 0)
        {
            sb.Append(",\"v\":{");
            bool first = true;
            foreach (var kv in Values) { if (!first) sb.Append(','); first = false; AISceneJson.Str(sb, kv.Key); sb.Append(':'); AISceneJson.Str(sb, kv.Value); }
            sb.Append('}');
        }
        sb.Append('}');
    }

    public static ChoiceFacts FromJson(Dictionary<string, object> o)
    {
        var f = new ChoiceFacts { Kind = AISceneJson.GetS(o, "kind"), Key = AISceneJson.GetS(o, "key"), Ent = EntRef.Parse(AISceneJson.GetS(o, "ent")) };
        if (o.TryGetValue("tile", out var t) && t is List<object> l && l.Count == 2) { f.TileX = AISceneJson.AsInt(l[0]); f.TileY = AISceneJson.AsInt(l[1]); }
        if (o.TryGetValue("v", out var v) && v is Dictionary<string, object> vd)
            foreach (var kv in vd) f.Values[kv.Key] = kv.Value as string ?? "";
        return f;
    }
}
