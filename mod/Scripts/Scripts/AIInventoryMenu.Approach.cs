using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

public static partial class AIInventoryMenu
{
    // Read-only chest route check for destination approach probes using the shared approach-route rule.
    private static string ChestApproachRoute(World world, Entity player, AIBase.ChestMem memory, out int steps)
    {
        steps = -1;
        var view = AIChestPair.Visible(world, player, memory, own: false);
        if (view != null && view.dist <= AIBase.ChestReach)
        {
            steps = 0;
            return "";
        }
        var stands = AIInventory.ChestStands(world, player, memory, out _);
        var plan = AIApproach.FirstCached(world, player, stands, out _, out string why);
        if (!AIBrain.CanUseApproachPlan(plan))
        {
            string rejectWhy = AIBrain.ApproachRouteRejectWhy(plan, why);
            return $"아는 길 없음({rejectWhy})";
        }
        steps = plan.path.Count;
        return "";
    }

    // Shared route-free store approach probe covering both directly named and non-named store scopes.
    internal static DestApproachProbe ProbeStoreApproach(World world, Entity player, AIObservation observation, AIGoal g, string stickyTargetKey, bool hasExtraAlternative, Func<string, bool> isExhausted, Func<int2, bool> allowChest)
    {
        var p = new DestApproachProbe();
        if (g == null || !g.IsReal || g.byCode || g.kind != GoalKind.Store) return p;
        var obs = observation ?? AIObservation.Take(world, player, false);
        if (AIInventory.GoalChestWhere("store", out _) != null)
        {
            if (!CanNamedChestErrandExceptRoute(world, player, obs, g, out var namedMem) || namedMem == null) return p;
            if (allowChest != null && !allowChest(namedMem.tile)) return p;
            string routeNote = ChestApproachRoute(world, player, namedMem, out int steps);
            p.Eligible = true;
            p.DirectNamed = true;
            p.HasAlternative = false;
            p.CanActNow = false;
            p.RouteSteps = steps;
            p.X = namedMem.tile.x;
            p.Y = namedMem.tile.y;
            p.Prefix = "지목 상자 접근";
            p.TargetLabel = $"지목 상자 ({namedMem.tile.x},{namedMem.tile.y})";
            p.TargetKey = $"chest:{namedMem.tile.x},{namedMem.tile.y}";
            p.RouteWhy = steps < 0 ? (routeNote ?? "") : "";
            return p;
        }

        if (!Readable(world, player)) return p;
        var items = new List<ObjectID>();
        if (g.item != ObjectID.None) items.Add(g.item);
        else foreach (var x in AIBase.Storable(world, player, ObjectID.None)) if (!items.Contains(x.id)) items.Add(x.id);
        if (items.Count == 0) return p;

        var pairs = CollectStorePairs(world, player, obs, g, items);
        if (pairs.Count == 0) return p;

        var eligibleChests = new List<AIBase.ChestMem>();
        var seenTiles = new HashSet<int2>();
        _probeNoRoute = true;
        try
        {
            for (int pass = 0; pass < 2; pass++)
            {
                bool allowStale = pass == 1;
                foreach (var (mem, it) in pairs)
                {
                    if (mem == null || seenTiles.Contains(mem.tile)) continue;
                    if (allowChest != null && !allowChest(mem.tile)) continue;
                    if (ChestErrandCore(world, player, obs, "", g, mem, it, allowStale) != null)
                    {
                        seenTiles.Add(mem.tile);
                        eligibleChests.Add(mem);
                    }
                }
            }
        }
        finally { _probeNoRoute = false; }

        if (eligibleChests.Count == 0) return p;
        return BuildNonNamedChestProbe(world, player, eligibleChests, stickyTargetKey, hasExtraAlternative, isExhausted);
    }

    // Shared route-free take approach probe covering directly named chests, remembered holding chests, and unopened chests.
    internal static DestApproachProbe ProbeTakeApproach(World world, Entity player, AIObservation observation, AIGoal g, string stickyTargetKey, Func<string, bool> isExhausted, Func<int2, bool> allowChest)
    {
        var p = new DestApproachProbe();
        if (g == null || !g.IsReal || g.byCode || g.kind != GoalKind.Take || g.item == ObjectID.None) return p;
        var obs = observation ?? AIObservation.Take(world, player, false);
        if (AIInventory.GoalChestWhere("take", out _) != null)
        {
            if (!CanNamedChestErrandExceptRoute(world, player, obs, g, out var namedMem) || namedMem == null) return p;
            if (allowChest != null && !allowChest(namedMem.tile)) return p;
            string routeNote = ChestApproachRoute(world, player, namedMem, out int steps);
            p.Eligible = true;
            p.DirectNamed = true;
            p.HasAlternative = false;
            p.CanActNow = false;
            p.RouteSteps = steps;
            p.X = namedMem.tile.x;
            p.Y = namedMem.tile.y;
            p.Prefix = "지목 상자 접근";
            p.TargetLabel = $"지목 상자 ({namedMem.tile.x},{namedMem.tile.y})";
            p.TargetKey = $"chest:{namedMem.tile.x},{namedMem.tile.y}";
            p.RouteWhy = steps < 0 ? (routeNote ?? "") : "";
            return p;
        }

        if (!Readable(world, player)) return p;
        var chests = CollectTakeChests(world, player, obs, g);
        if (chests.Count == 0) return p;

        var eligibleChests = new List<AIBase.ChestMem>();
        var seenTiles = new HashSet<int2>();
        _probeNoRoute = true;
        try
        {
            for (int pass = 0; pass < 2; pass++)
            {
                bool unopenedPass = pass == 1;
                foreach (var mem in chests)
                {
                    if (mem == null || seenTiles.Contains(mem.tile)) continue;
                    if (allowChest != null && !allowChest(mem.tile)) continue;
                    var vis = AIInventory.MenuVisibleChest(world, player, mem);
                    bool holds = vis != Entity.Null ? AIInventory.ChestCount(world, vis, g.item, -1) > 0 : Remembered(mem, g.item) > 0;
                    bool unopened = vis == Entity.Null && mem.openedUnix == 0;
                    if (unopenedPass ? !unopened : !holds) continue;
                    if (ChestErrand(world, player, obs, "", g, mem, g.item) != null)
                    {
                        seenTiles.Add(mem.tile);
                        eligibleChests.Add(mem);
                    }
                }
            }
        }
        finally { _probeNoRoute = false; }

        if (eligibleChests.Count == 0) return p;
        return BuildNonNamedChestProbe(world, player, eligibleChests, stickyTargetKey, false, isExhausted);
    }

    // The approach probe of one pointed chest (a look / sort_chest goal's picked chest): no item or bag check — only that the
    // chest is remembered, the bag can be read, and allowChest lets it; uses the shared read-only ChestApproachRoute rule.
    internal static DestApproachProbe ProbeChestPointApproach(World world, Entity player, int2 tile, Func<int2, bool> allowChest)
    {
        var p = new DestApproachProbe();
        if (!Readable(world, player)) return p;
        var memory = AIChestStock.MemAt(tile.x, tile.y);
        if (memory == null) return p;
        if (allowChest != null && !allowChest(memory.tile)) return p;
        string routeNote = ChestApproachRoute(world, player, memory, out int steps);
        p.Eligible = true;
        p.DirectNamed = true;
        p.HasAlternative = false;
        p.CanActNow = false;
        p.RouteSteps = steps;
        p.X = memory.tile.x;
        p.Y = memory.tile.y;
        p.Prefix = "지목 상자 접근";
        p.TargetLabel = $"지목 상자 ({memory.tile.x},{memory.tile.y})";
        p.TargetKey = $"chest:{memory.tile.x},{memory.tile.y}";
        p.RouteWhy = steps < 0 ? (routeNote ?? "") : "";
        return p;
    }

    private static DestApproachProbe BuildNonNamedChestProbe(World world, Entity player, List<AIBase.ChestMem> eligibleChests, string stickyTargetKey, bool hasExtraAlternative, Func<string, bool> isExhausted)
    {
        var p = new DestApproachProbe();
        bool hasAlt = hasExtraAlternative;
        AIBase.ChestMem stickyNoRoute = null; string stickyWhy = "";
        AIBase.ChestMem stickyRoutable = null; int stickyRoutableSteps = -1;
        AIBase.ChestMem firstNoRoute = null; string firstWhy = "";
        AIBase.ChestMem firstRoutable = null; int firstRoutableSteps = -1;
        for (int i = 0; i < eligibleChests.Count; i++)
        {
            var mem = eligibleChests[i];
            string key = $"chest:{mem.tile.x},{mem.tile.y}";
            bool isSticky = !string.IsNullOrEmpty(stickyTargetKey) && string.Equals(stickyTargetKey, key, StringComparison.Ordinal);
            string routeNote = ChestApproachRoute(world, player, mem, out int steps);
            if (steps >= 0)
            {
                hasAlt = true;
                if (isSticky && stickyRoutable == null) { stickyRoutable = mem; stickyRoutableSteps = steps; }
                if (firstRoutable == null) { firstRoutable = mem; firstRoutableSteps = steps; }
                continue;
            }
            if (isExhausted != null && isExhausted(key)) continue;
            if (isSticky)
            {
                stickyNoRoute = mem;
                stickyWhy = routeNote ?? "";
            }
            if (firstNoRoute == null)
            {
                firstNoRoute = mem;
                firstWhy = routeNote ?? "";
            }
        }

        var chosen = stickyNoRoute ?? stickyRoutable ?? firstNoRoute ?? firstRoutable;
        if (chosen == null) return p;
        int chosenSteps = ReferenceEquals(chosen, stickyRoutable) ? stickyRoutableSteps
            : ReferenceEquals(chosen, firstRoutable) && stickyNoRoute == null && firstNoRoute == null ? firstRoutableSteps : -1;
        string chosenWhy = ReferenceEquals(chosen, stickyNoRoute) ? stickyWhy : ReferenceEquals(chosen, firstNoRoute) ? firstWhy : "";
        p.Eligible = true;
        p.DirectNamed = false;
        p.HasAlternative = hasAlt;
        p.CanActNow = false;
        p.RouteSteps = chosenSteps;
        p.X = chosen.tile.x;
        p.Y = chosen.tile.y;
        p.Prefix = "상자 접근";
        p.TargetLabel = $"상자 ({chosen.tile.x},{chosen.tile.y})";
        p.TargetKey = $"chest:{chosen.tile.x},{chosen.tile.y}";
        p.RouteWhy = chosenSteps < 0 ? chosenWhy : "";
        return p;
    }

    private static List<(AIBase.ChestMem mem, ObjectID item)> CollectStorePairs(World world, Entity player, AIObservation observation, AIGoal g, List<ObjectID> items)
    {
        var pairs = new List<(AIBase.ChestMem, ObjectID)>();
        if (AIBasePick.Parse(g.where, out bool main, out _, out _))
        {
            if (main && AITestSwitches.ChestSortActive && AIShare.StoreRoledChestsMain(world, player, items, out var picks))
            {
                foreach (var p in picks) pairs.Add(p);
                return pairs;
            }
            var here = observation.pos.xz;
            var pickedChests = AIBase.KnownChests().FindAll(m => AIBase.InPickedBase(g.where, m.tile) && AIShare.PrepStoreOk(world, m.tile.x, m.tile.y));
            pickedChests.Sort((a, b) => math.distance((float2)a.tile, here).CompareTo(math.distance((float2)b.tile, here)));
            foreach (var m in pickedChests) foreach (var it in items) pairs.Add((m, it));
            return pairs;
        }
        bool baseWord = AIInventory.IsBaseWhere(g.where);
        if (baseWord ? AIShare.StoreRoledChestsMain(world, player, items, out var roled) : AIShare.StoreRoledChests(world, player, items, out roled))
        {
            foreach (var r in roled) pairs.Add(r);
            return pairs;
        }
        var chests = ScriptChestOrder(world, player, observation.pos.xz, g, false, default, baseWord, out bool mainNext);
        foreach (var m in chests) foreach (var it in items) pairs.Add((m, it));
        if (mainNext && AIShare.StoreRoledChestsMain(world, player, items, out var mainPicks))
            foreach (var mp in mainPicks) pairs.Add(mp);
        return pairs;
    }

    private static List<AIBase.ChestMem> CollectTakeChests(World world, Entity player, AIObservation observation, AIGoal g)
    {
        if (AIBasePick.Is(g.where))
        {
            var here = observation.pos.xz;
            var chests = AIBase.KnownChests().FindAll(m => AIBase.InPickedBase(g.where, m.tile));
            chests.Sort((a, b) => math.distance((float2)a.tile, here).CompareTo(math.distance((float2)b.tile, here)));
            return chests;
        }
        return ScriptChestOrder(world, player, observation.pos.xz, g, false, default, false, out _);
    }

    internal static List<AIBase.ChestMem> PickedBaseChests(World world, float2 here, string where, bool store)
    {
        var chests = AIBase.KnownChests().FindAll(m => AIBase.InPickedBase(where, m.tile) && (!store || AIShare.PrepStoreOk(world, m.tile.x, m.tile.y)));
        chests.Sort((a, b) => math.distance((float2)a.tile, here).CompareTo(math.distance((float2)b.tile, here)));
        return chests;
    }

    internal static bool CarriedHasRoomForTake(World world, Entity player, ObjectID item, Entity visibleChest)
        => AIInventory.CarriedHasRoomForTake(world, player, item, visibleChest);
}
