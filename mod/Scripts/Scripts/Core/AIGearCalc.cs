// AIGearCalc — what the deep thought's gear calculator (Tools/ai-bridge/gear-calc.mjs) reads of this member: body.gear_facts.calc. The mod only
// reads the values; the bridge reckons with them. No game API: AIGearCalcFacts.cs reads.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

public static class AIGearCalc
{
    // 1 reinforced, -1 broken, 0 any other (no durability too)
    public static int State(int amount, int max)
    {
        var level = AIGearWear.Level(amount, max);
        return level == WearLevel.Reinforced ? 1 : level == WearLevel.Broken ? -1 : 0;
    }
}

public sealed class GearCalcSet
{
    public string Name = "", Weapon = "";
    public bool Worn;
    public List<(string Part, string Item)> Want = new List<(string Part, string Item)>();   // the parts it wants an item on
}

public sealed class GearCalcFacts
{
    public string Base = "";   // the main base's id
    public List<(string Item, int Variation, int State, string At)> Mine = new List<(string Item, int Variation, int State, string At)>();   // At: worn, set:<name>, pack (the worn bag and lantern), bag
    public List<(string Chest, string Item, int Variation, int State)> Odd = new List<(string Chest, string Item, int Variation, int State)>();   // chest gear that is upgraded, reinforced or broken
    public (string Item, int Variation, int State)? Tool, Held;   // the tool the body mines with (null: bare hands) and what the hand holds (null: nothing)
    public Dictionary<int, int> Last = new Dictionary<int, int>(), Timed = new Dictionary<int, int>(), Sum = new Dictionary<int, int>();   // by condition number: the lasting ones, the passing ones, the game's own sum of all
    public List<(string Item, int Hit, bool Boss)> Foes = new List<(string Item, int Hit, bool Boss)>();   // the kinds seen: one hit before armor
    public List<string> Recent = new List<string>();   // the kinds fought last, the latest first
    public List<GearCalcSet> Sets = new List<GearCalcSet>();
    public List<string> Others = new List<string>();   // what the other members' sets wait for, a name for each piece

    public string Json(Func<string, string> esc)
    {
        var sb = new StringBuilder(2048);
        string N(int n) => n.ToString(CultureInfo.InvariantCulture);
        string S(string s) => "\"" + (esc == null ? s ?? "" : esc(s ?? "")) + "\"";
        string Piece((string Item, int Variation, int State)? p) => p == null ? "null" : $"[{S(p.Value.Item)},{N(p.Value.Variation)},{N(p.Value.State)}]";
        void Each<T>(IReadOnlyList<T> of, Func<T, string> one) { for (int i = 0; i < of.Count; i++) { if (i > 0) sb.Append(','); sb.Append(one(of[i])); } }
        void Conditions(string name, Dictionary<int, int> of)
        {
            sb.Append(",\"").Append(name).Append("\":{"); bool first = true;
            foreach (var kv in of) { if (!first) sb.Append(','); first = false; sb.Append('"').Append(N(kv.Key)).Append("\":").Append(N(kv.Value)); }
            sb.Append('}');
        }
        sb.Append("{\"base\":").Append(S(Base)).Append(",\"mine\":[");
        Each(Mine, x => $"[{S(x.Item)},{N(x.Variation)},{N(x.State)},{S(x.At)}]");
        sb.Append("],\"odd\":[");
        Each(Odd, x => $"[{S(x.Chest)},{S(x.Item)},{N(x.Variation)},{N(x.State)}]");
        sb.Append("],\"tool\":").Append(Piece(Tool)).Append(",\"held\":").Append(Piece(Held));
        Conditions("last", Last); Conditions("timed", Timed); Conditions("sum", Sum);
        sb.Append(",\"foes\":{");
        Each(Foes, x => $"{S(x.Item)}:[{N(x.Hit)},{(x.Boss ? 1 : 0)}]");
        sb.Append("},\"recent\":["); Each(Recent, S);
        sb.Append("],\"sets\":[");
        Each(Sets, x => $"{{\"name\":{S(x.Name)},\"worn\":{(x.Worn ? "true" : "false")},\"want\":{{{string.Join(",", x.Want.ConvertAll(w => S(w.Part) + ":" + S(w.Item)))}}},\"weapon\":{S(x.Weapon)}}}");
        sb.Append("],\"others\":["); Each(Others, S);
        return sb.Append("]}").ToString();
    }
}
