// Centralized writers for maintenance result facts and slot observations.
using System;

public static partial class AIMaintenance
{
    private static long NowUnix() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    private static MaintenanceSlotKind SlotKindOf(State s, Pending target)
    {
        if (s == null || target == null) return MaintenanceSlotKind.None;
        if (ReferenceEquals(target, s.Pending)) return MaintenanceSlotKind.Pending;
        if (ReferenceEquals(target, s.Repair)) return MaintenanceSlotKind.Repair;
        if (ReferenceEquals(target, s.Salvage)) return MaintenanceSlotKind.Salvage;
        return MaintenanceSlotKind.None;
    }

    private static void WriteResult(State s, MaintenanceResultFact fact, int rev, MaintenanceShortageFact shortage)
    {
        s.LastResultRev = rev;
        s.LastShortage = shortage;
        s.LastResultFact = fact;
    }

    private static void WriteResult(State s, MaintenanceResultKind kind, string text, int rev, MaintenanceShortageFact shortage, int runId, MaintenanceSlotKind slot)
    {
        string value = text ?? "";
        var fact = string.IsNullOrEmpty(value) ? null : new MaintenanceResultFact
        {
            Kind = kind,
            DetailKind = MaintenanceResultDetailKind.Text,
            Text = value,
            GoalRev = rev,
            Unix = NowUnix(),
            TimelineSeq = AITimelineSeq.Next(),
            RunId = runId,
            SlotKind = slot,
        };
        WriteResult(s, fact, rev, shortage);
    }

    private static void RecordCheckFail(State s, string text)
        => WriteResult(s, MaintenanceResultKind.CheckFail, text, AIGoals.GoalRevision, null, 0, MaintenanceSlotKind.None);

    private static void RecordOutcome(State s, string text, int rev, int runId = 0, MaintenanceSlotKind slot = MaintenanceSlotKind.None)
        => WriteResult(s, MaintenanceResultKind.Outcome, text, rev, null, runId, slot);

    private static void RecordOutcome(State s, MaintenanceResultFact fact, int rev, int runId = 0, MaintenanceSlotKind slot = MaintenanceSlotKind.None)
    {
        if (fact == null) { WriteResult(s, null, rev, null); return; }
        var copy = AIMaintenanceFacts.CopyResult(fact);
        copy.Kind = MaintenanceResultKind.Outcome;
        copy.GoalRev = rev;
        copy.Unix = NowUnix();
        copy.TimelineSeq = AITimelineSeq.Next();
        copy.RunId = runId;
        copy.SlotKind = slot;
        WriteResult(s, copy, rev, null);
    }

    private static void RecordRetain(State s, Pending target, int runId, string text)
    {
        string value = text ?? "";
        var slotKind = SlotKindOf(s, target);
        WriteResult(s, MaintenanceResultKind.Retain, value, AIGoals.GoalRevision, null, runId, slotKind);
        if (target != null)
        {
            target.Observation = value;
            target.RetainRunId = runId;
        }
    }

    private static void RecordShortage(State s, string text, MaintenanceShortageFact shortage)
        => WriteResult(s, MaintenanceResultKind.Shortage, text, AIGoals.GoalRevision, shortage, 0, MaintenanceSlotKind.None);

    private static void SetSlotObservation(Pending p, string obs)
    {
        if (p != null) p.SetObservation(obs);
    }
}
