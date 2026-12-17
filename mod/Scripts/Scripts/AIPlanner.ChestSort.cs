// AIPlanner — the plan queue's side of 상자분류정리 K3 (2026-11-15, work/2026-11/2026-11-15-상자분류정리/design.md 3-6 · 7-2 K3; the rules are
// Core/AIChestSortPlan.cs, the facts AIShare.ChestSort.cs). Only behind AITestSwitches.ChestSortActive — off, every entry returns at once
// and no step is ever marked (the plans run as before, byte for byte).
//  - ChestMarkPlan (Apply, before CheckReason and P1 · P2): the received plan's first chest craft / place judged once; skipped → it and
//    every later chest step marked (PlanStep.ChestSkip); allowed → one chest (craft 1, the first later place 1, the rest marked)
//  - ChestStepGate (StartNextStep · StartCurrentStep · StartMovedStep, before CheckGoal — never inside CheckGoal, which would stop the
//    plan): a marked step is passed over (the next step on the next tick, or the plan's done end: T1 and the report); an unmarked chest
//    craft is judged again; a place goal is judged by its own check (AIPlaces.ShareSkip)
//  - ChestFirstSkip (Apply, 재검수 새5): step 1 marked — the goal that ran ends (ReceiveFailed's order), step 1 is left to
//    StartCurrentStep on the next tick (its gate passes it over), never the cannot-start branch, no report from inside Apply
//  - WalkSteps (AIPlanner.Share.cs) leaves marked steps out of P1 · P2 / C5 (재검수 B'10)
// The public AIShare API catches inside; these wrap again (a failed check: the step as before).
using System;
using System.Collections.Generic;
using Unity.Entities;

public static partial class AIPlanner
{
    // a plan step's chest kind — a code step (prep / deposit / tidy / K3 gather) is none
    private static ChestStepKind ChestKindOf(World server, PlanStep st, bool queued) =>
        st == null || queued && S.Plan.KindOf(st) != null ? ChestStepKind.None : AIShare.ChestStepOf(server, st);

    // 3-6 1: the received steps (not set yet), marked in place; the decision waits for the set (ChestMarkTaken: its words and the placing
    // mark only for a plan that is taken, not for an answer CheckReason drops)
    private static ChestPlaceDecision ChestMarkPlan(World server, Entity player, List<PlanStep> steps)
    {
        if (!AITestSwitches.ChestSortActive || steps == null || steps.Count == 0) return null;
        try
        {
            Func<PlanStep, ChestStepKind> kindOf = x => ChestKindOf(server, x, false);
            var d = AIChestSortPlan.Mark(steps, kindOf, (st, k, places) =>
            {
                int i = steps.IndexOf(st); var rest = steps.GetRange(i + 1, steps.Count - i - 1);
                // a plan just received: the plan running now (replaced by this one) took nothing of it (D-K5b: received)
                return k == ChestStepKind.Craft ? AIShare.ChestCraftCheck(server, player, st, places, rest, true) : AIShare.ChestPlaceStepCheck(server, player, st, rest, true);
            });
            if (d == null || !d.Checked) return null;
            AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: report #{_reqReport} chest steps {(d.Allow ? "one chest" : "passed over")}: {d.Log}; marks [{string.Join(" ", steps.ConvertAll(s => s == null || s.ChestSkip == null ? "-" : s.ChestSkip.IsSilent ? "skip" : "SKIP"))}]");
            return d;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: chest marks failed (the steps as given)", e); return null; }
    }
    // the plan of those marks was set: an allowed chest's words (one chest — the skip words go with the step passed over), the decision taken
    private static void ChestMarkTaken(ChestPlaceDecision d)
    {
        if (!AITestSwitches.ChestSortActive || d == null || !d.Checked) return;
        if (d.Allow) AddEventRecord(EventRecord.StorageChestPlace(d.Fact, S.Plan.Source), force: true);
        AIShare.ChestTaken(d);   // allowed → the mark; skipped → a spare may take the group, only now the plan is taken (review-k34 B1)
    }

    // 3-6 2: true when st was passed over (the caller returns: nothing else starts)
    private static bool ChestStepGate(World server, Entity player, PlanStep st)
    {
        if (!AITestSwitches.ChestSortActive || st == null || S.Plan.KindOf(st) != null) return false;
        try
        {
            Func<PlanStep, ChestStepKind> kindOf = x => ChestKindOf(server, x, true);
            var k = st.ChestSkip != null ? ChestStepKind.None : kindOf(st);
            if (st.ChestSkip == null && k == ChestStepKind.None) return false;
            var all = S.Plan.Steps(); int i = all.IndexOf(st);
            var rest = i >= 0 ? all.GetRange(i + 1, all.Count - i - 1) : new List<PlanStep>();
            var later = i >= 0 ? AIChestSortPlan.Later(all, i, kindOf) : new List<PlanStep>();
            var r = AIChestSortPlan.Gate(st, k, later, kindOf, () => AIShare.ChestCraftCheck(server, player, st, AIChestSortPlan.PlacesOf(later, kindOf), rest), out var d);
            if (d != null && d.Checked)
            {
                AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: step {S.Plan.Index + 1}/{S.Plan.Count} '{st.Text}' {d.Log}");
                AIShare.ChestTaken(d);   // a craft step judged at its start (review-k34 B1)
            }
            if (r == AIChestSortPlan.GateDo.Run) return false;
            ChestSkipStep(server, player, st);
            return true;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: chest step gate failed (the step as before)", e); return false; }
    }

    // a chest step passed over: one event (the judged step's words; the later ones were said with it), then SoftSkip's two ends without
    // the tidy-failed note — the next step on the next tick, or the plan ends as done (OnGoalEnded goal_done: T1, plan_done)
    private static void ChestSkipStep(World server, Entity player, PlanStep st)
    {
        var note = st.ChestSkip; string why = AIChestSort.FormatPlace(note); string text = st.Text;
        string logWhy = why != "" ? why : string.Equals(st.Do, "take", StringComparison.OrdinalIgnoreCase) ? "paired chest place skipped" : "said with the chest step before it";
        AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: step {S.Plan.Index + 1}/{S.Plan.Count} '{text}' passed over (chest check): {logWhy}");
        if (note != null && !note.IsSilent) AddEventRecord(EventRecord.StorageChestPlace(note, S.Plan.Source), force: true);
        string endWhy = "상자 건너뜀" + (why != "" ? " — " + why : string.Equals(st.Do, "take", StringComparison.OrdinalIgnoreCase) ? " — 뒤의 상자 놓기 건너뜀" : "");
        AIExperience.StepNotStarted(server, player, st, new StepResult { Source = S.Plan.Source, Outcome = "cancelled", By = EndBy.Code, Cls = "", What = endWhy, EndWhy = endWhy });
        S._shareWalkDirty = true;
        if (AIChestSortPlan.After(S.Plan.HasNext) == AIPlanShare.SoftNext.NextStep) { S._planNext = true; return; }
        OnGoalEnded(server, player, "goal_done", text + " (상자 건너뜀)", endWhy, S.Plan.Source);
    }

    // 3-6 Apply (재검수 새5): step 1 of the plan just set is marked — true: handled (the caller records 'taken' and returns)
    private static bool ChestFirstSkip(World server, Entity player, float now)
    {
        var c = S.Plan.Current;
        if (!AITestSwitches.ChestSortActive || c == null || c.ChestSkip == null) return false;
        bool ran = DeferReceivedFirstStep(server, player, now,
            "새 계획을 받았고 1단계는 상자 검사로 건너뜀 — 하던 목표를 끝냄",
            "received plan: step 1 passed over (chest check)", "새 계획 1단계 상자 건너뜀");
        AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: report #{_reqReport} step 1 '{c.Text}' is passed over by the chest check{(ran ? "; the goal that ran ended" : "")}; the start helper takes it on the next tick");
        return true;
    }
}
