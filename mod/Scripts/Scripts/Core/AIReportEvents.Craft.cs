// AIReportEvents.Craft — immutable craft, smelt, material prep, take-carry, overlap, and station-intent event
// payloads, factories, and pure renderers. Unity-free (LangVersion 8.0).
using System;
using System.Collections.Generic;

public enum CraftSmeltEventKind
{
    CraftK1PutBack = 1,
    CraftK1MovedAhead = 2,
    CraftK3StartGather = 3,
    CraftK3GatherEnded = 4,
    CraftK3Credited = 5,
    SmeltWaitInfo = 6,
    SmeltAllCredited = 7,
    MaterialsInserted = 8,
    MaterialsNoRoute = 9,
    MaterialsCoveredRest = 10,
    MaterialsCoveredPass = 11,
    SmeltTakeEmpty = 12,
    SharePickupInserted = 13,
    SmeltDefer = 14,
    SmeltOverlapLimit = 15,
    SmeltOverlapAtTake = 16,
    SmeltOverlapAdjusted = 17,
    SmeltOverlapAfterSet = 18,
    StationIntentTaken = 19,
    SharePickupShort = 20,
    SmeltShareDepositLeft = 21
}

public enum K1PutBackKind
{
    CannotStart = 1,
    BudgetExceeded = 2,
    StepEnded = 3
}

public sealed class CraftK1PutBackPayload : IEventPayload
{
    public StepRefFact StepRef { get; }
    public K1PutBackKind Kind { get; }
    public double ElapsedSec { get; }
    public double LeftAtStartSec { get; }
    public string Trigger { get; }
    public string Detail { get; }
    public bool Orphaned { get; }
    public bool ByBudget => Kind == K1PutBackKind.BudgetExceeded;

    public CraftK1PutBackPayload(
        StepRefFact stepRef,
        K1PutBackKind kind,
        double elapsedSec = 0d,
        double leftAtStartSec = 0d,
        string trigger = "",
        string detail = "",
        bool orphaned = false)
    {
        StepRef = stepRef ?? StepRefFact.None;
        Kind = kind;
        ElapsedSec = elapsedSec;
        LeftAtStartSec = leftAtStartSec;
        Trigger = trigger ?? "";
        Detail = detail ?? "";
        Orphaned = orphaned;
    }

    public static string RenderFullWhy(CraftK1PutBackPayload p)
    {
        if (p == null) return "";
        switch (p.Kind)
        {
            case K1PutBackKind.CannotStart:
                return "시작할 수 없음 — " + p.Detail;
            case K1PutBackKind.BudgetExceeded:
                return $"{p.ElapsedSec:F0}초째 진행 중(시작 때 남은 가공 {p.LeftAtStartSec:F0}초)";
            case K1PutBackKind.StepEnded:
                return p.Orphaned ? p.Detail : $"{p.Trigger}: {p.Detail}";
            default:
                return p.Detail;
        }
    }

    public static string RenderEventLine(CraftK1PutBackPayload p)
        => p == null ? "" : $"먼저 하던 뒤 단계 '{p.StepRef.Text}'가 {(p.ByBudget ? "오래 걸려" : "막혀")}({AIJoinEnd.Cut(RenderFullWhy(p), 60)}) 원래 차례로 되돌리고 꺼내기로 돌아옴";

    public string FormatFullWhy() => RenderFullWhy(this);

    public string FormatEventLine() => RenderEventLine(this);
}

public sealed class CraftK1MovedAheadPayload : IEventPayload
{
    public int SmeltLeftSec { get; }
    public StepRefFact StepRef { get; }

    public CraftK1MovedAheadPayload(int smeltLeftSec, StepRefFact stepRef)
    {
        SmeltLeftSec = smeltLeftSec;
        StepRef = stepRef ?? StepRefFact.None;
    }
}

public sealed class CraftK3StartGatherPayload : IEventPayload
{
    public int StepNo { get; }
    public int PlanCount { get; }
    public StepRefFact StepRef { get; }
    public string RawItem { get; }
    public int RawNeed { get; }
    public bool IsSeen { get; }
    public int X { get; }
    public int Y { get; }
    public int MaxSec { get; }

    public CraftK3StartGatherPayload(
        int stepNo,
        int planCount,
        StepRefFact stepRef,
        string rawItem,
        int rawNeed,
        bool isSeen,
        int x,
        int y,
        int maxSec)
    {
        StepNo = stepNo;
        PlanCount = planCount;
        StepRef = stepRef ?? StepRefFact.None;
        RawItem = rawItem ?? "";
        RawNeed = rawNeed;
        IsSeen = isSeen;
        X = x;
        Y = y;
        MaxSec = maxSec;
    }
}

public sealed class CraftK3GatherEndedPayload : IEventPayload
{
    public StepRefFact StepRef { get; }
    public bool Done { get; }

    public CraftK3GatherEndedPayload(StepRefFact stepRef, bool done)
    {
        StepRef = stepRef ?? StepRefFact.None;
        Done = done;
    }
}

public sealed class CraftK3CreditedPayload : IEventPayload
{
    private static readonly IReadOnlyList<K3CreditEntry> EmptyEntries = Array.AsReadOnly(new K3CreditEntry[0]);

    public IReadOnlyList<K3CreditEntry> Entries { get; }

    public CraftK3CreditedPayload(IReadOnlyList<K3CreditEntry> entries)
    {
        if (entries == null || entries.Count == 0)
        {
            Entries = EmptyEntries;
        }
        else
        {
            var arr = new K3CreditEntry[entries.Count];
            for (int i = 0; i < entries.Count; i++)
            {
                var e = entries[i];
                arr[i] = e == null
                    ? new K3CreditEntry(K3CreditKind.GatherSkip, StepRefFact.None, StepRefFact.None, "", 0, "", false)
                    : new K3CreditEntry(e.Kind, e.StepRef, e.ReducedStepRef, e.Item, e.Count, e.Station, e.ViaInflight);
            }
            Entries = Array.AsReadOnly(arr);
        }
    }
}

public sealed class SmeltWaitInfoPayload : IEventPayload
{
    private static readonly IReadOnlyList<SmeltWaitCanDoItem> EmptyCanDo = Array.AsReadOnly(new SmeltWaitCanDoItem[0]);

    public int TakeIndex { get; }
    public string Output { get; }
    public float WaitSec { get; }
    public int Count { get; }
    public float PerSec { get; }
    public int BagOut { get; }
    public bool CanDoReadOk { get; }
    public IReadOnlyList<SmeltWaitCanDoItem> CanDo { get; }

    public SmeltWaitInfoPayload(
        int takeIndex,
        string output,
        float waitSec,
        int count,
        float perSec,
        int bagOut,
        bool canDoReadOk,
        IReadOnlyList<SmeltWaitCanDoItem> canDo)
    {
        TakeIndex = takeIndex;
        Output = output ?? "";
        WaitSec = waitSec;
        Count = count;
        PerSec = perSec;
        BagOut = bagOut;
        CanDoReadOk = canDoReadOk;
        if (canDo == null || canDo.Count == 0)
        {
            CanDo = EmptyCanDo;
        }
        else
        {
            var arr = new SmeltWaitCanDoItem[canDo.Count];
            for (int i = 0; i < canDo.Count; i++)
            {
                var c = canDo[i];
                arr[i] = c == null
                    ? new SmeltWaitCanDoItem("", "", 1, null)
                    : new SmeltWaitCanDoItem(c.Do, c.Item, c.Count, c.Costs);
            }
            CanDo = Array.AsReadOnly(arr);
        }
    }
}

public sealed class MaterialsInsertedPayload : IEventPayload
{
    public IReadOnlyList<StepRefFact> StepRefs { get; }
    public IReadOnlyList<PlanInsertWhy> Whys { get; }

    public MaterialsInsertedPayload(IReadOnlyList<StepRefFact> stepRefs, IReadOnlyList<PlanInsertWhy> whys)
    {
        StepRefs = StepRefFact.Copy(stepRefs);
        Whys = EventLists.Of(whys, PlanInsertWhy.Empty);
    }
}

public sealed class MaterialsNoRoutePayload : IEventPayload
{
    public bool InC5 { get; }
    public IReadOnlyList<PlanNoWayChest> Entries { get; }
    public StepRefFact StepRef { get; }

    public MaterialsNoRoutePayload(bool inC5, IReadOnlyList<PlanNoWayChest> entries, StepRefFact stepRef = null)
    {
        InC5 = inC5;
        StepRef = stepRef ?? StepRefFact.None;
        Entries = EventLists.Of(entries, null);
    }
}

public sealed class MaterialsCoveredRestPayload : IEventPayload
{
    public int StepNo { get; }
    public int PlanCount { get; }
    public StepRefFact StepRef { get; }
    public int Covered { get; }
    public int RestCount { get; }

    public MaterialsCoveredRestPayload(int stepNo, int planCount, StepRefFact stepRef, int covered, int restCount)
    {
        StepNo = stepNo;
        PlanCount = planCount;
        StepRef = stepRef ?? StepRefFact.None;
        Covered = covered;
        RestCount = restCount;
    }
}

public sealed class MaterialsCoveredPassPayload : IEventPayload
{
    public int StepNo { get; }
    public int PlanCount { get; }
    public StepRefFact StepRef { get; }
    public string Item { get; }
    public int Covered { get; }
    public int BagTotal { get; }

    public MaterialsCoveredPassPayload(int stepNo, int planCount, StepRefFact stepRef, string item, int covered, int bagTotal)
    {
        StepNo = stepNo;
        PlanCount = planCount;
        StepRef = stepRef ?? StepRefFact.None;
        Item = item ?? "";
        Covered = covered;
        BagTotal = bagTotal;
    }
}

public sealed class SmeltTakeEmptyPayload : IEventPayload
{
    public StepRefFact StepRef { get; }
    public bool HasInserted { get; }
    public IReadOnlyList<StepRefFact> InsertedSteps { get; }
    public IReadOnlyList<PlanInsertWhy> Whys { get; }

    public SmeltTakeEmptyPayload(StepRefFact stepRef, bool hasInserted, IReadOnlyList<StepRefFact> insertedSteps, IReadOnlyList<PlanInsertWhy> whys)
    {
        StepRef = stepRef ?? StepRefFact.None;
        HasInserted = hasInserted;
        InsertedSteps = StepRefFact.Copy(insertedSteps);
        Whys = EventLists.Of(whys, PlanInsertWhy.Empty);
    }
}

public sealed class SharePickupInsertedPayload : IEventPayload
{
    public string Station { get; }
    public string Output { get; }
    public IReadOnlyList<StepRefFact> StepRefs { get; }

    public SharePickupInsertedPayload(string station, string output, IReadOnlyList<StepRefFact> stepRefs)
    {
        Station = station ?? "";
        Output = output ?? "";
        StepRefs = StepRefFact.Copy(stepRefs);
    }
}

public sealed class SmeltDeferPayload : IEventPayload
{
    private static readonly IReadOnlyList<(string Member, int Count)> EmptyAhead = Array.AsReadOnly(new (string, int)[0]);

    public string Station { get; }
    public string Output { get; }
    public float LeftSec { get; }
    public SmeltDeferWhyKind WhyKind { get; }
    public IReadOnlyList<StepRefFact> UserSteps { get; }
    public IReadOnlyList<StepRefFact> DeferredSteps { get; }
    public bool BackKnown { get; }
    public float BackSec { get; }
    public IReadOnlyList<(string Member, int Count)> Ahead { get; }

    public SmeltDeferPayload(
        string station,
        string output,
        float leftSec,
        SmeltDeferWhyKind whyKind,
        IReadOnlyList<StepRefFact> userSteps,
        IReadOnlyList<StepRefFact> deferredSteps,
        bool backKnown,
        float backSec,
        IReadOnlyList<(string Member, int Count)> ahead)
    {
        Station = station ?? "";
        Output = output ?? "";
        LeftSec = leftSec;
        WhyKind = whyKind;
        UserSteps = StepRefFact.Copy(userSteps);
        DeferredSteps = StepRefFact.Copy(deferredSteps);
        BackKnown = backKnown;
        BackSec = backSec;
        if (ahead == null || ahead.Count == 0)
        {
            Ahead = EmptyAhead;
        }
        else
        {
            var arr = new (string, int)[ahead.Count];
            for (int i = 0; i < ahead.Count; i++) arr[i] = (ahead[i].Member ?? "", ahead[i].Count);
            Ahead = Array.AsReadOnly(arr);
        }
    }
}

public sealed class SmeltOverlapLimitPayload : IEventPayload
{
    private static readonly IReadOnlyList<(string Member, int Count)> EmptyAhead = Array.AsReadOnly(new (string, int)[0]);

    public string Station { get; }
    public string Output { get; }
    public IReadOnlyList<(string Member, int Count)> Ahead { get; }
    public float WaitSec { get; }

    public SmeltOverlapLimitPayload(string station, string output, IReadOnlyList<(string Member, int Count)> ahead, float waitSec)
    {
        Station = station ?? "";
        Output = output ?? "";
        WaitSec = waitSec;
        if (ahead == null || ahead.Count == 0)
        {
            Ahead = EmptyAhead;
        }
        else
        {
            var arr = new (string, int)[ahead.Count];
            for (int i = 0; i < ahead.Count; i++) arr[i] = (ahead[i].Member ?? "", ahead[i].Count);
            Ahead = Array.AsReadOnly(arr);
        }
    }
}

public sealed class SmeltOverlapAtTakePayload : IEventPayload
{
    public int TakeStepNo { get; }
    public string Station { get; }
    public string Output { get; }
    public float WaitSec { get; }

    public SmeltOverlapAtTakePayload(int takeStepNo, string station, string output, float waitSec)
    {
        TakeStepNo = takeStepNo;
        Station = station ?? "";
        Output = output ?? "";
        WaitSec = waitSec;
    }
}

public sealed class SharePickupShortPayload : IEventPayload
{
    public string Item { get; }
    public int Want { get; }
    public int Got { get; }

    public SharePickupShortPayload(string item, int want, int got)
    {
        Item = item ?? "";
        Want = want;
        Got = got;
    }
}

public sealed class SmeltShareDepositLeftPayload : IEventPayload
{
    public string StationKey { get; }
    public string Output { get; }
    public int DepositCount { get; }
    public int MineCount { get; }

    public SmeltShareDepositLeftPayload(string stationKey, string output, int depositCount, int mineCount)
    {
        StationKey = stationKey ?? "";
        Output = output ?? "";
        DepositCount = depositCount;
        MineCount = mineCount;
    }
}

public sealed partial class EventRecord
{
    public static EventRecord CraftK1PutBack(CraftK1PutBackPayload payload, string causeId = "", long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.CraftSmeltEvent, unix: unix, goalRev: goalRev, causeId: causeId, subKind: (int)CraftSmeltEventKind.CraftK1PutBack,
            payload: payload ?? new CraftK1PutBackPayload(StepRefFact.None, K1PutBackKind.StepEnded));

    public static EventRecord CraftK1MovedAhead(int smeltLeftSec, StepRefFact stepRef, string causeId = "", long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.CraftSmeltEvent, unix: unix, goalRev: goalRev, causeId: causeId, subKind: (int)CraftSmeltEventKind.CraftK1MovedAhead,
            payload: new CraftK1MovedAheadPayload(smeltLeftSec, stepRef));

    public static EventRecord CraftK3StartGather(int stepNo, int planCount, StepRefFact stepRef, string rawItem, int rawNeed, bool isSeen, int x, int y, int maxSec, string causeId = "", long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.CraftSmeltEvent, unix: unix, goalRev: goalRev, causeId: causeId, subKind: (int)CraftSmeltEventKind.CraftK3StartGather,
            payload: new CraftK3StartGatherPayload(stepNo, planCount, stepRef, rawItem, rawNeed, isSeen, x, y, maxSec));

    public static EventRecord CraftK3GatherEnded(StepRefFact stepRef, bool done, string causeId = "", long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.CraftSmeltEvent, unix: unix, goalRev: goalRev, causeId: causeId, subKind: (int)CraftSmeltEventKind.CraftK3GatherEnded,
            payload: new CraftK3GatherEndedPayload(stepRef, done));

    public static EventRecord CraftK3Credited(int answerReport, IReadOnlyList<K3CreditEntry> entries, string causeId = "", long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.CraftSmeltEvent, unix: unix, goalRev: goalRev, causeId: causeId, answerReport: answerReport, subKind: (int)CraftSmeltEventKind.CraftK3Credited,
            payload: new CraftK3CreditedPayload(entries));

    public static EventRecord CraftSmeltWaitInfo(
        int takeIndex,
        string output,
        float waitSec,
        int count,
        float perSec,
        int bagOut,
        bool canDoReadOk,
        IReadOnlyList<SmeltWaitCanDoItem> canDo,
        int answerReport = 0,
        long unix = 0,
        int goalRev = 0)
        => new EventRecord(EventKind.CraftSmeltEvent, unix: unix, goalRev: goalRev, answerReport: answerReport, subKind: (int)CraftSmeltEventKind.SmeltWaitInfo,
            payload: new SmeltWaitInfoPayload(takeIndex, output, waitSec, count, perSec, bagOut, canDoReadOk, canDo));

    public static EventRecord CraftSmeltAllCredited(int answerReport, string causeId = "", long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.CraftSmeltEvent, unix: unix, goalRev: goalRev, causeId: causeId, answerReport: answerReport, subKind: (int)CraftSmeltEventKind.SmeltAllCredited);

    public static EventRecord CraftMaterialsInserted(IReadOnlyList<StepRefFact> stepRefs, IReadOnlyList<PlanInsertWhy> whys, int answerReport = 0, string causeId = "", long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.CraftSmeltEvent, unix: unix, goalRev: goalRev, causeId: causeId, answerReport: answerReport, subKind: (int)CraftSmeltEventKind.MaterialsInserted,
            payload: new MaterialsInsertedPayload(stepRefs, whys));

    public static EventRecord CraftMaterialsNoRoute(bool inC5, IReadOnlyList<PlanNoWayChest> entries, StepRefFact stepRef = null, int answerReport = 0, string causeId = "", long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.CraftSmeltEvent, unix: unix, goalRev: goalRev, causeId: causeId, answerReport: answerReport, subKind: (int)CraftSmeltEventKind.MaterialsNoRoute,
            payload: new MaterialsNoRoutePayload(inC5, entries, stepRef));

    public static EventRecord CraftMaterialsCoveredRest(int stepNo, int planCount, StepRefFact stepRef, int covered, int restCount, string causeId = "", long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.CraftSmeltEvent, unix: unix, goalRev: goalRev, causeId: causeId, subKind: (int)CraftSmeltEventKind.MaterialsCoveredRest,
            payload: new MaterialsCoveredRestPayload(stepNo, planCount, stepRef, covered, restCount));

    public static EventRecord CraftMaterialsCoveredPass(int stepNo, int planCount, StepRefFact stepRef, string item, int covered, int bagTotal, string causeId = "", long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.CraftSmeltEvent, unix: unix, goalRev: goalRev, causeId: causeId, subKind: (int)CraftSmeltEventKind.MaterialsCoveredPass,
            payload: new MaterialsCoveredPassPayload(stepNo, planCount, stepRef, item, covered, bagTotal));

    public static EventRecord CraftSmeltTakeEmpty(StepRefFact stepRef, bool hasInserted, IReadOnlyList<StepRefFact> insertedSteps, IReadOnlyList<PlanInsertWhy> whys, string causeId = "", long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.CraftSmeltEvent, unix: unix, goalRev: goalRev, causeId: causeId, subKind: (int)CraftSmeltEventKind.SmeltTakeEmpty,
            payload: new SmeltTakeEmptyPayload(stepRef, hasInserted, insertedSteps, whys));

    public static EventRecord CraftSharePickupInserted(string station, string output, IReadOnlyList<StepRefFact> stepRefs, string causeId = "", long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.CraftSmeltEvent, unix: unix, goalRev: goalRev, causeId: causeId, subKind: (int)CraftSmeltEventKind.SharePickupInserted,
            payload: new SharePickupInsertedPayload(station, output, stepRefs));

    public static EventRecord CraftSmeltDefer(
        string station,
        string output,
        float leftSec,
        SmeltDeferWhyKind whyKind,
        IReadOnlyList<StepRefFact> userSteps,
        IReadOnlyList<StepRefFact> deferredSteps,
        bool backKnown,
        float backSec,
        IReadOnlyList<(string Member, int Count)> ahead,
        string causeId = "",
        long unix = 0,
        int goalRev = 0)
        => new EventRecord(EventKind.CraftSmeltEvent, unix: unix, goalRev: goalRev, causeId: causeId, subKind: (int)CraftSmeltEventKind.SmeltDefer,
            payload: new SmeltDeferPayload(station, output, leftSec, whyKind, userSteps, deferredSteps, backKnown, backSec, ahead));

    public static EventRecord CraftSmeltOverlapLimit(string station, string output, IReadOnlyList<(string Member, int Count)> ahead, float waitSec, string causeId = "", long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.CraftSmeltEvent, unix: unix, goalRev: goalRev, causeId: causeId, subKind: (int)CraftSmeltEventKind.SmeltOverlapLimit,
            payload: new SmeltOverlapLimitPayload(station, output, ahead, waitSec));

    public static EventRecord CraftSmeltOverlapAtTake(int takeStepNo, string station, string output, float waitSec, string causeId = "", long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.CraftSmeltEvent, unix: unix, goalRev: goalRev, causeId: causeId, subKind: (int)CraftSmeltEventKind.SmeltOverlapAtTake,
            payload: new SmeltOverlapAtTakePayload(takeStepNo, station, output, waitSec));

    public static EventRecord CraftSmeltOverlapAdjusted(SmeltOverlapAdjustEntry entry, int answerReport = 0, long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.CraftSmeltEvent, unix: unix, goalRev: goalRev, answerReport: answerReport, subKind: (int)CraftSmeltEventKind.SmeltOverlapAdjusted,
            payload: entry ?? new SmeltOverlapAdjustEntry(SmeltOverlapAdjustKind.MovedAfterTake, StepRefFact.None, StepRefFact.None, "", 0, 0));

    public static EventRecord CraftSmeltOverlapAfterSet(SmeltOverlapAfterSetEntry entry, int answerReport = 0, long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.CraftSmeltEvent, unix: unix, goalRev: goalRev, answerReport: answerReport, subKind: (int)CraftSmeltEventKind.SmeltOverlapAfterSet,
            payload: entry ?? new SmeltOverlapAfterSetEntry(SmeltOverlapAfterSetKind.ExtraPutBetween, 0, 0, 0, StepRefFact.None));

    public static EventRecord CraftStationIntentTaken(SiEventSnap snap, int answerReport = 0, long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.CraftSmeltEvent, unix: unix, goalRev: goalRev, answerReport: answerReport, subKind: (int)CraftSmeltEventKind.StationIntentTaken,
            payload: snap ?? new SiEventSnap(false, null));

    public static EventRecord CraftSharePickupShort(string item, int want, int got, long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.CraftSmeltEvent, unix: unix, goalRev: goalRev, subKind: (int)CraftSmeltEventKind.SharePickupShort,
            payload: new SharePickupShortPayload(item, want, got));

    public static EventRecord CraftSmeltShareDepositLeft(string stationKey, string output, int depositCount, int mineCount, string causeId = "", long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.CraftSmeltEvent, unix: unix, goalRev: goalRev, causeId: causeId, subKind: (int)CraftSmeltEventKind.SmeltShareDepositLeft,
            payload: new SmeltShareDepositLeftPayload(stationKey, output, depositCount, mineCount));
}

public static partial class AIReportEvents
{
    private static string RenderCraftSmeltEvent(EventRecord ev)
    {
        switch ((CraftSmeltEventKind)ev.SubKind)
        {
            case CraftSmeltEventKind.CraftK1PutBack:
            {
                var p = ev.Payload as CraftK1PutBackPayload;
                return CraftK1PutBackPayload.RenderEventLine(p);
            }
            case CraftSmeltEventKind.CraftK1MovedAhead:
            {
                var p = ev.Payload as CraftK1MovedAheadPayload;
                return p == null ? "" : $"제련(남은 약 {p.SmeltLeftSec}초)을 기다리는 동안 뒤 단계 '{p.StepRef.Text}'를 먼저 함(코드 판단). 끝나면 꺼내기로 돌아감";
            }
            case CraftSmeltEventKind.CraftK3StartGather:
            {
                var p = ev.Payload as CraftK3StartGatherPayload;
                return p == null ? "" : $"계획 {p.StepNo}/{p.PlanCount}단계 '{p.StepRef.Text}'이(가) 재료가 모자라 막힘. 위쪽 답을 기다리는 동안 모자란 원료 {p.RawItem} {p.RawNeed}개를 직접 캐러 감"
                    + $"(기다리는 중 채집: {(p.IsSeen ? "보이는" : "기억한")} {p.RawItem} ({p.X},{p.Y}), 최대 {p.MaxSec}초). 끝나도 막힌 단계는 다시 하지 않고 답을 기다림";
            }
            case CraftSmeltEventKind.CraftK3GatherEnded:
            {
                var p = ev.Payload as CraftK3GatherEndedPayload;
                return p == null ? "" : $"막힌 동안 원료 캐기 '{p.StepRef.Text}' 끝({(p.Done ? "끝냄" : "끝내지 못함")}): 막힌 단계는 다시 하지 않고 답을 기다림";
            }
            case CraftSmeltEventKind.CraftK3Credited:
            {
                var p = ev.Payload as CraftK3CreditedPayload;
                return p == null ? "" : K3SinceRule.EventText(ev.AnswerReport, p.Entries);
            }
            case CraftSmeltEventKind.SmeltWaitInfo:
            {
                var p = ev.Payload as SmeltWaitInfoPayload;
                return p == null ? "" : AIPlanSmeltWait.FormatEvent(p.TakeIndex, p.Output, p.WaitSec, p.Count, p.PerSec, p.BagOut, p.CanDoReadOk, p.CanDo);
            }
            case CraftSmeltEventKind.SmeltAllCredited:
                return SmeltOverlap.AllCreditedEvent;
            case CraftSmeltEventKind.MaterialsInserted:
            {
                var p = ev.Payload as MaterialsInsertedPayload;
                return p == null ? "" : AIPlanMaterials.FormatInserted(p.StepRefs, p.Whys);
            }
            case CraftSmeltEventKind.MaterialsNoRoute:
            {
                var p = ev.Payload as MaterialsNoRoutePayload;
                if (p == null) return "";
                string joined = PlanNoWayChest.Join(p.Entries);
                return p.InC5
                    ? $"재료를 {AIStockScope.NoWayMark}에서도 꺼내러 감 — 길 있는 상자 뒤: {joined}({p.StepRef.Text})"
                    : $"{AIStockScope.NoWayMark}에서도 꺼내러 감(길 있는 상자 뒤): {joined}.";
            }
            case CraftSmeltEventKind.MaterialsCoveredRest:
            {
                var p = ev.Payload as MaterialsCoveredRestPayload;
                return p == null ? "" : AIPlanMaterials.CoveredRestText(p.StepNo, p.PlanCount, p.StepRef, p.Covered, p.RestCount);
            }
            case CraftSmeltEventKind.MaterialsCoveredPass:
            {
                var p = ev.Payload as MaterialsCoveredPassPayload;
                return p == null ? "" : AIPlanMaterials.CoveredPassText(p.StepNo, p.PlanCount, p.StepRef, p.Item, p.Covered, p.BagTotal);
            }
            case CraftSmeltEventKind.SmeltTakeEmpty:
            {
                var p = ev.Payload as SmeltTakeEmptyPayload;
                if (p == null) return "";
                string how = p.HasInserted
                    ? AIPlanMaterials.FormatInserted(p.InsertedSteps, p.Whys) + "(그 결과물을 쓰는 단계 앞)"
                    : $"뒤 단계 재료는 가방·{AIStockScope.NearCraftLabel}로 충분해 넘어감";
                return $"{p.StepRef.Text} 빈손 꺼내기 — 완료 아님. {how}";
            }
            case CraftSmeltEventKind.SharePickupInserted:
            {
                var p = ev.Payload as SharePickupInsertedPayload;
                return p == null ? "" : $"{p.Station}의 내 {p.Output} 몫은 남이 공용 상자로 옮겨 둠 — 상자에서 꺼내는 단계를 넣음({string.Join(", ", StepRefFact.Texts(p.StepRefs))})";
            }
            case CraftSmeltEventKind.SmeltDefer:
            {
                var p = ev.Payload as SmeltDeferPayload;
                if (p == null) return "";
                string why = DeferRule.OkWhyText(p.WhyKind, StepRefFact.Texts(p.UserSteps));
                string steps = string.Join(" → ", StepRefFact.Texts(p.DeferredSteps));
                var back = new SmeltWaitEst { W = p.BackKnown ? p.BackSec : -1f, Model = p.BackKnown ? SmeltOverlap.QueueEnd : SmeltOverlap.Unknown };
                return DeferRule.EventText(p.Station, p.Output, p.LeftSec, why, steps, back, SmeltOverlap.FormatAhead(p.Ahead));
            }
            case CraftSmeltEventKind.SmeltOverlapLimit:
            {
                var p = ev.Payload as SmeltOverlapLimitPayload;
                return p == null ? "" : SmeltOverlap.LimitEvent(p.Station, p.Output, SmeltOverlap.FormatAhead(p.Ahead), p.WaitSec);
            }
            case CraftSmeltEventKind.SmeltOverlapAtTake:
            {
                var p = ev.Payload as SmeltOverlapAtTakePayload;
                return p == null ? "" : SmeltOverlap.AtTakeEvent(p.TakeStepNo, p.Station, p.Output, p.WaitSec);
            }
            case CraftSmeltEventKind.SmeltOverlapAdjusted:
            {
                var p = ev.Payload as SmeltOverlapAdjustEntry;
                return p == null ? "" : SmeltOverlap.FormatAdjust(p);
            }
            case CraftSmeltEventKind.SmeltOverlapAfterSet:
            {
                var p = ev.Payload as SmeltOverlapAfterSetEntry;
                return p == null ? "" : SmeltOverlap.FormatAfterSet(p);
            }
            case CraftSmeltEventKind.StationIntentTaken:
            {
                var p = ev.Payload as SiEventSnap;
                return p == null ? "" : StationIntentRules.EventText(p);
            }
            case CraftSmeltEventKind.SharePickupShort:
            {
                var p = ev.Payload as SharePickupShortPayload;
                return p == null ? "" : SmeltOrderBack.PickupShortText(p.Item, p.Want, p.Got);
            }
            case CraftSmeltEventKind.SmeltShareDepositLeft:
            {
                var p = ev.Payload as SmeltShareDepositLeftPayload;
                return p == null ? "" : $"{p.StationKey}의 {p.Output} {p.DepositCount}개(남의 계획 몫·남는 것)는 넣을 공용 상자가 없어 시설에 둠(내 몫 {p.MineCount}개만 꺼냄)";
            }
            default:
                return "";
        }
    }
}
