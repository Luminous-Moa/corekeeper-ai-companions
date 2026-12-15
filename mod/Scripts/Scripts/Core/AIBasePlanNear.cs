// AIBasePlanNear — 기지 설계 ②단계 N2 (설계 2026-11-16-기지설계-2단계 design.md 2.1~2.3): the names of what is used together. 3판
// (2026-11-22 기지-설계-3판.md 4.3): the near fill is gone (F1 · F2 · F3 · F5 · F6 · F7 · F8 · F9 · F10 · F12 · F13 — the code no longer
// puts a chest beside a station, pairs slots or opens a '?' chest slot); what stays is the game fact the base_plan judge reads (the
// '같이 쓰는 것' line, F11: AIBasePlanMap.NearFact), the 10-tile craft reach (N2, a warning of AIBasePlanRules.Check) and the names
// of the uses and chest groups older records and the chest sort read. Unity-free.
using System;
using System.Collections.Generic;

public static class AIBasePlanNear
{
    public const string Smelt = "smelt", Cook = "cook", Make = "make", Farm = "farm";
    public const string Ore = "광물", Block = "블록", Material = "재료", Food = "음식", Gear = "장비", Placeable = "설치물";
    public static readonly string[] Groups = { Ore, Block, Material, Food, Gear, Placeable };
    public const int CraftRange = 10;        // the game's crafting reads the chests within 10 tiles (centre to centre, m0-result G)
    public static readonly string[] MakeTie = { Block, Material, Ore };   // 2.2: a tie of the make groups

    /// <summary>The use of a station item by its name (the game gives its own: AISmelt.IsProcessStation · AICook.IsPotItem).</summary>
    public static string DefaultUse(string item)
    {
        string s = item ?? "";
        if (s.IndexOf("CookingPot", StringComparison.OrdinalIgnoreCase) >= 0) return Cook;
        if (s.IndexOf("Furnace", StringComparison.OrdinalIgnoreCase) >= 0 || s.IndexOf("Smelter", StringComparison.OrdinalIgnoreCase) >= 0) return Smelt;
        return Make;
    }

    /// <summary>The chest group of a use (make: makeGroup, the recipe's; null or none → 재료).</summary>
    public static string GroupOf(string use, string makeGroup = null)
    {
        if (use == Smelt) return Ore;
        if (use == Cook || use == Farm) return Food;
        return string.IsNullOrEmpty(makeGroup) || Array.IndexOf(Groups, makeGroup) < 0 ? Material : makeGroup;
    }

    /// <summary>2.2 make: the group most of the recipe's materials are in (one entry per material unit); a tie → 블록 → 재료 → 광물,
    /// then the first met; none → 재료.</summary>
    public static string MakeGroup(IEnumerable<string> materialGroups)
    {
        var n = new Dictionary<string, int>(StringComparer.Ordinal); var order = new List<string>();
        if (materialGroups != null) foreach (var g in materialGroups) { if (string.IsNullOrEmpty(g) || Array.IndexOf(Groups, g) < 0) continue; if (!n.ContainsKey(g)) { n[g] = 0; order.Add(g); } n[g]++; }
        if (n.Count == 0) return Material;
        string best = null;
        foreach (var g in order)
        {
            if (best == null || n[g] > n[best]) { best = g; continue; }
            if (n[g] == n[best]) { int a = Array.IndexOf(MakeTie, g), b = Array.IndexOf(MakeTie, best); if (a >= 0 && (b < 0 || a < b)) best = g; }
        }
        return best;
    }

    /// <summary>The centre distance of two footprints (the game's 10-tile craft rule, m0 G: ≤ 10 used).</summary>
    public static double CentreDist(BasePlanSlot a, BasePlanSlot b)
    {
        double ax = a.X + (a.W - 1) / 2.0, ay = a.Y + (a.H - 1) / 2.0, bx = b.X + (b.W - 1) / 2.0, by = b.Y + (b.H - 1) / 2.0;
        return Math.Sqrt((ax - bx) * (ax - bx) + (ay - by) * (ay - by));
    }
}

public static class AIBasePlanGroups
{
    /// <summary>②단계 N5: a material's chest group by its name, while the chest sort (상자 분류, its group per item) is not merged —
    /// AIBasePlan.ChestGroupOf takes over when it is set. Blocks: wood · dirt · stone · sand · clay · plank · block · brick · floor · wall;
    /// ores: ore · bar · scrap · ingot; food: seed · berry · meat · fish · food · mushroom · carrock · pepper · tulip · rice; the rest 재료.</summary>
    public static string ByName(string item)
    {
        string s = (item ?? "").ToLowerInvariant();
        bool Has(params string[] w) { foreach (var x in w) if (s.Contains(x)) return true; return false; }
        if (Has("ore", "bar", "scrap", "ingot")) return AIBasePlanNear.Ore;
        if (Has("seed", "berry", "meat", "fish", "food", "mushroom", "carrock", "pepper", "tulip", "rice", "egg", "milk")) return AIBasePlanNear.Food;
        if (Has("wood", "dirt", "stone", "sand", "clay", "plank", "block", "brick", "floor", "wall")) return AIBasePlanNear.Block;
        return AIBasePlanNear.Material;
    }

    /// <summary>review-B 확인1: the group of most of a bag (each entry a group name or an item name read ByName, weighed by its count); null: empty.
    /// A tie: the first met.</summary>
    public static string Majority(IEnumerable<(string item, int n)> bag)
    {
        var n = new Dictionary<string, int>(StringComparer.Ordinal); var order = new List<string>();
        if (bag != null) foreach (var (item, k) in bag) { if (k <= 0) continue; string g = Array.IndexOf(AIBasePlanNear.Groups, item) >= 0 ? item : ByName(item); if (!n.ContainsKey(g)) { n[g] = 0; order.Add(g); } n[g] += k; }
        string best = null; foreach (var g in order) if (best == null || n[g] > n[best]) best = g;
        return best;
    }
}
