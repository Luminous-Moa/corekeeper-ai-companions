using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

public static partial class AISmelt
{
    internal static List<(string station, int results)> TakePutDoneByStation()
    {
        var s = S;
        var list = new List<(string, int)>(s.putDoneByStation);
        s.putDoneByStation.Clear();
        return list;
    }

    // Read-only variant of DepositFirstCap without recording deposit-first state.
    private static int DepositFirstCapReadOnly(SmeltRecipe r, int bag, int n)
    {
        if (r == null || n <= 0) return n;
        try { return AIShareRules.ResultsBeforeDeposit(n, r.PerOutput, bag, AIShare.OwedCount(r.Input)); }
        catch { return n; }
    }

    // Read-only variant of HereWaitFor without mutating wait timers or stall text.
    private static bool HereWaitWouldApplyReadOnly(Known k, SmeltView v, AIGoal g)
    {
        if (!AIShare.SmeltOrderOn || k == null || v == null || v.OutputN <= 0 || string.IsNullOrEmpty(v.OutputItem)) return false;
        try
        {
            var a = AIShare.OrderAlloc(k.key, v.OutputItem, v.OutputN, OrderPieces(k.key, v.OutputItem, v), 0);
            if (a.HereNow <= 0) return false;
            string key = $"{k.key}|{v.OutputItem}|{GoalKey(g)}";
            long since = S.hereKey == key ? S.hereSince : NowMs;
            return SmeltOrderWait.Seconds(since, NowMs) > 0;
        }
        catch { return false; }
    }

    // Read-only variant of PickWaitFor without mutating wait timers or zero-watch state.
    private static bool PickWaitWouldApplyReadOnly(Known k, string output, TakeShare ts, AIGoal g)
    {
        if (!AIShare.SmeltOrderOn || k == null || string.IsNullOrEmpty(output) || ts == null || ts.Takeable + ts.ComingMine > 0) return false;
        try
        {
            string me = OrderMe;
            int moved = AIShare.Order.MovedOpenOf(me, k.key, output);
            if (moved <= 0) return false;
            AIShare.OrderReserved(output, k.key, out var chests, out int bag, out _);
            int remBag = Math.Min(bag, Math.Max(0, moved - AIShare.Whole(chests)));
            long since = S.pickKey == BackKey(k.key, output, g) ? S.pickSince : NowMs;
            bool over = remBag <= 0 || SmeltOrderWait.Seconds(since, NowMs) <= 0;
            var f = SmeltOrderBackJudge.Judge(moved, chests, bag, AIShare.Order.LeftOf(me, k.key, output), k.view != null && k.view.Visible, ts.Takeable + ts.ComingMine, over, S.zero, BackKey(k.key, output, g), NowMs, readOnly: true);
            return f.End == SmeltBackEnd.PickupWait || f.End == SmeltBackEnd.Unsure;
        }
        catch { return false; }
    }

    private static bool IsPutConfirmedShort(World w, Entity p, Known k, AIGoal g, int put, out string shortWhy)
    {
        shortWhy = null;
        var r = Recipe(w, k.id, g.item);
        if (r == null) { shortWhy = $"{k.id}에 {g.item} 한 재료 레시피 없음"; return true; }
        if (g.count > 0 && put >= (long)g.count * r.PerOutput) { shortWhy = $"넣기 {put}/{(long)g.count * r.PerOutput}개 완료"; return true; }
        Materials(w, p, k, Id(r.Input), out int bag, out int chests, out string word, out string unseen);
        if (AIStockJudge.Short(r.PerOutput, bag, chests) && string.IsNullOrEmpty(unseen))
        {
            shortWhy = $"재료 {r.Input} 부족 — 1개분 {r.PerOutput}개 필요, 가방 {bag}개·{word} {chests}개(넣음 {put}/{(long)g.count * r.PerOutput}개)";
            return true;
        }
        return false;
    }

    private static List<Known> OrderedCompatibleStations(World w, Entity p, AIGoal g, List<Known> known, int put, bool directNamed)
    {
        var list = new List<Known>();
        if (g.mode == "put")
        {
            var fits = known.FindAll(x => Recipe(w, x.id, g.item) != null && !IsPutConfirmedShort(w, p, x, g, put, out _));
            foreach (var x in fits) if (PutOpen(w, x, g.item)) list.Add(x);
            foreach (var x in fits) if (!list.Contains(x)) list.Add(x);
            return list;
        }
        foreach (var x in known)
        {
            var l = LoadAt(x.key);
            if (l != null && (g.item == ObjectID.None || l.Output == g.item.ToString()) && TakeFits(w, x, g.item))
                list.Add(x);
        }
        string activeWhere = ActiveStationKeyOrGoal(g);
        foreach (var x in known)
        {
            if (list.Contains(x)) continue;
            if (x.live != null) { if (TakeOutput(w, x, g.item, out _) != null && TakeFits(w, x, g.item)) list.Add(x); }
            else if (TakeFits(w, x, g.item) || (!directNamed && x.view == null && x.key == activeWhere)) list.Add(x);
        }
        return list;
    }

    private static bool TryReadSentConfirm(World w, Entity p, Known k, out Sent sent, out int seen, out long ago)
    {
        sent = null;
        seen = 0;
        ago = 0;
        var s = S.sent;
        if (k?.live == null || s == null || s.Key != k.key) return false;
        if (AIBody.Current is SmeltSkill && AIBody.Current.Status == SkillStatus.Running) return false;
        sent = s;
        ago = Now - s.Unix;
        seen = SentSeen(w, p, k, s);
        return true;
    }

    private static bool HasPendingSentConfirmReadOnly(World w, Entity p, Known k, out Sent sent, out int seen)
        => TryReadSentConfirm(w, p, k, out sent, out seen, out long ago) && seen <= 0 && ago <= AISmeltRules.SentWindow;

    private static bool HasPendingSentConfirmReadOnly(World w, Entity p, Known k)
        => HasPendingSentConfirmReadOnly(w, p, k, out _, out _);

    private static bool CanActAtVisibleStation(World w, Entity p, Known k, AIGoal g, int put, int got)
    {
        if (k?.live == null) return false;
        var v = k.live.view;
        var em = w.EntityManager;
        if (!em.HasComponent<CraftingCD>(k.live.entity)) return false;
        int outIdx = em.GetComponentData<CraftingCD>(k.live.entity).outputSlotIndex;
        if (!AIInventory.Read(w, k.live.entity, 0, out _) || !AIInventory.Read(w, k.live.entity, outIdx, out _)) return false;
        if (HasPendingSentConfirmReadOnly(w, p, k, out var sent, out int seen)) return true;
        if (sent != null && seen > 0 && sent.GoalKey != "" && sent.GoalKey == GoalKey(g))
        {
            if (sent.Mode == "put") put += seen;
            else if (sent.Mode == "take") got += sent.Mine >= 0 ? Math.Min(seen, sent.Mine) : seen;
        }
        if (g.mode == "put")
        {
            var r = Recipe(w, k.id, g.item);
            if (r == null || IsPutConfirmedShort(w, p, k, g, put, out _)) return false;
            var use = InputUse(w, k.id, v);
            string block = AISmeltRules.PutBlock(v, r, use);
            if (block != null)
            {
                string clear = AISmeltRules.ClearFirst(v, r, use);
                if (clear == "output" && HereWaitWouldApplyReadOnly(k, v, g)) return true;
                if (clear == "input")
                    return AIInventory.Read(w, k.live.entity, 0, out var itIn) && itIn.objectID != ObjectID.None && BagRoom(w, p, itIn) > 0;
                if (clear == "output")
                    return AIInventory.Read(w, k.live.entity, outIdx, out var itOut) && itOut.objectID != ObjectID.None && BagRoom(w, p, itOut) > 0;
                return false;
            }
            if (RecipeIndex(w, k.live.entity, g.item) < 0) return false;
            var mat = Id(r.Input);
            Materials(w, p, k, mat, out int bag, out int chests, out _);
            long left = (long)g.count * r.PerOutput - put;
            int room = SlotRoom(w, k.live.entity, 0, Unit(mat));
            long avail = PutAvailable(k, r.Input, bag, chests, (int)Math.Min(int.MaxValue, Math.Max(r.PerOutput, Math.Min(left, (long)AISmeltRules.PressResultsMax * r.PerOutput))), out _);
            int n = AISmeltRules.PutResults(left, avail, room, AISmeltRules.OutputRoom(v, r), r.PerOutput);
            if (n <= 0) return false;
            return DepositFirstCapReadOnly(r, bag, n) > 0;
        }
        if (g.count > 0 && got >= g.count) return false;
        string output = TakeOutput(w, k, g.item, out var tr);
        if (output == null) return false;
        int bagRoom = BagRoom(w, p, Unit(Id(output)));
        var ts = TakeShareOf(w, p, k, v, tr, output, g, got, bagRoom, true, readOnly: true);
        if (PickWaitWouldApplyReadOnly(k, output, ts, g)) return true;
        int amount = ts != null ? ts.Split.Total : AISmeltRules.TakeAmount(v, output, g.count > 0 ? g.count - got : 0, bagRoom);
        if (amount > 0) return true;
        int coming = ts != null ? Math.Max(AISmeltRules.Coming(v, tr), ts.Coming) : AISmeltRules.Coming(v, tr);
        int outHere = v.OutputItem == output ? v.OutputN : 0;
        int comingForMe = ts != null ? ts.ComingMine : coming, outForMe = ts != null ? ts.Takeable : outHere;
        if (coming > 0 && v.OutputN > 0 && v.OutputItem != output)
        {
            if (HereWaitWouldApplyReadOnly(k, v, g)) return true;
            return AIInventory.Read(w, k.live.entity, outIdx, out var itOut) && itOut.objectID != ObjectID.None && BagRoom(w, p, itOut) > 0;
        }
        return comingForMe > 0 && (g.count <= 0 || got + outForMe < g.count);
    }

    private static Known FindReachableAlternative(World w, Entity p, AIGoal g, List<Known> known, int put, int got, HashSet<string> skipKeys)
    {
        var ordered = OrderedCompatibleStations(w, p, g, known, put, directNamed: false);
        foreach (var x in ordered)
        {
            if (skipKeys != null && skipKeys.Contains(x.key)) continue;
            if (x.live != null)
            {
                if (CanActAtVisibleStation(w, p, x, g, put, got)) return x;
                continue;
            }
            var stands = AICraft.StandTilesFor(w, p, new AIMemory.Station { id = x.id, tile = x.tile });
            var plan = AIApproach.FirstCached(w, p, stands, out _, out _);
            if (AIBrain.CanUseApproachPlan(plan)) return x;
        }
        return null;
    }

    // Read-only smelt approach probe sharing station compatibility, material shortage, and route selection with Candidates.
    internal static DestApproachProbe EvaluateSmeltApproach(World w, Entity p, AIObservation o, AIGoal g, string stickyTargetKey, Func<string, bool> isExhausted)
    {
        var probe = new DestApproachProbe();
        if (g == null || !g.IsReal || g.byCode || g.kind != GoalKind.Smelt) return probe;
        StepProgressReadOnly(out int put, out int got);
        if (g.mode == "take" && g.count > 0 && got >= g.count) return probe;

        bool directNamed = g.whereExplicit && !string.IsNullOrEmpty(g.where) && g.where.Contains("@");
        var known = KnownStations(w, p, record: false);
        if (directNamed)
        {
            var k = known.Find(x => x.key == g.where);
            if (k == null) return probe;
            if (k.live != null)
            {
                if (!CanActAtVisibleStation(w, p, k, g, put, got)) return probe;
                probe.Eligible = true;
                probe.DirectNamed = true;
                probe.CanActNow = true;
                probe.RouteSteps = 0;
                probe.X = k.tile.x;
                probe.Y = k.tile.y;
                probe.Prefix = "가공 시설 접근";
                probe.TargetLabel = $"가공 시설 {k.id} ({k.tile.x},{k.tile.y})";
                probe.TargetKey = k.key;
                probe.StationId = k.id.ToString();
                return probe;
            }
            if (g.mode == "put")
            {
                if (IsPutConfirmedShort(w, p, k, g, put, out _)) return probe;
            }
            else
            {
                if (g.item != ObjectID.None && Recipe(w, k.id, g.item) == null && k.view?.OutputItem != g.item.ToString()) return probe;
            }
            var stands = AICraft.StandTilesFor(w, p, new AIMemory.Station { id = k.id, tile = k.tile });
            var plan = AIApproach.FirstCached(w, p, stands, out _, out string routeWhy);
            bool usable = AIBrain.CanUseApproachPlan(plan);
            probe.Eligible = true;
            probe.DirectNamed = true;
            probe.HasAlternative = false;
            probe.CanActNow = false;
            probe.RouteSteps = usable ? plan.path.Count : -1;
            probe.X = k.tile.x;
            probe.Y = k.tile.y;
            probe.Prefix = "가공 시설 접근";
            probe.TargetLabel = $"가공 시설 {k.id} ({k.tile.x},{k.tile.y})";
            probe.TargetKey = k.key;
            probe.StationId = k.id.ToString();
            probe.RouteWhy = usable ? "" : AIBrain.ApproachRouteRejectWhy(plan, routeWhy);
            return probe;
        }

        var compatible = OrderedCompatibleStations(w, p, g, known, put, directNamed: false);
        string activeWhere = ActiveStationKeyOrGoal(g);
        bool hasAlt = false, canActNow = false;
        Known canActKnown = null;
        if (!string.IsNullOrEmpty(activeWhere))
        {
            var activeKnown = known.Find(x => x.key == activeWhere);
            if (activeKnown != null && HasPendingSentConfirmReadOnly(w, p, activeKnown))
            {
                hasAlt = true;
                canActNow = true;
                canActKnown = activeKnown;
            }
        }
        Known stickyNoRoute = null; string stickyWhy = "";
        Known pinnedNoRoute = null; string pinnedWhy = "";
        Known firstNoRoute = null; string firstWhy = "";
        Known firstRoutable = null; int firstRoutableSteps = -1;

        foreach (var x in compatible)
        {
            if (x.live != null)
            {
                if (CanActAtVisibleStation(w, p, x, g, put, got))
                {
                    hasAlt = true;
                    canActNow = true;
                    if (canActKnown == null) canActKnown = x;
                }
                continue;
            }
            var stands = AICraft.StandTilesFor(w, p, new AIMemory.Station { id = x.id, tile = x.tile });
            var plan = AIApproach.FirstCached(w, p, stands, out _, out string routeWhy);
            if (AIBrain.CanUseApproachPlan(plan))
            {
                hasAlt = true;
                if (firstRoutable == null) { firstRoutable = x; firstRoutableSteps = plan.path.Count; }
                continue;
            }
            if (isExhausted != null && isExhausted(x.key)) continue;
            string rejectWhy = AIBrain.ApproachRouteRejectWhy(plan, routeWhy);
            if (!string.IsNullOrEmpty(stickyTargetKey) && string.Equals(stickyTargetKey, x.key, StringComparison.Ordinal))
            {
                stickyNoRoute = x; stickyWhy = rejectWhy;
            }
            if (!string.IsNullOrEmpty(activeWhere) && string.Equals(activeWhere, x.key, StringComparison.Ordinal))
            {
                pinnedNoRoute = x; pinnedWhy = rejectWhy;
            }
            if (firstNoRoute == null)
            {
                firstNoRoute = x; firstWhy = rejectWhy;
            }
        }

        var chosen = stickyNoRoute ?? pinnedNoRoute ?? firstNoRoute ?? firstRoutable;
        if (chosen == null)
        {
            if (canActNow)
            {
                probe.Eligible = true;
                probe.DirectNamed = false;
                probe.HasAlternative = true;
                probe.CanActNow = true;
                probe.RouteSteps = 0;
                probe.Prefix = "가공 시설 접근";
                if (canActKnown != null)
                {
                    probe.X = canActKnown.tile.x;
                    probe.Y = canActKnown.tile.y;
                    probe.TargetLabel = $"가공 시설 {canActKnown.id} ({canActKnown.tile.x},{canActKnown.tile.y})";
                    probe.TargetKey = canActKnown.key;
                    probe.StationId = canActKnown.id.ToString();
                }
            }
            return probe;
        }
        bool noRouteChosen = stickyNoRoute != null || pinnedNoRoute != null || firstNoRoute != null;
        string chosenWhy = ReferenceEquals(chosen, stickyNoRoute) ? stickyWhy : ReferenceEquals(chosen, pinnedNoRoute) ? pinnedWhy : firstWhy;
        probe.Eligible = true;
        probe.DirectNamed = false;
        probe.HasAlternative = hasAlt;
        probe.CanActNow = canActNow;
        probe.RouteSteps = noRouteChosen ? -1 : firstRoutableSteps;
        probe.X = chosen.tile.x;
        probe.Y = chosen.tile.y;
        probe.Prefix = "가공 시설 접근";
        probe.TargetLabel = $"가공 시설 {chosen.id} ({chosen.tile.x},{chosen.tile.y})";
        probe.TargetKey = chosen.key;
        probe.StationId = chosen.id.ToString();
        probe.RouteWhy = noRouteChosen ? chosenWhy : "";
        return probe;
    }

    // Summarizes distance and other compatible processing stations for approach-blocked reports.
    internal static string ApproachBlockFact(World w, Entity p, AIGoal g, string targetKey, int tx, int ty)
    {
        if (g == null || g.kind != GoalKind.Smelt) return "";
        StepProgressReadOnly(out int put, out int got);
        var pos = AIBody.Pos(w, p).xz;
        float dist = math.distance(pos, new float2(tx, ty));
        var known = KnownStations(w, p, record: false);
        var offscreenCompatible = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in OrderedCompatibleStations(w, p, g, known, put, directNamed: false))
            if (c.live == null) offscreenCompatible.Add(c.key);
        var others = new List<string>();
        foreach (var x in known)
        {
            if (x.key == targetKey) continue;
            bool fits = x.live != null
                ? CanActAtVisibleStation(w, p, x, g, put, got)
                : offscreenCompatible.Contains(x.key);
            if (fits) others.Add($"{x.key}({math.distance(pos, (float2)x.tile):F0}칸)");
        }
        string otherText = others.Count > 0 ? $"다른 적합 시설: {string.Join(", ", others)}" : "다른 적합 시설 없음";
        return $"시설 {targetKey}(거리 {dist:F0}칸); {otherText}";
    }

    private static TunnelPlan ResolveOffscreenStation(World w, Entity p, AIGoal g, List<Known> known, int put, int got, ref Known k, out int2 st, out string why, out string shortWhy, out bool confirmedShort, HashSet<string> skipKeys = null)
    {
        st = default; why = ""; shortWhy = null;
        confirmedShort = g.mode == "put" && IsPutConfirmedShort(w, p, k, g, put, out shortWhy);
        var stands = AICraft.StandTilesFor(w, p, new AIMemory.Station { id = k.id, tile = k.tile });
        var plan = !confirmedShort ? AIApproach.FirstCached(w, p, stands, out st, out why) : null;
        if (!AIBrain.CanUseApproachPlan(plan))
        {
            why = AIBrain.ApproachRouteRejectWhy(plan, why);
            plan = null;
        }
        if ((confirmedShort || plan == null) && !g.whereExplicit && !g.byCode)
        {
            var excluded = skipKeys != null ? new HashSet<string>(skipKeys, StringComparer.Ordinal) : new HashSet<string>(StringComparer.Ordinal);
            excluded.Add(k.key);
            var alt = FindReachableAlternative(w, p, g, known, put, got, excluded);
            if (alt != null)
            {
                k = alt;
                confirmedShort = false;
                if (k.live == null)
                {
                    stands = AICraft.StandTilesFor(w, p, new AIMemory.Station { id = k.id, tile = k.tile });
                    plan = AIApproach.FirstCached(w, p, stands, out st, out why);
                    if (!AIBrain.CanUseApproachPlan(plan))
                    {
                        why = AIBrain.ApproachRouteRejectWhy(plan, why);
                        plan = null;
                    }
                }
            }
        }
        return plan;
    }

    // Read-only catalog/recipe lookup for report walks (the gather phase already populated _processRecipes and _unsupported).
    internal static List<ObjectID> StationKindsForReadOnly(ObjectID item)
    {
        var res = new List<ObjectID>();
        if (_processRecipes != null) foreach (var kv in _processRecipes) if (kv.Value.Contains(item)) res.Add(kv.Key);
        return res;
    }
    private static bool IsSmeltOnlyReadOnly(World server, Entity player, ObjectID item)
    {
        if (_processRecipes == null || item == ObjectID.None || _manualMade.Contains(item) || AICraft.HandRecipes(server, player).Contains(item)) return false;
        foreach (var l in _processRecipes.Values) if (l.Contains(item)) return true;
        return false;
    }
    private static SmeltRecipe RecipeReadOnly(World server, ObjectID station, ObjectID output)
    {
        if (_processRecipes == null || !_processRecipes.TryGetValue(station, out var list) || !list.Contains(output)) return null;
        if (_unsupported.ContainsKey((station, output))) return null;
        ObjectInfo info = PugDatabase.GetObjectInfo(output);
        if (info == null || info.requiredObjectsToCraft == null || info.requiredObjectsToCraft.Count != 1) return null;
        float seconds = info.craftingTime;
        int amount = 1;
        try
        {
            var em = server.EntityManager; Entity p = Prefab(server, station);
            if (p != Entity.Null && em.HasBuffer<CanCraftObjectsBuffer>(p))
            {
                var b = em.GetBuffer<CanCraftObjectsBuffer>(p, true);
                for (int i = 0; i < b.Length; i++) if (b[i].objectID == output) { amount = b[i].amount; if (b[i].craftingTimeOverride > 0f) seconds = b[i].craftingTimeOverride; }
            }
        }
        catch { }
        if (info.craftingSettings.canOnlyUseAnyMaterialsWithTag != ObjectCategoryTag.None || amount != 1 || info.initialAmount != 1) return null;
        var req = info.requiredObjectsToCraft[0];
        return new SmeltRecipe(output.ToString(), req.objectID.ToString(), req.amount, seconds);
    }
    private static SmeltInputUse InputUseReadOnly(World w, ObjectID station, SmeltView v)
    {
        if (v == null || v.InputN <= 0 || string.IsNullOrEmpty(v.InputItem)) return null;
        if (_processRecipes == null || !_processRecipes.TryGetValue(station, out var outputs)) return null;
        foreach (var o in outputs)
        {
            var r = RecipeReadOnly(w, station, o);
            if (r != null && r.Input == v.InputItem) return new SmeltInputUse { Output = r.Output, Enough = v.InputN >= r.PerOutput };
        }
        return null;
    }
    private static bool PutOpenReadOnly(World w, Known k, ObjectID item)
    {
        var v = k.view; var r = RecipeReadOnly(w, k.id, item);
        if (v == null || r == null) return r != null;
        var use = InputUseReadOnly(w, k.id, v);
        return AISmeltRules.PutBlock(v, r, use) == null || AISmeltRules.ClearFirst(v, r, use) != null;
    }
    // Read-only variant for report walks: resolves from pre-gathered known stations and pre-captured stock chests without writing state.
    internal static PlanSmeltCost PlanSmeltReadOnly(World server, Entity player, ObjectID output, string where, List<Known> known, IList<StockChest> stockChests, out int nearChests, out int share, out float left)
    {
        nearChests = 0; share = 0; left = 0f;
        if (output == ObjectID.None || known == null || known.Count == 0) return null;
        if (!IsSmeltOnlyReadOnly(server, player, output) && StationKindsForReadOnly(output).Count == 0) return null;
        string key = AILifeGoalForm.Text(where);
        Known k = null;
        if (key != null)
        {
            k = known.Find(x => x.key == key);
        }
        else
        {
            var fits = known.FindAll(x => RecipeReadOnly(server, x.id, output) != null);
            k = fits.Find(x => PutOpenReadOnly(server, x, output)) ?? (fits.Count > 0 ? fits[0] : null);
        }
        if (k == null) return null;
        var r = RecipeReadOnly(server, k.id, output); if (r == null) return null;
        var part = AIStockScope.Part(AIStockScope.NearKey(k.key), AIStockScope.NearLabel(AIStockScope.NearKind.Smelt), AIStockScope.Near(stockChests, k.tile.x, k.tile.y), false);
        if (k.live != null && part.Unseen.Count > 0)
        {
            foreach (var e in AICraft.CraftChests(server, player, k.live.entity))
            {
                var v = AIBase.View(server, e, float3.zero); if (v == null) continue;
                var t = AIBody.TileOf(v.pos); int idx = part.Unseen.FindIndex(c => c.X == t.x && c.Y == t.y); if (idx < 0) continue;
                part.Unseen.RemoveAt(idx);
                foreach (var kv in v.items) if (kv.Value > 0) part.Items[kv.Key.ToString()] = (part.Items.TryGetValue(kv.Key.ToString(), out int cur) ? cur : 0) + kv.Value;
            }
        }
        nearChests = part.Count(r.Input);
        if (k.view != null) { long now = Now; left = AISmeltRules.RemainingNow(k.view, r, now); share = (k.view.OutputItem == r.Output ? AISmeltRules.OutputNow(k.view, r, now) : 0) + (k.view.Visible || r.Seconds <= 0f ? AISmeltRules.Coming(k.view, r) : (int)Math.Ceiling(left / r.Seconds)); }
        return new PlanSmeltCost { Station = k.key, Input = r.Input, Per = r.PerOutput, Seconds = r.Seconds };
    }
    internal static void StepProgressReadOnly(out int putUnits, out int received)
    {
        var s = S;
        if (s.goalRevision == AIGoals.GoalRevision || s.goalRevision == -2 && s.progressKey == GoalKey(AIGoals.Goal))
        {
            putUnits = s.putUnits; received = s.received; return;
        }
        putUnits = 0; received = 0;
    }
}
