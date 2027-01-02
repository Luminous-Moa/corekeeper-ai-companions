// AIFarmPlanView — 기지 설계 ①단계 B11 (설계 2026-11-15-기지설계-1단계 design.md 6.2 '계획 기준 한 곳 PlanView' 고침 2 M5 · 고침 3 N4 H9,
// 9장 B11 줄): the farm goal's counts by the farm plan — one place the hoe count, the end of the goal, the tools and the report read.
// The game reads the tiles (AIFarm.PlanTake, the game thread); here only the rules. Unity-free: core-tests FARMVIEW.
//   tiles        the plan's tiles: each crop's patch (the record's patches, 2.2) inside the farm zones now; with no patch (the fit was not
//                known) every farm zone tile, for any plan crop (Seed ""); review-b11 좋음 9: patches with a plan crop that has none (its
//                ground lists not read) — the zone tiles no patch holds, for those crops only (Seed "?")
//   group        a tile's crops: its patch's seed · every plan crop ("") · the crops with no patch ("?")
//   PlanSeeds    the plan crops' seeds only (my bag + the main base's chests I would fetch from); keep_seeds and seeds out of the plan
//                do not count (M5, review-b11 확인 6)
//   Room         a tile the hoe could till for the plan (AIFarmPlotOrder.PlanRoom: the hoe's rule without the view, and the crop's ground)
//   Want         by group: min(its tiles − its tilled tiles (anyone's), its seeds − the field's empty tiles of it), at most its Room — summed (no
//                new plot worth asking a hoe for when no tile of the crop can be tilled, or for a crop I have no seed of). Hoe · RoomOut: the
//                Room tiles of the groups with a Want only
//   Fix          a fix tile not of its target ground yet: none of tiles / tilled / empty / room; GroundTodo · GroundHere · GroundOut the
//                ones this member can do now (FixDo) — the hoe step's ground fix (AIFarmGroundFixRun.OfferForScript)
//   Plantable    an empty plan tile of the field — in view, or out of view and seen empty in this goal step (EmptyOut) — whose group's
//                seed I have: in my bag, or in the main base chests counted (the ones the take path fetches from)
//   PlantOut     the EmptyOut tiles whose group's seed is in my bag (the walk there to plant)
//   Fetch        the plan seeds to take out of the counted chests: of an empty plan tile's group (in view or EmptyOut), or of a group with
//                a Want, that my bag has none of — the same count as Plantable, so a tile it keeps open has its fetch
//   NoSeed       the empty plan tiles (in view or EmptyOut) whose seed is neither in my bag nor in a counted chest — a seed whose fetch
//                failed in this goal step (input NoFetch: FarmFetchBook) counts with my bag only
//   NoWay        the EmptyOut tiles the walk to failed in this goal step (input NoWalk): neither done nor kept open
//   SeedsAvail   a plan crop short of its tiles whose seed I have, or Plantable (꼭 1: the tilled empty tiles still to plant)
//   Plots·InView the field's plots inside the farm zones only (an old plot outside: not counted — N4 '화면 밖 옛 칸')
//   Empty        the field's empty tilled plan tiles in view (an old empty plot outside the plan: not counted — N4 '계획 밖 옛 빈 칸')
//   NothingLeft  nothing for me to do on a plan tile now: no Want (to till with a seed for it), nothing Plantable, no GroundTodo — the farm goal
//                ends (N4 '남이 다 일굼', plots 0 too; keep_seeds only, M5). review-b11 꼭 2: the end and taking the goal (CanFarm)
//                read this one count
//   Order        the plan seeds I have, the most short first (plant without an item)
using System;
using System.Collections.Generic;

/// <summary>One plan tile as the game read it now.</summary>
public struct FarmPlanTile
{
    public int X, Y;
    public string Seed;      // the patch's seed; "" no patches (any plan crop)
    public bool InView;
    public bool Tilled;      // tilled ground (empty or with a crop)
    public bool Crop;        // a crop on it (in view; out of view: not known, false)
    public bool Mine;        // a plot of the field (the world's ledger)
    public bool Seen;        // out of view: seen tilled and empty in this goal step (FarmEmptySeen)
    public bool Root;        // in view: a big root over the tilled tile (cut first, AIFarmRootRule) — no empty tile to plant
    public bool Room;        // AIFarmPlotOrder.PlanRoom (untilled, the hoe's rule without the view, the crop's ground)
    public bool Fix;         // a fix tile of the plan whose ground is not its target yet (no crop on it): not counted as tilled, empty or room
    public bool FixDo;       // a Fix tile this member can do now (AIFarmGroundFix.Doable: the switch, a shovel, a block, no open pit, not left out)
    public bool FixNoShovel;
    public string FixWhy;    // why Fix is not doable now ("" when doable or unspecified)
}

public sealed class FarmPlanViewInput
{
    public BasePlanFarm Farm;
    public readonly List<FarmPlanTile> Tiles = new List<FarmPlanTile>();
    public readonly Dictionary<string, int> Seeds = new Dictionary<string, int>(StringComparer.Ordinal);   // plan seed → my bag + base chests
    public readonly Dictionary<string, int> Bag = new Dictionary<string, int>(StringComparer.Ordinal);     // plan seed → my bag (its part of Seeds)
    public readonly HashSet<string> NoFetch = new HashSet<string>(StringComparer.Ordinal);                 // plan seeds whose fetch failed in this goal step: my bag only
    public readonly HashSet<(int x, int y)> NoWalk = new HashSet<(int x, int y)>();                         // seen empty tiles the walk to failed in this goal step
    public int ZonePlots, ZoneInView;   // the field's plots inside the farm zones, of them in view
}

public enum FarmStuck { None, Tilled, Room, NoRoom }

public sealed class FarmPlanView
{
    public const string Any = "", NoPatch = "?";   // a tile's group: every plan crop (no patches) · the crops with no patch (좋음 9)
    public int PlanSeeds, Want, Plots, InView, Room, RoomInView, Tilled;
    public int Left;   // plan total − tilled plan tiles (the plan's tiles still to till, whether the zones have room for them or not)
    public int GroundTodo;   // the fix tiles this member can do now (FixDo); the goal does not end while there are some
    public int GroundFixLeft;   // all remaining fix tiles not of their target ground yet (Fix)
    public string GroundFixBlockedWhy = "";   // reason when GroundFixLeft > 0 and GroundTodo == 0
    public bool GroundFixNoShovel;
    public bool GroundKeeps => GroundTodo > 0;   // the one rule: fix tiles I can do keep the farm goal (NothingLeft, AIFarmPlotBook.PlanKeeps)
    public readonly List<(int x, int y)> GroundHere = new List<(int x, int y)>();        // GroundTodo tiles in view
    public readonly List<(int x, int y)> GroundOut = new List<(int x, int y)>();         // GroundTodo tiles out of view (the walk)
    public bool SeedsAvail, NothingLeft, Plantable;
    public readonly List<(int x, int y)> Empty = new List<(int x, int y)>();             // the field's empty plan tiles in view
    public readonly List<(int x, int y)> EmptyOut = new List<(int x, int y)>();          // the field's empty plan tiles out of view, seen empty in this goal step
    public readonly List<(int x, int y)> PlantOut = new List<(int x, int y)>();          // EmptyOut tiles whose seed is in my bag
    public readonly List<(int x, int y)> NoSeed = new List<(int x, int y)>();            // empty plan tiles with no seed in my bag or a counted chest
    public readonly List<(int x, int y)> NoWay = new List<(int x, int y)>();             // EmptyOut tiles with no walk there in this goal step
    public readonly List<string> Fetch = new List<string>();                             // plan seeds to take out of the counted chests
    public readonly List<(int x, int y)> Hoe = new List<(int x, int y)>();               // Room tiles in view of a group with a Want (the hoe's candidates)
    public readonly List<(int x, int y)> RoomOut = new List<(int x, int y)>();           // Room tiles out of view of a group with a Want (the walk, G8)
    public readonly Dictionary<(int x, int y), string> SeedOf = new Dictionary<(int x, int y), string>();
    readonly Dictionary<(int x, int y), string> _fixSeedOf = new Dictionary<(int x, int y), string>();

    // Ground checks include assigned tiles awaiting a fix. PlantOn and tilling still use SeedOf alone.
    public string PlanSeedOf(int x, int y)
    {
        if (SeedOf.TryGetValue((x, y), out var seed)) return seed;
        return _fixSeedOf.TryGetValue((x, y), out seed) ? seed : Any;
    }

    public readonly Dictionary<string, int> Short = new Dictionary<string, int>(StringComparer.Ordinal); // plan seed → its tiles − its tilled plan tiles
    public readonly List<string> Order = new List<string>();
    /// <summary>Want by plan seed: the tiles still to till that each seed is then planted on.</summary>
    public readonly Dictionary<string, int> TillFor = new Dictionary<string, int>(StringComparer.Ordinal);
    /// <summary>The plan seeds the tiles still to till with no patch can take, each of them (TillSharedTiles: how many tiles).</summary>
    public readonly HashSet<string> TillShared = new HashSet<string>(StringComparer.Ordinal);
    int _wantShared;
    readonly HashSet<string> _plan = new HashSet<string>(StringComparer.Ordinal), _noPatch = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>Whether seed is planted on tile t by the plan: its group's crop (seed null: any of the group, as before). review-b11 확인 8: a
    /// tile with no patch takes the plan's crops only — keep_seeds and seeds out of the plan not.</summary>
    public bool PlantOn((int x, int y) t, string seed) => SeedOf.TryGetValue(t, out var g) && (seed == null || InGroup(g, seed));
    bool InGroup(string group, string seed) => group == Any ? _plan.Contains(seed) : group == NoPatch ? _noPatch.Contains(seed) : group == seed && _plan.Contains(seed);
    /// <summary>review-b11 꼭 2: the farm goal with the plan ends (GoalDone) — nothing for me on a plan tile and nothing ripe or dry in
    /// view; CanFarm takes the goal only when it would not end at once (the same count, !Ends).</summary>
    public bool Ends(int ripe, int dry) => NothingLeft && ripe == 0 && dry == 0;
    /// <summary>The end once the field is known: Ends, but not while plots of the plan's zones are out of view (Plots &gt; InView) and the
    /// field is not seen yet (fieldSeen: every plot in view or checked in this goal step, a plot with no way to it too) — their ripe and
    /// dry are not known from where the member stands (a wide base range: far from the field inside the base too).</summary>
    public bool EndsSeen(int ripe, int dry, bool fieldSeen) => Ends(ripe, dry) && (fieldSeen || Plots <= InView);
    /// <summary>What leaves this member's seeds without a plan tile (nothing to till for them, nothing to plant): Tilled — the plan all
    /// tilled; Room — plan tiles left to till, none for these seeds; NoRoom — plan tiles left that no tile can take now (Room 0, Left &gt; 0)
    /// with no widening on its way (widenOnWay: the dig jobs or the widen judgement, whose own line tells the wait). None otherwise.</summary>
    public FarmStuck Stuck(bool widenOnWay) => Want != 0 || Plantable ? FarmStuck.None
        : Room == 0 && Left > 0 ? (widenOnWay ? FarmStuck.None : FarmStuck.NoRoom) : Room == 0 ? FarmStuck.Tilled : FarmStuck.Room;
    /// <summary>A plan crop's seed (one with tiles).</summary>
    public bool IsPlanSeed(string seed) => seed != null && _plan.Contains(seed);

    /// <summary>TillFor within an area: at most the seed's tiles to till there (in view or not).</summary>
    public int TillForSeed(string seed, Func<int, int, bool> inWhere)
    {
        if (seed == null || !TillFor.TryGetValue(seed, out int till)) return 0;
        return Math.Min(till, RoomCount(t => PlantOn(t, seed) && inWhere(t.x, t.y)));
    }

    /// <summary>The tiles still to till that the TillShared seeds share, within an area: each counted once, whichever seed it takes.</summary>
    public int TillSharedTiles(Func<int, int, bool> inWhere)
        => Math.Min(_wantShared, RoomCount(t => (SeedOf[t] == Any || SeedOf[t] == NoPatch) && inWhere(t.x, t.y)));

    int RoomCount(Func<(int x, int y), bool> takes)
    {
        int n = 0;
        foreach (var t in Hoe) if (takes(t)) n++;
        foreach (var t in RoomOut) if (takes(t)) n++;
        return n;
    }

    /// <summary>The observed out-of-view empty plan tiles matching the given seed and optional area filter; not the ones the walk to failed (NoWay).</summary>
    public List<(int x, int y)> EmptyOutForSeed(string seed, Func<int, int, bool> inWhere = null)
    {
        var res = new List<(int x, int y)>();
        if (EmptyOut.Count == 0 || string.IsNullOrEmpty(seed)) return res;
        for (int i = 0; i < EmptyOut.Count; i++)
        {
            var pt = EmptyOut[i];
            if (NoWay.Contains(pt)) continue;
            if (inWhere != null && !inWhere(pt.x, pt.y)) continue;
            if (PlantOn(pt, seed)) res.Add(pt);
        }
        return res;
    }

    /// <summary>Determines whether a seeder selection must obey the farm plan patch predicate.</summary>
    public static bool SeederPlanRequired(bool isFarmGoal, bool hasExplicitItem, bool hasPlanView, bool scriptInCharge, bool planExistsOrPending)
        => isFarmGoal && !hasExplicitItem && (hasPlanView || (scriptInCharge && planExistsOrPending));

    /// <summary>Structural equality key for a farm plan snapshot (independent of object reference identity).</summary>
    public static string StructuralKey(BasePlanFarm farm, IReadOnlyList<(int x1, int y1, int x2, int y2)> zones = null, string baseId = "", long recUnix = 0)
    {
        if (farm == null) return "";
        var sb = new System.Text.StringBuilder(160);
        sb.Append(baseId ?? "").Append('|').Append(recUnix).Append('|')
          .Append(farm.Unix).Append('|').Append(farm.Total).Append('|').Append(farm.Patches.Count);
        for (int i = 0; i < farm.Crops.Count; i++)
        {
            var c = farm.Crops[i];
            if (c != null && c.Tiles > 0) sb.Append(';').Append(c.Seed).Append('=').Append(c.Tiles);
        }
        for (int i = 0; i < farm.Patches.Count; i++)
        {
            var p = farm.Patches[i];
            if (p == null) continue;
            sb.Append('#').Append(p.Seed).Append(':').Append(p.Runs.Count);
            for (int j = 0; j < p.Runs.Count; j++)
            {
                var r = p.Runs[j];
                sb.Append('(').Append(r.x0).Append(',').Append(r.x1).Append(',').Append(r.y).Append(')');
            }
        }
        if (zones != null)
        {
            for (int i = 0; i < zones.Count; i++)
            {
                var z = zones[i];
                sb.Append('@').Append(z.x1).Append(',').Append(z.y1).Append(',').Append(z.x2).Append(',').Append(z.y2);
            }
        }
        return sb.ToString();
    }

    /// <summary>Returns a per-tile patch predicate for a seeder run under a farm plan. Never returns null when a plan is required; returns false for all tiles if patch data cannot be confirmed.</summary>
    public static Func<(int x, int y), bool> SeedPatchPredicate(
        BasePlanFarm farm,
        IReadOnlyList<(int x, int y, string seed)> planTiles,
        string seedName,
        FarmPlanView cachedView = null,
        string cachedKey = null,
        string currentKey = null)
    {
        if (farm == null || farm.Total <= 0 || string.IsNullOrEmpty(seedName)) return _ => false;
        if (cachedView != null && !string.IsNullOrEmpty(cachedKey) && string.Equals(cachedKey, currentKey, StringComparison.Ordinal))
            return t => cachedView.PlantOn(t, seedName);

        var planSeeds = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < farm.Crops.Count; i++)
        {
            var c = farm.Crops[i];
            if (c != null && c.Tiles > 0 && !string.IsNullOrEmpty(c.Seed)) planSeeds.Add(c.Seed);
        }
        if (!planSeeds.Contains(seedName) || planTiles == null || planTiles.Count == 0) return _ => false;

        var noPatch = new HashSet<string>(NoPatchCrops(farm), StringComparer.Ordinal);
        var seedOf = new Dictionary<(int x, int y), string>(planTiles.Count);
        for (int i = 0; i < planTiles.Count; i++)
        {
            var pt = planTiles[i];
            var coord = (pt.x, pt.y);
            if (!seedOf.ContainsKey(coord)) seedOf[coord] = pt.seed ?? Any;
        }
        return t =>
        {
            if (!seedOf.TryGetValue(t, out var g)) return false;
            return g == Any ? planSeeds.Contains(seedName)
                : g == NoPatch ? noPatch.Contains(seedName)
                : g == seedName && planSeeds.Contains(seedName);
        };
    }

    /// <summary>The plan crops (tiles &gt; 0) that have no patch while others do — their tiles are the zone's tiles no patch holds (좋음 9).</summary>
    public static List<string> NoPatchCrops(BasePlanFarm f)
    {
        var l = new List<string>();
        if (f == null || f.Patches.Count == 0) return l;
        var patched = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in f.Patches) if (!string.IsNullOrEmpty(p.Seed)) patched.Add(p.Seed);
        foreach (var c in f.Crops) if (c.Tiles > 0 && !string.IsNullOrEmpty(c.Seed) && !patched.Contains(c.Seed) && !l.Contains(c.Seed)) l.Add(c.Seed);
        return l;
    }

    /// <summary>review-b11 꼭 3 (B10's Settle for the farm goal): every plan crop's ground list read empty (none null) — the lists taken as
    /// not read: all null (the tile fits). Returns whether it did.</summary>
    public static bool SettleGrounds(IDictionary<string, List<string>> grounds)
    {
        if (grounds == null || grounds.Count == 0) return false;
        foreach (var g in grounds.Values) if (g == null || g.Count > 0) return false;
        foreach (var k in new List<string>(grounds.Keys)) grounds[k] = null;
        return true;
    }

    public static FarmPlanView Make(FarmPlanViewInput i)
    {
        var v = new FarmPlanView();
        if (i?.Farm == null) return v;
        var tiles = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var c in i.Farm.Crops) if (c.Tiles > 0 && !string.IsNullOrEmpty(c.Seed)) tiles[c.Seed] = (tiles.TryGetValue(c.Seed, out int n) ? n : 0) + c.Tiles;
        foreach (var k in tiles.Keys) v._plan.Add(k);
        foreach (var s in NoPatchCrops(i.Farm)) v._noPatch.Add(s);
        int Total(string seed) => seed != null && i.Seeds.TryGetValue(seed, out int n) ? Math.Max(0, n) : 0;
        int BagRaw(string seed) => seed != null && i.Bag.TryGetValue(seed, out int n) ? Math.Max(0, n) : 0;
        int Have(string seed) => seed != null && i.NoFetch.Contains(seed) ? Math.Min(BagRaw(seed), Total(seed)) : Total(seed);   // a failed fetch: the chests' part is not mine now
        foreach (var kv in tiles) v.PlanSeeds += Have(kv.Key);
        int noPatchSeeds = 0; foreach (var s in v._noPatch) noPatchSeeds += Have(s);
        int HaveFor(string group) => group == Any ? v.PlanSeeds : group == NoPatch ? noPatchSeeds : tiles.ContainsKey(group) ? Have(group) : 0;
        int Bag(string seed) => Math.Min(BagRaw(seed), Have(seed));
        IEnumerable<string> SeedsOf(string group) => group == Any ? (IEnumerable<string>)tiles.Keys : group == NoPatch ? (IEnumerable<string>)v._noPatch : tiles.ContainsKey(group) ? new[] { group } : new string[0];
        int BagFor(string group) { int n = 0; foreach (var s in SeedsOf(group)) n += Bag(s); return n; }
        string GroupOf(string seed) => seed ?? Any;
        var tilledOf = new Dictionary<string, int>(StringComparer.Ordinal);
        var emptyOf = new Dictionary<string, int>(StringComparer.Ordinal);
        var roomOf = new Dictionary<string, int>(StringComparer.Ordinal);
        var room = new List<(FarmPlanTile t, (int x, int y) key, string g)>();
        int tilledAny = 0, tilledNoPatch = 0;
        foreach (var t in i.Tiles)
        {
            var key = (t.X, t.Y);
            if (v.SeedOf.ContainsKey(key)) continue;
            if (t.Fix)
            {
                if (!v._fixSeedOf.ContainsKey(key))
                {
                    v._fixSeedOf.Add(key, GroupOf(t.Seed));
                    v.GroundFixLeft++;
                }
                if (t.FixDo && !v.GroundHere.Contains(key) && !v.GroundOut.Contains(key)) { v.GroundTodo++; (t.InView ? v.GroundHere : v.GroundOut).Add(key); }
                else if (!t.FixDo)
                {
                    v.GroundFixNoShovel |= t.FixNoShovel;
                    if (string.IsNullOrEmpty(v.GroundFixBlockedWhy) && !string.IsNullOrEmpty(t.FixWhy)) v.GroundFixBlockedWhy = t.FixWhy;
                }
                continue;
            }   // not tilled, empty or room until its ground is fixed
            string g = GroupOf(t.Seed);
            v.SeedOf[key] = g;
            if (t.Tilled)
            {
                v.Tilled++;
                if (g == Any) tilledAny++; else if (g == NoPatch) tilledNoPatch++; else tilledOf[g] = (tilledOf.TryGetValue(g, out int n) ? n : 0) + 1;
                if (t.InView && t.Root) continue;   // a big root over it: cut first, not planted
                if (t.InView && !t.Crop)
                {
                    if (t.Mine) { v.Empty.Add(key); emptyOf[g] = (emptyOf.TryGetValue(g, out int e) ? e : 0) + 1; }
                }
                else if (!t.InView && t.Seen && t.Mine) { v.EmptyOut.Add(key); emptyOf[g] = (emptyOf.TryGetValue(g, out int eo) ? eo : 0) + 1; }
                continue;
            }
            if (!t.Room) continue;
            if (g != Any && g != NoPatch && !tiles.ContainsKey(g)) continue;   // a patch of a crop cut to 0: nothing to till
            if (g == NoPatch && v._noPatch.Count == 0) continue;
            v.Room++;
            if (t.InView) v.RoomInView++;
            roomOf[g] = (roomOf.TryGetValue(g, out int rn) ? rn : 0) + 1;
            room.Add((t, key, g));
        }
        foreach (var kv in tiles) v.Short[kv.Key] = Math.Max(0, kv.Value - (tilledOf.TryGetValue(kv.Key, out int n) ? n : 0));
        void Give(int left, Func<string, bool> to)   // tiles with no patch: the tilled ones go to their crops in the plan's order
        {
            foreach (var c in i.Farm.Crops)
            {
                if (left <= 0 || !to(c.Seed ?? "") || !v.Short.TryGetValue(c.Seed ?? "", out int s) || s <= 0) continue;
                int take = Math.Min(s, left); v.Short[c.Seed] = s - take; left -= take;
            }
        }
        if (tilledAny > 0) Give(tilledAny, s => true);
        if (tilledNoPatch > 0) Give(tilledNoPatch, s => v._noPatch.Contains(s));
        int total = Math.Max(0, i.Farm.Total);
        v.Left = Math.Max(0, total - v.Tilled);
        // Want by group (review-b11 꼭 2 · 확인 6): a crop's tiles are tilled only for its seeds I would plant there
        var want = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var g in roomOf.Keys)
        {
            int shortG, haveG = HaveFor(g);
            if (g == Any) shortG = Math.Max(0, total - v.Tilled);
            else if (g == NoPatch) { shortG = 0; foreach (var s in v._noPatch) shortG += v.Short.TryGetValue(s, out int x) ? x : 0; }
            else shortG = v.Short.TryGetValue(g, out int x) ? x : 0;
            int w = Math.Min(shortG, haveG - (emptyOf.TryGetValue(g, out int e) ? e : 0));
            want[g] = Math.Max(0, Math.Min(w, roomOf[g]));
            v.Want += want[g];
            int give = want[g];
            foreach (var c in i.Farm.Crops)   // a group of several crops: by each one's short, in the plan's order
            {
                string s = c.Seed ?? "";
                if (give <= 0) break;
                if (v.TillFor.ContainsKey(s) || !v.InGroup(g, s)) continue;
                int n = Math.Min(give, Math.Min(v.Short.TryGetValue(s, out int sh) ? sh : 0, Have(s)));
                if (n <= 0) continue;
                v.TillFor[s] = n; give -= n;
            }
            if ((g == Any || g == NoPatch) && want[g] > 0)
            {
                v._wantShared += want[g];
                v.TillShared.UnionWith(SeedsOf(g));
            }
        }
        foreach (var (t, key, g) in room)   // the hoe's and the walk's tiles, in the input's order, of the groups with a Want
        {
            if (want[g] <= 0) continue;
            if (t.InView) v.Hoe.Add(key); else v.RoomOut.Add(key);
        }
        // the one seed count of the empty plan tiles: a seed in my bag or in a counted chest keeps the tile open (Plantable), and the
        // same count gives what to do there — plant in view, the walk to an EmptyOut tile with the seed in my bag, or the fetch
        var fetch = new HashSet<string>(StringComparer.Ordinal);
        void FetchFor(string g) { if (BagFor(g) > 0) return; foreach (var s in SeedsOf(g)) if (Have(s) - Bag(s) > 0) fetch.Add(s); }
        foreach (var e in v.Empty) { string g = v.SeedOf[e]; if (HaveFor(g) > 0) { v.Plantable = true; FetchFor(g); } else v.NoSeed.Add(e); }
        foreach (var e in v.EmptyOut)
        {
            if (i.NoWalk.Contains(e)) { v.NoWay.Add(e); continue; }
            string g = v.SeedOf[e];
            if (HaveFor(g) <= 0) { v.NoSeed.Add(e); continue; }
            v.Plantable = true; FetchFor(g);
            if (BagFor(g) > 0) v.PlantOut.Add(e);
        }
        foreach (var kv in want) if (kv.Value > 0) FetchFor(kv.Key);
        foreach (var c in i.Farm.Crops) if (!string.IsNullOrEmpty(c.Seed) && fetch.Contains(c.Seed) && !v.Fetch.Contains(c.Seed)) v.Fetch.Add(c.Seed);
        foreach (var kv in v.Short) if (kv.Value > 0 && Have(kv.Key) > 0) { v.SeedsAvail = true; break; }
        if (v.Plantable) v.SeedsAvail = true;   // 꼭 1: my tilled empty plan tiles with their seed still to plant
        v.NothingLeft = v.Want == 0 && !v.Plantable && !v.GroundKeeps;
        if (v.GroundTodo > 0) { v.GroundFixBlockedWhy = ""; v.GroundFixNoShovel = false; }
        v.Plots = Math.Max(0, i.ZonePlots);
        v.InView = Math.Max(0, Math.Min(i.ZoneInView, v.Plots));
        var order = new List<string>();
        foreach (var c in i.Farm.Crops) if (c.Tiles > 0 && Have(c.Seed) > 0 && !order.Contains(c.Seed)) order.Add(c.Seed);
        order.Sort((a, b) =>
        {
            int sa = v.Short.TryGetValue(a, out int x) ? x : 0, sb = v.Short.TryGetValue(b, out int y) ? y : 0;
            return sa != sb ? sb.CompareTo(sa) : i.Farm.Crops.FindIndex(c => c.Seed == a).CompareTo(i.Farm.Crops.FindIndex(c => c.Seed == b));
        });
        v.Order.AddRange(order);
        return v;
    }

    /// <summary>The plan's tiles inside the zones: each patch's runs (tile → seed), or every zone tile (seed "") when there is no patch;
    /// with patches and a plan crop that has none (좋음 9), the zone tiles no patch holds (seed "?", those crops only).</summary>
    public static List<(int x, int y, string seed)> PlanTiles(BasePlanFarm f, Func<int, int, bool> inZone, IEnumerable<(int x, int y)> zoneTiles, int max)
    {
        var res = new List<(int x, int y, string seed)>();
        if (f == null) return res;
        var seen = new HashSet<(int, int)>();
        bool any = false;
        foreach (var p in f.Patches)
        {
            if (string.IsNullOrEmpty(p.Seed)) continue;
            any = true;
            foreach (var r in p.Runs)
                for (int x = r.x0; x <= r.x1 && res.Count < max; x++)
                    if ((inZone == null || inZone(x, r.y)) && seen.Add((x, r.y))) res.Add((x, r.y, p.Seed));
        }
        if (zoneTiles == null || any && NoPatchCrops(f).Count == 0) return res;
        foreach (var t in zoneTiles) { if (res.Count >= max) break; if (seen.Add((t.x, t.y))) res.Add((t.x, t.y, any ? NoPatch : Any)); }
        return res;
    }

    /// <summary>
    /// HEAD 추가 고침 (확인 4 벗어난 점 2): with a design and no farm plan to go by, the farm zone tile nearest to (mx, my) that skip
    /// leaves (the game: not in view) — the walk to the zone, so the member does not stand waiting for the plan. false: none.
    /// </summary>
    public static bool NearestZoneTile(IEnumerable<(int x1, int y1, int x2, int y2)> rects, int mx, int my, Func<int, int, bool> skip, out (int x, int y) at)
    {
        at = default; long best = long.MaxValue; int n = 0;
        if (rects == null) return false;
        foreach (var r in rects)
            for (int y = Math.Min(r.y1, r.y2); y <= Math.Max(r.y1, r.y2) && n < 1 << 14; y++)
                for (int x = Math.Min(r.x1, r.x2); x <= Math.Max(r.x1, r.x2) && n < 1 << 14; x++)
                {
                    n++;
                    if (skip != null && skip(x, y)) continue;
                    long dx = x - mx, dy = y - my, d = dx * dx + dy * dy;
                    if (d < best) { best = d; at = (x, y); }
                }
        return best != long.MaxValue;
    }

    /// <summary>review-b11 확인 5: the farm zones' tiles of two records differ (a same point design moved them) — the patches are stale.</summary>
    public static bool ZonesDiffer(BasePlanRecord a, BasePlanRecord b)
    {
        HashSet<(int, int)> Tiles(BasePlanRecord r)
        {
            var s = new HashSet<(int, int)>();
            if (r == null) return s;
            foreach (var z in r.Zones) if (z.Kind == "farm") foreach (var q in z.Rects) for (int x = q.x1; x <= q.x2 && s.Count < 1 << 16; x++) for (int y = q.y1; y <= q.y2; y++) s.Add((x, y));
            return s;
        }
        return !Tiles(a).SetEquals(Tiles(b));
    }
}

/// <summary>The empty plan tiles a member saw in this goal step (a new goal revision starts it over): a tile in view is noted as it is
/// (tilled and empty, or not); a tile out of view answers whether it was seen so. AIFarmSeedFetch keeps one per character.</summary>
public sealed class FarmEmptySeen
{
    int _rev = int.MinValue;
    readonly HashSet<(int x, int y)> _empty = new HashSet<(int x, int y)>();
    /// <summary>In view: notes whether the tile is tilled and empty and returns false. Out of view: whether it was seen so in this step.</summary>
    public bool Look(int revision, (int x, int y) t, bool inView, bool empty)
    {
        if (revision != _rev) { _rev = revision; _empty.Clear(); }
        if (!inView) return _empty.Contains(t);
        if (empty) _empty.Add(t); else _empty.Remove(t);
        return false;
    }
}

/// <summary>One member's fetches and walks for the plan's empty tiles in this goal step (a new goal revision starts it over): the options
/// offered (their keys) and what failed — a seed whose fetch failed (no room in the bag, the walk to the chest or the take failed) and a
/// seen empty tile the walk to failed. Fill puts them into the plan view's input, so the count the end reads leaves them out.</summary>
public sealed class FarmFetchBook
{
    struct NoFetchEntry
    {
        public string Why;
        public bool IsRoute;
        public int MapRev;
        public int ChestWayVer;
    }

    int _rev = int.MinValue;
    readonly Dictionary<string, List<string>> _fetchKeys = new Dictionary<string, List<string>>(StringComparer.Ordinal);
    readonly Dictionary<string, (string seed, int cx, int cy)> _fetchSingle = new Dictionary<string, (string, int, int)>(StringComparer.Ordinal);
    readonly Dictionary<string, (int x, int y)> _walkKeys = new Dictionary<string, (int x, int y)>(StringComparer.Ordinal);
    readonly Dictionary<string, NoFetchEntry> _noFetch = new Dictionary<string, NoFetchEntry>(StringComparer.Ordinal);
    readonly Dictionary<(string seed, int cx, int cy), NoFetchEntry> _noFetchChest = new Dictionary<(string, int, int), NoFetchEntry>();
    readonly Dictionary<(int x, int y), string> _noWalk = new Dictionary<(int x, int y), string>();
    void Rev(int revision) { if (revision != _rev) { _rev = revision; _fetchKeys.Clear(); _fetchSingle.Clear(); _walkKeys.Clear(); _noFetch.Clear(); _noFetchChest.Clear(); _noWalk.Clear(); } }

    public void OfferFetch(int revision, string key, IEnumerable<string> seeds) { Rev(revision); if (!string.IsNullOrEmpty(key)) _fetchKeys[key] = new List<string>(seeds); }
    public void OfferFetch(int revision, string key, string seed, int cx, int cy) { Rev(revision); if (!string.IsNullOrEmpty(key) && !string.IsNullOrEmpty(seed)) _fetchSingle[key] = (seed, cx, cy); }
    public void OfferWalk(int revision, string key, (int x, int y) t) { Rev(revision); if (!string.IsNullOrEmpty(key)) _walkKeys[key] = t; }
    public void NoFetch(int revision, string seed, string why) => NoFetch(revision, seed, why, false, 0, 0);
    public void NoFetch(int revision, string seed, string why, bool isRoute, int mapRev, int chestWayVer)
    {
        Rev(revision);
        if (string.IsNullOrEmpty(seed)) return;
        if (_noFetch.TryGetValue(seed, out var existing) && !(existing.IsRoute && (mapRev > existing.MapRev || chestWayVer > existing.ChestWayVer))) return;
        _noFetch[seed] = new NoFetchEntry { Why = isRoute ? WhyRoute(why) : Why(why), IsRoute = isRoute, MapRev = mapRev, ChestWayVer = chestWayVer };
    }
    public void NoFetchChest(int revision, string seed, int cx, int cy, string why, bool isRoute = false, int mapRev = 0, int chestWayVer = 0)
    {
        if (cx == int.MinValue) { NoFetch(revision, seed, why, isRoute, mapRev, chestWayVer); return; }
        Rev(revision);
        if (string.IsNullOrEmpty(seed)) return;
        var k = (seed, cx, cy);
        if (_noFetchChest.TryGetValue(k, out var existing) && !(existing.IsRoute && (mapRev > existing.MapRev || chestWayVer > existing.ChestWayVer))) return;
        _noFetchChest[k] = new NoFetchEntry { Why = isRoute ? WhyRoute(why) : Why(why), IsRoute = isRoute, MapRev = mapRev, ChestWayVer = chestWayVer };
    }
    public bool IsChestBlocked(int revision, string seed, int cx, int cy, int mapRev = 0, int chestWayVer = 0)
    {
        if (revision != _rev || string.IsNullOrEmpty(seed)) return false;
        if (mapRev > 0 || chestWayVer > 0) ReleaseRouteFails(revision, mapRev, chestWayVer);
        return _noFetch.ContainsKey(seed) || _noFetchChest.ContainsKey((seed, cx, cy));
    }
    public int ReleaseRouteFails(int revision, int mapRev, int chestWayVer)
    {
        if (revision != _rev || (_noFetch.Count == 0 && _noFetchChest.Count == 0)) return 0;
        int removed = 0;
        if (_noFetch.Count > 0)
        {
            List<string> gone = null;
            foreach (var kv in _noFetch)
                if (kv.Value.IsRoute && (mapRev > kv.Value.MapRev || chestWayVer > kv.Value.ChestWayVer))
                    (gone ?? (gone = new List<string>())).Add(kv.Key);
            if (gone != null) { foreach (var k in gone) _noFetch.Remove(k); removed += gone.Count; }
        }
        if (_noFetchChest.Count > 0)
        {
            List<(string seed, int cx, int cy)> goneC = null;
            foreach (var kv in _noFetchChest)
                if (kv.Value.IsRoute && (mapRev > kv.Value.MapRev || chestWayVer > kv.Value.ChestWayVer))
                    (goneC ?? (goneC = new List<(string, int, int)>())).Add(kv.Key);
            if (goneC != null) { foreach (var k in goneC) _noFetchChest.Remove(k); removed += goneC.Count; }
        }
        return removed;
    }
    public void NoWalk(int revision, (int x, int y) t, string why) { Rev(revision); if (!_noWalk.ContainsKey(t)) _noWalk[t] = Why(why); }
    /// <summary>Consumes any offered fetch/walk binding for this key without recording failure (on Done or Cancelled).</summary>
    public void Consume(int revision, string key)
    {
        if (revision != _rev || string.IsNullOrEmpty(key)) return;
        _fetchSingle.Remove(key);
        _fetchKeys.Remove(key);
        _walkKeys.Remove(key);
    }
    /// <summary>Classifies whether a skill failure is a route/approach failure that should release when map or chest route versions change.</summary>
    public static bool IsRouteSkillFailure(bool isTunnel, bool isWalkSkill, bool hasWalkFail, SkillEnd end, WalkStop stop)
        => isTunnel || isWalkSkill || hasWalkFail || end == SkillEnd.NoPath || end == SkillEnd.Stuck || end == SkillEnd.Timeout || stop != WalkStop.None;
    /// <summary>An action ended failed: when it was a fetch or a walk offered in this step, its seeds or its tile leave the count (true) and the binding is consumed.</summary>
    public bool Failed(int revision, string key, string why) => Failed(revision, key, why, false, 0, 0);
    public bool Failed(int revision, string key, string why, bool isRoute, int mapRev, int chestWayVer)
    {
        if (revision != _rev || string.IsNullOrEmpty(key)) return false;
        bool hit = false;
        if (_fetchSingle.TryGetValue(key, out var single)) { _fetchSingle.Remove(key); NoFetchChest(revision, single.seed, single.cx, single.cy, why, isRoute, mapRev, chestWayVer); hit = true; }
        if (_fetchKeys.TryGetValue(key, out var seeds)) { _fetchKeys.Remove(key); foreach (var s in seeds) NoFetch(revision, s, why, isRoute, mapRev, chestWayVer); hit = true; }
        if (_walkKeys.TryGetValue(key, out var t)) { _walkKeys.Remove(key); NoWalk(revision, t, why); hit = true; }
        return hit;
    }
    public void Fill(int revision, FarmPlanViewInput i)
    {
        if (revision != _rev || i == null) return;
        foreach (var s in _noFetch.Keys) i.NoFetch.Add(s);
        foreach (var t in _noWalk.Keys) i.NoWalk.Add(t);
    }
    public void Fill(int revision, FarmPlanViewInput i, int mapRev, int chestWayVer)
    {
        ReleaseRouteFails(revision, mapRev, chestWayVer);
        Fill(revision, i);
    }
    public static string RouteBlockedWords(string seed, int have, int chestCount, int firstX, int firstY, string reason)
    {
        string why = string.IsNullOrEmpty(reason) ? "길 없음" : reason;
        if (chestCount <= 0) return $"{seed} 꺼낼 수 있는 상자 0개(가는 길 없음: {why})";
        string where = chestCount == 1 ? $"상자 ({firstX},{firstY})에" : $"상자 ({firstX},{firstY}) 외 {chestCount - 1}곳에";
        return $"{seed} {have}개는 {where} 있으나 가는 길 없음({why}), 꺼낼 수 있는 상자 0개";
    }
    /// <summary>This step's failures for the end words: ", 꺼내기 실패: BombPepperSeed(가방에 넣을 자리 없음)" and the walks; "" with none.</summary>
    public string Words(int revision)
    {
        if (revision != _rev || (_noFetch.Count == 0 && _noFetchChest.Count == 0 && _noWalk.Count == 0)) return "";
        var parts = new List<string>();
        foreach (var kv in _noFetch)
            parts.Add(kv.Value.IsRoute ? $"꺼내기 실패: {kv.Value.Why}" : $"꺼내기 실패: {kv.Key}({kv.Value.Why})");
        foreach (var kv in _noFetchChest)
            parts.Add(kv.Value.IsRoute ? $"꺼내기 실패: {kv.Value.Why}" : $"꺼내기 실패: {kv.Key.seed}@({kv.Key.cx},{kv.Key.cy})({kv.Value.Why})");
        foreach (var kv in _noWalk) parts.Add($"빈 계획 칸 ({kv.Key.x},{kv.Key.y})로 가지 못함({kv.Value})");
        return ", " + string.Join(", ", parts);
    }
    static string Why(string why) => string.IsNullOrEmpty(why) ? "까닭 기록 없음" : why.Length > 80 ? why.Substring(0, 80) + "…" : why;
    static string WhyRoute(string why) => string.IsNullOrEmpty(why) ? "가는 길 없음" : why.Length > 180 ? why.Substring(0, 180) + "…" : why;
}
