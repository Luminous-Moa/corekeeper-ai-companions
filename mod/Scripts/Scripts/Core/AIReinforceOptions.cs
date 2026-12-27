// The gear worth reinforcing and the report's lines about it (state.body.reinforce_options): one line a piece, facts only. Unity-free.
using System;
using System.Collections.Generic;

public sealed class ReinforcePieceFact
{
    public string ItemId = "";
    public int Slot = -1;
    public bool Worn, Held;
    public int Amount, Max;
    public int Damage;   // a weapon's damage up to its maximum durability; 0: no weapon, or not read
    public List<BuildMatFact> Costs = new List<BuildMatFact>();   // Bag: my part of the bag; Shared: what I may use of the chests
}

public static class AIReinforceOptions
{
    public const string HeadLine = "강화 = 수리 + 내구도 최대의 2배 + 최대를 넘는 동안 무기 피해·장비 효과 +15%. 수리에 드는 폐품 조각에 아래 재료가 더 듦";

    // The slots in the order they are reinforced: the weapons, the pick, what is worn. A slot under 0 or named before is left out.
    public static List<int> Order(int melee, int ranged, int pick, IList<int> worn)
    {
        var slots = new List<int>();
        void Add(int slot) { if (slot >= 0 && !slots.Contains(slot)) slots.Add(slot); }
        Add(melee); Add(ranged); Add(pick);
        for (int i = 0; i < worn.Count; i++) Add(worn[i]);
        return slots;
    }
    // Not above its maximum durability yet.
    public static bool Wanted(int amount, int max) => max > 0 && amount <= max;
    public static bool CanGet(int need, int bagMine, int share) => bagMine + share >= need;

    public static List<string> Lines(IReadOnlyList<ReinforcePieceFact> pieces)
    {
        var lines = new List<string>();
        if (pieces == null || pieces.Count == 0) return lines;
        lines.Add(HeadLine);
        for (int i = 0; i < pieces.Count; i++) lines.Add(Line(pieces[i]));
        return lines;
    }
    static string Line(ReinforcePieceFact p)
    {
        int top = AIMaintenanceRules.TargetAmount("reinforce", p.Max);
        string line = $"{p.ItemId}[{(p.Worn ? "착용" : "슬롯")} {p.Slot}{(p.Held ? ", 손" : "")}] 내구도 {p.Amount}/{p.Max}→{top}";
        if (p.Damage > 0) line += $" · 무기 피해 {AIGearWear.WeaponDamage(p.Damage, p.Amount, p.Max)}→{AIGearWear.WeaponDamage(p.Damage, top, p.Max)}";
        var parts = new List<string>();
        foreach (var c in p.Costs) if (c.ItemId != AIRepairFacts.ScrapItemName) parts.Add(CostText(c));
        foreach (var c in p.Costs) if (c.ItemId == AIRepairFacts.ScrapItemName) parts.Add(CostText(c));
        return parts.Count == 0 ? line : line + " · " + string.Join(", ", parts);
    }
    static string CostText(BuildMatFact c) => $"{c.ItemId} {c.Need}({AIRepairFacts.Have(c.Bag, c.Shared, 0)})";

    // "\"reinforce_options\":[…]," — "" when there is no piece
    public static string Field(IReadOnlyList<ReinforcePieceFact> pieces, Func<string, string> esc)
    {
        var lines = Lines(pieces);
        return lines.Count == 0 ? "" : "\"reinforce_options\":[" + string.Join(",", lines.ConvertAll(l => "\"" + (esc == null ? l : esc(l)) + "\"")) + "],";
    }
}
