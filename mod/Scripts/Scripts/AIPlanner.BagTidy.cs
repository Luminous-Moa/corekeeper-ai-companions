// Host stop and gear reporting.
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

public static partial class AIPlanner
{
    internal static bool HostHoldOpen => AITestSwitches.ChestSortActive && S.HostHeld || AITestControl.Held;

    // ---- HostHeld (2-9, 개정 3.4: 이대로 구현)
    // released only where a movement really starts: set taken, /ai goal, a real goal (AIGoals.SetGoal), the idle work, /ai stop, a reset
    internal static void HostHeldRelease(string why)
    {
        if (!AITestSwitches.ChestSortActive || !S.HostHeld) return;
        S.HostHeld = false;
        AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: the host's stop released ({why})");
    }
    private static void HostHeldSet(string why)
    {
        if (S.HostHeld) return;
        S.HostHeld = true;
        AIPlayerSpikeMod.Log($"PLAN {AIAgent.Cur.Name}: the host's stop set ({why}, report #{_reqReport} {_reqTrigger})");
    }

    private static void BagTidyAfterAnswer(string decision, bool holdStop)
    {
        if (!AITestSwitches.ChestSortActive) return;
        if (BagTidyLedger.ShouldHold(decision, AIPlanRules.IsHostTrigger(_reqTrigger), holdStop, S.Plan.Active, AIGoals.Goal.IsReal, S.Idle.Active))
            HostHeldSet(decision);
    }

    // End-of-plan gear question at the main base.
    private static void BagTidyT1Held()
    {
        if (!AITestSwitches.ChestSortActive) return;
        S.BagTidy.T1Plan = S.Plan.Source ?? "";
    }
    private static void BagTidyPlanDone(string source)
    {
        if (!AITestSwitches.ChestSortActive) return;
        var led = S.BagTidy;
        led.EndAsk = BagTidyLedger.ShouldAskGear(led.T1Plan != "" && led.T1Plan == (source ?? ""), AIPlanRules.IsHostTrigger(S.PlanTrigger));
        led.T1Plan = "";
    }

    // The report's gear question (null: none in this report).
    internal static BagTidyDraft BagTidyGather(World server, Entity player, string trigger, int reportId)
    {
        if (!AITestSwitches.ChestSortActive) return null;
        try
        {
            var led = S.BagTidy; float now = Time.realtimeSinceStartup;
            string kind = led.TakeAsk(trigger, S.Idle.Active || S.HeldWatch && !S.Plan.Active && !AIGoals.Goal.IsReal);
            bool retry = kind == "retry";
            float3 p = AIBody.Pos(server, player); bool inMain = AIShare.InMainBase(p.x, p.z);
            bool ask = inMain && !HostHoldOpen && kind != null;
            bool asker = UnusedAsker(inMain, ask && !S.DeepOn);   // the deep thought on: the surface is asked about no chest piece (DeepGearGather takes the base)
            if (!ask) return null;
            var gear = UnusedGearGather(server, player, reportId, trigger, retry, asker, now);
            if (gear == null || gear.KindOrder.Count == 0) return null;
            led.Asked(reportId, trigger);
            return new BagTidyDraft { UnusedGear = gear };
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: tidy_ask failed (none in this report)", e); return null; }
    }

    // The answer to a report that carried the gear question: stale twice → the question goes again; a refused plan or an answer without a
    // plan of its own → answered. A set is answered where its plan is taken (BagTidyAskTaken).
    private static void BagTidyAskAnswer(string decision, bool talkOnly, bool refusedAll)
    {
        if (!AITestSwitches.ChestSortActive || S.BagTidy.AskReport != _reqReport) return;
        if (talkOnly) S.BagTidy.AskDropped();
        else if (refusedAll || decision != "set") S.BagTidy.AskTaken();
    }
    private static void BagTidyAskTaken()
    {
        if (AITestSwitches.ChestSortActive && S.BagTidy.AskReport == _reqReport) S.BagTidy.AskTaken();
    }
    private static void BagTidyAnswerEnd(int report) => BagTidyAnswerEnd(report, S._ansTaken);
    // 고침 1 (검수 하-1): also where a report on the way is cut (/ai stop, the test hold, /ai upper off): not taken
    private static void BagTidyAnswerEnd(int report, bool taken)
    {
        if (!AITestSwitches.ChestSortActive) return;
        var led = S.BagTidy;
        UnusedAnswerEnd(report, taken);
        // 고침 2 (하-6): the same trigger re-sent only when the answer's end queued that very trigger again (409, KeepForRetry, Down — the error
        // paths); a dropped answer queues retry (or nothing): its lines go only with a retry report
        if (led.AskReport == report) led.AskDropped(!taken && _pendingTrigger != null && _pendingTrigger == led.AskTrigger);
    }

    // M5 (7-3): a step that cannot start for want of an item the tidy put in within the hour — one line (the 실기 count)
    private static void BagTidyMissing(PlanStep st, string bad)
    {
        if (!AITestSwitches.ChestSortActive || st == null || string.IsNullOrEmpty(st.Item) || bad == null || bad.IndexOf("가방에 없", StringComparison.Ordinal) < 0) return;
        var led = S.BagTidy; float now = Time.realtimeSinceStartup;
        if (led.Puts.TryGetValue(st.Item, out float at) && now - at <= BagTidyLedger.MissingSeconds)
            AIPlayerSpikeMod.Log($"BAGTIDY-MISSING {st.Item} tidy=#{(led.PutNo.TryGetValue(st.Item, out int no) ? no : 0)} ({(int)(now - at)}s ago; step '{st.Text}': {Trim(bad, 80)})");
    }
}
