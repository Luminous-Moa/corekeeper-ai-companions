// Play journals, calculation records and the data reference file for a build.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

public sealed class AIScenePlay
{
    public readonly List<Dictionary<string, object>> Events = new List<Dictionary<string, object>>();
    public readonly AIJournals Journals = new AIJournals();
    public readonly List<string> Errors = new List<string>();
    public int JournalLines, CalcLines, SdefLines;
    public long JournalChars, CalcChars, EventChars;
    public readonly List<string> MemChecks = new List<string>();

    /// <summary>Reads the lines of one play file in order.</summary>
    public static AIScenePlay Read(IEnumerable<string> lines)
    {
        var p = new AIScenePlay();
        int n = 0;
        foreach (var line in lines)
        {
            n++;
            if (string.IsNullOrEmpty(line)) continue;
            try
            {
                if (line.StartsWith("{\"j\":", StringComparison.Ordinal))
                {
                    var o = AISceneJson.Parse(line) as Dictionary<string, object>;
                    var l = AIJournal.Line.FromJson(o);
                    p.Journals.Apply(l);
                    if (l.Kind == "sdef") p.SdefLines++; else p.JournalLines++;
                    p.JournalChars += line.Length;
                    continue;
                }
                if (line.StartsWith("{\"calc\":", StringComparison.Ordinal))
                {
                    var c = AICalcRecord.FromJson(line);
                    p.Journals.Calcs[c.Id] = c;
                    p.CalcLines++; p.CalcChars += line.Length;
                    continue;
                }
                var ev = AISceneJson.Parse(line) as Dictionary<string, object>;
                if (ev == null || !ev.ContainsKey("ev")) throw new FormatException("journal: unknown line");
                p.Events.Add(ev); p.EventChars += line.Length;
                if (AISceneJson.GetS(ev, "ev") == "memcheck") p.MemChecks.Add(AISceneJson.GetS(ev, "field"));
            }
            catch (Exception e) { p.Errors.Add("line " + n.ToString(CultureInfo.InvariantCulture) + ": " + e.Message); }
        }
        return p;
    }
}

/// <summary>
/// The data table of a build (2.3 게임 데이터): enum names by type (ObjectID, ConditionID, TileType, Tileset …), as
/// [[value, name], …] in value order. The game writes it once per version to scenes/ref/data-<hash>.json.
/// </summary>
public sealed class AIDataTable
{
    public const int Version = 1;
    /// <summary>S0 code review F8: the game version and build the table was read from (so the hash changes with the game).</summary>
    public string Game = "";
    public readonly SortedDictionary<string, List<KeyValuePair<long, string>>> Enums = new SortedDictionary<string, List<KeyValuePair<long, string>>>(StringComparer.Ordinal);

    public void Add(string name, Type enumType)
    {
        var l = new List<KeyValuePair<long, string>>();
        var seen = new HashSet<long>();
        foreach (var v in Enum.GetValues(enumType))
        {
            long x = Convert.ToInt64(v, CultureInfo.InvariantCulture);
            if (seen.Add(x)) l.Add(new KeyValuePair<long, string>(x, Enum.GetName(enumType, v)));
        }
        l.Sort((a, b) => a.Key.CompareTo(b.Key));
        Enums[name] = l;
    }

    public string ToJson()
    {
        var sb = new StringBuilder();
        sb.Append("{\"v\":").Append(Version.ToString(CultureInfo.InvariantCulture));
        if (Game != "") { sb.Append(",\"game\":"); AISceneJson.Str(sb, Game); }
        sb.Append(",\"enums\":{");
        bool first = true;
        foreach (var kv in Enums)
        {
            if (!first) sb.Append(','); first = false;
            AISceneJson.Str(sb, kv.Key); sb.Append(":[");
            for (int i = 0; i < kv.Value.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append('[').Append(kv.Value[i].Key.ToString(CultureInfo.InvariantCulture)).Append(','); AISceneJson.Str(sb, kv.Value[i].Value); sb.Append(']');
            }
            sb.Append(']');
        }
        sb.Append("}}");
        return sb.ToString();
    }

    public static AIDataTable FromJson(string text)
    {
        var t = new AIDataTable();
        var o = AISceneJson.Parse(text) as Dictionary<string, object>;
        t.Game = AISceneJson.GetS(o, "game");
        var e = AISceneJson.GetO(o, "enums");
        if (e == null) return t;
        foreach (var kv in e)
        {
            var l = new List<KeyValuePair<long, string>>();
            if (kv.Value is List<object> rows)
                foreach (var r in rows)
                    if (r is List<object> p && p.Count == 2 && p[0] is AISceneJson.JNum n)
                        l.Add(new KeyValuePair<long, string>(long.Parse(n.Text, CultureInfo.InvariantCulture), p[1] as string ?? ""));
            t.Enums[kv.Key] = l;
        }
        return t;
    }

    /// <summary>Load object names from the data reference into AIIds.</summary>
    public void LoadIds()
    {
        if (!Enums.TryGetValue("ObjectID", out var l)) return;
        var names = new List<KeyValuePair<int, string>>();
        foreach (var kv in l) names.Add(new KeyValuePair<int, string>((int)kv.Key, kv.Value));
        AIIds.Set(names);
    }
}
