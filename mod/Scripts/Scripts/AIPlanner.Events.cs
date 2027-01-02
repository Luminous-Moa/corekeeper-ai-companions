// AIPlanner.Events — per-member EventQueue bridge and pure-read EventsFacts / ChatFacts capture
// for AIReportGather (render-writes --root AIPlanner.EventsFactsGather).
using System;
using System.Collections.Generic;
using Unity.Entities;

public static partial class AIPlanner
{
    // force: planner events go into the next report regardless of Watching mode.
    internal static void AddWarpUnlockedEvent(ObjectID id, int x, int y, string locTag)
        => AddEventRecord(EventRecord.WarpUnlocked(id.ToString(), x, y, locTag));

    internal static long AddEventRecord(EventRecord draft, bool force = true, bool preserveGoalRev = false)
    {
        if (draft != null && draft.Kind == EventKind.CombatEvent && draft.SubKind == (int)CombatEventKind.PlayerDown)
        {
            OnPlayerDownRetreatReset(draft.Unix > 0 ? draft.Unix * 1000L : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            OnPlayerDownPrecisionTactic();
        }
        if (draft == null || !AIPlanRules.EventKept(Watching, force)) return 0;
        long unix = draft.Unix > 0 ? draft.Unix : UnixNow;
        int goalRev = preserveGoalRev ? draft.GoalRev : (draft.GoalRev > 0 ? draft.GoalRev : AIBrain.GoalRevision);
        long timelineSeq = draft.TimelineSeq > 0 ? draft.TimelineSeq : AITimelineSeq.Next();
        if (unix != draft.Unix || goalRev != draft.GoalRev || timelineSeq != draft.TimelineSeq) draft = draft.WithTiming(unix, goalRev, timelineSeq);
        long seq = S.Events.Add(draft);
        if (seq > 0) AIPlayerSpikeMod.Log($"PLANNER: event #{seq} {draft.Kind}/{draft.SubKind} force={(force ? 1 : 0)}");
        return seq;
    }

    // State move outside EventsFactsGather: called once in AIReportGather.Run before E11 / E14 add theirs.
    internal static IReadOnlyList<EventRecord> TakeEventsForReport() => S.Events.Take();

    internal static void NoteChestHostEvent() { S.ChestHostEvent = true; S._chestHostGen++; }

    internal static void ClearEvents(bool resetSeq = false)
    {
        S.Events.Clear(resetSeq);
        S.ChestHostEvent = false;
        S.LastAnsweredTimelineSeq = AITimelineSeq.Current();
        S.EndedInInterval.Clear();
        S._fullRejected = null;
    }

    internal static void SetFullRejected(string reason, int reportId)
    {
        if (string.IsNullOrEmpty(reason)) { S._fullRejected = null; return; }
        S._fullRejected = new RejectedAnswerFact
        {
            Unix = UnixNow,
            ReportId = reportId,
            TimelineSeq = AITimelineSeq.Next(),
            Reason = reason,
        };
    }

    internal static void NotePartialReject(string why)
    {
        if (string.IsNullOrEmpty(why)) return;
        if (S._ansPartialRejects != null)
        {
            S._ansPartialRejects.Add(why);
            return;
        }
        if (S.LastDecision != null)
        {
            if (S.LastDecision.PartialRejects == null) S.LastDecision.PartialRejects = new List<string>();
            S.LastDecision.PartialRejects.Add(why);
        }
    }

    internal static void AddExecutionObservation(string text, int goalRev, int run, bool isGoalCondition = false, long obsSeq = 0)
    {
        long seq = AddEventRecord(EventRecord.ExecObserved(text, goalRev, isGoalCondition, UnixNow, obsSeq: obsSeq, timelineSeq: obsSeq), force: false, preserveGoalRev: true);
        if (seq > 0)
        {
            string head = string.IsNullOrEmpty(text) ? "" : (text.Length > 80 ? text.Substring(0, 80) : text);
            AIPlayerSpikeMod.Log($"PLANNER: exec-obs #{seq} goalRev={goalRev} curRev={AIBrain.GoalRevision} run={run} cond={(isGoalCondition ? 1 : 0)} text='{head}'");
        }
    }

    internal static void AddGoalBlockedObservation(string text, GoalBlockedKind blockedKind, int goalRev, int run, long obsSeq = 0)
    {
        var ev = blockedKind != GoalBlockedKind.None
            ? EventRecord.ExecGoalBlocked(blockedKind, text, goalRev, UnixNow, obsSeq: obsSeq, timelineSeq: obsSeq)
            : EventRecord.ExecObserved(text, goalRev, false, UnixNow, obsSeq: obsSeq, timelineSeq: obsSeq);
        long seq = AddEventRecord(ev, force: false, preserveGoalRev: true);
        if (seq > 0)
        {
            string head = string.IsNullOrEmpty(text) ? "" : (text.Length > 80 ? text.Substring(0, 80) : text);
            AIPlayerSpikeMod.Log($"PLANNER: exec-obs #{seq} goalRev={goalRev} curRev={AIBrain.GoalRevision} run={run} cond=0 blocked={blockedKind} text='{head}'");
        }
    }

    internal static void AddInstantDoneEvent(string placeKey, float distance)
        => AddEventRecord(EventRecord.ExecInstantDone(placeKey, distance, UnixNow, AIBrain.GoalRevision), force: false);

    internal static void AddBuildFallbackEvent(World server, Entity player, int fails, string errorType, string modFrame)
    {
        var ev = EventRecord.SessionBuildFallback(fails, errorType, modFrame, UnixNow, AIBrain.GoalRevision);
        if (IsWatching) RequestReplan(server, player, ev);
        else AddEventRecord(ev, force: true);
    }

    private static void AddBaseAreaEvent(PolicyEventKind sub, int orderId, BaseAreaReply reply)
        => AddEventRecord(EventRecord.PolicyBaseArea(sub, orderId, reply, _reqReport, UnixNow, AIBrain.GoalRevision), force: true);

    // Pure-read gather root (render-writes --root AIPlanner.EventsFactsGather):
    // reads F.TakenEvents and AIPlanner.Chat read-only to capture EventsFacts and ChatFacts once per report.
    internal static (ReportEventsFacts EventsFacts, ReportChatFacts ChatFacts) EventsFactsGather(ReportFacts f)
    {
        var eventsFacts = new ReportEventsFacts(
            f?.TakenEvents,
            S.Events.LatestResultSeq,
            S.LastDecision?.Report ?? 0,
            f?.TakenFailures,
            f?.FailRefs);
        List<int> pinSeqs = null;
        if (f != null && f.Slim)
        {
            var open = S.Orders.OpenAll();
            pinSeqs = new List<int>(open.Count);
            for (int i = 0; i < open.Count; i++)
            {
                int seq = open[i].ChatSeq;
                if (seq > 0) pinSeqs.Add(seq);
            }
        }
        var chatFacts = Chat.Capture(
            f != null ? f.NowT : 0f,
            AIAgent.Cur?.Id ?? "",
            S._chatSeen,
            slim: f != null && f.Slim,
            pinSeqs: pinSeqs);
        return (eventsFacts, chatFacts);
    }
}
