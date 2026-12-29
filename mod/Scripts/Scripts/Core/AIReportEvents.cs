// AIReportEvents — event/chat value snapshots, per-member Pending/InFlight EventQueue, and pure renderers
// for report.events and report.chat / report.chat_more. Unity-free (LangVersion 8.0).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

public enum EventKind
{
    StepResult,        // structured step/goal result carrying a deep-copied StepResult
    PlanState,         // plan completion, pause end, step stop/count, dropped, cut, limit rejection
    OrderState,        // host order state change, refusing hold, host /ai goal set
    PolicyChanged,     // extra goals, avoid zones, world base / base area / farm plan ask
    SessionFlow,       // host /ai stop, join auto start, choice build fallback
    ExecutionObserved, // whitelisted execution observation, goal condition observation, instant-done walk hold
    ReplanRequest,     // upper replan request
    StorageEvent,      // storage, chest sort, bag tidy, gear, and unused-gear events
    CraftSmeltEvent,   // craft, smelt, material prep, take-carry, overlap, and station-intent events
    BaseWorldEvent,    // farm plan, dig-fill debt, and host door events
    CombatEvent,       // boss flee, self-defence, and player-down events
    ShareClaimEvent    // shared plan claim release events
}

// Marker interface for immutable structured event payloads attached to EventRecord.
public interface IEventPayload { }

// The defensive list copy event values share: a read-only array of the source in order, null or empty → one shared empty
// list, a null element → nullAs.
public static class EventLists
{
    public static IReadOnlyList<T> Of<T>(IReadOnlyList<T> src, T nullAs) where T : class
    {
        if (src == null || src.Count == 0) return Empty<T>.List;
        var arr = new T[src.Count];
        for (int i = 0; i < src.Count; i++) arr[i] = src[i] ?? nullAs;
        return Array.AsReadOnly(arr);
    }

    public static IReadOnlyList<string> Strings(IReadOnlyList<string> src) => Of(src, "");

    private static class Empty<T> { public static readonly IReadOnlyList<T> List = Array.AsReadOnly(new T[0]); }
}

// The entries an answer's "extra" or "avoid" left out, in the answer's order.
public sealed class PolicyDropPayload : IEventPayload
{
    public IReadOnlyList<ExtraDrop> Extra { get; }
    public IReadOnlyList<AvoidDrop> Avoid { get; }
    public PolicyDropPayload(IReadOnlyList<ExtraDrop> extra, IReadOnlyList<AvoidDrop> avoid)
    {
        var e = new ExtraDrop[extra?.Count ?? 0]; for (int i = 0; i < e.Length; i++) e[i] = extra[i];
        var a = new AvoidDrop[avoid?.Count ?? 0]; for (int i = 0; i < a.Length; i++) a[i] = avoid[i];
        Extra = Array.AsReadOnly(e); Avoid = Array.AsReadOnly(a);
    }
}

// A world base action of an answer as it ended: the gate that refused it, the base range reply, where its at was resolved to and
// the change (or why none).
public sealed class PolicyBasePayload : IEventPayload
{
    public BaseGate Gate { get; }
    public BaseAreaReply Area { get; }
    public BaseAtFact At { get; }
    public BaseChange Change { get; }
    public PolicyBasePayload(BaseGate gate = null, BaseAreaReply area = null, BaseAtFact at = null, BaseChange change = null) { Gate = gate; Area = area; At = at; Change = change; }
}

// What a member's "farm_plan": "again" came to.
public sealed class PolicyFarmAskPayload : IEventPayload
{
    public FarmAskReply Reply { get; }
    public PolicyFarmAskPayload(FarmAskReply reply) { Reply = reply; }
}

// Choice preparation failure streak reported once at the threshold: exception type and first mod stack frame.
public sealed class BuildFallbackPayload : IEventPayload
{
    public string ErrorType { get; }
    public string ModFrame { get; }
    public BuildFallbackPayload(string errorType, string modFrame)
    {
        ErrorType = errorType ?? "";
        ModFrame = modFrame ?? "";
    }
}

// Explicit max_count binding rejection carried on PlanState/LimitRejected events.
public sealed class PlanLimitRejectedPayload : IEventPayload
{
    public PlanLimitRejection Rejection { get; }
    public PlanLimitRejectedPayload(PlanLimitRejection rejection) { Rejection = rejection; }
}

// Immutable repeated life execution failure fact carried on ExecutionObserved/General events.
public sealed class LifeRepeatFailurePayload : IEventPayload
{
    public LifeRepeatFailureFact Failure { get; }
    public LifeRepeatFailurePayload(LifeRepeatFailureFact failure)
    {
        Failure = failure ?? new LifeRepeatFailureFact("", "", "", "", "", "", 0, 0, 0);
    }
}

public sealed class GoalBlockedEventPayload : IEventPayload
{
    public GoalBlockedKind Kind { get; }
    public string Text { get; }

    public GoalBlockedEventPayload(GoalBlockedKind kind, string text)
    {
        Kind = kind;
        Text = text ?? "";
    }
}

public enum PlanEventKind
{
    AllDone = 1,
    PauseEnd = 2,
    StepStopPending = 3,
    StepCountChanged = 4,
    StepStopped = 5,
    Dropped = 6,
    Cut = 7,
    LimitRejected = 8
}

public enum OrderEventKind
{
    Changed = 1,
    HoldRefused = 2,
    HostGoalSet = 3
}

public enum PolicyEventKind
{
    ExtraAllInvalid = 1,
    ExtraChanged = 2,
    ExtraDropped = 3,
    AvoidAllInvalid = 4,
    AvoidChanged = 5,
    AvoidDropped = 6,
    BaseGateRefused = 7,
    BaseAreaStop = 8,
    BaseAreaRedo = 9,
    BaseAreaStart = 10,
    BaseUnchanged = 11,
    BaseChanged = 12,
    FarmPlanAsk = 13,
    BasePlanPref = 14,
    RetreatDeathZeroCleared = 15
}

public enum SessionEventKind
{
    HostStopped = 1,
    JoinStarted = 2,
    BuildFallback = 3
}

public enum ExecEventKind
{
    General = 1,
    GoalCondition = 2,
    InstantDone = 3
}

public enum HoldRunningKind
{
    Other = 0,
    Goal = 1,
    Plan = 2
}

public sealed class ExtraGoalEntry
{
    public string ItemId { get; }
    public int Count { get; }
    public bool Filled { get; }

    public ExtraGoalEntry(string itemId, int count, bool filled)
    {
        ItemId = itemId ?? "";
        Count = count;
        Filled = filled;
    }
}

public sealed class AvoidZoneEntry
{
    public string At { get; }
    public int R { get; }
    public string RawWhy { get; }

    public AvoidZoneEntry(string at, int r, string rawWhy)
    {
        At = at ?? "";
        R = r;
        RawWhy = rawWhy ?? "";
    }
}

// Immutable snapshot of structured event subject values; all collection fields are defensively copied at construction.
public sealed class EventSubject
{
    private static readonly IReadOnlyList<int> EmptyInts = Array.AsReadOnly(new int[0]);
    private static readonly IReadOnlyList<ExtraGoalEntry> EmptyExtras = Array.AsReadOnly(new ExtraGoalEntry[0]);
    private static readonly IReadOnlyList<AvoidZoneEntry> EmptyAvoids = Array.AsReadOnly(new AvoidZoneEntry[0]);
    public static readonly EventSubject Empty = new EventSubject();

    public int OrderId { get; }
    public IReadOnlyList<int> OrderIds { get; }
    public string OrderState { get; }
    public string PlaceKey { get; }
    public int PlanAt { get; }
    public int PlanOf { get; }
    public int Count { get; }
    public int OldCount { get; }
    public long Acquired { get; }
    public float Distance { get; }
    public bool Flag { get; }
    public HoldRunningKind RunningKind { get; }
    public StepRefFact StepRef { get; }
    public IReadOnlyList<StepRefFact> StepRefs { get; }
    public int RunningAt { get; }      // plan dropped: the index in StepRefs of the step that ran then (-1: none)
    public string Progress { get; }    // plan dropped: that step's progress then, as the dropped note keeps it (null: not counted)
    public IReadOnlyList<ExtraGoalEntry> ExtraItems { get; }
    public IReadOnlyList<AvoidZoneEntry> AvoidZones { get; }

    public EventSubject(
        int orderId = 0,
        IReadOnlyList<int> orderIds = null,
        string orderState = "",
        string placeKey = "",
        int planAt = 0,
        int planOf = 0,
        int count = 0,
        int oldCount = 0,
        long acquired = 0,
        float distance = 0f,
        bool flag = false,
        HoldRunningKind runningKind = HoldRunningKind.Other,
        StepRefFact stepRef = null,
        IReadOnlyList<StepRefFact> stepRefs = null,
        IReadOnlyList<ExtraGoalEntry> extraItems = null,
        IReadOnlyList<AvoidZoneEntry> avoidZones = null,
        int runningAt = -1,
        string progress = null)
    {
        OrderId = orderId;
        OrderIds = CopyInts(orderIds);
        OrderState = orderState ?? "";
        PlaceKey = placeKey ?? "";
        PlanAt = planAt;
        PlanOf = planOf;
        Count = count;
        OldCount = oldCount;
        Acquired = acquired;
        Distance = distance;
        Flag = flag;
        RunningKind = runningKind;
        StepRef = stepRef ?? StepRefFact.None;
        StepRefs = StepRefFact.Copy(stepRefs);
        RunningAt = runningAt;
        Progress = progress;
        ExtraItems = CopyExtras(extraItems);
        AvoidZones = CopyAvoids(avoidZones);
    }

    private static IReadOnlyList<int> CopyInts(IReadOnlyList<int> src)
    {
        if (src == null || src.Count == 0) return EmptyInts;
        var arr = new int[src.Count];
        for (int i = 0; i < src.Count; i++) arr[i] = src[i];
        return Array.AsReadOnly(arr);
    }

    private static IReadOnlyList<ExtraGoalEntry> CopyExtras(IReadOnlyList<ExtraGoalEntry> src)
    {
        if (src == null || src.Count == 0) return EmptyExtras;
        var arr = new ExtraGoalEntry[src.Count];
        for (int i = 0; i < src.Count; i++) arr[i] = src[i] ?? new ExtraGoalEntry("", 0, false);
        return Array.AsReadOnly(arr);
    }

    private static IReadOnlyList<AvoidZoneEntry> CopyAvoids(IReadOnlyList<AvoidZoneEntry> src)
    {
        if (src == null || src.Count == 0) return EmptyAvoids;
        var arr = new AvoidZoneEntry[src.Count];
        for (int i = 0; i < src.Count; i++) arr[i] = src[i] ?? new AvoidZoneEntry("", 0, "");
        return Array.AsReadOnly(arr);
    }
}

// Immutable event record; EventQueue.Add assigns a monotonic Seq on a frozen copy.
public sealed partial class EventRecord
{
    public long Seq { get; }
    public EventKind Kind { get; }
    public int SubKind { get; }
    public long Unix { get; }
    public int GoalRev { get; }
    public string CauseId { get; }
    public int AnswerReport { get; }
    public StepResult StepResult { get; }
    public string Code { get; }
    public string RawWhy { get; }
    public string ObsText { get; }
    public EventSubject Subject { get; }
    public IEventPayload Payload { get; }
    public long TimelineSeq { get; }
    public long CauseSeq { get; }
    public long ObsSeq { get; }

    public EventRecord(
        EventKind kind,
        long unix = 0,
        int goalRev = 0,
        string causeId = "",
        int answerReport = 0,
        StepResult stepResult = null,
        long seq = 0,
        int subKind = 0,
        string code = "",
        string rawWhy = "",
        string obsText = "",
        EventSubject subject = null,
        IEventPayload payload = null,
        long timelineSeq = 0,
        long causeSeq = 0,
        long obsSeq = 0)
    {
        Seq = seq;
        Kind = kind;
        SubKind = subKind;
        Unix = unix;
        GoalRev = goalRev;
        CauseId = causeId ?? "";
        AnswerReport = answerReport;
        StepResult = stepResult == null ? null : stepResult.Copy();
        Code = code ?? "";
        RawWhy = rawWhy ?? "";
        ObsText = obsText ?? "";
        Subject = subject ?? EventSubject.Empty;
        Payload = payload;
        TimelineSeq = timelineSeq;
        CauseSeq = causeSeq;
        ObsSeq = obsSeq;
    }

    public static EventRecord FromStepResult(StepResult r)
    {
        if (r == null) return new EventRecord(EventKind.StepResult);
        return new EventRecord(
            EventKind.StepResult,
            unix: r.Unix,
            goalRev: r.GoalRev,
            causeId: r.Source ?? "",
            answerReport: r.Answer > 0 ? r.Answer : r.StopAnswerReport,
            stepResult: r,
            timelineSeq: r.TimelineSeq,
            causeSeq: r.CauseSeq);
    }

    public static EventRecord FromOrderChanged(HostOrder o, string why, string wasSource, long unix = 0, int goalRev = 0, long causeSeq = 0, long timelineSeq = 0)
    {
        if (o == null) return null;
        string w = why ?? "";
        return new EventRecord(
            EventKind.OrderState,
            unix: unix,
            goalRev: goalRev,
            causeId: wasSource ?? "",
            answerReport: o.NoteReport > 0 ? o.NoteReport : 0,
            subKind: (int)OrderEventKind.Changed,
            rawWhy: w,
            subject: new EventSubject(
                orderId: o.Id,
                orderState: o.State ?? ""),
            timelineSeq: timelineSeq,
            causeSeq: causeSeq);
    }

    public static EventRecord OrderHoldRefused(
        HostOrder lo,
        int answerReport,
        string why,
        HoldRunningKind runningKind,
        StepRefFact stepRef = null,
        int planAt = 0,
        int planOf = 0,
        long unix = 0,
        int goalRev = 0)
        => new EventRecord(
            EventKind.OrderState,
            unix: unix,
            goalRev: goalRev,
            answerReport: answerReport,
            subKind: (int)OrderEventKind.HoldRefused,
            rawWhy: why ?? "",
            subject: new EventSubject(
                orderId: lo?.Id ?? 0,
                orderState: lo?.State ?? "",
                planAt: planAt,
                planOf: planOf,
                flag: answerReport > 0,
                runningKind: runningKind,
                stepRef: stepRef));

    public static EventRecord OrderHostGoalSet(int orderId, StepRefFact goal, long unix = 0, int goalRev = 0)
        => new EventRecord(
            EventKind.OrderState,
            unix: unix,
            goalRev: goalRev,
            causeId: "host",
            subKind: (int)OrderEventKind.HostGoalSet,
            subject: new EventSubject(orderId: orderId, stepRef: goal));

    public static EventRecord PlanAllDone(int planOf, string causeId, long unix = 0, int goalRev = 0, long causeSeq = 0, long timelineSeq = 0)
        => new EventRecord(
            EventKind.PlanState,
            unix: unix,
            goalRev: goalRev,
            causeId: causeId ?? "",
            subKind: (int)PlanEventKind.AllDone,
            subject: new EventSubject(planOf: planOf),
            timelineSeq: timelineSeq,
            causeSeq: causeSeq);

    public static EventRecord PlanPauseEnd(int planAt, int planOf, StepRefFact nextStep, bool late, string causeId, long unix = 0, int goalRev = 0)
        => new EventRecord(
            EventKind.PlanState,
            unix: unix,
            goalRev: goalRev,
            causeId: causeId ?? "",
            subKind: (int)PlanEventKind.PauseEnd,
            subject: new EventSubject(planAt: planAt, planOf: planOf, stepRef: nextStep, flag: late));

    public static EventRecord PlanStepStopPending(StepRefFact stepRef, string causeId, int answerReport, long unix = 0, int goalRev = 0)
        => new EventRecord(
            EventKind.PlanState,
            unix: unix,
            goalRev: goalRev,
            causeId: causeId ?? "",
            answerReport: answerReport,
            subKind: (int)PlanEventKind.StepStopPending,
            subject: new EventSubject(stepRef: stepRef));

    public static EventRecord PlanStepCountChanged(StepRefFact stepRef, int oldCount, int newCount, long acquired, string causeId, int answerReport, long unix = 0, int goalRev = 0)
        => new EventRecord(
            EventKind.PlanState,
            unix: unix,
            goalRev: goalRev,
            causeId: causeId ?? "",
            answerReport: answerReport,
            subKind: (int)PlanEventKind.StepCountChanged,
            subject: new EventSubject(stepRef: stepRef, oldCount: oldCount, count: newCount, acquired: acquired));

    public static EventRecord PlanStepStopped(StepRefFact stepRef, string causeId, int answerReport, long unix = 0, int goalRev = 0)
        => new EventRecord(
            EventKind.PlanState,
            unix: unix,
            goalRev: goalRev,
            causeId: causeId ?? "",
            answerReport: answerReport,
            subKind: (int)PlanEventKind.StepStopped,
            subject: new EventSubject(stepRef: stepRef));

    // steps: the dropped steps; runningAt, progress: the one of them that ran and its progress then (-1, "": none); hostGoal: the
    // host's goal the answer left out (from host_goal; None otherwise)
    public static EventRecord PlanDropped(string from, IReadOnlyList<StepRefFact> steps, int runningAt, string progress, StepRefFact hostGoal, string causeId, int answerReport, long unix = 0, int goalRev = 0)
        => new EventRecord(
            EventKind.PlanState,
            unix: unix,
            goalRev: goalRev,
            causeId: causeId ?? "",
            answerReport: answerReport,
            subKind: (int)PlanEventKind.Dropped,
            code: from ?? "",
            subject: new EventSubject(stepRef: hostGoal, stepRefs: steps, runningAt: runningAt, progress: progress));

    public static EventRecord PlanCut(int cut, int answerReport, long unix = 0, int goalRev = 0)
        => new EventRecord(
            EventKind.PlanState,
            unix: unix,
            goalRev: goalRev,
            answerReport: answerReport,
            subKind: (int)PlanEventKind.Cut,
            subject: new EventSubject(count: cut));

    public static EventRecord PlanLimitRejected(PlanLimitRejection rejection, int answerReport, long unix = 0, int goalRev = 0)
        => new EventRecord(
            EventKind.PlanState,
            unix: unix,
            goalRev: goalRev,
            answerReport: answerReport,
            subKind: (int)PlanEventKind.LimitRejected,
            payload: rejection == null ? null : new PlanLimitRejectedPayload(rejection));

    public static EventRecord PolicyExtraChanged(IReadOnlyList<ExtraGoal> items, int answerReport, long unix = 0, int goalRev = 0)
    {
        ExtraGoalEntry[] snap = null;
        if (items != null && items.Count > 0)
        {
            snap = new ExtraGoalEntry[items.Count];
            for (int i = 0; i < items.Count; i++)
            {
                var g = items[i];
                snap[i] = g == null ? new ExtraGoalEntry("", 0, false) : new ExtraGoalEntry(g.Item, g.Count, g.Filled);
            }
        }
        return new EventRecord(
            EventKind.PolicyChanged,
            unix: unix,
            goalRev: goalRev,
            answerReport: answerReport,
            subKind: (int)PolicyEventKind.ExtraChanged,
            subject: new EventSubject(extraItems: snap));
    }

    public static EventRecord PolicyAvoidChanged(IReadOnlyList<AvoidZone> zones, int answerReport, long unix = 0, int goalRev = 0)
    {
        AvoidZoneEntry[] snap = null;
        if (zones != null && zones.Count > 0)
        {
            snap = new AvoidZoneEntry[zones.Count];
            for (int i = 0; i < zones.Count; i++)
            {
                var z = zones[i];
                snap[i] = z == null ? new AvoidZoneEntry("", 0, "") : new AvoidZoneEntry(z.At, z.R, z.Why);
            }
        }
        return new EventRecord(
            EventKind.PolicyChanged,
            unix: unix,
            goalRev: goalRev,
            answerReport: answerReport,
            subKind: (int)PolicyEventKind.AvoidChanged,
            subject: new EventSubject(avoidZones: snap));
    }

    public static EventRecord PolicyExtraDropped(bool allInvalid, IReadOnlyList<ExtraDrop> dropped, int answerReport, long unix = 0, int goalRev = 0)
        => new EventRecord(
            EventKind.PolicyChanged,
            unix: unix,
            goalRev: goalRev,
            answerReport: answerReport,
            subKind: (int)(allInvalid ? PolicyEventKind.ExtraAllInvalid : PolicyEventKind.ExtraDropped),
            payload: new PolicyDropPayload(dropped, null));

    public static EventRecord PolicyAvoidDropped(bool allInvalid, IReadOnlyList<AvoidDrop> dropped, int answerReport, long unix = 0, int goalRev = 0)
        => new EventRecord(
            EventKind.PolicyChanged,
            unix: unix,
            goalRev: goalRev,
            answerReport: answerReport,
            subKind: (int)(allInvalid ? PolicyEventKind.AvoidAllInvalid : PolicyEventKind.AvoidDropped),
            payload: new PolicyDropPayload(null, dropped));

    public static EventRecord PolicyBaseGateRefused(BaseGate gate, int answerReport, int orderId = 0, long unix = 0, int goalRev = 0)
        => new EventRecord(
            EventKind.PolicyChanged,
            unix: unix,
            goalRev: goalRev,
            answerReport: answerReport,
            subKind: (int)PolicyEventKind.BaseGateRefused,
            subject: orderId > 0 ? new EventSubject(orderId: orderId) : null,
            payload: new PolicyBasePayload(gate: gate));

    public static EventRecord PolicyBaseArea(PolicyEventKind sub, int orderId, BaseAreaReply reply, int answerReport, long unix = 0, int goalRev = 0)
        => new EventRecord(
            EventKind.PolicyChanged,
            unix: unix,
            goalRev: goalRev,
            answerReport: answerReport,
            subKind: (int)sub,
            subject: new EventSubject(orderId: orderId, flag: reply != null && reply.Changed),
            payload: new PolicyBasePayload(area: reply));

    public static EventRecord PolicyBaseUnchanged(string act, BaseAtFact at, int orderId, BaseChange change, int answerReport, long unix = 0, int goalRev = 0)
        => new EventRecord(
            EventKind.PolicyChanged,
            unix: unix,
            goalRev: goalRev,
            answerReport: answerReport,
            subKind: (int)PolicyEventKind.BaseUnchanged,
            code: act ?? "",
            subject: new EventSubject(orderId: orderId),
            payload: new PolicyBasePayload(at: at, change: change));

    public static EventRecord PolicyBaseChanged(int orderId, BaseChange change, int answerReport, long unix = 0, int goalRev = 0)
        => new EventRecord(
            EventKind.PolicyChanged,
            unix: unix,
            goalRev: goalRev,
            answerReport: answerReport,
            subKind: (int)PolicyEventKind.BaseChanged,
            subject: new EventSubject(orderId: orderId),
            payload: new PolicyBasePayload(change: change));

    public static EventRecord PolicyFarmPlanAsk(FarmAskReply reply, int answerReport, long unix = 0, int goalRev = 0)
        => new EventRecord(
            EventKind.PolicyChanged,
            unix: unix,
            goalRev: goalRev,
            answerReport: answerReport,
            subKind: (int)PolicyEventKind.FarmPlanAsk,
            payload: new PolicyFarmAskPayload(reply));

    public static EventRecord PolicyBasePlanPref(int orderId, string summary, int answerReport, long unix = 0, int goalRev = 0)
        => new EventRecord(
            EventKind.PolicyChanged,
            unix: unix,
            goalRev: goalRev,
            answerReport: answerReport,
            subKind: (int)PolicyEventKind.BasePlanPref,
            rawWhy: summary ?? "",
            subject: orderId > 0 ? new EventSubject(orderId: orderId) : null);

    public static EventRecord PolicyRetreatDeathCleared(string detail, long unix = 0, int goalRev = 0)
        => new EventRecord(
            EventKind.PolicyChanged,
            unix: unix,
            goalRev: goalRev,
            subKind: (int)PolicyEventKind.RetreatDeathZeroCleared,
            rawWhy: detail ?? "");

    public static EventRecord SessionHostStopped(string why, IReadOnlyList<int> closedIds, bool hadPlan, long unix = 0, int goalRev = 0, long timelineSeq = 0)
        => new EventRecord(
            EventKind.SessionFlow,
            unix: unix,
            goalRev: goalRev,
            causeId: "stop",
            subKind: (int)SessionEventKind.HostStopped,
            rawWhy: why ?? "",
            subject: new EventSubject(orderIds: closedIds, flag: hadPlan),
            timelineSeq: timelineSeq);

    public static EventRecord SessionJoinStarted(long unix = 0, int goalRev = 0)
        => new EventRecord(
            EventKind.SessionFlow,
            unix: unix,
            goalRev: goalRev,
            subKind: (int)SessionEventKind.JoinStarted);

    public static EventRecord SessionBuildFallback(int fails, string errorType, string modFrame, long unix = 0, int goalRev = 0)
        => new EventRecord(
            EventKind.SessionFlow,
            unix: unix,
            goalRev: goalRev,
            subKind: (int)SessionEventKind.BuildFallback,
            subject: new EventSubject(count: fails),
            payload: new BuildFallbackPayload(errorType, modFrame));

    public static EventRecord ExecObserved(string obsText, int goalRev, bool isGoalCondition = false, long unix = 0, long obsSeq = 0, long timelineSeq = 0)
        => new EventRecord(
            EventKind.ExecutionObserved,
            unix: unix,
            goalRev: goalRev,
            subKind: (int)(isGoalCondition ? ExecEventKind.GoalCondition : ExecEventKind.General),
            obsText: obsText ?? "",
            timelineSeq: timelineSeq,
            obsSeq: obsSeq);

    public static EventRecord ExecGoalBlocked(GoalBlockedKind kind, string obsText, int goalRev, long unix = 0, long obsSeq = 0, long timelineSeq = 0)
        => new EventRecord(
            EventKind.ExecutionObserved,
            unix: unix,
            goalRev: goalRev,
            subKind: (int)ExecEventKind.General,
            obsText: obsText ?? "",
            payload: new GoalBlockedEventPayload(kind, obsText),
            timelineSeq: timelineSeq,
            obsSeq: obsSeq);

    public static EventRecord ExecLifeRepeat(LifeRepeatFailureFact failure, long unix = 0)
        => new EventRecord(
            EventKind.ExecutionObserved,
            unix: unix,
            goalRev: failure?.GoalRev ?? 0,
            subKind: (int)ExecEventKind.General,
            obsText: "",
            payload: new LifeRepeatFailurePayload(failure));

    public static EventRecord ExecInstantDone(string placeKey, float distance, long unix = 0, int goalRev = 0)
        => new EventRecord(
            EventKind.ExecutionObserved,
            unix: unix,
            goalRev: goalRev,
            subKind: (int)ExecEventKind.InstantDone,
            subject: new EventSubject(placeKey: placeKey ?? "", distance: distance));

    public EventRecord WithReplanContext(string causeId, bool aboutGoal)
        => new EventRecord(Kind, Unix, GoalRev, string.IsNullOrEmpty(CauseId) ? (causeId ?? "") : CauseId, AnswerReport, StepResult, Seq, SubKind, Code, RawWhy, ObsText, new EventSubject(count: Subject.Count, flag: aboutGoal), Payload, TimelineSeq, CauseSeq, ObsSeq);

    public EventRecord Copy()
        => new EventRecord(Kind, Unix, GoalRev, CauseId, AnswerReport, StepResult, Seq, SubKind, Code, RawWhy, ObsText, Subject, Payload, TimelineSeq, CauseSeq, ObsSeq);

    public EventRecord CopyForReport(ReportFailRefSnapshot failRefs)
    {
        if (failRefs == null || Kind != EventKind.StepResult || StepResult == null) return Copy();
        var resolved = StepResult.ResolveForReport(StepResult, failRefs);
        return new EventRecord(Kind, Unix, GoalRev, CauseId, AnswerReport, resolved, Seq, SubKind, Code, RawWhy, ObsText, Subject, Payload, TimelineSeq, CauseSeq, ObsSeq);
    }

    public EventRecord WithSeq(long seq)
        => new EventRecord(Kind, Unix, GoalRev, CauseId, AnswerReport, StepResult, seq, SubKind, Code, RawWhy, ObsText, Subject, Payload, TimelineSeq, CauseSeq, ObsSeq);

    public EventRecord WithTiming(long unix, int goalRev)
        => new EventRecord(Kind, unix, goalRev, CauseId, AnswerReport, StepResult, Seq, SubKind, Code, RawWhy, ObsText, Subject, Payload, TimelineSeq, CauseSeq, ObsSeq);

    public EventRecord WithTiming(long unix, int goalRev, long timelineSeq)
        => new EventRecord(Kind, unix, goalRev, CauseId, AnswerReport, StepResult, Seq, SubKind, Code, RawWhy, ObsText, Subject, Payload, timelineSeq, CauseSeq, ObsSeq);
}

// Per-member Pending / InFlight event queue with monotonic Seq (every Add appends a distinct record).
public sealed class EventQueue
{
    private long _seq;
    private long _inFlightMaxSeq;
    private readonly List<EventRecord> _pending = new List<EventRecord>();
    private readonly List<EventRecord> _inFlight = new List<EventRecord>();

    public long LastSeq => _seq;
    public long LatestResultSeq { get; private set; }
    public int PendingCount => _pending.Count;
    public int InFlightCount => _inFlight.Count;
    public bool HasInFlight => _inFlight.Count > 0;

    public long Add(EventRecord draft)
    {
        if (draft == null) return 0;
        long seq = ++_seq;
        var rec = draft.WithSeq(seq);
        _pending.Add(rec);
        if (rec.Kind == EventKind.StepResult) LatestResultSeq = seq;
        return seq;
    }

    // Removes matching records from both Pending and InFlight recovery lists.
    // Never lowers _inFlightMaxSeq so Answered() still advances LastAnsweredEventSeq.
    public int RemovePendingAndInFlight(Predicate<EventRecord> match)
    {
        if (match == null) return 0;
        return _pending.RemoveAll(match) + _inFlight.RemoveAll(match);
    }

    public IReadOnlyList<EventRecord> Take()
    {
        if (_inFlight.Count > 0 || _inFlightMaxSeq > 0) Lost();
        if (_pending.Count == 0)
        {
            _inFlightMaxSeq = 0;
            return Array.AsReadOnly(new EventRecord[0]);
        }
        _inFlight.AddRange(_pending);
        _pending.Clear();
        long maxSeq = 0;
        var snap = new EventRecord[_inFlight.Count];
        for (int i = 0; i < _inFlight.Count; i++)
        {
            if (_inFlight[i].Seq > maxSeq) maxSeq = _inFlight[i].Seq;
            snap[i] = _inFlight[i].Copy();
        }
        _inFlightMaxSeq = maxSeq;
        return Array.AsReadOnly(snap);
    }

    // Returns the max Seq of the taken in-flight batch even if all items were removed while in flight.
    public long Answered()
    {
        long max = _inFlightMaxSeq;
        _inFlight.Clear();
        _inFlightMaxSeq = 0;
        return max;
    }

    // Merges remaining InFlight records back in front of Pending in ascending Seq order.
    public void Lost()
    {
        if (_inFlight.Count > 0)
        {
            if (_pending.Count == 0)
            {
                _pending.AddRange(_inFlight);
            }
            else
            {
                var merged = new List<EventRecord>(_inFlight.Count + _pending.Count);
                merged.AddRange(_inFlight);
                merged.AddRange(_pending);
                merged.Sort((a, b) => a.Seq.CompareTo(b.Seq));
                _pending.Clear();
                _pending.AddRange(merged);
            }
            _inFlight.Clear();
        }
        _inFlightMaxSeq = 0;
    }

    public void Clear(bool resetSeq = false)
    {
        _pending.Clear();
        _inFlight.Clear();
        _inFlightMaxSeq = 0;
        LatestResultSeq = 0;
        if (resetSeq) _seq = 0;
    }

    public void ClearPending()
    {
        _pending.Clear();
    }

    public void CollectFailTokens(HashSet<long> dst)
    {
        if (dst == null) return;
        for (int i = 0; i < _pending.Count; i++)
        {
            long t = _pending[i]?.StepResult?.FailToken ?? 0;
            if (t > 0) dst.Add(t);
        }
        for (int i = 0; i < _inFlight.Count; i++)
        {
            long t = _inFlight[i]?.StepResult?.FailToken ?? 0;
            if (t > 0) dst.Add(t);
        }
    }
}

public sealed class ReportEventsFacts
{
    public IReadOnlyList<EventRecord> Events { get; }
    public long LatestResultEventSeq { get; }
    public int LastDecisionReport { get; }
    public ReportFailuresFacts Failures { get; }

    public ReportEventsFacts(IReadOnlyList<EventRecord> events, long latestResultEventSeq, int lastDecisionReport)
        : this(events, latestResultEventSeq, lastDecisionReport, null)
    {
    }

    public ReportEventsFacts(IReadOnlyList<EventRecord> events, long latestResultEventSeq, int lastDecisionReport, ReportFailuresFacts failures, ReportFailRefSnapshot failRefs = null)
    {
        if (events == null || events.Count == 0)
        {
            Events = Array.AsReadOnly(new EventRecord[0]);
        }
        else
        {
            var copy = new EventRecord[events.Count];
            for (int i = 0; i < events.Count; i++) copy[i] = events[i]?.CopyForReport(failRefs);
            Events = Array.AsReadOnly(copy);
        }
        LatestResultEventSeq = latestResultEventSeq;
        LastDecisionReport = lastDecisionReport;
        Failures = failures ?? ReportFailuresFacts.Empty;
    }
}

// Immutable chat line snapshot holding raw speaker/recipient IDs (display formatting happens only in AIReportEvents).
public sealed class ChatLineSnapshot
{
    public int Seq { get; }
    public float At { get; }
    public long Unix { get; }
    public string FromId { get; }
    public string From { get; }
    public bool FromReal { get; }
    public IReadOnlyList<string> ToIds { get; }
    public bool ToAll { get; }
    public bool IsHost { get; }
    public bool IsMe { get; }
    public bool ToMe { get; }
    public bool IsNew { get; }
    public string Text { get; }
    public long TimelineSeq { get; }

    public ChatLineSnapshot(
        int seq,
        float at,
        long unix,
        string fromId,
        string from,
        IReadOnlyList<string> toIds,
        bool toAll,
        bool isHost,
        bool isMe,
        bool toMe,
        bool isNew,
        string text,
        bool? fromReal = null,
        long timelineSeq = 0)
    {
        Seq = seq;
        At = at;
        Unix = unix;
        FromId = fromId ?? "";
        From = from ?? "";
        FromReal = fromReal ?? (!string.IsNullOrEmpty(From) && (!isHost || From != AIChatLog.HostFallbackName));
        if (toIds == null || toIds.Count == 0)
        {
            ToIds = Array.AsReadOnly(new string[0]);
        }
        else
        {
            var copy = new string[toIds.Count];
            for (int i = 0; i < toIds.Count; i++) copy[i] = toIds[i];
            ToIds = Array.AsReadOnly(copy);
        }
        ToAll = toAll;
        IsHost = isHost;
        IsMe = isMe;
        ToMe = toMe;
        IsNew = isNew;
        Text = text ?? "";
        TimelineSeq = timelineSeq;
    }
}

public sealed class ReportChatFacts
{
    public IReadOnlyList<ChatLineSnapshot> Lines { get; }
    public int More { get; }
    public int MaxSeq { get; }
    public float NowT { get; }
    public int SeenSeq { get; }

    public ReportChatFacts(IReadOnlyList<ChatLineSnapshot> lines, int more, int maxSeq, float nowT, int seenSeq = 0)
    {
        if (lines == null || lines.Count == 0)
        {
            Lines = Array.AsReadOnly(new ChatLineSnapshot[0]);
        }
        else
        {
            var copy = new ChatLineSnapshot[lines.Count];
            for (int i = 0; i < lines.Count; i++) copy[i] = lines[i];
            Lines = Array.AsReadOnly(copy);
        }
        More = more;
        MaxSeq = maxSeq;
        NowT = nowT;
        SeenSeq = seenSeq;
    }
}

public static partial class AIReportEvents
{
    public const int SideV = 2;

    private static List<EventRecord> NonNullEvents(ReportEventsFacts f)
    {
        var list = new List<EventRecord>();
        if (f == null || f.Events == null) return list;
        for (int i = 0; i < f.Events.Count; i++)
        {
            var ev = f.Events[i];
            if (ev != null) list.Add(ev);
        }
        return list;
    }

    private static List<ChatLineSnapshot> NonNullChatLines(ReportChatFacts f)
    {
        var list = new List<ChatLineSnapshot>();
        if (f == null || f.Lines == null) return list;
        for (int i = 0; i < f.Lines.Count; i++)
        {
            var l = f.Lines[i];
            if (l != null) list.Add(l);
        }
        return list;
    }

    public static string RenderEvent(EventRecord ev, long latestResultEventSeq, int lastDecisionReport)
    {
        if (ev == null) return "";
        var s = ev.Subject ?? EventSubject.Empty;
        switch (ev.Kind)
        {
            case EventKind.StepResult:
                return AIStepResult.EventLine(ev.StepResult, latestResultEventSeq > 0 && ev.Seq != latestResultEventSeq);
            case EventKind.PlanState:
                return RenderPlanState(ev, s);
            case EventKind.OrderState:
                return RenderOrderState(ev, s);
            case EventKind.PolicyChanged:
                return RenderPolicyChanged(ev, s);
            case EventKind.SessionFlow:
                return RenderSessionFlow(ev, s);
            case EventKind.ExecutionObserved:
                return RenderExecutionObserved(ev, s);
            case EventKind.ReplanRequest:
                return AIReportEventsReplan.Render(ev, s);
            case EventKind.StorageEvent:
                return RenderStorageEvent(ev);
            case EventKind.CraftSmeltEvent:
                return RenderCraftSmeltEvent(ev);
            case EventKind.BaseWorldEvent:
                return RenderBaseWorldEvent(ev);
            case EventKind.CombatEvent:
                return RenderCombatEvent(ev);
            case EventKind.ShareClaimEvent:
                return RenderShareClaimEvent(ev);
            default:
                return "";
        }
    }

    private static string IdText(int orderId) => orderId > 0 ? orderId.ToString(CultureInfo.InvariantCulture) : "";

    private static string RenderPlanState(EventRecord ev, EventSubject s)
    {
        switch ((PlanEventKind)ev.SubKind)
        {
            case PlanEventKind.AllDone:
                return $"계획 {s.PlanOf}단계를 모두 끝냄";
            case PlanEventKind.PauseEnd:
                return $"계획 {s.PlanAt}/{s.PlanOf}단계 뒤 기다림 끝: 다음 단계 '{s.StepRef.Text}' 시작{(s.Flag ? "(답이 오지 않음)" : "")}";
            case PlanEventKind.StepStopPending:
                return $"위쪽 LLM의 단계 끝냄은 근접전이 끝나면 적용: {s.StepRef.Text}";
            case PlanEventKind.StepCountChanged:
                return $"위쪽 LLM이 단계 수량을 바꿈: {s.OldCount} → {s.Count} ({s.StepRef.Text}, 확보 {s.Acquired})";
            case PlanEventKind.StepStopped:
                return $"위쪽 LLM이 단계를 끝냄: {s.StepRef.Text}";
            case PlanEventKind.Dropped:
                return AIPlanDropped.EventText(ev.Code, AIPlanDropped.StepTexts(s.StepRefs, s.RunningAt, s.Progress), s.StepRef.IsNone ? null : s.StepRef.Text) ?? "";
            case PlanEventKind.Cut:
                return $"계획을 {s.Count}단계까지만 받음(그 뒤 단계는 last_answer_rejected)";
            case PlanEventKind.LimitRejected:
                return PlanLimitRejection.NoteText((ev.Payload as PlanLimitRejectedPayload)?.Rejection);
            default:
                return "";
        }
    }

    private static string RenderOrderState(EventRecord ev, EventSubject s)
    {
        switch ((OrderEventKind)ev.SubKind)
        {
            case OrderEventKind.Changed:
                return $"호스트 지시 #{IdText(s.OrderId)}을 {s.OrderState}({ev.RawWhy})";
            case OrderEventKind.HoldRefused:
            {
                string id = IdText(s.OrderId);
                string running = s.RunningKind == HoldRunningKind.Goal ? $"'{s.StepRef.Text}'"
                    : s.RunningKind == HoldRunningKind.Plan ? $"계획 {s.PlanAt}/{s.PlanOf}단계"
                    : "하던 일";
                return $"호스트 부탁 #{id}을(를) 지금 하지 않음({s.OrderState}, hold: {ev.RawWhy}). 하던 {running}은(는) 그대로 계속함";
            }
            case OrderEventKind.HostGoalSet:
                return $"호스트가 목표를 줌({s.StepRef.Text})";
            default:
                return "";
        }
    }

    private static string RenderPolicyChanged(EventRecord ev, EventSubject s)
    {
        switch ((PolicyEventKind)ev.SubKind)
        {
            case PolicyEventKind.ExtraAllInvalid:
                return "보조 목표 변경 안 함(모든 항목 잘못됨): " + AIExtraGoalList.DropText((ev.Payload as PolicyDropPayload)?.Extra);
            case PolicyEventKind.ExtraChanged:
            {
                if (s.ExtraItems.Count == 0) return "보조 목표: 없음";
                var parts = new string[s.ExtraItems.Count];
                for (int i = 0; i < s.ExtraItems.Count; i++)
                {
                    var x = s.ExtraItems[i];
                    parts[i] = $"{x.ItemId} {x.Count}{(x.Filled ? "(채움)" : "")}";
                }
                return "보조 목표: " + string.Join(", ", parts);
            }
            case PolicyEventKind.ExtraDropped:
                return "보조 목표에서 뺀 항목: " + AIExtraGoalList.DropText((ev.Payload as PolicyDropPayload)?.Extra);
            case PolicyEventKind.AvoidAllInvalid:
                return "피할 곳 변경 안 함(모든 항목 잘못됨): " + AIAvoidList.DropText((ev.Payload as PolicyDropPayload)?.Avoid);
            case PolicyEventKind.AvoidChanged:
            {
                if (s.AvoidZones.Count == 0) return "피할 곳: 없음";
                var parts = new string[s.AvoidZones.Count];
                for (int i = 0; i < s.AvoidZones.Count; i++)
                {
                    var z = s.AvoidZones[i];
                    parts[i] = $"{z.At} r{z.R}{(z.RawWhy == "" ? "" : " (" + z.RawWhy + ")")}";
                }
                return "피할 곳: " + string.Join(", ", parts);
            }
            case PolicyEventKind.AvoidDropped:
                return "피할 곳에서 뺀 항목: " + AIAvoidList.DropText((ev.Payload as PolicyDropPayload)?.Avoid);
            case PolicyEventKind.BaseGateRefused:
                return "기지 안 바꿈: " + (AIWorldBaseRules.GateText((ev.Payload as PolicyBasePayload)?.Gate) ?? "");
            case PolicyEventKind.BaseAreaStop:
                return s.Flag ? $"기지 범위 인식 멈춤(호스트 지시 #{IdText(s.OrderId)})" : "기지 범위 인식 멈춤 안 바뀜: " + AreaLine(ev);
            case PolicyEventKind.BaseAreaRedo:
                return s.Flag ? $"기지 범위 다시 봄(호스트 지시 #{IdText(s.OrderId)})" : "기지 범위 다시 보기 안 함: " + AreaLine(ev);
            case PolicyEventKind.BaseAreaStart:
                return s.Flag ? $"기지 범위 인식 다시 켬(호스트 지시 #{IdText(s.OrderId)})" : "기지 범위 인식 켜기 안 바뀜: " + AreaLine(ev);
            case PolicyEventKind.BaseUnchanged:
            {
                var b = ev.Payload as PolicyBasePayload;
                return $"기지 그대로({ev.Code}, {AIWorldBaseRules.AtText(b?.At)}): {AIWorldBaseRules.KeepText(b?.Change) ?? ""}";
            }
            case PolicyEventKind.BaseChanged:
            {
                var c = (ev.Payload as PolicyBasePayload)?.Change;
                return $"기지 바꿈(호스트 지시 #{IdText(s.OrderId)}): {AIWorldBaseRules.DoneText(c) ?? ""} — {AIWorldBaseRules.BasesText(c?.After)}";
            }
            case PolicyEventKind.FarmPlanAsk:
            {
                var r = (ev.Payload as PolicyFarmAskPayload)?.Reply;
                return r == null ? "" : BasePlanFarmWords.AskText(r);
            }
            case PolicyEventKind.BasePlanPref:
                return s.OrderId > 0
                    ? $"기지·밭 설계 선호 반영(호스트 지시 #{IdText(s.OrderId)}): {ev.RawWhy}"
                    : $"기지·밭 설계 선호 반영: {ev.RawWhy}";
            case PolicyEventKind.RetreatDeathZeroCleared:
                return string.IsNullOrEmpty(ev.RawWhy)
                    ? "쓰러짐으로 심층 도주 끔 설정 자동 해제(기본값 복귀)"
                    : $"쓰러짐으로 심층 도주 끔 설정 자동 해제: {ev.RawWhy}";
            default:
                return "";
        }
    }

    private static string AreaLine(EventRecord ev) => AIBaseAreaStop.ReplyFirstLine((ev.Payload as PolicyBasePayload)?.Area);

    private static string RenderSessionFlow(EventRecord ev, EventSubject s)
    {
        switch ((SessionEventKind)ev.SubKind)
        {
            case SessionEventKind.HostStopped:
                return AIPlanStop.EventText(ev.RawWhy, s.OrderIds, s.Flag) ?? $"호스트가 멈춤({ev.RawWhy})";
            case SessionEventKind.JoinStarted:
                return AIJoinStart.Event;
            case SessionEventKind.BuildFallback:
            {
                var p = ev.Payload as BuildFallbackPayload;
                return AIBuildFallback.Event(s.Count, p?.ErrorType, p?.ModFrame);
            }
            default:
                return "";
        }
    }

    private static string RenderExecutionObserved(EventRecord ev, EventSubject s)
    {
        switch ((ExecEventKind)ev.SubKind)
        {
            case ExecEventKind.General:
                if (ev.Payload is LifeRepeatFailurePayload life)
                    return $"실행 관측({AILifeWords.RepeatFailureText(life.Failure)})";
                if (ev.Payload is GoalBlockedEventPayload gbp)
                    return $"실행 관측({gbp.Text})";
                return $"실행 관측({ev.ObsText})";
            case ExecEventKind.GoalCondition:
                return $"실행 관측({AIPlanRules.GoalObservedHead}{ev.ObsText})";
            case ExecEventKind.InstantDone:
                return InstantDoneMemory.Fact(s.PlaceKey, s.Distance);
            default:
                return "";
        }
    }

    public static string ChatJson(ReportChatFacts f, Func<string, string> nameOf, Func<string, string> esc)
    {
        var sb = new StringBuilder("[");
        var lines = NonNullChatLines(f);
        for (int i = 0; i < lines.Count; i++)
        {
            var l = lines[i];
            if (i > 0) sb.Append(',');
            string to;
            if (l.ToAll)
            {
                to = "모두";
            }
            else if (l.ToIds == null || l.ToIds.Count == 0)
            {
                to = "";
            }
            else
            {
                var names = new string[l.ToIds.Count];
                for (int j = 0; j < l.ToIds.Count; j++)
                    names[j] = nameOf != null ? nameOf(l.ToIds[j]) : l.ToIds[j];
                to = string.Join(",", names);
            }
            string fromShown = l.IsMe ? l.From + "(나)" : l.From;
            sb.Append("{\"from\":\"").Append(esc != null ? esc(fromShown) : fromShown).Append('"');
            if (to.Length > 0) sb.Append(",\"to\":\"").Append(esc != null ? esc(to) : to).Append('"');
            if (l.ToMe && !l.IsMe && l.IsHost) sb.Append(",\"to_me\":true");
            sb.Append(",\"ago_s\":").Append(Math.Max(0, (int)(f.NowT - l.At)));
            if (l.IsNew) sb.Append(",\"new\":true");
            sb.Append(",\"text\":\"").Append(esc != null ? esc(l.Text) : l.Text).Append('"');
            if (l.IsHost) sb.Append(",\"host\":true");
            sb.Append('}');
        }
        sb.Append(']');
        return sb.ToString();
    }

    // Pure predicate: whether a GoalCondition observation matches a settled step result's What or Basis exactly.
    public static bool GoalConditionMatchesResult(EventRecord ev, StepResult r)
        => ev != null && r != null
        && ev.Kind == EventKind.ExecutionObserved
        && ev.SubKind == (int)ExecEventKind.GoalCondition
        && !string.IsNullOrEmpty(ev.ObsText)
        && ((!string.IsNullOrEmpty(r.What) && ev.ObsText == r.What)
            || (!string.IsNullOrEmpty(r.Basis) && ev.ObsText == r.Basis));

    // body.events_facts v2 side value beside the report (chat-only); {"v":0} when both snapshots are null.
    public static string BridgeJson(ReportEventsFacts ef, ReportChatFacts cf, Func<string, string> esc)
    {
        if (ef == null && cf == null) return "{\"v\":0}";
        string N(int n) => n.ToString(CultureInfo.InvariantCulture);
        string B(bool b) => b ? "true" : "false";
        string S(string s) => "\"" + (esc != null ? esc(s ?? "") : (s ?? "")) + "\"";
        var chat = NonNullChatLines(cf);
        var sb = new StringBuilder();
        sb.Append("{\"v\":").Append(N(SideV)).Append(",\"chat\":[");
        for (int i = 0; i < chat.Count; i++)
        {
            var l = chat[i];
            if (i > 0) sb.Append(',');
            bool toMe = l.ToMe && !l.IsMe && l.IsHost;
            sb.Append($"{{\"id\":{N(l.Seq)},\"from\":{S(l.From)},\"from_real\":{B(l.FromReal)},\"host\":{B(l.IsHost)},\"is_me\":{B(l.IsMe)},\"to_me\":{B(toMe)},\"text\":{S(l.Text)}}}");
        }
        sb.Append("]}");
        return sb.ToString();
    }
}
