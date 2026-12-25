// AIPlanner — the plan queue's side of 상자분류정리 K3 (2026-11-15, work/2026-11/2026-11-15-상자분류정리/design.md 3-6 · 7-2 K3; the rules are
// Core/AIChestSortPlan.cs, the facts AIShare.ChestSort.cs). Only behind AITestSwitches.ChestSortActive — off, every entry returns at once
// and no step is ever marked (the plans run as before, byte for byte).
//  - ChestStepBlocked: a step about to start, that step only (Core Gate) — a chest craft while another member is placing at the base of its
//    place, or a chest place whose craft was passed over with none in the bag → marked (PlanStep.ChestSkip). Any other place goal is judged by
//    its own check (AIPlaces.ShareSkip)
//  - ChestStepGate (StartNextStep · StartCurrentStep · StartMovedStep, before CheckGoal — never inside CheckGoal, which would stop the
//    plan): a blocked step is passed over (the next step on the next tick, or the plan's done end: T1 and the report)
//  - ChestFirstSkip (Apply, where a received plan's step 1 would start, 재검수 새5): step 1 blocked — the goal that ran ends (ReceiveFailed's
//    order), step 1 is left to StartCurrentStep on the next tick (its gate passes it over), no report from inside Apply
//  - TickChestPlacing (Tick): my '놓는 중' mark ends once no chest craft / place goal or skill of mine runs and my plan places none there next
//  - WalkSteps (AIPlanner.Share.cs) leaves marked steps out of P1 · P2 / C5 (재검수 B'10)
// The public AIShare API catches inside; these wrap again (a failed check: the step as before).
using System;
using System.Collections.Generic;
using Unity.Entities;

public static partial class AIPlanner
{
    // a plan step's chest kind — a code step (prep / deposit / tidy / K3 gather) is none
    private static ChestStepKind ChestKindOf(World server, PlanStep st) => st == null || S.Plan.KindOf(st) != null ? ChestStepKind.None : AIShare.ChestStepOf(server, st);

    // 3-6: st about to start — true: it is passed over (marked); a go takes the base's placing mark
    private static bool ChestStepBlocked(World server, Entity player, PlanStep st)
    {
        if (!AITestSwitches.ChestSortActive || st == null) return false;
        try
        {
            var all = S.Plan.Steps();
            var r = AIChestSortPlan.Gate(all, all.IndexOf(st), x => ChestKindOf(server, x), () => BagTotalOf(server, player, st.Item),
                place => AIShare.ChestCraftCheck(server, player, st, place), out var d);
            if (d != null && d.Checked)
            {
                AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: step {S.Plan.Index + 1}/{S.Plan.Count} '{st.Text}' {d.Log}");
                AIShare.ChestTaken(d);
            }
            return r == AIChestSortPlan.GateDo.Skip;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: chest step check failed (the step as before)", e); return false; }
    }

    // 3-6 2: true when st was passed over (the caller returns: nothing else starts)
    private static bool ChestStepGate(World server, Entity player, PlanStep st)
    {
        if (!ChestStepBlocked(server, player, st)) return false;
        ChestSkipStep(server, player, st);
        return true;
    }

    // a chest step passed over: one event (the judged step's words; none for a place whose craft was passed over), then SoftSkip's two ends without
    // the tidy-failed note — the next step on the next tick, or the plan ends as done (OnGoalEnded goal_done: T1, plan_done)
    private static void ChestSkipStep(World server, Entity player, PlanStep st)
    {
        var note = st.ChestSkip; string why = AIChestSort.FormatPlace(note); string text = st.Text;
        string logWhy = why != "" ? why : "its chest craft was passed over, none in the bag";
        AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: step {S.Plan.Index + 1}/{S.Plan.Count} '{text}' passed over (chest check): {logWhy}");
        if (note != null && !note.IsSilent) AddEventRecord(EventRecord.StorageChestPlace(note, S.Plan.Source), force: true);
        string endWhy = "상자 건너뜀" + (why != "" ? " — " + why : "");
        AIExperience.StepNotStarted(server, player, st, new StepResult { Source = S.Plan.Source, Outcome = "cancelled", By = EndBy.Code, Cls = "", What = endWhy, EndWhy = endWhy });
        S._shareWalkDirty = true;
        if (AIChestSortPlan.After(S.Plan.HasNext) == AIPlanShare.SoftNext.NextStep) { S._planNext = true; return; }
        OnGoalEnded(server, player, "goal_done", text + " (상자 건너뜀)", endWhy, S.Plan.Source);
    }

    // 3-6 Apply (재검수 새5): step 1 of the plan just set is passed over — true: handled (the caller records 'taken' and returns)
    private static bool ChestFirstSkip(World server, Entity player, float now)
    {
        var c = S.Plan.Current;
        if (!AITestSwitches.ChestSortActive || !ChestStepBlocked(server, player, c)) return false;
        bool ran = DeferReceivedFirstStep(server, player, now,
            "새 계획을 받았고 1단계는 상자 검사로 건너뜀 — 하던 목표를 끝냄",
            "received plan: step 1 passed over (chest check)", "새 계획 1단계 상자 건너뜀");
        AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: report #{_reqReport} step 1 '{c.Text}' is passed over by the chest check{(ran ? "; the goal that ran ended" : "")}; the start helper takes it on the next tick");
        return true;
    }

    // 2-3: my '놓는 중' goes on while my chest craft / place runs at that base, or my plan places a chest there next; else it ends here — however
    // the goal or the plan ended (done, blocked, cancelled, replaced)
    private static void TickChestPlacing(World server, Entity player)
    {
        if (!AITestSwitches.ChestSortActive) return;
        try
        {
            string at = AIShare.ChestPlacingBase();
            if (at == null) return;
            bool goesOn = ChestWorkNow(server, out string workBase) ? workBase == null || workBase == at
                : AIChestSortPlan.PlacesNextAt(at, S.Plan.Steps(), S.Plan.Index + (S._startCurrent ? 0 : 1), x => ChestKindOf(server, x), x => AIShare.ChestPlaceBase(server, player, x));
            if (!goesOn) AIShare.ChestPlacingEnd(AIAgent.Cur.Name);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: chest placing mark check failed (it runs out by itself)", e); }
    }
    // my goal or skill makes or places a chest now. placeBase: the base a place goal was judged to place in (null: not known)
    private static bool ChestWorkNow(World server, out string placeBase)
    {
        placeBase = null;
        var g = AIBrain.Goal;
        if ((g.kind == GoalKind.Craft || g.kind == GoalKind.Place) && AIShare.IsChestItem(server, g.item))
        {
            if (g.kind == GoalKind.Place) placeBase = AIPlaceGoal.ChestPlaceBase(g);
            return true;
        }
        var skill = AIBody.Current;
        return skill != null && skill.Status == SkillStatus.Running && (skill is BaseStoreSkill || skill is PlaceSkill place && AIShare.IsChestItem(server, place.Item));
    }
}
