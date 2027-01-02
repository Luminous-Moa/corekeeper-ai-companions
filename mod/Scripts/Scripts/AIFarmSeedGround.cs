// AIFarmSeedGround — a named seed's ground on the plant step's tilled tiles. The game plants a seed only on the tilled ground its
// lists allow (CarrockSeed: Stone); a press on other ground changes nothing. The plant step leaves those tiles out of its choice and,
// when none is left, its words name the tiles' ground, the seed's ground and how much of that ground a hoe step would till now (the
// plan's tiles with a plan, else the base's farm room: AIFarm.HoeTiles); a seed that is no plan crop gets how to ask for the plan made
// again instead (Core AIFarmGroundWords); with a plan, the fix tiles still to turn to the seed's ground are named too (the ground fix).
using System;
using System.Collections.Generic;
using PugTilemap;
using Unity.Entities;
using Unity.Mathematics;

public static class AIFarmSeedGround
{
    /// <summary>The seed an item key names (CarrockSeed#v0 → CarrockSeed); None for no item, "all" or not a seed id.</summary>
    public static ObjectID SeedOf(string itemKey)
    {
        if (string.IsNullOrEmpty(itemKey) || itemKey == "all") return ObjectID.None;
        int i = itemKey.IndexOf("#v", StringComparison.Ordinal);
        string name = i < 0 ? itemKey : itemKey.Substring(0, i);
        return Enum.TryParse(name, out ObjectID id) ? id : ObjectID.None;
    }

    /// <summary>Removes from tiles the tilled tiles whose ground the seed does not grow on; the count removed. Nothing when the seed's
    /// ground is not known (grounds null).</summary>
    public static int LeaveOut(World w, Entity p, ObjectID seed, List<int2> tiles, AITileReader tr, out List<string> grounds)
    {
        grounds = seed == ObjectID.None ? null : AIBasePlan.SeedGrounds(w, p, seed);
        if (grounds == null || tiles.Count == 0) return 0;
        var g = grounds;
        return tiles.RemoveAll(t => !g.Contains(((Tileset)tr.Top(t).tileset).ToString()));
    }

    /// <summary>The tiles of empty whose ground the seed does not grow on, each with its ground, in empty's order (none when the seed's
    /// ground is not known: grounds null). The plant step's words count these; the interaction record keeps the ones in the step's range.</summary>
    public static List<(int x, int y, string ground)> Cut(World w, Entity p, ObjectID seed, List<int2> empty, out List<string> grounds, AITileReader tr = null)
    {
        var res = new List<(int x, int y, string ground)>();
        grounds = null;
        if (seed == ObjectID.None || empty == null || empty.Count == 0) return res;
        tr = tr ?? new AITileReader(w);
        var tiles = new List<int2>(empty);
        if (LeaveOut(w, p, seed, tiles, tr, out grounds) == 0) return res;
        foreach (var t in empty) if (!tiles.Contains(t)) res.Add((t.x, t.y, ((Tileset)tr.Top(t).tileset).ToString()));
        return res;
    }

    /// <summary>The plant step's words when its tiles are cut by the seed's ground: the cut tiles' grounds, the seed's grounds, and —
    /// with a farm plan the seed is no crop of — that the plan has no tile for it and how to ask for the plan made again
    /// (AIFarmGroundWords.OutOfPlan); else the tiles of those grounds a hoe step would till now (AIFarmGroundWords.Note; null: the hoe's
    /// list not known). "" when none is cut.</summary>
    internal static string Note(World w, Entity p, AIFarm.PlantGroundCuts cuts, AIFarm.Snap snap)
    {
        if (cuts == null || cuts.Groups.Count == 0) return "";
        var tr = new AITileReader(w);
        string text = "";
        foreach (var group in cuts.Groups)
            text += SeedNote(w, p, tr, group.seed, group.tiles, group.grounds, snap);
        return text;
    }

    static string SeedNote(World w, Entity p, AITileReader tr, ObjectID seed, List<(int x, int y, string ground)> left, List<string> grounds, AIFarm.Snap snap)
    {
        int n = left.Count;
        if (n == 0) return "";
        var cut = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var t in left) cut[t.ground] = (cut.TryGetValue(t.ground, out int c) ? c : 0) + 1;
        if (snap?.plan != null && !snap.plan.IsPlanSeed(seed.ToString()))
            return AIFarmGroundWords.OutOfPlan(n, cut, seed.ToString(), grounds, AIFarmPlotBook.AskAgain(new[] { seed.ToString() }));
        return AIFarmGroundWords.Note(n, cut, seed.ToString(), grounds, Tillable(w, p, tr, grounds, snap, out var at), at, snap?.plan != null ? AIFarmGroundWords.PlanRoom : AIFarmGroundWords.BaseRoom, snap?.plan != null ? AIFarmGroundFixRun.FixesLeftTo(grounds) : 0);
    }

    /// <summary>The plant step's words inside "범위 안 심을 빈 칸 0(…)" (Core AIFarmGroundWords.EmptyWords): the empty plots in view
    /// (emptyAll, else empty) with their ground, split by the step's range (inRange: its where and the goal's bound, the filter its record
    /// of the tiles left out uses); the range's tiles the seed does not grow on are told by Note, the ones outside by ground.</summary>
    internal static string EmptyWords(World w, Entity p, string itemKey, AIFarm.Snap snap, AIFarm.PlantGroundCuts cuts, Func<int2, bool> inRange)
    {
        var all = snap.emptyAll ?? snap.empty;
        var seed = SeedOf(itemKey);
        var grounds = seed == ObjectID.None ? null : AIBasePlan.SeedGrounds(w, p, seed);
        var tr = new AITileReader(w);
        var list = all.ConvertAll(t => (t.x, t.y, ((Tileset)tr.Top(t).tileset).ToString()));
        return AIFarmGroundWords.EmptyWords(list, (x, y) => inRange(new int2(x, y)), grounds, snap.seedsBag, mine => Note(w, p, cuts?.Within(mine), snap));
    }

    // the tiles of these grounds a hoe step would till now (AIFarm.HoeTiles: the plan's tiles in view with a plan, else the base's farm
    // room in view; a few of them in at); null: the hoe's list not known
    static int? Tillable(World w, Entity p, AITileReader tr, List<string> grounds, AIFarm.Snap snap, out List<int2> at)
    {
        at = new List<int2>();
        if (snap == null || AIFarm.HoeableTilesets(w, p).Count == 0) return null;
        int n = 0;
        foreach (var t in AIFarm.HoeTiles(w, p, snap))
        {
            if (!grounds.Contains(((Tileset)tr.Top(t).tileset).ToString())) continue;
            n++; if (at.Count < 3) at.Add(t);
        }
        return n;
    }
}
