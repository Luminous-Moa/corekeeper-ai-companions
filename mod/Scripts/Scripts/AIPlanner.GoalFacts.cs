// AIPlanner — the report's goal facts (Core/AIReportGoal GoalFacts): the values of the goal running now, the last result, the
// plan and the host orders, taken at the end of the report's Gather (AIReportGather.Run) and drawn by Core/AIReportGoal. Reads
// only: GoalFactsGather writes none of the planner's or the game's state (render-writes --root AIPlanner.GoalFactsGather). Beside them: the
// last answer (last_decision) an end points to, and how /ai stop's order closings are logged (OnOrderStopped).
using System;
using System.Collections.Generic;
using Unity.Entities;
using UnityEngine;

public static partial class AIPlanner
{
    // the last end (AIPlanner.StepResult: RecordLast and NoteCleared write it)
    private static StepResult LastEnd { get => S.LastEnd; set => S.LastEnd = value; }
    // the last answer taken (last_decision): an end it makes points to its why (NoteCleared, IsAnswerSource)
    private static DecisionFacts LastAnswer => S.LastDecision;

    internal static GoalFacts GoalFactsGather(World server, Entity player, ReportFacts f)
    {
        var cg = AIBrain.Goal;
        var endedSrc = AIGoals.Ended;
        var haveNowDict = new Dictionary<string, int>();
        // Completion total now for every preserved ended gather/craft item (EndedMax = 8).
        if (endedSrc != null)
        {
            for (int i = 0; i < endedSrc.Count; i++)
            {
                var e = endedSrc[i];
                if (e == null || !AIGoalCount.Counted(e.Do)) continue;
                string k = GoalFacts.HaveKey(e.Do, e.Item);
                if (!haveNowDict.ContainsKey(k)) haveNowDict[k] = AIGoals.TryItemPublic(e.Item, out ObjectID rid, out _) ? AIGoalCountSources.Total(server, player, rid) : 0;
            }
        }
        var at = AIMaintenance.SlotsShown(cg);
        return GoalFacts.CloneSnapshot(new GoalFacts
        {
            NowT = f.NowT, Unix = f.Unix,
            GoalGround = AIReportGoalGroundGather.Capture(server, player, f, f.GroundInput),
            Real = cg.IsReal, Source = cg.source, Text = cg.RefAt(at.slot, at.slots).Text, Mode = cg.mode, Second = cg.second, Where = cg.where, Note = cg.note, CountIs = cg.countIs, From = cg.from,
            Count = cg.count, MaxCount = cg.maxCount, MaxOrder = cg.maxOrder, Slot = at.slot, StartTime = cg.startTime,
            Slots = AIMaintenanceScript.CopySlots(at.slots), All = cg.all,
            RepairSlots = cg.IsReal && cg.kind == GoalKind.Maintenance && AIMaintenanceRules.BatchInPlace(cg.mode, cg.slots, cg.all)
                ? AIMaintenanceScript.CopySlots(f.MaintRepairSlots)
                : null,
            By = !cg.IsReal ? "none" : GoalSource.IsHost(cg.source) ? "host" : GoalSource.IsLlm(cg.source) ? "me" : cg.source,
            LastEnd = S.LastEnd, DownGoal = S.DownGoal,
            EndedInInterval = S.EndedInInterval,
            SuppressedEndSeqs = S.SuppressedEndSeqs,
            StepOk = f.StepOk, StepHave = f.StepHave, StepGot = f.StepGot, StepBag = f.StepBag, GatherMoreWord = f.GatherMoreWord,
            Ended = endedSrc, HaveNow = haveNowDict,
            Extra = ExtraReportFacts(server, player),
            Plan = S.Plan, Dropped = S.PlanDrop, Orders = S.Orders,
            LastDecision = S.LastDecision,
            FullRejected = S._fullRejected,
            // body goal_facts: the goal's kind and item, the plan's steps still to do, the orders (values, Core/AIReportGoal)
            Do = cg.IsReal ? AIGoalKinds.Of(cg.kind)?.WireName ?? "" : "", Item = cg.item == ObjectID.None ? "" : cg.item.ToString(),
            RetreatSummary = RetreatReportSummary(),
            RetreatDeep = RetreatDeepFactsNow(),
            Tactic = PrecisionTacticReportFact(),
        }, f?.FailRefs);
    }

    // the goal values a /ai goal order keeps (HostOrder.Goal, set where OnHostGoal makes the order)
    private static OrderGoal OrderGoalOf(AIGoal g)
        => new OrderGoal { Do = AIGoalKinds.Of(g.kind)?.WireName ?? "", Item = g.item == ObjectID.None ? "" : g.item.ToString(), Count = g.count };

    // /ai stop's closing of the open orders (AIPlanStop.Apply): logged and recorded as OnOrderChanged does; no event line each — the stop's
    // one event line names every order it closed
    private static void OnOrderStopped(HostOrder o, string was, string why, string wasSource)
    {
        if (!o.Open) o.ClosedAt = Time.realtimeSinceStartup;
        AIPlayerSpikeMod.Log($"ORDER {AIAgent.Cur.Name}: host instruction #{o.Id} '{Trim(o.Text, 100)}' {was} -> {o.State} (report #{_reqReport}): {Trim(why, 160)}");
        AIExperience.Order(o.Text, was, o.State, why, _reqReport, _reqTrigger, S._orderAbout, extra: AIJoinEnd.OrderIdExtra(o.Id));
    }

    internal static void RecordGearSlotHistory(Action<GearSlotHistoryRing, long> record)
    {
        record?.Invoke(S.GearSlotHistory, UnixNow);
    }

    internal static GearSlotHistorySnapshot SnapshotGearSlotHistory() => S.GearSlotHistory.Snapshot();
}
