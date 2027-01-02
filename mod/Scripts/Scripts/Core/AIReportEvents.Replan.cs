// Immutable replan-request event payloads, factories, and pure renderers. Unity-free (LangVersion 8.0).
using System;
using System.Collections.Generic;

public enum ReplanKind
{
    GatherScriptStall = 11,
    MoveScriptStall = 13,
    LimitOwnerError = 17,
    RareOpportunity = 18,
    PremiseLost = 19,
    MaintenanceLost = 20,
    SmeltTakeStall = 21,
    OrderCompletionConflict = 22,
    SalvageStationGone = 23,
    BoatUnrecovered = 24,
    SeaNeedsBoat = 25,
    WaterGraveNeedsBoat = 26
}

public enum LimitOwnerErrorKind
{
    None = 0,
    AmbiguousOrder = 1,
    CannotChangeExplicit = 2
}

public sealed class GatherScriptStallReplanPayload : IEventPayload
{
    public string ScriptReason { get; }
    public IReadOnlyList<string> BlockedTargets { get; }
    public string GatherFacts { get; }

    public GatherScriptStallReplanPayload(string scriptReason, IReadOnlyList<string> blockedTargets, string gatherFacts)
    {
        ScriptReason = scriptReason ?? "";
        BlockedTargets = EventLists.Strings(blockedTargets);
        GatherFacts = gatherFacts ?? "";
    }
}

public sealed class MoveScriptStallReplanPayload : IEventPayload
{
    public string ScriptReason { get; }
    public IReadOnlyList<string> BlockedTargets { get; }

    public MoveScriptStallReplanPayload(string scriptReason, IReadOnlyList<string> blockedTargets)
    {
        ScriptReason = scriptReason ?? "";
        BlockedTargets = EventLists.Strings(blockedTargets);
    }
}

public sealed class LimitOwnerErrorReplanPayload : IEventPayload
{
    public LimitOwnerErrorKind Kind { get; }

    public LimitOwnerErrorReplanPayload(LimitOwnerErrorKind kind)
    {
        Kind = kind;
    }
}

public sealed class RareOpportunityReplanPayload : IEventPayload
{
    public IReadOnlyList<string> FreshItems { get; }
    public IReadOnlyList<string> Reasons { get; }
    public string At { get; }

    public RareOpportunityReplanPayload(IReadOnlyList<string> freshItems, IReadOnlyList<string> reasons, string at)
    {
        FreshItems = EventLists.Strings(freshItems);
        Reasons = EventLists.Strings(reasons);
        At = at ?? "";
    }
}

public sealed class PremiseLostReplanPayload : IEventPayload
{
    public string GoalText { get; }
    public string LastLocation { get; }
    public GoalObsFact Obs { get; }

    public PremiseLostReplanPayload(string goalText, string lastLocation, GoalObsFact obs)
    {
        GoalText = goalText ?? "";
        LastLocation = lastLocation ?? "";
        Obs = obs ?? GoalObsFact.Empty;
    }
}

public sealed class MaintenanceLostReplanPayload : IEventPayload
{
    public MaintenanceLostFact Lost { get; }

    public MaintenanceLostReplanPayload(MaintenanceLostFact lost)
    {
        Lost = lost;
    }
}

public sealed class SalvageStationGoneReplanPayload : IEventPayload
{
    public string StationWhere { get; }
    public MaintenanceItemFact Item { get; }

    public SalvageStationGoneReplanPayload(string stationWhere, MaintenanceItemFact item)
    {
        StationWhere = stationWhere ?? "";
        Item = item ?? MaintenanceItemFact.Empty;
    }
}

public sealed class SmeltTakeStallReplanPayload : IEventPayload
{
    public SmeltStallFact Stall { get; }

    public SmeltTakeStallReplanPayload(SmeltStallFact stall)
    {
        Stall = stall;
    }
}

public sealed class OrderCompletionConflictReplanPayload : IEventPayload
{
    private static readonly IReadOnlyList<int> EmptyInts = Array.AsReadOnly(new int[0]);

    public IReadOnlyList<int> OrderIds { get; }
    public string Source { get; }
    public string Pending { get; }
    public string CutNote { get; }

    public OrderCompletionConflictReplanPayload(IReadOnlyList<int> orderIds, string source, string pending, string cutNote)
    {
        if (orderIds == null || orderIds.Count == 0)
        {
            OrderIds = EmptyInts;
        }
        else
        {
            var copy = new int[orderIds.Count];
            for (int i = 0; i < orderIds.Count; i++) copy[i] = orderIds[i];
            OrderIds = Array.AsReadOnly(copy);
        }
        Source = source ?? "";
        Pending = pending ?? "";
        CutNote = cutNote ?? "";
    }
}

public sealed class BoatUnrecoveredReplanPayload : IEventPayload
{
    public string BoatItem { get; }
    public int TileX { get; }
    public int TileY { get; }
    public int BagFree { get; }
    public int BagTotal { get; }
    public string Reason { get; }
    public bool DroppedAsItem { get; }

    public BoatUnrecoveredReplanPayload(string boatItem, int tileX, int tileY, int bagFree, int bagTotal, string reason, bool droppedAsItem)
    {
        BoatItem = boatItem ?? "";
        TileX = tileX;
        TileY = tileY;
        BagFree = bagFree;
        BagTotal = bagTotal;
        Reason = reason ?? "";
        DroppedAsItem = droppedAsItem;
    }
}

public sealed class SeaNeedsBoatReplanPayload : IEventPayload
{
    public string GoalText { get; }
    public int TargetX { get; }
    public int TargetY { get; }
    public bool HasTarget { get; }
    public string Reason { get; }

    public SeaNeedsBoatReplanPayload(string goalText, int targetX, int targetY, bool hasTarget, string reason)
    {
        GoalText = goalText ?? "";
        TargetX = targetX;
        TargetY = targetY;
        HasTarget = hasTarget;
        Reason = reason ?? "";
    }
}

public sealed class WaterGraveNeedsBoatReplanPayload : IEventPayload
{
    public int GraveX { get; }
    public int GraveY { get; }
    public string Reason { get; }

    public WaterGraveNeedsBoatReplanPayload(int graveX, int graveY, string reason)
    {
        GraveX = graveX;
        GraveY = graveY;
        Reason = reason ?? "";
    }
}

public sealed partial class EventRecord
{
    public static EventRecord ReplanBoatUnrecovered(string boatItem, int tileX, int tileY, int bagFree, int bagTotal, string reason, bool droppedAsItem, string causeId = "", long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.ReplanRequest, unix: unix, goalRev: goalRev, causeId: causeId,
            subKind: (int)ReplanKind.BoatUnrecovered, subject: new EventSubject(flag: false),
            payload: new BoatUnrecoveredReplanPayload(boatItem, tileX, tileY, bagFree, bagTotal, reason, droppedAsItem));

    public static EventRecord ReplanSeaNeedsBoat(string goalText, int targetX, int targetY, bool hasTarget, string reason, string causeId = "", long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.ReplanRequest, unix: unix, goalRev: goalRev, causeId: causeId,
            subKind: (int)ReplanKind.SeaNeedsBoat, subject: new EventSubject(flag: true),
            payload: new SeaNeedsBoatReplanPayload(goalText, targetX, targetY, hasTarget, reason));

    public static EventRecord ReplanWaterGraveNeedsBoat(int graveX, int graveY, string reason, string causeId = "", long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.ReplanRequest, unix: unix, goalRev: goalRev, causeId: causeId,
            subKind: (int)ReplanKind.WaterGraveNeedsBoat, subject: new EventSubject(flag: true),
            payload: new WaterGraveNeedsBoatReplanPayload(graveX, graveY, reason));

    public static EventRecord ReplanGatherScriptStall(string scriptReason, IReadOnlyList<string> blockedTargets, string gatherFacts, string causeId = "", long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.ReplanRequest, unix: unix, goalRev: goalRev, causeId: causeId,
            subKind: (int)ReplanKind.GatherScriptStall, subject: new EventSubject(flag: true),
            payload: new GatherScriptStallReplanPayload(scriptReason, blockedTargets, gatherFacts));

    public static EventRecord ReplanMoveScriptStall(string scriptReason, IReadOnlyList<string> blockedTargets, string causeId = "", long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.ReplanRequest, unix: unix, goalRev: goalRev, causeId: causeId,
            subKind: (int)ReplanKind.MoveScriptStall, subject: new EventSubject(flag: true),
            payload: new MoveScriptStallReplanPayload(scriptReason, blockedTargets));

    public static EventRecord ReplanLimitOwnerError(LimitOwnerErrorKind kind, string causeId = "", long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.ReplanRequest, unix: unix, goalRev: goalRev, causeId: causeId,
            subKind: (int)ReplanKind.LimitOwnerError, subject: new EventSubject(flag: true),
            payload: new LimitOwnerErrorReplanPayload(kind));

    public static EventRecord ReplanRareOpportunity(IReadOnlyList<string> freshItems, IReadOnlyList<string> reasons, string at, string causeId = "", long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.ReplanRequest, unix: unix, goalRev: goalRev, causeId: causeId,
            subKind: (int)ReplanKind.RareOpportunity, subject: new EventSubject(flag: false),
            payload: new RareOpportunityReplanPayload(freshItems, reasons, at));

    public static EventRecord ReplanPremiseLost(string goalText, string lastLocation, GoalObsFact obs, string causeId = "", long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.ReplanRequest, unix: unix, goalRev: goalRev, causeId: causeId,
            subKind: (int)ReplanKind.PremiseLost, subject: new EventSubject(flag: true),
            payload: new PremiseLostReplanPayload(goalText, lastLocation, obs));

    public static EventRecord ReplanMaintenanceLost(MaintenanceLostFact lost, string causeId = "", long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.ReplanRequest, unix: unix, goalRev: goalRev, causeId: causeId,
            subKind: (int)ReplanKind.MaintenanceLost, subject: new EventSubject(flag: false),
            payload: new MaintenanceLostReplanPayload(lost));

    public static EventRecord ReplanSalvageStationGone(string stationWhere, MaintenanceItemFact item, string causeId = "", long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.ReplanRequest, unix: unix, goalRev: goalRev, causeId: causeId,
            subKind: (int)ReplanKind.SalvageStationGone, subject: new EventSubject(flag: false),
            payload: new SalvageStationGoneReplanPayload(stationWhere, item));

    public static EventRecord ReplanSmeltTakeStall(SmeltStallFact stall, string causeId = "", long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.ReplanRequest, unix: unix, goalRev: goalRev, causeId: causeId,
            subKind: (int)ReplanKind.SmeltTakeStall, subject: new EventSubject(flag: false),
            payload: new SmeltTakeStallReplanPayload(stall));

    public static EventRecord ReplanOrderCompletionConflict(OrderCompletionConflictReplanPayload payload, string causeId = "", long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.ReplanRequest, unix: unix, goalRev: goalRev, causeId: causeId,
            subKind: (int)ReplanKind.OrderCompletionConflict, subject: new EventSubject(flag: true),
            payload: payload ?? new OrderCompletionConflictReplanPayload(null, "", "", ""));

    public static EventRecord ReplanOrderCompletionConflict(IReadOnlyList<int> orderIds, string source, string pending, string cutNote, string causeId = "", long unix = 0, int goalRev = 0)
        => ReplanOrderCompletionConflict(new OrderCompletionConflictReplanPayload(orderIds, source, pending, cutNote), causeId, unix, goalRev);
}

public static class AIReportEventsReplan
{
    public static string FormatLimitOwnerError(LimitOwnerErrorKind kind)
    {
        switch (kind)
        {
            case LimitOwnerErrorKind.AmbiguousOrder:
                return "명시 상한의 원래 부탁을 확정하지 못함. max_order와 따르는 원부탁을 상위가 다시 지정해야 함";
            case LimitOwnerErrorKind.CannotChangeExplicit:
                return "같은 원부탁의 사용자 명시 상한을 새 계획만으로 변경할 수 없음";
            default:
                return "";
        }
    }

    public static string RenderOrderCompletionConflict(OrderCompletionConflictReplanPayload p)
    {
        if (p == null) return "";
        string ids = string.Join(",#", p.OrderIds);
        return $"원래 부탁 #{ids} 완료 선언을 보류함. 운반 계획 {p.Source}. {p.Pending}. 새 계획은 실행되지 않았음 ({p.CutNote}). 현재 관측으로 부탁의 완료·계속·미룸·포기를 다시 판단해야 함.";
    }

    public static string Render(EventRecord ev, EventSubject s)
    {
        if (ev == null) return "";
        switch ((ReplanKind)ev.SubKind)
        {
            case ReplanKind.BoatUnrecovered:
            {
                var p = ev.Payload as BoatUnrecoveredReplanPayload;
                if (p == null) return "";
                return $"하선 뒤 자기 {p.BoatItem}을(를) 회수하지 못해 tile:{p.TileX},{p.TileY} 물가에 {(p.DroppedAsItem ? "드롭으로 남음" : "둠")}({p.Reason}, 가방 빈칸 {p.BagFree}/{p.BagTotal})";
            }
            case ReplanKind.SeaNeedsBoat:
            {
                var p = ev.Payload as SeaNeedsBoatReplanPayload;
                if (p == null) return "";
                return $"잠긴 바다 넓은 수역(연속 3칸 초과) 이동에 보트가 없음 — {p.GoalText}{(p.HasTarget ? $" tile:{p.TargetX},{p.TargetY}" : "")} ({p.Reason})";
            }
            case ReplanKind.WaterGraveNeedsBoat:
            {
                var p = ev.Payload as WaterGraveNeedsBoatReplanPayload;
                if (p == null) return "";
                return $"물 위 내 무덤 tile:{p.GraveX},{p.GraveY} 회수에 보트가 없음({p.Reason})";
            }
            case ReplanKind.GatherScriptStall:
            {
                var p = ev.Payload as GatherScriptStallReplanPayload;
                if (p == null) return "";
                string targets = AIStallText.Targets(p.BlockedTargets);
                return p.ScriptReason
                    + (targets.Length == 0 ? "" : " 갈 수 없는 대상: " + targets)
                    + (string.IsNullOrEmpty(p.GatherFacts) ? "" : " 살펴본 것: " + p.GatherFacts);
            }
            case ReplanKind.MoveScriptStall:
            {
                var p = ev.Payload as MoveScriptStallReplanPayload;
                if (p == null) return "";
                string targets = AIStallText.Targets(p.BlockedTargets);
                return p.ScriptReason + (targets.Length == 0 ? "" : " 갈 수 없는 곳: " + targets);
            }
            case ReplanKind.LimitOwnerError:
            {
                var p = ev.Payload as LimitOwnerErrorReplanPayload;
                return p == null ? "" : FormatLimitOwnerError(p.Kind);
            }
            case ReplanKind.RareOpportunity:
            {
                var p = ev.Payload as RareOpportunityReplanPayload;
                if (p == null) return "";
                return "현장 이탈 선택 전에 미검토 자원 기회: " + string.Join(", ", p.FreshItems)
                    + "; 관련 근거 " + string.Join(", ", p.Reasons)
                    + "; 위치 " + p.At + ". 재방문 이동이 필요해짐.";
            }
            case ReplanKind.PremiseLost:
            {
                var p = ev.Payload as PremiseLostReplanPayload;
                if (p == null) return "";
                return "현재 채집 전제 상실과 맡은 범위의 실행 대안 부재: " + AIReportObs.JoinGoalSources4(p.Obs);
            }
            case ReplanKind.MaintenanceLost:
            {
                var p = ev.Payload as MaintenanceLostReplanPayload;
                return p?.Lost == null ? "" : $"정비 장비를 잃음 — 회수 불가로 기록을 자동 포기함: {AIMaintenanceFacts.RenderLostFact(p.Lost)}";
            }
            case ReplanKind.SalvageStationGone:
            {
                var p = ev.Payload as SalvageStationGoneReplanPayload;
                return p == null ? "" : $"분해대 소실 — {AIMaintenanceFacts.RenderSalvageStationGoneFact(p.StationWhere, p.Item)}";
            }
            case ReplanKind.SmeltTakeStall:
            {
                var p = ev.Payload as SmeltTakeStallReplanPayload;
                return p?.Stall == null ? "" : "자동 가공 꺼내기 정체(기다리기는 진척으로 세지 않음): " + AISmeltRules.StallText(p.Stall);
            }
            case ReplanKind.OrderCompletionConflict:
            {
                var p = ev.Payload as OrderCompletionConflictReplanPayload;
                return RenderOrderCompletionConflict(p);
            }
            default:
                return "";
        }
    }
}
