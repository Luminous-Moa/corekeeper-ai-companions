// AIPlanner — the plan queue's side of 상자분류정리 K5 (2026-11-16, work/2026-11/2026-11-15-상자분류정리/design.md 4-3 · 7-2 K5; the rules are
// Core/AIStoreRoute.cs and AIChestSort.Expand, the facts AIShare.StoreRoute.cs). Role routing depends on ChestSortActive.
// An explicit main-base tidy is expanded before role routing, regardless of the switch.
//  - StoreRouteMark (Apply, before CheckReason): the received LLM store steps into the main base marked (one naming a chest is done as named:
//    not marked; one naming an area goes into the chests of that area only); their where stays as written
//  - StoreRouteGate (StartNextStep · StartCurrentStep · StartMovedStep, right after ChestStepGate, before CheckGoal): a marked store is put
//    into role chests — its place taken by route steps (kind route, "store <item> [n] chest:x,y"); no table / no roles → as named (no
//    event, HEAD 결정); nothing to put → done; no chest takes it → it does not start (blocked, '넣을 상자 없음'). A route step's chest is looked
//    at again (full now → its amount expanded again); a tidy / deposit step's chest too (full now → the roled chest now)
//  - StoreRouteFirst (Apply, before step 1's SetGoalFrom): step 1 a marked store — expanded there; done / blocked → left to the start helper
//    on the next tick (the goal that ran ends first, as ChestFirstSkip)
//  - RouteBlocked (OnGoalEnded, a step not done): a route step blocked → what is left expanded again, twice per original step at most (재검수 B'1)
//  - RouteDone (OnGoalEnded, a step done): the last route step of an original → the items the caps left expanded once more (B'4), then
//    the original's results wait for the plan's one store: line (검수 C6)
//  - HostStoreGoOn (OnGoalEnded, first): the host's store goal done with a share left → the next share's goal, quietly (B'5)
using System;
using System.Collections.Generic;
using Unity.Entities;

public static partial class AIPlanner
{
    // 재검수 B'5: the host store's next share is set as a host goal without a host_goal report (OnHostGoal returns at once while this is set)
    private static bool _hostGoOn;

    // 4-3-2 1 (8-1 27): the received steps (not set yet) — an LLM store into the main base naming no chest is marked, nothing else changes
    private static void StoreRouteMark(World server, Entity player, List<PlanStep> steps)
    {
        if (!AITestSwitches.ChestSortActive || steps == null || steps.Count == 0) return;
        try
        {
            int n = AIStoreRoute.Mark(steps, st => AIChestAreas.NamesChest(st.Where) ? ChestSortScope.None : AIShare.StoreScope(server, player, st.Where));
            if (n > 0) AIPlayerSpikeMod.Log($"STORE-ROUTE {AIAgent.Cur.Name}: report #{_reqReport} {n} store step(s) marked for the role chests (the where as written): {string.Join(" → ", steps.FindAll(s => s.StoreRoute).ConvertAll(s => s.Text))}");
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: store route marks failed (the steps as given)", e); }
    }

    private static bool IsPlannedTidy(PlanStep step)
    {
        return AIInventoryGoalForm.IsTidy(step) && S.Plan.KindOf(step) == null && GoalSource.IsLlm(S.Plan.Source);
    }

    private static List<PlanStep> TidyRows(World server, Entity player, out ChestBlock block)
    {
        if (!AtMainBaseForTidy(server, player))
        {
            block = new ChestBlock(StepWhy.WrongWhere, "가방 정리는 본 기지(또는 본 기지 경계 15칸 이내)에서만 가능 — 본 기지로 귀환한 뒤 다시 시도");
            return null;
        }
        if (AIInventory.Gate(server, player) is string why)
        {
            block = ChestBlock.Unknown($"가방 정리 준비 불가 — {why}");
            return null;
        }
        int from = S.Plan.Index + 1;
        var rest = new List<PlanStep>();
        ShareWalk walk;
        if (!S.Plan.HasNext) walk = new ShareWalk();
        else
        {
            PlanWorld world = null;
            using (var plans = new AITunnel.MaterialPlans())
            {
                rest = PlanFrom(server, player, from, ref world, plans);
                walk = AIPlanMaterials.Walk(rest, world, from).ShareWalk;
            }
            TidyBagNeeds.ProtectLater(rest, walk, s =>
            {
                if (s.Do == "use") return AIBrain.TryDeclaredItemPublic(s.Item, out _, out string name) ? name : null;
                return S.Plan.KindOf(s.Origin) == null ? StoreStepItem(server, player, s) : null;
            }, () => AICook.BagIngredients(server, player));
        }
        return AIShare.TidySteps(server, player, rest, walk, out block);
    }

    // the item a store step names, or the one now in the slot it names; null: neither
    private static string StoreStepItem(World server, Entity player, PlanStep st)
    {
        if (!AIInventoryGoalForm.NoItem(st.Item)) return AIShare.StoreItemName(st.Item);
        return st.Slot >= 0 && AIInventory.Read(server, player, st.Slot, out var x) && x.objectID != ObjectID.None ? x.objectID.ToString() : null;
    }

    // the items the LLM's store steps of the plan put in, from the running (or held) step on: the item a step names, and for a step naming
    // only a chest or an area every item such a store takes of the bag now
    internal static HashSet<string> LlmStoreItems(World server, Entity player)
    {
        var items = new HashSet<string>(StringComparer.Ordinal);
        if (!GoalSource.IsLlm(S.Plan.KeepsSource)) return items;
        var steps = S.Plan.KeepsSteps();
        for (int i = Math.Max(0, S.Plan.KeepsIndex); i < steps.Count; i++)
        {
            string kind = S.Plan.KindOf(steps[i]);
            if (steps[i].Do != "store" || kind != null && kind != AIPlanCode.Route) continue;
            if (StoreStepItem(server, player, steps[i]) is string item) items.Add(item);
            else if (AIInventoryGoalForm.NoItem(steps[i].Item) && steps[i].Slot < 0 && (AIChestAreas.NamesChest(steps[i].Where) || AIChestAreas.AreaOf(steps[i].Where) != null))
                foreach (var (_, id, _) in AIBase.Storable(server, player, ObjectID.None)) items.Add(id.ToString());
        }
        return items;
    }

    private static bool TidyGate(World server, Entity player, ref PlanStep st, float now)
    {
        if (!IsPlannedTidy(st)) return false;
        List<PlanStep> rows;
        ChestBlock block;
        try { rows = TidyRows(server, player, out block); }
        catch (Exception e)
        {
            AIPlayerSpikeMod.LogError("planner: cannot prepare bag tidy", e);
            rows = null;
            block = new ChestBlock(StepWhy.ChestUnknown, "가방 정리에 필요한 물품과 상자 상태를 확인하지 못함");
        }
        if (rows != null && rows.Count > 0)
        {
            // The item selectors already reported every skipped row. Only a complete miss holds the plan here.
            if (S.Plan.ReplaceTidy(st, rows))
            {
                S._shareWalkDirty = true;
                st = S.Plan.Current;
                AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: by=code:tidy {string.Join(" → ", rows.ConvertAll(x => x.Text))}");
                return false;
            }
            block = new ChestBlock(StepWhy.ChestUnknown, "현재 계획의 가방 정리 단계를 교체할 수 없음");
        }
        if (block != null) StepCannotStart(server, player, now, st, block.Words, false, block);
        else RoutePass(server, player, st, "본 기지에 정리할 물건 없음");
        return true;
    }

    // 4-3-2 2 · 3: true when st was handled (the caller returns); st may come back as the first route step that starts now
    private static bool StoreRouteGate(World server, Entity player, ref PlanStep st, float now)
    {
        if (st == null || !S.Plan.Active) return false;
        try
        {
            string kind = S.Plan.KindOf(st);
            if (LockRecheck(server, player, st, kind)) return true;
            if (!AITestSwitches.ChestSortActive) return false;
            if (!AIPlanShare.Soft(kind) && AIShare.StoreSlotLacksItem(server, player, st)) return false;   // not expanded: CheckGoal says why
            if (kind == AIPlanCode.Route) return RouteRecheck(server, player, ref st, now);
            if (AIPlanShare.Soft(kind)) { if (UnusedStepGate(server, player, st, out bool keepWhere)) return true; if (!keepWhere && CodeStoreRecheck(server, player, st, now)) return true; return false; }   // 안 쓰는 물건 정리 고침 2 (code-review-3 중-1 · 중-2): a gear move step — the four again, an 안씀 step never re-picked
            if (kind != null || !st.StoreRoute || !AIStoreRoute.Routable(st)) return false;
            if (S.Plan.IsFirst(st)) { if (!S.Plan.RouteLater(st)) RouteFlush(); return false; }   // 제작 Celeris K1: a step done first while the smelting runs stays the object the interleave holds — as named
            if (StoreDeferGate(server, player, st)) return true;   // 상자분류정리 D-S1: no where, outside every base → carried until the main base (the bag full: on below, the A path)
            if (OwedStoreGate(server, player, st)) return true;   // basestock K5b N3 (merge-bs, the order D-S1 → N3 → K5): another's share — a base chest (where set, on below) or held
            var r = AIShare.StoreRouteExpand(server, player, st, 0, out var ask);
            if (r != null && r.Next == ExpandNext.Blocked && AIShare.OwedStoreIsRouted(st)) return OwedRouteBlocked(server, player, st, r);   // merge-bs (HEAD 결정): N3's base chest step with no room by the table — held, not failed
            if (r == null) { if (!S.Plan.RouteLater(st)) RouteFlush(); return false; }   // not the sorted base now: as named (F1: the waiting lines go)
            return RouteAct(server, player, ref st, now, r, new StoreRouteOrigin { Step = st, Ask = ask }, "into role chests");
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: store route gate failed (the step as before)", e); return false; }
    }

    // what an expansion does with the step: Run → its place to the route steps (st: the first); OldPath → as named; Done → passed as done;
    // Blocked → it does not start (the 'no chest' line, then the cannot-start branch)
    private static bool RouteAct(World server, Entity player, ref PlanStep st, float now, ExpandResult r, StoreRouteOrigin origin, string how)
    {
        string head = $"STORE-ROUTE {AIAgent.Cur.Name}: step {S.Plan.Index + 1}/{S.Plan.Count} '{st.Text}'";
        switch (r.Next)
        {
            case ExpandNext.OldPath:
                AIPlayerSpikeMod.Log($"{head}: {r.Why}");   // HEAD 결정: no table / no roles → as named, no event
                if (!S.Plan.RouteLater(st)) RouteFlush();   // 검수 review-k5 F1: the lines that waited for this store go now
                return false;
            case ExpandNext.Done:
                AIPlayerSpikeMod.Log($"{head}: {r.Why} — done");
                if (!S.Plan.RouteLater(st)) RouteFlush();   // 검수 review-k5 F1
                RoutePass(server, player, st, r.Why);
                return true;
            case ExpandNext.Blocked:
            {
                string line = AIShare.StoreNoRoomText(server, player, r, false, origin?.Step?.Where ?? st.Where);
                AIPlayerSpikeMod.Log($"{head}: {r.Why} — not started ({line})");
                if (origin != null) S.Plan.RouteTell(origin);
                RouteFlush();
                StepCannotStart(server, player, now, st, line, false, new ChestBlock(StepWhy.NoChestRoom, line));   // its words are the result's reason (why_ended), not an event of their own
                return true;
            }
            default:
            {
                var steps = AIStoreRoute.StepsOf(r);
                if (!S.Plan.RouteReplace(S.Plan.IndexOf(st), steps, origin)) return false;
                origin.Results.Add(r);
                AIPlayerSpikeMod.Log($"{head} {how}: {string.Join(" → ", steps.ConvertAll(x => x.Text))}{RouteTail(r)}");
                S._shareWalkDirty = true;
                st = S.Plan.Current;
                return false;
            }
        }
    }
    // the where of the store the running route step came from (null: no route step)
    internal static string RouteAskedWhere() => S.Plan.OriginOf(S.Plan.Current)?.Step?.Where;
    private static string RouteTail(ExpandResult r)
    {
        var l = new List<string>();
        foreach (var s in r.Steps) l.Add($"{s.Item}→{s.Label} r{s.Rank}");
        if (r.Left.Count > 0) l.Add("left " + string.Join(",", new List<string>(r.Left.Keys)));
        if (r.Over.Count > 0 || r.Capped.Count > 0) l.Add($"over {r.Over.Count + r.Capped.Count}");
        if (r.RoleChanges.Count > 0) l.Add($"spares to take a group {r.RoleChanges.Count} (on the put)");
        return " [" + string.Join("; ", l) + "]";
    }
    // a store with nothing to put is done: the next step on the next tick, or the plan's done end (SoftSkip's two ends, no tidy-failed note)
    private static void RoutePass(World server, Entity player, PlanStep st, string why, int goalRev = 0)
    {
        S._shareWalkDirty = true;
        if (S.Plan.OriginOf(st) != null) RouteDone(server, player, st);
        if (AIChestSortPlan.After(S.Plan.HasNext) == AIPlanShare.SoftNext.NextStep) { S._planNext = true; return; }
        OnGoalEnded(server, player, "goal_done", st.Text + " (넣을 것 없음)", why, S.Plan.Source, goalRev);
    }
    // 4-3-2 3 (8-1 28): a route step about to start — its chest full for it now → its own amount expanded again into the chests with room now
    private static bool RouteRecheck(World server, Entity player, ref PlanStep st, float now)
    {
        var o = S.Plan.OriginOf(st);
        bool avoided = o != null && o.AvoidedChests.Count > 0 && AIStoreRoute.TryTileKey(st.Where, out string tileKey) && o.AvoidedChests.Contains(tileKey);
        if (!avoided && AIShare.RouteStepRoomOk(server, player, st)) return false;
        o = o ?? new StoreRouteOrigin { Step = st };
        var r = AIShare.StoreRouteExpand(server, player, st, 0, out var ask, avoidedChests: o.AvoidedChests, asked: o.Step?.Where);
        if (r == null) return false;
        if (o.Ask == null) o.Ask = ask;
        return RouteAct(server, player, ref st, now, r, o, avoided ? "again (its chest failed earlier in this store)" : "again (its chest is full now)");
    }
    // A tidy / deposit step of an item about to start: what it leaves in the bag follows the item's lock now. A route step of a store that
    // named neither an item nor a slot puts nothing of an item locked now. true: nothing is left to put and the step was passed.
    private static bool LockRecheck(World server, Entity player, PlanStep st, string kind)
    {
        bool bare = kind == AIPlanCode.Route && S.Plan.OriginOf(st)?.Step is PlanStep o && AIInventoryGoalForm.NoItem(o.Item) && o.Slot < 0;
        if (kind != AIPlanShare.Tidy && kind != AIPlanShare.Deposit && !bare || st.Do != "store" || st.Slot >= 0) return false;
        if (!AIBrain.TryItemPublic(st.Item, out ObjectID id, out _)) return false;
        if (bare && !HasStoreProtection(id.ToString())) return false;
        int bag = AIInventory.Available(server, player, id);
        if (kind == AIPlanShare.Tidy)
        {
            int keep = EffectiveStoreKeep(server, player, st.Item);
            if (keep != AIBagLock.All)
            {
                st.Keep = Math.Max(0, st.Keep + keep - st.KeepLock);
                st.KeepLock = keep;
                int left = bag - st.Keep;
                if (left > 0) { if (st.Count > left) st.Count = left; return false; }
            }
        }
        else if (!bare)
        {
            if (!HasStoreProtection(id.ToString()) || !AIPlanCode.TileOf(st.Where, out int x, out int y)) return false;
            st.Count = AIShare.LockCap(id.ToString(), st.Count > 0 ? st.Count : bag, bag, AIShareBases.IndexAt(AIShare.SharedBases(), x, y));
            if (st.Count > 0) return false;
        }
        RoutePass(server, player, st, "잠근 만큼 남겨 넣을 것 없음");
        return true;
    }
    // A code store step about to start: its chest again (AIShare.CodeStoreRepick), and when that takes only part, the rest as one more step
    // into the same chest right after it. true: skipped with no usable chest.
    private static bool CodeStoreRecheck(World server, Entity player, PlanStep st, float now)
    {
        string kind = S.Plan.KindOf(st);
        string key = AIShare.CodeStoreRepick(server, player, st, out int count, out bool skipNoAlt, out StepWhy skipWhy, tidyOnly: kind == AIPlanShare.Tidy);
        if (skipNoAlt)
        {
            string why = skipWhy == StepWhy.NoChestRoom
                ? $"상자 {st.Where} 자리 부족으로 대체 상자 없음"
                : skipWhy == StepWhy.ChestUnknown
                    ? $"상자 {st.Where}이(가) 기지 상자 목록에 없어 대체 상자 없음"
                    : $"상자 {st.Where} 접근 실패 기록으로 대체 상자 없음";
            SoftSkip(server, player, st, kind, why, skipWhy);
            return true;
        }
        string head = $"STORE-ROUTE {AIAgent.Cur.Name}: code step '{st.Text}'";
        if (key != null) { st.Where = key; AIPlayerSpikeMod.Log($"{head} — chest repicked → {key}"); }
        if (count != st.Count)
        {
            var rest = PlanStep.CopyOf(st);
            if (st.Count > 0) rest.Count = st.Count - count;
            st.Count = count;
            S.Plan.InsertBefore(S.Plan.IndexOf(st) + 1, new List<PlanStep> { rest }, kind);
            S._shareWalkDirty = true;
            AIPlayerSpikeMod.Log($"{head} — its chest takes {count}, the rest after it: '{rest.Text}'");
        }
        return false;
    }

    // 4-3-2 2 · Apply: step 1 a marked store — expanded before its SetGoalFrom (Run / as named: false, Apply starts S.Plan.Current); done /
    // blocked: true — the goal that ran ends in ReceiveFailed's order and the start helper takes step 1 on the next tick (never inside Apply)
    private static bool StoreRouteFirst(World server, Entity player, float now)
    {
        var c = S.Plan.Current;
        if (IsPlannedTidy(c))
        {
            DeferReceivedFirstStep(server, player, now, "새 계획 1단계 가방 정리 준비", "received plan: tidy next tick", "본 기지 가방 정리 준비");
            return true;
        }
        if (!AITestSwitches.ChestSortActive || c == null || S.Plan.KindOf(c) != null || !c.StoreRoute) return false;
        try
        {
            if (AIShare.StoreSlotLacksItem(server, player, c)) return false;
            bool defer = AIShare.StoreDeferPick(server, player, c, AIPlanRules.IsHostTrigger(S.PlanTrigger)) == DeferPick.Defer;   // 상자분류정리 D-S1: carried — the start helper ends it on the next tick (as done / blocked)
            if (!defer && AIShare.OwedStoreTurn(server, player, c, S.Plan.KindOf(c), out _, out _) != OwedStorePick.AsBefore) return false;   // merge-bs: N3 before K5 (OwedStoreFirst takes it; ToBaseChest · Split · Held)
            StoreAsk ask = null;
            var r = defer ? null : AIShare.StoreRouteExpand(server, player, c, 0, out ask);
            if (!defer && r == null) return false;
            if (!defer && (r.Next == ExpandNext.Run || r.Next == ExpandNext.OldPath)) { var st = c; RouteAct(server, player, ref st, now, r, new StoreRouteOrigin { Step = c, Ask = ask }, "into role chests (step 1)"); return false; }
            bool ran = DeferReceivedFirstStep(server, player, now,
                "새 계획을 받았고 1단계 보관은 용도 상자 검사로 다음 틱에 정함 — 하던 목표를 끝냄",
                "received plan: step 1 store routed next tick", "새 계획 1단계 보관 검사");
            AIPlayerSpikeMod.Log($"STORE-ROUTE {AIAgent.Cur.Name}: report #{_reqReport} step 1 '{c.Text}': {(defer ? "no where, outside every base — carried until the main base (D-S1)" : r.Why)}{(ran ? "; the goal that ran ended" : "")}; the start helper takes it on the next tick");
            return true;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: store route of step 1 failed (the step as before)", e); return false; }
    }

    // 재검수 B'1 (OnGoalEnded, not done): a route step blocked — what it did not put expanded again (twice per original); true: handled (the plan
    // goes on with the new route steps on the next tick, no stop, no report)
    private static bool RouteBlocked(World server, Entity player, string trigger, string why, int origGoalRev, out bool retriedOtherChest)
    {
        retriedOtherChest = false;
        if (!AITestSwitches.ChestSortActive || !S.Plan.Active) return false;
        var st = S.Plan.Current; var o = S.Plan.OriginOf(st);
        if (o == null) return false;
        try
        {
            ExpandResult r = null; bool tried = o.Retries < AIStoreRoute.RetryMax;
            if (AIStoreRoute.TryTileKey(st.Where, out string failedTile)) o.AvoidedChests.Add(failedTile);
            if (tried) { o.Retries++; r = AIShare.StoreRouteExpand(server, player, st, AIInventory.MovedOfLastGoal(), out _, st.Where, o.AvoidedChests, o.Step?.Where); }   // avoids all previously blocked chests of this origin
            if (r != null && r.Next == ExpandNext.Done) { AIPlayerSpikeMod.Log($"STORE-ROUTE {AIAgent.Cur.Name}: route step '{st.Text}' ended {trigger} with nothing left to put — done"); RoutePass(server, player, st, r.Why, origGoalRev); return true; }
            if (r == null || r.Next != ExpandNext.Run || !S.Plan.RouteReplace(S.Plan.Index, AIStoreRoute.StepsOf(r), o))
            {
                AIPlayerSpikeMod.Log($"STORE-ROUTE {AIAgent.Cur.Name}: route step '{st.Text}' ended {trigger} ({Trim(why, 80)}); {(!tried ? $"expanded again {o.Retries} times already" : r == null ? "not the sorted base now" : r.Why)} — the step stops as before");
                S.Plan.RouteTell(o); RouteFlush();
                if (AIShare.OwedStoreIsRouted(o.Step)) return OwedRouteStepHeld(server, player, st, o.Step, origGoalRev);   // review-bs Q2: N3's step — held, not stopped
                return false;
            }
            o.Results.Add(r);
            S._startCurrent = true; S._shareWalkDirty = true;
            AIPlayerSpikeMod.Log($"STORE-ROUTE {AIAgent.Cur.Name}: route step ended {trigger} ({Trim(why, 80)}) — again ({o.Retries}/{AIStoreRoute.RetryMax}): {string.Join(" → ", AIStoreRoute.StepsOf(r).ConvertAll(x => x.Text))}{RouteTail(r)}");
            retriedOtherChest = true;
            return true;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: route step again failed (the step stops as before)", e); return false; }
    }
    // OnGoalEnded (done): the last route step of an original — the items the caps left once more (재검수 B'4), else its results wait for the
    // plan's one line, said when no later step is still to go into role chests (검수 C6)
    private static void RouteDone(World server, Entity player, PlanStep st)
    {
        if (!AITestSwitches.ChestSortActive || st == null) return;
        try
        {
            var o = S.Plan.OriginOf(st);
            if (o == null || !S.Plan.RouteLast(st)) return;
            var last = o.Results.Count > 0 ? o.Results[o.Results.Count - 1] : null;
            if (!o.Again && AIStoreRoute.HasMore(last))
            {
                o.Again = true;
                var r = AIShare.StoreRouteAgain(server, player, o, last);
                if (r != null && r.Next == ExpandNext.Run && S.Plan.RouteInsertAfter(S.Plan.IndexOf(st), AIStoreRoute.StepsOf(r), o))
                {
                    last.Over.Clear(); last.Capped.Clear();   // the second expansion says what is left of them now
                    o.Results.Add(r); S._shareWalkDirty = true;
                    AIPlayerSpikeMod.Log($"STORE-ROUTE {AIAgent.Cur.Name}: '{o.Step?.Text}' — what the caps left once more: {string.Join(" → ", AIStoreRoute.StepsOf(r).ConvertAll(x => x.Text))}{RouteTail(r)}");
                    return;
                }
            }
            S.Plan.RouteTell(o);
            if (!S.Plan.RouteLater(st)) RouteFlush();
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: route step end failed", e); }
    }
    // 검수 review-k5 F1: before every report (and right before a new plan is set) — the lines told are said unless this very plan still has a
    // store to go into role chests from the running step on (stopped, ended, replaced by a set / host goal / hold: said now, once)
    private static void RouteFlushIdle(bool replaced = false)
    {
        if (!AITestSwitches.ChestSortActive || S.Plan.RouteSaid.Count == 0) return;
        try { if (replaced || !S.Plan.RouteWaiting()) RouteFlush(); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: store line flush failed", e); }
    }
    // 4-3-5: the store: line of the originals waiting (one per plan; "" when every item went into its role chest)
    private static void RouteFlush()
    {
        var l = S.Plan.RouteFlush();
        if (l.Count == 0) return;
        var snap = AIChestSort.StoreRouteSnap.From(l);
        string line = AIChestSort.FormatStoreRoute(snap, false);
        AIPlayerSpikeMod.Log($"STORE-ROUTE {AIAgent.Cur.Name}: {l.Count} expansion(s) of this plan — {(line == "" ? "no event (every item into its role chest)" : line)}");
        if (!snap.IsEmpty) AddEventRecord(EventRecord.StorageStoreRouted(false, snap, S.Plan.Source), force: true);
    }

    // 4-3-3 · 재검수 B'5 (OnGoalEnded, first): the host's store goal done with a share left → the next share's goal (a host goal, set quietly:
    // no host_goal report, the host order stays as it is); true: handled. Its last end goes on as before (goal_done, the line, the report)
    private static bool HostStoreGoOn(World server, Entity player, string trigger, string goalText, string source)
    {
        if (!AITestSwitches.ChestSortActive || !GoalSource.IsHost(source)) return false;
        try
        {
            if (!AIShare.HostStoreNext(goalText, AIPlanRules.StepDone(trigger), out var item, out string where, out int count, out int keep, out int slot)) return false;
            _hostGoOn = true;
            try { AIGoals.SetGoal(server, player, GoalKind.Store, item, item.ToString(), count, "host", where, keep, slot); }
            finally { _hostGoOn = false; }
            AIGoals.Goal.byCode = true;
            AIShare.HostStoreBound(AIGoals.Goal);
            AIPlayerSpikeMod.Log($"STORE-ROUTE {AIAgent.Cur.Name}: host store '{goalText}' done — the next share: {AIGoals.Goal.Text}");
            return true;
        }
        catch (Exception e) { _hostGoOn = false; AIPlayerSpikeMod.LogError("planner: host store next share failed (the goal ends as before)", e); return false; }
    }
    // ---------------------------------------------------------------- 상자분류정리 D-S1 (사용자 결정 C, impl-ds1.md)
    // a marked store with no where, the member in no base (StoreBase would fall to the main base): no walk — its items go on the member's
    // carried list (AIShare.StoreDefer) and the step ends at once as done ('미룸', the words for the LLM: AIChestSortDefer.DoneText); nothing
    // to put → false (the old path: 넣을 것 없음 as before). The bag with no empty slot → false: the A path below (the role chests now).
    // true: handled
    private static bool StoreDeferGate(World server, Entity player, PlanStep st)
    {
        var pick = AIShare.StoreDeferPick(server, player, st, AIPlanRules.IsHostTrigger(S.PlanTrigger));
        if (pick == DeferPick.AsBefore) return false;
        string head = $"STORE-DEFER {AIAgent.Cur.Name}: step {S.Plan.Index + 1}/{S.Plan.Count} '{st.Text}'";
        if (pick == DeferPick.GoNow) { AIPlayerSpikeMod.Log($"{head}: no where, outside every base, the bag has no empty slot — into the main base's role chests now (as before)"); return false; }
        var items = AIShare.StoreDefer(server, player, st);
        if (items == null) return false;
        if (!S.Plan.RouteLater(st)) RouteFlush();
        string text = AIChestSortDefer.DoneText(items);
        AIPlayerSpikeMod.Log($"{head}: {text} — done (carried)");
        S._shareWalkDirty = true;
        if (AIChestSortPlan.After(S.Plan.HasNext) == AIPlanShare.SoftNext.NextStep) { AddEventRecord(EventRecord.StorageStoreDeferDone(items, S.Plan.Source), force: true); S._planNext = true; return true; }
        OnGoalEnded(server, player, "goal_done", st.Text + " (미룸)", text, S.Plan.Source);
        return true;
    }
    // 규칙 6 (StartNextStep · StartMovedStep after ShareBeforeStep, Apply after ShareSetFront): an LLM step about to start while carrying,
    // outside every base, the bag with no empty slot — the carried items' role chest steps (the A path's expansion, kind deposit: they fail
    // softly) put in front of it; only those that can start now. Returns the step that starts now (Plan.Current)
    private static PlanStep DeferReturnBefore(World server, Entity player, PlanStep st)
    {
        if (!AITestSwitches.ChestSortActive || st == null || !S.Plan.Active || S.Plan.IsFirst(st) || IsInvalidUseStep(st)) return st;
        try
        {
            var dep = AIShare.DeferReturnSteps(server, player, AIPlanRules.IsHostTrigger(S.PlanTrigger), S.Plan.KindOf(st));
            if (dep == null || dep.Count == 0) return st;
            var ok = dep.FindAll(x => CheckGoal(server, player, x, x.Count) == null);
            if (ok.Count == 0) { AIPlayerSpikeMod.Log($"STORE-DEFER {AIAgent.Cur.Name}: the role chest steps not put before '{st.Text}': none can start now"); return st; }
            S.Plan.InsertBefore(S.Plan.IndexOf(st), ok, AIPlanShare.Deposit); S._shareWalkDirty = true;
            AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: inserted by=code:deposit before '{st.Text}' (the bag is full while carrying — D-S1): {string.Join(" → ", ok.ConvertAll(x => x.Text))}");
            return S.Plan.Current;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: carried return before a step failed (the step as before)", e); return S.Plan.Current ?? st; }
    }
    private static void DeferReturnFront(World server, Entity player) { if (AITestSwitches.ChestSortActive && S.Plan.Active) DeferReturnBefore(server, player, S.Plan.Current); }
}
