// AIPlanner.PlanShort — read-only plan material shortage evaluation for report.plan.short.
// Computes the current shortage while a plan is active or held without writing any planner, share, smelt, or way state.
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

public static partial class AIPlanner
{
    // Read-only plan shortage gather that populates plan.short, active goal ownership, and confirmed current-step missing counts on f.
    internal static string PlanShortGather(World server, Entity player, ReportFacts f)
    {
        if (f != null)
        {
            f.PlanShortActiveOwnsGoal = false;
            f.PlanShortCurrentMissing = null;
        }
        bool active = S.Plan.Active;
        bool held = !active && S.Plan.IsHeld;
        if (!active && !held) return null;
        try
        {
            var allSteps = active ? AIReportGoal.ActiveStepsOf(S.Plan) : AIReportGoal.HeldStepsOf(S.Plan);
            if (allSteps.Count == 0) return null;
            int startIdx = active ? Math.Max(0, S.Plan.Index) : Math.Max(0, S.Plan.Held.Index);
            if (startIdx >= allSteps.Count) return null;

            var stockChests = f.StockSnap?.Chests ?? new List<StockChest>();
            var stockParts = f.StockSnap?.Parts ?? new List<StockPart>();
            var bases = f.SharedBases ?? new List<ShareBase>();
            var area = f.BaseAreaHook;

            var slice = allSteps.GetRange(startIdx, allSteps.Count - startIdx);
            var rest = WalkStepsReadOnly(slice);
            var w = PlanWorldReadOnly(server, player, rest.FindAll(x => x != null), f.Stations, f.PlanStations ?? f.MemoryStations, stockChests, stockParts, bases, area);

            var cur = rest.Count > 0 ? rest[0] : null;
            if ((active || held) && cur != null)
            {
                long done = active ? RunningDoneReadOnly(f, allSteps[startIdx]) : S.Plan.Held.Done;
                if (cur.Do == "smelt" && cur.Mode == "put" && done > 0) done /= Math.Max(1, w.Smelt(cur.Item, cur.Where)?.Per ?? 1);
                rest[0] = AIPlanShare.Remaining(cur, done, AIGoalCount.Resolve(cur.CountIs, false) == AIGoalCount.Total);
            }

            var walk = AIPlanMaterials.Walk(rest, w, startIdx);
            var shortFacts = PlanShortFacts.FromWalk(walk);
            string shortText = AIPlanMaterials.FormatShort(shortFacts);
            if (f.Goal != null) f.Goal.PlanShort = shortFacts;

            var goal = AIGoals.Goal;
            if (active && !S.Plan.IsHeld && S.Plan.Current != null && goal != null && goal.IsReal && AIPlanRules.OwnsStep(S.Plan, goal.source))
            {
                if (f != null)
                {
                    f.PlanShortActiveOwnsGoal = true;
                    if (!string.IsNullOrEmpty(shortText))
                        f.PlanShortCurrentMissing = AIPlanMaterials.CurrentStepDirectMissing(walk);
                }
            }
            return shortText;
        }
        catch (Exception e)
        {
            AIPlayerSpikeMod.LogError("planner: plan.short read-only walk failed", e);
            return null;
        }
    }

    // Reads all kept active or held plan step items and secondary goal items without creating per-character planner state.
    internal static List<string> PeekPlanAndExtraItems()
    {
        var roots = new List<string>();
        var cur = AIAgent.Cur;
        var s = cur != null && cur.Slots != null && AISlot.Planner < cur.Slots.Length ? cur.Slots[AISlot.Planner] as State : null;
        if (s == null) return roots;
        if (s.Plan != null && (s.Plan.Active || s.Plan.IsHeld))
        {
            var steps = s.Plan.Active ? AIReportGoal.ActiveStepsOf(s.Plan) : AIReportGoal.HeldStepsOf(s.Plan);
            for (int i = 0; i < steps.Count; i++)
            {
                var st = steps[i];
                if (st == null) continue;
                if (!string.IsNullOrEmpty(st.Item) && st.Item != "null") roots.Add(st.Item);
                if (!string.IsNullOrEmpty(st.Second) && st.Second != "null") roots.Add(st.Second);
            }
        }
        if (s.Extra != null && s.Extra.Items != null)
        {
            foreach (var extraItem in s.Extra.Items)
            {
                if (extraItem != null && !string.IsNullOrEmpty(extraItem.Item) && extraItem.Item != "null")
                    roots.Add(extraItem.Item);
            }
        }
        return roots;
    }

    private static List<PlanStep> WalkStepsReadOnly(List<PlanStep> steps)
    {
        var l = new List<PlanStep>(steps.Count);
        bool chestSort = AITestSwitches.ChestSortActive;
        foreach (var st in steps)
        {
            if (AIChestSortPlan.OutOfWalk(st, chestSort)) { l.Add(null); continue; }
            if (st == null || AIReportGoal.PlanKindOf(S.Plan, st) != AIPlanShare.Deposit || st.Do != "store" || st.Count <= 0) { l.Add(st); continue; }
            int rest = st.Count - AIShare.OwedForOthersReadOnly(st.Item);
            l.Add(rest > 0 ? AIPlanShare.Copy(st, rest) : null);
        }
        return l;
    }

    private static long RunningDoneReadOnly(ReportFacts f, PlanStep st)
    {
        try
        {
            var g = AIGoals.Goal;
            if (st == null || g == null || !g.IsReal || !AIPlanRules.OwnsStep(S.Plan, g.source) || !ReferenceEquals(st, S.Plan.Current)) return 0;
            if (g.kind == GoalKind.Smelt) { AISmelt.StepProgressReadOnly(out int put, out int got); return g.mode == "take" ? got : put; }
            if (AIInventory.OwnsGoal(g)) return AIInventory.MovedForGoal(g);
            if ((g.kind == GoalKind.Gather || g.kind == GoalKind.Craft) && f.StepOk) return f.StepGot;
            if (g.kind == GoalKind.Place && !AIPlaces.IsShapeWhere(st.Where)) return AIPlaceGoal.PlacedSinceStart(g.item);
            return 0;
        }
        catch { return 0; }
    }

    private static PlanWorld PlanWorldReadOnly(World server, Entity player, IList<PlanStep> steps, List<AISmelt.Known> knownStations, List<AIMemory.Station> memStations, List<StockChest> stockChests, List<StockPart> stockParts, List<ShareBase> bases, Func<ShareBase, float, float, bool?> area)
    {
        var w = new PlanWorld { ChestRange = AICraft.CraftChestRange };
        var costCtx = AICraft.CaptureButtonCostContext(server, player);
        var items = new HashSet<string>(StringComparer.Ordinal);
        var crafts = new Dictionary<string, PlanCraftCost>(StringComparer.Ordinal);
        var craftAnchors = new Dictionary<string, (int2 tile, bool isHand)>(StringComparer.Ordinal);
        var smelts = new Dictionary<string, PlanSmeltCost>(StringComparer.Ordinal);
        var knownPartByScope = new Dictionary<string, StockPart>(StringComparer.Ordinal);
        foreach (var p in stockParts) if (p != null && !string.IsNullOrEmpty(p.Scope)) knownPartByScope[p.Scope] = p;

        bool Id(string name, out ObjectID id) { id = ObjectID.None; return !string.IsNullOrEmpty(name) && name != "null" && AIBrain.TryItemPublic(name, out id, out _) && id != ObjectID.None; }

        PlanSmeltCost SmeltOf(string output, string where)
        {
            string k = output + "|" + (where ?? "");
            if (smelts.TryGetValue(k, out var c)) return c;
            c = null;
            if (Id(output, out var oid))
            {
                c = AISmelt.PlanSmeltReadOnly(server, player, oid, where, knownStations, stockChests, out int near, out int share, out float left);
                if (c != null && where == null) c = SmeltRankedReadOnly(server, player, oid, output, knownStations, stockChests, bases, area, c, ref near, ref share, ref left);
                if (c != null) { w.NearStation[c.Station + "|" + c.Input] = near; w.StationShare[c.Station + "|" + output] = share; w.StationLeft[c.Station + "|" + output] = left; items.Add(c.Input); }
            }
            smelts[k] = c; return c;
        }

        PlanCraftCost CraftOf(string item, string where)
        {
            string k = item + "|" + (where ?? "");
            if (crafts.TryGetValue(k, out var c)) return c;
            c = null;
            if (Id(item, out var iid))
            {
                int2? memTile = null;
                ObjectID memStationId = ObjectID.None;
                string at = AILifeGoalForm.Text(where);
                var sel = AICraft.StepRecipe(server, player, iid, at, out Entity read);
                Entity station = at != null && at != CraftStepRecipe.Hand ? read : Entity.Null;
                if (at != null && at != CraftStepRecipe.Hand && station == Entity.Null && memStations != null)
                    foreach (var m in memStations)
                        if (AIPlaces.ObjectId("station", m.id.ToString(), m.tile.x, m.tile.y) == at) { memTile = m.tile; memStationId = m.id; break; }
                var resolved = ResolveCraftAnchor(server, player, iid, at, station, read, memTile, memStationId, memStations, in costCtx, resolvePrefabCosts: sel == null);
                c = new PlanCraftCost();
                PlanCraftCost seenBefore = null;
                if (sel != null)
                {
                    foreach (var x in sel.Costs) c.Costs.Add((x.id.ToString(), x.need));
                    c.OutPerCall = Math.Max(1, sel.BaseOutput);
                }
                else if ((seenBefore = S._recipeSeen.Recall(item, at)) != null) c = seenBefore;
                else if (resolved.unitCosts != null)
                {
                    foreach (var x in resolved.unitCosts) c.Costs.Add((x.id.ToString(), x.need));
                    c.OutPerCall = Math.Max(1, resolved.baseOutput);
                }
                else if (!AICraft.IsLockedByInactiveBossStatue(server, player, iid))
                {
                    foreach (var x in AICraft.Materials(server, player, iid, 1)) c.Costs.Add((x.id.ToString(), x.need));
                    c.Estimated = true;
                }
                int2? nearAt = resolved.tile;
                bool isHand = resolved.isHand;
                if (nearAt.HasValue) craftAnchors[k] = (nearAt.Value, isHand);
                string nearKey = AIPlanMaterials.CraftNearWhere(where, nearAt.HasValue ? (int?)nearAt.Value.x : null, nearAt.HasValue ? (int?)nearAt.Value.y : null);
                var nearPart = nearAt.HasValue
                    ? AIStockScope.Part(
                        AIStockScope.NearKey(isHand ? CraftStepRecipe.Hand : at),
                        AIStockScope.NearLabel(isHand ? AIStockScope.NearKind.Hand : AIStockScope.NearKind.Craft),
                        AIStockScope.Near(stockChests, nearAt.Value.x, nearAt.Value.y),
                        false)
                    : null;
                foreach (var x in c.Costs)
                {
                    items.Add(x.item);
                    w.NearStation[nearKey + "|" + x.item] = nearPart != null ? nearPart.Count(x.item) : 0;
                }
            }
            crafts[k] = c; return c;
        }

        foreach (var s in steps)
        {
            if (s == null) continue;
            if (!string.IsNullOrEmpty(s.Item) && s.Item != "null") items.Add(s.Item);
            if (s.Do == "craft") { var c = CraftOf(s.Item, s.Where); if (c != null) foreach (var x in c.Costs) SmeltOf(x.item, null); }
            if (s.Do == "smelt") SmeltOf(s.Item, s.Where);
            if (s.Do == "give" || s.Do == "drop" || s.Do == "place") SmeltOf(s.Item, null);
        }

        foreach (var name in new List<string>(items))
        {
            if (!Id(name, out var id)) continue;
            var have = AIGoalCountSources.Have(server, player, id, default, false);
            w.BagMaterial[name] = have.Material; w.BagTotal[name] = have.Total;
        }

        var noWayByKey = new HashSet<string>(StringComparer.Ordinal);
        foreach (var ch in stockChests)
        {
            string key = $"{ch.X},{ch.Y}";
            if (ch.Way.NoWay) noWayByKey.Add(key);
            if (!ch.Opened) { w.Unseen.Add(key); continue; }
            if (!AIBaseStockTake.ConfirmedTable(ch.FromTable, ch.Fresh, 1)) w.Unseen.Add(key);
            var pc = new PlanChest { Key = key, X = ch.X, Y = ch.Y, Active = AIStockScope.IsActiveChest(ch.BaseId, ch.InView, ch.JustLooked) };
            foreach (var kv in ch.Items) if (kv.Value > 0) pc.Items[kv.Key] = kv.Value;
            if (pc.Items.Count > 0) w.Chests.Add(pc);
        }

        var takeIn = new Dictionary<string, Func<PlanChest, bool>>(StringComparer.Ordinal);
        w.TakeIn = (where, item) =>
        {
            string k = (where ?? "") + "|" + (item ?? "");
            if (takeIn.TryGetValue(k, out var fn)) return fn;
            if (string.IsNullOrEmpty(where) || where == "null")
            {
                var activeKeys = new HashSet<string>(StringComparer.Ordinal);
                foreach (var c in stockChests)
                    if (c.Opened && AIStockScope.IsActiveChest(c.BaseId, c.InView, c.JustLooked)) activeKeys.Add($"{c.X},{c.Y}");
                return takeIn[k] = pc => activeKeys.Contains(pc.Key);
            }
            Id(item, out var iid);
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var c in stockChests)
                if (c.Opened && ChestWhereReadOnly(where, c, iid, false, bases)) keys.Add($"{c.X},{c.Y}");
            return takeIn[k] = pc => keys.Contains(pc.Key);
        };

        var feeds = new Dictionary<string, bool>(StringComparer.Ordinal);
        w.StoreFeeds = (storeWhere, takeWhere, item) =>
        {
            string k = (storeWhere ?? "") + "|" + (takeWhere ?? "") + "|" + (item ?? "");
            if (feeds.TryGetValue(k, out bool ok)) return ok;
            ok = false;
            if (!string.IsNullOrEmpty(storeWhere) && storeWhere != "null" && Id(item, out var iid))
            {
                var into = new List<StockChest>();
                foreach (var c in stockChests)
                    if (ChestWhereReadOnly(storeWhere, c, ObjectID.None, true, bases)) into.Add(c);
                ok = into.Count > 0 && into.TrueForAll(c => ChestWhereReadOnly(takeWhere, c, iid, false, bases));
            }
            return feeds[k] = ok;
        };

        w.TakeLabel = where => string.IsNullOrEmpty(where) || where == "null" ? AIStockScope.KnowLabel : AIStockScope.TakeLabel(where);
        w.StationBaseSum = (station, item) =>
        {
            if (!AIPlanCode.TileOf(station, out int sx, out int sy)) return "";
            int idx = AIShareBases.IndexAt(bases, sx, sy, AIShareBases.R, area);
            if (idx < 0) return "";
            if (!knownPartByScope.TryGetValue(AIStockScope.BaseKey(bases[idx].Id), out var bp) || bp == null) return "";
            int n = bp.Count(item);
            var sp = AIStockScope.Part(AIStockScope.NearKey(station), AIStockScope.NearLabel(AIStockScope.NearKind.Smelt), AIStockScope.Near(stockChests, sx, sy), false);
            int near = sp.Count(item);
            return n > near ? $"{bp.Label} {item} {n}" : "";
        };
        w.ByCode = st => st != null && (S.Plan.ByCode.Contains(st.Origin) || st.Origin.WhereByCode);
        w.Craft = (item, where) => CraftOf(item, where);
        w.CraftAnchorTile = (item, where) =>
            craftAnchors.TryGetValue((item ?? "") + "|" + (where ?? ""), out var a) ? ((int, int)?)(a.tile.x, a.tile.y) : null;
        w.CraftIsHand = (item, where) =>
            craftAnchors.TryGetValue((item ?? "") + "|" + (where ?? ""), out var a) ? a.isHand : where == CraftStepRecipe.Hand;
        w.Smelt = (output, where) => SmeltOf(output, where);
        w.Grave = where => GraveLost(where);
        w.Ground = FacilityGround;

        // Share world (pure read-only)
        try
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var it in items) if (!string.IsNullOrEmpty(it)) names.Add(it);
            w.Share = AIShare.BudgetReadOnly(names, stockChests, bases, area, S.Plan.KeepsSource);
            var heldMap = new Dictionary<string, bool>(StringComparer.Ordinal);
            w.ShareHeld = it => it != null && names.Contains(it) && (heldMap.TryGetValue(it, out bool h) ? h : heldMap[it] = AIShare.HeldByOthers(it));
            foreach (var it in names) { int o = AIShare.OwedForOthersReadOnly(it); if (o > 0) w.Owed[it] = o; }
            w.NearShared = (it, where, n) => AIPlanCode.TileOf(where, out int sx, out int sy) ? NearSharedReadOnly(it, sx, sy, n, bases, area) : n;
            w.SharedPlace = place => SharedPlaceReadOnly(place, bases, area);
        }
        catch (Exception e) { w.Share = null; w.ShareHeld = _ => false; w.Owed.Clear(); w.NearShared = null; w.SharedPlace = null; AIPlayerSpikeMod.LogError("planner: plan.short share budget failed", e); }

        w.ChestRoute = c => c != null && !noWayByKey.Contains(c.Key);
        return w;
    }

    private static int NearSharedReadOnly(string item, int sx, int sy, int near, IList<ShareBase> bases, Func<ShareBase, float, float, bool?> area)
    {
        if (near <= 0 || AIShareBases.IndexAt(bases, sx, sy, AIShareBases.R, area) < 0) return 0;
        int n = 0;
        foreach (var c in AIShare.Board.Chests.Values)
            if (c.Opened && AIShareBases.IndexAt(bases, c.X, c.Y, AIShareBases.R, area) >= 0 && AIShareRules.InRadius(c.X, c.Y, sx, sy, AISmeltRules.ChestRange) && c.Items.TryGetValue(item, out int k)) n += Math.Max(0, k);
        return Math.Min(near, n);
    }

    private static bool SharedPlaceReadOnly(string place, IList<ShareBase> bases, Func<ShareBase, float, float, bool?> area)
    {
        if (!AIPlanCode.TileOf(place, out int x, out int y) || AIShareBases.IndexAt(bases, x, y, AIShareBases.R, area) < 0) return false;
        if (!(place ?? "").StartsWith("chest:", StringComparison.Ordinal)) return true;
        return AIShare.OpenedAtReadOnly(x, y) != null;
    }

    private static string MainBaseId(IList<ShareBase> bases)
    {
        if (bases != null) foreach (var b in bases) if (b.Main) return b.Id;
        return "base";
    }

    private static bool InPickedBaseReadOnly(string where, StockChest c, IList<ShareBase> bases)
    {
        if (!AIBasePick.Parse(where, out bool main, out int px, out int py) || bases == null) return false;
        foreach (var b in bases)
            if (main ? b.Main : (!b.Main && b.X == px && b.Y == py)) return !string.IsNullOrEmpty(c.BaseId) && c.BaseId == b.Id;
        return false;
    }

    private static bool ChestWhereReadOnly(string where, StockChest c, ObjectID takeItem, bool store, IList<ShareBase> bases)
    {
        if (c == null) return false;
        if (string.IsNullOrEmpty(where) || where == "null")
            return store || AIStockScope.IsActiveChest(c.BaseId, c.InView, c.JustLooked);
        var tile = new int2(c.X, c.Y);
        if (AIBasePick.Is(where)) return InPickedBaseReadOnly(where, c, bases);
        if (AIInventory.IsBaseWhere(where))
        {
            if (!AIInventory.BaseAreaHolds(where, tile)) return false;
            bool inMain = !string.IsNullOrEmpty(c.BaseId) && c.BaseId == MainBaseId(bases);
            if (store) return inMain;
            return takeItem != ObjectID.None && c.FromTable && inMain;
        }
        if (AIChestAreas.IsArea(where)) return AIChestAreas.Holds(where, tile);
        if (where == $"chest:{c.X},{c.Y}") return true;
        return false;
    }

    private static PlanSmeltCost SmeltRankedReadOnly(World server, Entity player, ObjectID oid, string output, List<AISmelt.Known> knownStations, List<StockChest> stockChests, List<ShareBase> bases, Func<ShareBase, float, float, bool?> area, PlanSmeltCost c, ref int near, ref int share, ref float left)
    {
        try
        {
            if (!AIPlanShare.TeamOn(AIShare.Registry, AIAgent.Cur.Name) || share > 0) return c;
            if (!AIPlanShare.RankFromNearest(c.Station, (x, y) => AIShareBases.IndexAt(bases, x, y, AIShareBases.R, area) >= 0)) return c;
            float3 me = AIBody.Pos(server, player);
            int targetBaseIdx;
            if (AIPlanCode.TileOf(c.Station, out int nx, out int ny))
            {
                targetBaseIdx = AIShareBases.IndexAt(bases, nx, ny, AIShareBases.R, area);
            }
            else
            {
                targetBaseIdx = AIShareBases.IndexAt(bases, me.x, me.z, AIShareBases.R, area);
                if (targetBaseIdx < 0) for (int i = 0; i < bases.Count; i++) if (bases[i].Main) { targetBaseIdx = i; break; }
            }
            if (targetBaseIdx < 0) return c;
            var kinds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var k in AISmelt.StationKindsForReadOnly(oid)) kinds.Add(k.ToString());
            var cands = new List<BoardStation>();
            foreach (var b in AIShare.Board.Stations.Values)
                if (b.Process && (kinds.Count == 0 || kinds.Contains(b.Kind)) && AIShareBases.IndexAt(bases, b.X, b.Y, AIShareBases.R, area) == targetBaseIdx) cands.Add(b);
            var ranked = AIShareBoard.RankForSmelt(output, c.Input, cands, AIShare.WaitingCount, me.x, me.z);
            var mine = new HashSet<string>(StringComparer.Ordinal);
            if (knownStations != null) foreach (var ks in knownStations) mine.Add(ks.key);
            string pick = AIPlanShare.PickSmeltStation(ranked.ConvertAll(b => b.Key), c.Station, mine.Contains);
            if (pick == null) return c;
            var c2 = AISmelt.PlanSmeltReadOnly(server, player, oid, pick, knownStations, stockChests, out int n2, out int s2, out float l2);
            if (c2 == null) return c;
            near = n2; share = s2; left = l2;
            return c2;
        }
        catch { return c; }
    }
}
