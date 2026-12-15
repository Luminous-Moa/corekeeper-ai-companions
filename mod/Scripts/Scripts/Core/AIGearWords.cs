// AIGearWords — unusedfix-8b (2026-11-20, 사용자 결정 '장비 줄의 효과를 게임 지식 그래프의 말로'): a gear piece's equip effects as the item
// tooltip writes them, instead of raw condition ids ("{IncreasedMaxHealth+25,AllDamageIncrease+72}" → "{최대 체력 +25, 피해 +7.2%}").
// Unity-free (core-tests UF8B-W). The words are the game's own: the ConditionsTable flags and the "Conditions/<id>" Korean text — the same
// table and text the knowledge graph's condition nodes are built from (AIKnowledge.AppendConditionsTable → kgdump "conds" → build.mjs
// c:<id> ko / dec / noSign / hide / same / dev). The rules are kg.mjs condValue / condText / effects (ConditionUI.GetConditionValueString,
// SlotUIBase.MergeConditionsWithSameDescriptions):
//   dec (showDecimal)       value / 10 with one decimal ("+7.2")
//   noSign (skipSign)       the absolute value, no '+'; else '+' before a value ≥ 0
//   dev (damage deviation)  the tooltip's range "a-b" (y = max(1, trunc(|v| / 10)), a = max(1, v - y), b = v + y)
//   hide (skipStatText)     left out
//   same (useSameDescAsId)  summed with the other conditions of that description, one text
//   ko                      "{0}" → the value; no "{0}": the text alone
// A condition with no words (not in the table, no Korean text, or no table at all): the raw "<Name>+<value>" as before.
// Two deliberate differences from kg.mjs (code-review-8b 하-5): a condition without Korean text (34 in build 26332184) is the raw
// "<Name>+<value>" (kg.mjs: "<name> <value>") and is never summed by same (only conditions with text are) — the old words, readable either way.
// A condition whose description is the piece's main value (same = ArmorIncrease / MiningIncrease: ArmorIncreaseFromPotion, GardeningLevelAsArmor)
// is not folded into the value; no equipment of the graph gives one (하-6, seen 2026-11-20).
using System;
using System.Collections.Generic;
using System.Globalization;

public sealed class CondWords
{
    public string Ko = "";
    public bool Dec, NoSign, Hide, Dev;
    public int Same;   // the description's condition id (0: its own)
}

public static class AIGearWords
{
    // the tables of AIGearKgData (Tools/knowledge/gear-words.mjs), read once; Load: a test's own tables
    public sealed class Tables { public readonly Dictionary<int, CondWords> Conds = new Dictionary<int, CondWords>(); public readonly Dictionary<string, (string Use, string Tag)> Items = new Dictionary<string, (string, string)>(StringComparer.Ordinal);
        public readonly Dictionary<string, int> Repair = new Dictionary<string, int>(StringComparer.Ordinal); public readonly List<(string Item, int Need)> Station = new List<(string, int)>(); }   // unusedfix-8c: repair ScrapPart, the repair station recipe
    static Tables _t;
    public static Tables T => _t ?? (_t = Load(AIGearKgData.Conds, AIGearKgData.Items, AIGearKgData.Station));
    const char NL = '\n', TAB = '\t';
    public static Tables Load(string conds, string items, string station = "")
    {
        var t = new Tables();
        try
        {
            foreach (var line in (conds ?? "").Split(NL))
            {
                var f = line.Split(TAB); if (f.Length < 5 || !int.TryParse(f[0], out int id)) continue;
                int.TryParse(f[4], out int same);
                t.Conds[id] = new CondWords { Ko = f[2], Dec = f[3].Contains("d"), NoSign = f[3].Contains("n"), Hide = f[3].Contains("h"), Dev = f[3].Contains("v"), Same = same };
            }
            foreach (var line in (items ?? "").Split(NL))
            {
                var f = line.Split(TAB); if (f.Length < 3 || f[0] == "") continue;
                t.Items[f[0]] = (f[1], f[2]);
                if (f.Length >= 4 && int.TryParse(f[3], out int rep) && rep > 0) t.Repair[f[0]] = rep;
            }
            foreach (var line in (station ?? "").Split(NL)) { var f = line.Split(TAB); if (f.Length >= 2 && f[0] != "" && int.TryParse(f[1], out int n)) t.Station.Add((f[0], n)); }
        }
        catch { }   // a broken table: what was read (the rest raw)
        return t;
    }
    public static CondWords Cond(int id) => T.Conds.TryGetValue(id, out var c) ? c : null;
    public static string Use(string item) => item != null && T.Items.TryGetValue(item, out var i) ? i.Use : "";
    public static string SetTag(string item) => item != null && T.Items.TryGetValue(item, out var i) ? i.Tag : "";
    // unusedfix-8c: the ScrapPart a broken one takes to repair (the graph's repairScrapPartsFull; -1 not known) and the repair station's recipe
    public static int Repair(string item) => item != null && T.Repair.TryGetValue(item, out int n) ? n : -1;
    public static IReadOnlyList<(string Item, int Need)> StationRecipe => T.Station;

    public const string Join = ", ";
    public static string Raw(string name, int v) => $"{name}{(v >= 0 ? "+" : "")}{v}";

    public static string Value(CondWords n, int v)
    {
        if (n.Dev) { int y = Math.Max(1, (int)Math.Truncate(0.1 * Math.Abs(v))); return $"{Math.Max(1, v - y)}-{v + y}"; }
        int x = n.NoSign ? Math.Abs(v) : v;
        string s = n.Dec ? (x / 10.0).ToString("0.0", CultureInfo.InvariantCulture) : x.ToString(CultureInfo.InvariantCulture);
        return !n.NoSign && x >= 0 ? "+" + s : s;
    }

    public static string Text(string name, int v, CondWords n)
    {
        if (n == null || string.IsNullOrEmpty(n.Ko)) return Raw(name, v);
        return n.Ko.Contains("{0}") ? n.Ko.Replace("{0}", Value(n, v)) : n.Ko;
    }

    // the effects of one piece in order: hidden ones out, one description summed, at most max texts. info(id): the words (null: none)
    public static List<string> Effects(IList<(int Id, string Name, int Value)> list, Func<int, CondWords> info, int max)
    {
        var merged = new List<(int Key, int Id, string Name, int Value, CondWords N)>();
        foreach (var c in list)
        {
            var n = info?.Invoke(c.Id);
            if (n != null && n.Hide) continue;
            int key = n != null && n.Same > 0 ? n.Same : c.Id;
            int at = n == null || string.IsNullOrEmpty(n.Ko) ? -1 : merged.FindIndex(m => m.Key == key && m.N != null && !string.IsNullOrEmpty(m.N.Ko));
            if (at >= 0) { var m = merged[at]; merged[at] = (m.Key, m.Id, m.Name, m.Value + c.Value, m.N); }
            else merged.Add((key, c.Id, c.Name, c.Value, n));
        }
        var r = new List<string>();
        foreach (var m in merged) { if (r.Count >= max) break; r.Add(Text(m.Name, m.Value, m.N)); }
        return r;
    }
}
