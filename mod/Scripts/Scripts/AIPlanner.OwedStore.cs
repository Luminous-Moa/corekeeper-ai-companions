// AIPlanner — 기지 자원 동기화 K5b N3 (사용자 결정, 2026-11-16, work/2026-11/2026-11-16-basestock-n3고침.md): the plan's side of 'an LLM
// store with no where whose item holds another's share goes only into a base chest, else it is held' (the rule: Core/AIOwedStore.cs, the
// facts: AIShare.OwedStore.cs). Whatever basestock.on / chestsort; a store of my own only, a code step or a store naming a chest: as before.
//  - OwedStoreGate (StartNextStep · StartMovedStep · StartCurrentStep, where 상자분류정리 K5's StoreRouteGate stands — after ShareBeforeStep,
//    before CheckGoal): ToBaseChest → the step's where becomes the base chest the deposit picks (its end watched: its blocked words are
//    this rule's; asked again it is tried again); Held → no walk, the step ends at once as done ('미룸', 상자분류정리 D-S1 StoreDeferGate's two ends); Split (HEAD 결정 1:
//    a store naming no item with another's share among the bag) → the step becomes per item steps (the first in its place, the rest right
//    after it as the LLM's own), the held items said once ('store: 아직 안 넣음 — …')
//  - OwedStoreFirst (Apply, after ShareSetFront, where StoreRouteFirst stands): step 1 — ToBaseChest / Split set before its SetGoalFrom;
//    Held → the goal that ran ends and StartCurrentStep takes it on the next tick (as StoreRouteFirst)
using System;
using Unity.Entities;

public static partial class AIPlanner
{
    // true: handled (the step ended as held); false: the step starts (its where may now be a base chest, or it is the split's first step).
    // The turn's dispatch is Core (AIOwedStore.Gate — 검수 중-2). A failure once another's share is known holds (검수 하-4)
    private static bool OwedStoreGate(World server, Entity player, PlanStep st)
    {
        if (st == null || !S.Plan.Active) return false;
        var pick = OwedStorePick.AsBefore;
        try
        {
            pick = AIShare.OwedStoreTurn(server, player, st, S.Plan.KindOf(st), out var spot, out var split);
            return AIOwedStore.Gate(pick, () => OwedStoreRoute(st, spot), () => OwedStoreSplit(st, split), () => OwedStoreHeldEnd(server, player, st, AIShare.OwedStoreHeldOf(server, player, st, split)));
        }
        catch (Exception e)
        {
            if (pick == OwedStorePick.AsBefore) { AIPlayerSpikeMod.LogError("planner: owed store gate failed (the step as before)", e); return false; }
            AIPlayerSpikeMod.LogError($"OWED-STORE {AIAgent.Cur.Name}: the gate of '{st.Text}' failed with another's share in the bag — held (never a chest outside the bases)", e);
            try { OwedStoreHeldEnd(server, player, st, OwedStoreHeldFact.Error); return true; }
            catch (Exception e2) { AIPlayerSpikeMod.LogError("planner: owed store held end failed (the step as before)", e2); return false; }
        }
    }
    // Held: no walk — the step ends at once as done ('미룸', 상자분류정리 D-S1 StoreDeferGate's two ends)
    private static void OwedStoreHeldEnd(World server, Entity player, PlanStep st, OwedStoreHeldFact fact, int goalRev = 0)
    {
        string text = AIOwedStore.FormatHeldFact(fact);
        AIPlayerSpikeMod.Log($"{OwedStoreHead(st)}: {text} — done (held)");
        S._shareWalkDirty = true;
        if (!S.Plan.IsFirst(st) && AIPlanShare.AfterSoft(S.Plan.HasNext) == AIPlanShare.SoftNext.NextStep) { AddEventRecord(EventRecord.StorageOwedStoreHeld(fact, S.Plan.Source), force: true); S._planNext = true; return; }
        OnGoalEnded(server, player, "goal_done", st.Text + " (미룸)", text, S.Plan.Source, goalRev);
    }
    // merge-bs (HEAD 결정, 합칠 때 할 일 8): the base chest N3 picked has no room by K5's table (its overflow order runs to the rest of the base's
    // chests, so there is truly none — a fact known before a walk): no OldPath (3-7: never any chest), no failure — held as N3 holds, the owed stays
    private static bool OwedRouteBlocked(World server, Entity player, PlanStep st, ExpandResult r)
    {
        AIShare.OwedStoreEnded(st, false);   // the watch ends
        if (!S.Plan.RouteLater(st)) RouteFlush();
        AIPlayerSpikeMod.Log($"{OwedStoreHead(st)}: its base chest {st.Where} has no room by the table (K5: 넣을 상자 없음) — held, not failed");
        OwedStoreHeldEnd(server, player, st, AIShare.OwedStoreHeldOf(server, player, st, null, OwedStoreHeldKind.SingleTableFull, AIShare.StoreTableAge(server, player, st.Where), StoreFullChests.Of(r)));
        return true;
    }
    // review-bs Q2: a K5 route step of N3's step ended not done and could not be expanded again (no way, no room on the walk) — the plan is
    // not stopped: N3's step is held (the owed stays); the running route step ends as the held step's end
    private static bool OwedRouteStepHeld(World server, Entity player, PlanStep cur, PlanStep origin, int origGoalRev = 0)
    {
        AIShare.OwedStoreEnded(origin, false);
        AIPlayerSpikeMod.Log($"{OwedStoreHead(cur)}: its route step ended not done and the base has no other chest for it now — held, not stopped");
        OwedStoreHeldEnd(server, player, cur, AIShare.OwedStoreHeldOf(server, player, origin, null, OwedStoreHeldKind.SingleRouteFail), origGoalRev);
        return true;
    }
    // the blocked words of the current store step (AIBrain's ① rules): this rule's store into a base chest, a K5 route step, else neither
    internal static string StoreStepKind(string source)
    {
        var c = S.Plan.Owns(source) ? S.Plan.Current : null;
        if (c == null) return "";
        if (AIShare.OwedStoreIsRouted(c)) return "owed";
        return S.Plan.KindOf(c) == AIPlanCode.Route ? AIPlanCode.Route : "";
    }
    private static string OwedStoreHead(PlanStep st) => $"OWED-STORE {AIAgent.Cur.Name}: step {S.Plan.Index + 1}/{S.Plan.Count} '{st.Text}' — {(string.IsNullOrEmpty(st.Item) ? "the bag" : st.Item)} holds another's share";
    // ToBaseChest: the step's where is the base chest the deposit picked (CheckGoal knows it: DepositChestIn reads AIBase.KnownChests)
    private static void OwedStoreRoute(PlanStep st, ShareChestSpot spot)
    {
        string head = OwedStoreHead(st);
        st.Where = spot.Key; AIShare.OwedStoreRouted(st, st.Item);
        st.WhereByCode = true;
        AIPlayerSpikeMod.Log($"{head}: into the base chest {spot.Key} (the deposit's pick), never a chest outside the bases");
    }
    // Split (HEAD 결정 1): the original step takes the first per item step's place (its object stays: the plan, Apply's steps[0] and the
    // report keep pointing at it), the rest go right after it as the LLM's own steps; the base chest ones are watched
    private static void OwedStoreSplit(PlanStep st, OwedSplit split)
    {
        string head = OwedStoreHead(st);
        var first = split.Steps[0];
        st.Item = first.Item; st.Count = first.Count; st.Where = first.Where; st.WhereByCode = first.WhereByCode || !string.IsNullOrEmpty(first.Where); st.Keep = -1; st.Slot = -1;
        var rest = split.Steps.GetRange(1, split.Steps.Count - 1);
        foreach (var x in rest) x.StoreRoute = st.StoreRoute;   // merge-bs (합칠 때 할 일 6): the split's new steps keep the K5 mark of the step they came from
        foreach (var x in rest) if (!string.IsNullOrEmpty(x.Where)) x.WhereByCode = true;
        S.Plan.InsertAfterAsOwn(st, rest);
        foreach (var (rs, ri) in AIOwedStore.RoutedOf(split, st)) AIShare.OwedStoreRouted(rs, ri);   // 검수 중-2 E4: the base chest steps watched (the first is st itself)
        S._shareWalkDirty = true;
        string held = AIOwedStore.HeldText(split.Held);
        AIPlayerSpikeMod.Log($"{head}: split per item — {st.Text}{(rest.Count > 0 ? " → " + string.Join(" → ", rest.ConvertAll(x => x.Text)) : "")}{(held == "" ? "" : "; " + held)}");
        if (split.Held.Count > 0) AddEventRecord(EventRecord.StorageOwedStoreSplitHeld(split.Held, S.Plan.Source), force: true);
    }
    // Apply: step 1. false: SetGoalFrom goes on (its where may now be a base chest, or it is the split's first step); true: held — taken,
    // StartCurrentStep ends it next tick (a failure once another's share is known: held too — 검수 하-4)
    private static bool OwedStoreFirst(World server, Entity player, float now)
    {
        _owedFirstSplit = false;   // review-bs Q3
        var c = S.Plan.Current;
        if (c == null) return false;
        var pick = OwedStorePick.AsBefore;
        try
        {
            pick = AIShare.OwedStoreTurn(server, player, c, S.Plan.KindOf(c), out var spot, out var split);
            bool held = AIOwedStore.Gate(pick, () => OwedStoreRoute(c, spot), () => OwedStoreSplit(c, split), () => OwedStoreFirstHeld(server, player, c, now));
            if (!held && pick == OwedStorePick.Split && AITestSwitches.ChestSortActive && c.StoreRoute) { OwedStoreFirstLater(server, player, c, now); return true; }   // review-bs Q3
            return held;
        }
        catch (Exception e)
        {
            if (pick == OwedStorePick.AsBefore) { AIPlayerSpikeMod.LogError("planner: owed store of step 1 failed (the step as before)", e); return false; }
            AIPlayerSpikeMod.LogError($"OWED-STORE {AIAgent.Cur.Name}: step 1 '{c.Text}' failed with another's share in the bag — held next tick (never a chest outside the bases)", e);
            S._startCurrent = true;
            return true;
        }
    }
    // review-bs Q3: Apply's step 1 was split (chestsort active, a marked store) — its first step (my own item, or another's share into a base
    // chest) starts through the start helper on the next tick, so StoreRouteGate puts it into its role chest (K5) as any marked store
    private static bool _owedFirstSplit;
    private static void OwedStoreFirstLater(World server, Entity player, PlanStep c, float now)
    {
        bool ran = DeferReceivedFirstStep(server, player, now,
            "새 계획을 받았고 1단계 보관은 품목별로 나눠 다음 틱에 용도 상자로 정함 — 하던 목표를 끝냄",
            "received plan: step 1 owed store split, role chests next tick", "새 계획 1단계 보관 나눔");
        _owedFirstSplit = true;
        AIPlayerSpikeMod.Log($"OWED-STORE {AIAgent.Cur.Name}: report #{_reqReport} step 1 split per item — '{c.Text}' starts through the start helper on the next tick (its role chest){(ran ? "; the goal that ran ended" : "")}");
    }
    private static void OwedStoreFirstHeld(World server, Entity player, PlanStep c, float now)
    {
        bool ran = DeferReceivedFirstStep(server, player, now,
            "새 계획을 받았고 1단계 보관은 남의 몫이라 기지 상자 검사로 다음 틱에 정함 — 하던 목표를 끝냄",
            "received plan: step 1 owed store held next tick", "새 계획 1단계 보관 검사");
        AIPlayerSpikeMod.Log($"OWED-STORE {AIAgent.Cur.Name}: report #{_reqReport} step 1 '{c.Text}': another's share and no base chest it can be put in — held{(ran ? "; the goal that ran ended" : "")}; the start helper takes it on the next tick");
    }
}
