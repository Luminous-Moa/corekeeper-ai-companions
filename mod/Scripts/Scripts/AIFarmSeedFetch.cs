// AIFarmSeedFetch — the farm goal's plan seeds out of the main base chests. The plan view (Core FarmPlanView) counts a seed in my bag or
// in a counted chest as a seed I have; the same count gives what to do with an empty plan tile: plant it in view, walk to it (seen empty
// in this goal step, out of view now) with the seed in my bag, or fetch the seed (FarmPlanView.Fetch). The counted chests are the ones
// the take path fetches from: known (AIBase.KnownChests), opened, in the main base, and not found with no route lately. What fails in
// this goal step — a fetch (no room in the bag, the walk to the chest, the take), a walk to a seen empty tile (no way, the walk failed) —
// is noted in FarmFetchBook and leaves the count (Failures), so the goal ends instead of offering it again or waiting on it.
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Unity.Entities;
using Unity.Mathematics;

public static class AIFarmSeedFetch
{
    sealed class Box { public readonly FarmEmptySeen Seen = new FarmEmptySeen(); public readonly FarmFetchBook Book = new FarmFetchBook(); }
    static readonly ConditionalWeakTable<AIAgent, Box> Boxes = new ConditionalWeakTable<AIAgent, Box>();
    static Box Mine => Boxes.GetValue(AIAgent.Cur, _ => new Box());

    /// <summary>A chest whose plan seeds count as known in the main base (route reachability is ranked at take time).</summary>
    public static bool Counted(AIBase.ChestMem c) => c != null && c.openedUnix != 0 && AIBasePlanPlace.InMain(c.tile);

    /// <summary>A counted main-base chest that currently has no recorded route block.</summary>
    public static bool CountedReachable(AIBase.ChestMem c) => Counted(c) && !AIChestWay.Of(c.tile).NoWay;

    /// <summary>The plan seeds in the counted chests, by seed (excluding per-chest blocked entries).</summary>
    public static Dictionary<string, int> CountedSeeds(HashSet<string> plan)
    {
        var d = new Dictionary<string, int>(StringComparer.Ordinal);
        int rev = AIGoals.GoalRevision;
        int mapRev = AITravel.MapRev, chestVer = AIChestWay.Ver;
        var book = Mine.Book;
        foreach (var c in AIBase.KnownChests())
        {
            if (!Counted(c)) continue;
            foreach (var kv in c.items)
            {
                string k = kv.Key.ToString();
                if (kv.Value <= 0 || !plan.Contains(k)) continue;
                if (book.IsChestBlocked(rev, k, c.tile.x, c.tile.y, mapRev, chestVer)) continue;
                d[k] = (d.TryGetValue(k, out int h) ? h : 0) + kv.Value;
            }
        }
        return d;
    }

    internal static bool IsChestBlocked(int rev, string seed, int cx, int cy)
        => Mine.Book.IsChestBlocked(rev, seed, cx, cy, AITravel.MapRev, AIChestWay.Ver);

    internal static void NoteOfferFetch(int rev, string key, string seed, int cx, int cy)
        => Mine.Book.OfferFetch(rev, key, seed, cx, cy);

    internal static void NoteOfferWalk(int rev, string key, int2 tile)
        => Mine.Book.OfferWalk(rev, key, (tile.x, tile.y));

    internal static void NoteNoFetchChest(int rev, string seed, int cx, int cy, string why, bool isRoute = false)
        => Mine.Book.NoFetchChest(rev, seed, cx, cy, why, isRoute, AITravel.MapRev, AIChestWay.Ver);

    internal static void NoteNoWalk(int rev, int2 tile, string why)
        => Mine.Book.NoWalk(rev, (tile.x, tile.y), why);

    // Raw chest seeds (excluding per-chest blocked entries) for FarmSeedSelect.Rank.
    internal static List<FarmChestSeed> CountedChestSeeds(World server, bool planOnly)
    {
        var list = new List<FarmChestSeed>();
        int rev = AIGoals.GoalRevision;
        int mapRev = AITravel.MapRev, chestVer = AIChestWay.Ver;
        var book = Mine.Book;
        foreach (var c in AIBase.KnownChests())
        {
            if (c == null || c.openedUnix == 0) continue;
            if (planOnly && !Counted(c)) continue;
            foreach (var kv in c.items)
            {
                if (kv.Value <= 0 || !AIFarm.IsSeed(server, kv.Key)) continue;
                string seed = kv.Key.ToString();
                if (book.IsChestBlocked(rev, seed, c.tile.x, c.tile.y, mapRev, chestVer)) continue;
                list.Add(new FarmChestSeed(seed, kv.Value, c.tile.x, c.tile.y));
            }
        }
        return list;
    }

    /// <summary>This goal step's failed fetches and walks into the plan view's input (FarmFetchBook.Fill).</summary>
    public static void Failures(FarmPlanViewInput input) => Mine.Book.Fill(AIGoals.GoalRevision, input, AITravel.MapRev, AIChestWay.Ver);

    /// <summary>A plan tile read now: in view it is noted (empty: tilled, no crop, no root); out of view, whether it was seen empty in this
    /// goal step (FarmPlanTile.Seen).</summary>
    public static bool SeenEmpty(int2 t, bool inView, bool empty) => Mine.Seen.Look(AIGoals.GoalRevision, (t.x, t.y), inView, empty);

    /// <summary>An action ended (AIBrain.OnSkillEnded): a failed fetch or walk this goal offered leaves its seeds or its tile out of the step; Done or Cancelled consumes the binding.</summary>
    public static void Ended(AISkill skill)
    {
        if (skill != null && skill.Status != SkillStatus.Failed && AIAgent.Cur != null) Mine.Book.Consume(AIGoals.GoalRevision, skill.Key);
        if (skill == null || skill.Status != SkillStatus.Failed || AIAgent.Cur == null) return;
        int rev = AIGoals.GoalRevision;
        bool isRoute = FarmFetchBook.IsRouteSkillFailure(
            skill is TunnelSkill,
            skill.IsWalkSkill,
            skill.Walk != null && skill.Walk.Owns(skill.Reason ?? ""),
            skill.End,
            skill.Stop);
        if (Mine.Book.Failed(rev, skill.Key, skill.Reason, isRoute, AITravel.MapRev, AIChestWay.Ver))
            AIPlayerSpikeMod.Log($"FARM: {skill.Key} for the plan's empty tiles failed: {skill.Reason} — left out of this goal step's count");
    }

    /// <summary>The empty plan tiles with no seed in my bag or a counted chest, the tiles not reached and this step's failures, for the end
    /// words; "" with none.</summary>
    public static string NoSeedFact(AIFarm.Snap snap)
    {
        var v = snap?.plan;
        if (v == null) return "";
        string s = "";
        if (v.NoSeed.Count > 0)
        {
            var l = new List<string>();
            foreach (var t in v.NoSeed) { if (l.Count >= 4) break; l.Add($"{t.x},{t.y}"); }
            s = $", 빈 계획 칸 {v.NoSeed.Count}칸({string.Join(" ", l)}{(v.NoSeed.Count > l.Count ? " …" : "")})은 그 씨앗이 가방·꺼낼 수 있는 상자에 없음";
        }
        if (v.NoSeed.Count > 0 || v.NoWay.Count > 0) s += Mine.Book.Words(AIGoals.GoalRevision);
        return s;
    }
}
