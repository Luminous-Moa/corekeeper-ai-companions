// AIPlanner — P1 · P2 · C5 (실행층 정비 ① 설계 5-1 · 5-2 · 5-3, 커밋 5; the walk and the words are Core/AIPlanMaterials.cs).
//  - receiving a set (Apply, 지킬 것 1~6): after Set and carry the plan is walked once (P1) and the preparation steps put in
//    (P2, the queue's InsertBefore, marked by=code); the first step is checked again (a short first step was not cut); the
//    events (P1 shortage, P2 steps) go before the 5-6 / 5-7 ones; a first step that still cannot start ends the goal that ran
//    and is held at it (Settle) — the report queued, not sent inside Apply.
//  - C5 (5-3): a step that cannot start because it is short (자리 2), or that the ① rules found blocked (자리 1), gets one more
//    P1 · P2 of the plan from that step — once per step (by reference, the three places together); a give only when its
//    recipient is in view (the short mark says so).
//  - the same step blocked for the same shortage again within 30 minutes is said in the stop's words (5-4, never stopped).
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

public static partial class AIPlanner
{
    // Resolves the anchor tile, hand-craft flag, station id, and offscreen prefab button costs in a single pass.
    internal static (int2? tile, bool isHand, ObjectID stationId, int baseOutput, List<(ObjectID id, int need)> unitCosts) ResolveCraftAnchor(
        World server,
        Entity player,
        ObjectID iid,
        string at,
        Entity station,
        Entity read,
        int2? memTile,
        ObjectID memStationId,
        IEnumerable<AIMemory.Station> knownStations,
        in AICraft.ButtonCostContext costCtx,
        bool resolvePrefabCosts)
    {
        var em = server.EntityManager;
        if (at == CraftStepRecipe.Hand)
            return (AIBody.TileOf(AIBody.Pos(server, player)), true, ObjectID.None, 1, null);
        if (station != Entity.Null && em.HasComponent<Unity.Transforms.LocalTransform>(station))
        {
            var sid = em.HasComponent<ObjectDataCD>(station) ? em.GetComponentData<ObjectDataCD>(station).objectID : memStationId;
            return (AIBody.TileOf(em.GetComponentData<Unity.Transforms.LocalTransform>(station).Position), false, sid, 1, null);
        }
        if (at != null)
        {
            if (resolvePrefabCosts && memTile.HasValue && memStationId != ObjectID.None
                && AICraft.TryPrefabUnitButtonCosts(server, player, memStationId, memTile.Value, iid, in costCtx, out int baseOut, out var costs))
                return (memTile, false, memStationId, baseOut, costs);
            return (memTile, false, memStationId, 1, null);
        }
        if (read != Entity.Null && em.HasComponent<Unity.Transforms.LocalTransform>(read))
        {
            var sid = em.HasComponent<ObjectDataCD>(read) ? em.GetComponentData<ObjectDataCD>(read).objectID : ObjectID.None;
            return (AIBody.TileOf(em.GetComponentData<Unity.Transforms.LocalTransform>(read).Position), false, sid, 1, null);
        }
        var hand = AICraft.HandRecipes(server, player);
        for (int i = 0; i < hand.Count; i++)
            if (hand[i] == iid) return (AIBody.TileOf(AIBody.Pos(server, player)), true, ObjectID.None, 1, null);
        if (knownStations != null)
        {
            foreach (var m in knownStations)
            {
                if (AICraft.TryPrefabUnitButtonCosts(server, player, m.id, m.tile, iid, in costCtx, out int baseOut, out var costs))
                    return (m.tile, false, m.id, baseOut, resolvePrefabCosts ? costs : null);
            }
        }
        return (null, false, ObjectID.None, 1, null);
    }

    // ---- the world for one walk (the items the steps name, their recipes' materials, the smelt inputs of those)
    private static PlanWorld PlanWorldNow(World server, Entity player, IList<PlanStep> steps, AITunnel.MaterialPlans materialPlans = null)
    {
        AIBaseStockReader.ReadDue(server, "plan");
        var w = new PlanWorld { ChestRange = AICraft.CraftChestRange };
        var costCtx = AICraft.CaptureButtonCostContext(server, player);
        var items = new HashSet<string>(StringComparer.Ordinal);
        var crafts = new Dictionary<string, PlanCraftCost>(StringComparer.Ordinal);
        var craftAnchors = new Dictionary<string, (int2 tile, string baseId, bool isHand)>(StringComparer.Ordinal);
        var smelts = new Dictionary<string, PlanSmeltCost>(StringComparer.Ordinal);
        bool Id(string name, out ObjectID id) { id = ObjectID.None; return !string.IsNullOrEmpty(name) && name != "null" && AIBrain.TryItemPublic(name, out id, out _) && id != ObjectID.None; }
        PlanSmeltCost SmeltOf(string output, string where)
        {
            string k = output + "|" + (where ?? "");
            if (smelts.TryGetValue(k, out var c)) return c;
            c = null;
            if (Id(output, out var oid))
            {
                c = AISmelt.PlanSmelt(server, player, oid, where, out int near, out int share, out float left);
                if (c != null && where == null) c = SmeltRanked(server, player, oid, output, c, ref near, ref share, ref left);   // 공용생활 B② (G7): the station RankForSmelt puts first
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
                var knownStations = AICraft.KnownMemoryAndBaseStations(AIBody.Pos(server, player));
                // Reads the live recipe at the step's station when in view, or falls back to recalled/prefab recipe before estimating.
                var sel = AICraft.StepRecipe(server, player, iid, at, out Entity read);
                Entity station = at != null && at != CraftStepRecipe.Hand ? read : Entity.Null;
                if (at != null && at != CraftStepRecipe.Hand && station == Entity.Null)
                    foreach (var m in knownStations) if (AIPlaces.ObjectId("station", m.id.ToString(), m.tile.x, m.tile.y) == at) { memTile = m.tile; memStationId = m.id; break; }
                // Resolve the craft anchor tile, station id, and offscreen prefab button costs in one pass.
                var resolved = ResolveCraftAnchor(server, player, iid, at, station, read, memTile, memStationId, knownStations, in costCtx, resolvePrefabCosts: sel == null);
                c = new PlanCraftCost();
                PlanCraftCost seenBefore = null;
                if (sel != null)
                {
                    foreach (var x in sel.Costs) c.Costs.Add((x.id.ToString(), x.need));
                    c.OutPerCall = Math.Max(1, sel.BaseOutput);
                    S._recipeSeen.Note(item, at, c);
                }
                else if ((seenBefore = S._recipeSeen.Recall(item, at)) != null) c = seenBefore;
                else if (resolved.unitCosts != null)
                {
                    foreach (var x in resolved.unitCosts) c.Costs.Add((x.id.ToString(), x.need));
                    c.OutPerCall = Math.Max(1, resolved.baseOutput);
                }
                else
                {
                    foreach (var x in AICraft.Materials(server, player, iid, 1)) c.Costs.Add((x.id.ToString(), x.need));
                    c.Estimated = true;
                }
                int2? nearAt = resolved.tile;
                bool isHand = resolved.isHand;
                if (nearAt.HasValue)
                    craftAnchors[k] = (nearAt.Value, AIChestStock.BaseIdAt(nearAt.Value.x, nearAt.Value.y), isHand);
                string nearKey = AIPlanMaterials.CraftNearWhere(where, nearAt.HasValue ? (int?)nearAt.Value.x : null, nearAt.HasValue ? (int?)nearAt.Value.y : null);
                var nearPart = !nearAt.HasValue ? null
                    : isHand ? AIChestStock.Near(nearAt.Value, CraftStepRecipe.Hand, AIStockScope.NearKind.Hand)
                    : AIChestStock.Near(nearAt.Value, at, AIStockScope.NearKind.Craft);
                foreach (var x in c.Costs)
                {
                    items.Add(x.item);
                    if (nearKey == (where ?? ""))
                        w.NearStation[(where ?? "") + "|" + x.item] = nearPart != null ? nearPart.Count(x.item) : 0;
                    else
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
            w.BagMaterial[name] = have.Material; w.BagTotal[name] = have.Total;   // 검수 M2: the total leaves the cursor slot out
        }
        var visibleTiles = AIChestStock.VisibleChestTiles(server, player);
        long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        bool hasLooked = AIBase.JustLooked(nowUnix, out int2 lookedTile);
        var baseKeys = materialPlans == null ? null : new HashSet<string>(StringComparer.Ordinal);
        foreach (var ch in AIChestStock.Chests())
        {
            if (!ch.Opened) { w.Unseen.Add($"{ch.X},{ch.Y}"); continue; }
            if (!AIBaseStockTake.ConfirmedTable(ch.FromTable, ch.Fresh, 1)) w.Unseen.Add($"{ch.X},{ch.Y}");
            bool active = AIStockScope.IsActiveChest(ch.BaseId, visibleTiles.Contains(new int2(ch.X, ch.Y)), hasLooked && ch.X == lookedTile.x && ch.Y == lookedTile.y);
            var pc = new PlanChest { Key = $"{ch.X},{ch.Y}", X = ch.X, Y = ch.Y, Active = active };
            foreach (var kv in ch.Items) if (kv.Value > 0) pc.Items[kv.Key] = kv.Value;
            if (pc.Items.Count == 0) continue;
            w.Chests.Add(pc);
            if (!string.IsNullOrEmpty(ch.BaseId)) baseKeys?.Add(pc.Key);
        }
        // a take's chests as the executor picks them for its where (AIChestStock.TakeIn → AIInventory.ChestWhere), asked once per where and item
        var takeIn = new Dictionary<string, Func<PlanChest, bool>>(StringComparer.Ordinal);
        w.TakeIn = (where, item) =>
        {
            string k = (where ?? "") + "|" + (item ?? "");
            if (takeIn.TryGetValue(k, out var f)) return f;
            Id(item, out var iid);
            var part = AIChestStock.TakeIn(server, player, where, iid, visibleTiles, nowUnix);
            var keys = new HashSet<string>(StringComparer.Ordinal);
            if (part != null) { foreach (var c in part.In) keys.Add($"{c.X},{c.Y}"); foreach (var c in part.NoWay) keys.Add($"{c.X},{c.Y}"); }
            return takeIn[k] = pc => keys.Contains(pc.Key);
        };
        // a store step supplies a later take when every chest a store with its where may put into is one the take takes from
        var feeds = new Dictionary<string, bool>(StringComparer.Ordinal);
        w.StoreFeeds = (storeWhere, takeWhere, item) =>
        {
            string k = (storeWhere ?? "") + "|" + (takeWhere ?? "") + "|" + (item ?? "");
            if (feeds.TryGetValue(k, out bool f)) return f;
            f = false;
            if (!string.IsNullOrEmpty(storeWhere) && storeWhere != "null" && Id(item, out var iid))
            {
                var into = new List<AIBase.ChestMem>();
                foreach (var c in AIChestStock.Chests()) { var m = AIChestStock.MemAt(c.X, c.Y); if (m != null && AIInventory.ChestWhere(server, player, storeWhere, m, ObjectID.None, true)) into.Add(m); }
                f = into.Count > 0 && into.TrueForAll(m => AIInventory.ChestWhere(server, player, takeWhere, m, iid, false, visibleTiles, nowUnix));
            }
            return feeds[k] = f;
        };
        w.TakeLabel = where => string.IsNullOrEmpty(where) || where == "null" ? AIStockScope.KnowLabel : AIStockScope.TakeLabel(where);
        w.StationBaseSum = (station, item) =>
        {
            if (!AIPlanCode.TileOf(station, out int sx, out int sy)) return "";
            var bp = AIChestStock.BaseOfTile(sx, sy); if (bp == null) return "";
            int n = bp.Count(item), near = AIChestStock.Near(new int2(sx, sy), station, AIStockScope.NearKind.Smelt).Count(item);
            return n > near ? $"{bp.Label} {item} {n}" : "";
        };
        w.ByCode = st => st != null && (S.Plan.ByCode.Contains(st.Origin) || st.Origin.WhereByCode);
        w.Craft = (item, where) => CraftOf(item, where);
        w.CraftAnchorTile = (item, where) =>
            craftAnchors.TryGetValue((item ?? "") + "|" + (where ?? ""), out var a) ? ((int, int)?)(a.tile.x, a.tile.y) : null;
        w.CraftIsHand = (item, where) =>
            craftAnchors.TryGetValue((item ?? "") + "|" + (where ?? ""), out var a) ? a.isHand : where == CraftStepRecipe.Hand;
        w.CraftChestAllowed = (step, chest) =>
        {
            if (step == null || chest == null) return false;
            if (!craftAnchors.TryGetValue((step.Item ?? "") + "|" + (step.Where ?? ""), out var a) || string.IsNullOrEmpty(a.baseId)) return false;
            return AIChestStock.BaseIdAt(chest.X, chest.Y) == a.baseId;
        };
        w.CraftBagFits = (step, takes, outputCount) =>
        {
            if (step == null || !Id(step.Item, out var outId)) return true;
            var list = new List<(ObjectID id, int count)>(takes?.Count ?? 0);
            if (takes != null)
            {
                for (int ti = 0; ti < takes.Count; ti++)
                {
                    if (Id(takes[ti].item, out var mid) && takes[ti].count > 0)
                        list.Add((mid, takes[ti].count));
                }
            }
            return AIInventory.CraftBagFitsTakes(server, player, outId, list, outputCount);
        };
        w.Smelt = (output, where) => SmeltOf(output, where);
        w.Grave = where => GraveLost(where);
        w.Ground = FacilityGround;
        ShareWorld(server, player, w, items, baseKeys, baseKeys?.Count >= 2 ? materialPlans : null);
        return w;
    }

    // recover_grave: the lost list of that grave (the latest one not opened when where names none)
    private static Dictionary<string, int> GraveLost(string where)
    {
        try
        {
            DownLoss best = null; int gx = 0, gy = 0;
            bool named = TryTile(where, out gx, out gy);
            foreach (var t in AIVitals.TrackedGraves())
            {
                var l = t.loss; if (l == null || l.Gone || !l.GraveFound) continue;
                if (named && math.distance(new float2(l.GraveX, l.GraveZ), new float2(gx, gy)) > 3f) continue;
                if (best == null || l.At > best.At) best = l;
            }
            return best?.Items;
        }
        catch { return null; }
    }
    private static bool TryTile(string s, out int x, out int y)
    {
        x = y = 0; if (string.IsNullOrEmpty(s)) return false;
        int c = s.LastIndexOf(':'); var p = (c >= 0 ? s.Substring(c + 1) : s).Split(',');
        return p.Length == 2 && int.TryParse(p[0], out x) && int.TryParse(p[1], out y);
    }

    // ---- receiving a set (Apply): P1 + P2 on the plan just set. Returns the events (P2 put in, P1 shortage) to leave.
    private static void ReceiveFill(World server, Entity player, PlanStep first, out EventRecord p2Event, out EventRecord p1Event)
    {
        p2Event = p1Event = null;
        try
        {
            PlanWorld w = null;
            PlanFillResult f;
            using (var materialPlans = new AITunnel.MaterialPlans())
            {
                var plan = PlanFrom(server, player, 0, ref w, materialPlans);
                f = AIPlanMaterials.Fill(plan, w);
            }
            var appliedInserts = new List<(PlanStep before, List<PlanStep> steps, PlanInsertWhy why)>();
            foreach (var ins in f.Inserts)
            {
                if (TakeForInvalidUseWhy(ins.before) != null) continue;
                if (!S.Plan.InsertFill(f, ins.before, ins.steps)) continue;
                appliedInserts.Add(ins);
                AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: prep inserted: {string.Join(" → ", ins.steps.ConvertAll(x => x.Text))} before {ins.before.Text}");
            }
            if (first != null) S._c5Used.Add(first);   // 5-3: the first step had its P1 · P2 here (C5 does not run again for it)
            PublishShareWalk(server, player, w);   // 공용생활 (검수 impl-1 A4): the walk record after Fill
            S._lastShortRaw.Clear(); foreach (var r in f.ShortRaw) S._lastShortRaw.Add(r);
            if (appliedInserts.Count > 0)
            {
                AIPlanMaterials.ExtractInserted(appliedInserts, out var stepRefs, out var whys);
                p2Event = EventRecord.CraftMaterialsInserted(stepRefs, whys, _reqReport, S.Plan.Source);
            }
            if (f.NoRoute.Count > 0) p1Event = EventRecord.CraftMaterialsNoRoute(false, f.NoRoute, StepRefFact.None, _reqReport, S.Plan.Source);
            AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: {AIPlanMaterials.LogLine(f)}");
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: P1/P2 failed", e); }
    }

    // a received plan whose first step still cannot start (지킬 것 4~6): taken; the goal that ran ends first; the step's
    // 'cannot start' branch without Advance; the report queued (not sent inside Apply)
    private static void ReceiveFailed(World server, Entity player, float now, string bad)
    {
        foreach (var step in AIPlanReceive.FailSteps(AIBrain.Goal.IsReal))   // 검수 반영 7: the order is a Core value
            switch (step)
            {
                case AIPlanReceive.FailStep.EndGoal: AIGoals.ClearGoal(new GoalEnd("새 계획을 받았으나 1단계를 시작할 수 없어 하던 목표를 끝냄", "cancelled") { By = EndBy.Upper, ByAnswer = true }); break;
                case AIPlanReceive.FailStep.CancelChoices: AIBrain.CancelPendingChoices("received plan: step 1 cannot start"); break;
                case AIPlanReceive.FailStep.StopBody: AIBody.Stop(server, player, now, "새 계획 1단계 시작 못 함", true); break;
                case AIPlanReceive.FailStep.CannotStartNoAdvance: StepCannotStart(server, player, now, S.Plan.Current, bad, true); break;
                case AIPlanReceive.FailStep.QueueReport: break;   // StepCannotStart(queue: true) puts the report in _pendingTrigger
            }
    }

    // C5 (5-3): one more P1 · P2 of the plan from step st (the running one) — the preparation put in before it when they fill
    // its shortage; once per step. true: put in (and the plan goes on from the first of them).
    private static bool C5Fill(World server, Entity player, PlanStep st, string why)
    {
        if (st == null || !S._c5Used.Add(st)) return false;
        try
        {
            var plan = S.Plan.Steps(); int i = plan.IndexOf(st); if (i < 0) return false;
            PlanWorld w = null;
            PlanFillResult f;
            using (var materialPlans = new AITunnel.MaterialPlans())
            {
                var rest = PlanFrom(server, player, i, ref w, materialPlans);
                f = AIPlanMaterials.Fill(rest, w);
            }
            // 실기 craftbase-1 s7: a chest with the item and no known way — said (taken from after the chests with a way)
            if (f.NoRoute.Count > 0 && S._noRouteSaid.Add(PlanNoWayChest.Join(f.NoRoute))) AddEventRecord(EventRecord.CraftMaterialsNoRoute(true, f.NoRoute, StepRefFact.Of(st), causeId: S.Plan.Source), force: true);
            var mine = f.Inserts.FindAll(x => ReferenceEquals(x.before.Origin, st));
            var all = AIPlanReceive.C5Inserts(f, st, out bool filled);   // 검수 반영 7: 'filled' is a Core value
            S._lastShortRaw.Clear(); foreach (var r in f.ShortRaw) S._lastShortRaw.Add(r);
            if (!filled) { AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: C5 recheck of '{st.Text}' ({why}): no way to fill — {AIPlanMaterials.LogLine(f)}"); return false; }
            S.Plan.InsertFill(f, mine[0].before, all);   // the walk's step for st (its rest while it runs): what it moved counts as covered
            PublishShareWalk(server, player, w);   // 공용생활 (A4): after an insert
            AIPlanMaterials.ExtractInserted(mine, out var stepRefs, out var whys);
            AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: C5 recheck of '{st.Text}' ({why}): prep inserted: {string.Join(" → ", all.ConvertAll(x => x.Text))} before {st.Text}");
            if (stepRefs.Count > 0) AddEventRecord(EventRecord.CraftMaterialsInserted(stepRefs, whys, causeId: S.Plan.Source), force: true);
            return true;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: C5 failed", e); return false; }
    }

    // the plan's current step starts (after code put steps in front of it): checked like a step that starts, without Advance
    private static void StartCurrentStep(World server, Entity player, float now)
    {
        var st = S.Plan.Current; if (st == null) return;
        bool skipCheck = S._sameUseHandoff;
        S._sameUseHandoff = false;
        if (!skipCheck)
        {
            var (outcome, bad) = PreparePlannedStep(server, player, now, ref st, restartCurrent: true);
            if (outcome == StepStart.Handled) return;
            if (outcome == StepStart.Rejected) { StepCannotStart(server, player, now, st, bad, false); return; }
        }
        AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: step {S.Plan.Index + 1}/{S.Plan.Count} '{st.Text}' starts (put in by code)");
        SetGoalFrom(server, player, st, st.GoalCount, S.Plan.Source);
        ApplyStepExtras(st);   // 채집 손 규칙 K1
    }

    // a take step the steps before it filled (PlanStep.Covered): nothing of its count left → passed over (the next step on the next
    // tick, or the plan ends as done: its end words carry the reason once); part of it left → it starts with the rest, said once here
    private static bool CoveredTakeGate(World server, Entity player, PlanStep st)
    {
        if (st == null || !st.TakeCovered || TakeForInvalidUseWhy(st) != null) return false;
        int k = S.Plan.Index + 1, n = S.Plan.Count;
        if (st.GoalCount > 0) { AddEventRecord(EventRecord.CraftMaterialsCoveredRest(k, n, StepRefFact.Of(st), st.Covered, st.GoalCount, S.Plan.Source), force: true); return false; }
        int bagTotal = BagTotalOf(server, player, st.Item);
        string ev = AIPlanMaterials.CoveredPassText(k, n, st, bagTotal);
        AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: step {k}/{n} '{st.Text}' passed over: {st.Covered} {st.Item} counted as filled before it");
        S._shareWalkDirty = true;
        if (S.Plan.HasNext) { AddEventRecord(EventRecord.CraftMaterialsCoveredPass(k, n, StepRefFact.Of(st), st.Item, st.Covered, bagTotal, S.Plan.Source), force: true); S._planNext = true; return true; }
        OnGoalEnded(server, player, "goal_done", st.Text + " (앞 단계에서 채움)", ev, S.Plan.Source);
        return true;
    }
    // the bag's completion total of an item (worn gear, broken things and the cursor slot left out; 0 unknown)
    private static int BagTotalOf(World server, Entity player, string item)
    {
        try { return AIBrain.TryItemPublic(item ?? "", out ObjectID id, out _) ? AIGoalCountSources.Total(server, player, id) : 0; }
        catch { return 0; }
    }

    // C5 자리 1 (5-3): the ① rules found the running step blocked — one more P1 · P2 from it before the step ends not done.
    // true: preparation put in before it; the step was put down (not ended) and the first of them starts.
    internal static bool BlockedRecheck(World server, Entity player, float now, string why)
    {
        if (!S.Plan.Active || !S.Plan.Owns(AIBrain.Goal.source)) return false;
        var st = S.Plan.Current;
        if (S.Plan.IsFirst(st)) return false;   // 제작 Celeris K1 (3-5): a step done first is chosen as doable now — it goes back (OnGoalEnded) instead of growing
        if (AIPlanShare.Soft(S.Plan.KindOf(st))) return false;   // 공용생활 큐 R1: a deposit / tidy gets no C5 (it ends not done → passed over)
        if (st != null && st.Do == "take" && !S.Plan.ByCode.Contains(st) && !st.WhereByCode && AIPlanMaterials.IsNamedChestWhere(st.Where)) return false;
        if (!C5Fill(server, player, st, why)) return false;
        AIGoals.ClearGoal(new GoalEnd("실행기 막힘 직전 재확인: 준비 단계를 넣어 다시 시작", "cancelled") { By = EndBy.Code });
        AIBrain.CancelPendingChoices("C5 recheck");
        AIBody.Stop(server, player, now, "준비 단계를 먼저 함", true);
        StartCurrentStep(server, player, now);
        return true;
    }

    // 5-4: the same step blocked for the same shortage again within 30 minutes (said, not stopped): n (1 the first time, 0 none)
    internal static int BlockedAgain(string shortItem, float now)
    {
        var st = S.Plan.Current; if (st == null || string.IsNullOrEmpty(shortItem)) return 0;
        string key = BlockRepeat.KeyOf(st.Do, st.Item, st.Where, shortItem);
        int n = S._blockRepeat.Note(key, now);
        if (n >= 2) AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: blocked again: {st.Text} short {shortItem} n={n} within 30m");
        return n;
    }

    // 5-7 (커밋 8): what a gather between a put and its take still adds (total: NeedToAdd by the bag's total; -1 unknown)
    private static int GatherNeed(World server, Entity player, PlanStep st)
    {
        if (st == null || st.Do != "gather" || AIGoalCount.Resolve(st.CountIs, false) != AIGoalCount.Total || !AIBrain.TryItemPublic(st.Item ?? "", out ObjectID id, out _)) return -1;
        try { return AIGoalCount.NeedToAdd(AIGoalCount.Total, st.Count, AIGoalCountSources.Total(server, player, id), 0); } catch { return -1; }
    }
}
