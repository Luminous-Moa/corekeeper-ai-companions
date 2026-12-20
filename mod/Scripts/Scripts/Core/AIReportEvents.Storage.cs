// AIReportEvents.Storage — immutable storage/chest/tidy/gear/unused event payloads, factories, and pure renderers.
// Unity-free (LangVersion 8.0).
using System;
using System.Collections.Generic;

public enum StorageEventKind
{
    BaseWidenStoreNoChest = 1,
    DepositWaitFailed = 2,
    ChestPlaceSkipped = 3,
    ChestPlaceAllowed = 4,
    ChestPlacingLost = 5,
    StationPlaceReduced = 6,
    StashPlanRefused = 7,
    StashApplied = 8,
    OwedStoreHeld = 9,
    OwedStoreSplitHeld = 10,
    DepositOwedPending = 11,
    BlockRefillNone = 12,
    BlockRefillTaken = 13,
    StoreRouted = 14,
    StoreDeferDone = 15,
    GearMarkCleared = 16,
    GearAnswerApplied = 17,
    UnusedChestGone = 18,
    UnusedCarryChanged = 19,
    UnusedCarryStored = 20,
    GearMoveDeferred = 21,
    UnusedNoRoom = 22,
    GearStepSkipped = 23,
    GearMoved = 24,
    TidyMoved = 25,
    TidyFailed = 26,
    TidySpecialMissing = 27,
    StashPlanKept = 28,
    DeferLetGo = 29,
    DepositNoChest = 30,
    DepositOverflow = 31,
    StoreNoRoom = 32,
    TidyNoChest = 33,
    UnusedChestAssigned = 34,
    TidyQuickStack = 35
}

public sealed class BaseWidenStoreNoChestPayload : IEventPayload
{
    public string Item { get; }
    public int Count { get; }

    public BaseWidenStoreNoChestPayload(string item, int count)
    {
        Item = item ?? "";
        Count = count;
    }
}

public enum ExecFailKind
{
    SkillFailed = 1
}

public enum TidyFailKind
{
    NoChestRoute = 1,
    SkillFailed = 2
}

public sealed class DepositWaitFailedPayload : IEventPayload
{
    public ExecFailKind Kind { get; }
    public string CleanedReason { get; }

    public DepositWaitFailedPayload(string cleanedReason, ExecFailKind kind = ExecFailKind.SkillFailed)
    {
        Kind = kind;
        CleanedReason = cleanedReason ?? "";
    }
}

public sealed class StationPlaceReducedPayload : IEventPayload
{
    private static readonly IReadOnlyList<(string Kind, int X, int Y)> EmptyStations = Array.AsReadOnly(new (string, int, int)[0]);

    public string StationKind { get; }
    public int OrigCount { get; }
    public int NewCount { get; }
    public IReadOnlyList<(string Kind, int X, int Y)> NewIdleStations { get; }

    public StationPlaceReducedPayload(
        string stationKind,
        int origCount,
        int newCount,
        IReadOnlyList<(string Kind, int X, int Y)> newIdleStations)
    {
        StationKind = stationKind ?? "";
        OrigCount = origCount;
        NewCount = newCount;
        if (newIdleStations == null || newIdleStations.Count == 0)
        {
            NewIdleStations = EmptyStations;
        }
        else
        {
            var copy = new (string, int, int)[newIdleStations.Count];
            for (int i = 0; i < newIdleStations.Count; i++)
                copy[i] = (newIdleStations[i].Kind ?? "", newIdleStations[i].X, newIdleStations[i].Y);
            NewIdleStations = Array.AsReadOnly(copy);
        }
    }
}

public sealed class StashAppliedPayload : IEventPayload
{
    private static readonly IReadOnlyList<(string RawKey, int Keep)> EmptyTaken = Array.AsReadOnly(new (string, int)[0]);

    public IReadOnlyList<(string RawKey, int Keep)> Taken { get; }
    public IReadOnlyList<StashRefusal> Refused { get; }

    public StashAppliedPayload(IReadOnlyList<(string RawKey, int Keep)> taken, IReadOnlyList<StashRefusal> refused)
    {
        if (taken == null || taken.Count == 0)
        {
            Taken = EmptyTaken;
        }
        else
        {
            var copy = new (string, int)[taken.Count];
            for (int i = 0; i < taken.Count; i++) copy[i] = (taken[i].RawKey ?? "", taken[i].Keep);
            Taken = Array.AsReadOnly(copy);
        }
        Refused = EventLists.Of(refused, new StashRefusal("", StashRefuseKind.BadForm));
    }
}

public sealed class OwedStoreSplitHeldPayload : IEventPayload
{
    private static readonly IReadOnlyList<(string Item, int Held, int Own)> EmptyHeld = Array.AsReadOnly(new (string, int, int)[0]);

    public IReadOnlyList<(string Item, int Held, int Own)> HeldList { get; }

    public OwedStoreSplitHeldPayload(IReadOnlyList<(string Item, int Held, int Own)> heldList)
    {
        if (heldList == null || heldList.Count == 0)
        {
            HeldList = EmptyHeld;
        }
        else
        {
            var copy = new (string, int, int)[heldList.Count];
            for (int i = 0; i < heldList.Count; i++) copy[i] = (heldList[i].Item ?? "", heldList[i].Held, heldList[i].Own);
            HeldList = Array.AsReadOnly(copy);
        }
    }
}

public sealed class DepositOwedPendingPayload : IEventPayload
{
    private static readonly IReadOnlyList<OwedBatchSnap> EmptyBatches = Array.AsReadOnly(new OwedBatchSnap[0]);

    public IReadOnlyList<OwedBatchSnap> Batches { get; }
    public bool AtBase { get; }

    public DepositOwedPendingPayload(IReadOnlyList<OwedBatchSnap> batches, bool atBase)
    {
        if (batches == null || batches.Count == 0)
        {
            Batches = EmptyBatches;
        }
        else
        {
            var copy = new OwedBatchSnap[batches.Count];
            for (int i = 0; i < batches.Count; i++)
            {
                var b = batches[i];
                copy[i] = b == null ? new OwedBatchSnap("", 0, null) : new OwedBatchSnap(b.Item, b.Total, b.Parts);
            }
            Batches = Array.AsReadOnly(copy);
        }
        AtBase = atBase;
    }
}

public sealed class BlockRefillNonePayload : IEventPayload
{
    public int BagHave { get; }

    public BlockRefillNonePayload(int bagHave)
    {
        BagHave = bagHave;
    }
}

public sealed class BlockRefillTakeEntry
{
    public string Item { get; }
    public int Before { get; }
    public int Count { get; }
    public int X { get; }
    public int Y { get; }

    public BlockRefillTakeEntry(string item, int before, int count, int x, int y)
    {
        Item = item ?? "";
        Before = before;
        Count = count;
        X = x;
        Y = y;
    }
}

public sealed class BlockRefillTakenPayload : IEventPayload
{
    private static readonly IReadOnlyList<BlockRefillTakeEntry> EmptyTakes = Array.AsReadOnly(new BlockRefillTakeEntry[0]);

    public IReadOnlyList<BlockRefillTakeEntry> Takes { get; }

    public BlockRefillTakenPayload(IReadOnlyList<BlockRefillTakeEntry> takes)
    {
        if (takes == null || takes.Count == 0)
        {
            Takes = EmptyTakes;
        }
        else
        {
            var copy = new BlockRefillTakeEntry[takes.Count];
            for (int i = 0; i < takes.Count; i++)
            {
                var t = takes[i];
                copy[i] = t == null ? new BlockRefillTakeEntry("", 0, 0, 0, 0) : new BlockRefillTakeEntry(t.Item, t.Before, t.Count, t.X, t.Y);
            }
            Takes = Array.AsReadOnly(copy);
        }
    }
}

public sealed class StoreRoutedPayload : IEventPayload
{
    public bool IsHost { get; }
    public AIChestSort.StoreRouteSnap Snap { get; }

    public StoreRoutedPayload(bool isHost, AIChestSort.StoreRouteSnap snap)
    {
        IsHost = isHost;
        Snap = snap ?? new AIChestSort.StoreRouteSnap(false, "", ChestRoleFact.None, false, false, null, null, 0);
    }
}

public sealed class StoreDeferDonePayload : IEventPayload
{
    private static readonly IReadOnlyList<(string Item, int Count)> EmptyItems = Array.AsReadOnly(new (string, int)[0]);

    public IReadOnlyList<(string Item, int Count)> Items { get; }

    public StoreDeferDonePayload(IReadOnlyList<(string Item, int Count)> items)
    {
        if (items == null || items.Count == 0)
        {
            Items = EmptyItems;
        }
        else
        {
            var copy = new (string, int)[items.Count];
            for (int i = 0; i < items.Count; i++) copy[i] = (items[i].Item ?? "", items[i].Count);
            Items = Array.AsReadOnly(copy);
        }
    }
}

public sealed class GearAnswerAppliedPayload : IEventPayload
{
    private static readonly IReadOnlyList<(string U, Judge Judge, string RawWord)> EmptyTaken = Array.AsReadOnly(new (string, Judge, string)[0]);

    public IReadOnlyList<(string U, Judge Judge, string RawWord)> Taken { get; }
    public IReadOnlyList<GearRefusal> Refused { get; }

    public GearAnswerAppliedPayload(
        IReadOnlyList<(string U, Judge Judge, string RawWord)> taken,
        IReadOnlyList<GearRefusal> refused)
    {
        if (taken == null || taken.Count == 0)
        {
            Taken = EmptyTaken;
        }
        else
        {
            var copy = new (string, Judge, string)[taken.Count];
            for (int i = 0; i < taken.Count; i++) copy[i] = (taken[i].U ?? "", taken[i].Judge, taken[i].RawWord ?? "");
            Taken = Array.AsReadOnly(copy);
        }
        Refused = EventLists.Of(refused, new GearRefusal("", GearRefuseKind.BadForm));
    }
}

public sealed class UnusedChestGonePayload : IEventPayload
{
    public string Item { get; }
    public int Slot { get; }

    public UnusedChestGonePayload(string item, int slot)
    {
        Item = item ?? "";
        Slot = slot;
    }
}

public sealed class UnusedCarryChangedPayload : IEventPayload
{
    public string Item { get; }

    public UnusedCarryChangedPayload(string item)
    {
        Item = item ?? "";
    }
}

public sealed class UnusedCarryStoredPayload : IEventPayload
{
    public string Item { get; }
    public string DestWhere { get; }
    public string PlannedChest { get; }
    public bool MatchedPlanned { get; }

    public UnusedCarryStoredPayload(string item, string destWhere, string plannedChest, bool matchedPlanned)
    {
        Item = item ?? "";
        DestWhere = destWhere ?? "";
        PlannedChest = plannedChest ?? "";
        MatchedPlanned = matchedPlanned;
    }
}

public sealed class UnusedNoRoomPayload : IEventPayload
{
    public int WaitingCount { get; }
    public bool HasUnusedChest { get; }

    public UnusedNoRoomPayload(int waitingCount, bool hasUnusedChest = false)
    {
        WaitingCount = waitingCount;
        HasUnusedChest = hasUnusedChest;
    }
}

public sealed class GearStepSkippedPayload : IEventPayload
{
    public string Item { get; }
    public int Slot { get; }
    public AIUnusedMove.StepWhy StepWhy { get; }
    public bool BagRead { get; }

    public GearStepSkippedPayload(string item, int slot, AIUnusedMove.StepWhy stepWhy, bool bagRead)
    {
        Item = item ?? "";
        Slot = slot;
        StepWhy = stepWhy;
        BagRead = bagRead;
    }
}

public sealed class GearMovedPayload : IEventPayload
{
    public string Item { get; }
    public int Slot { get; }
    public string DestWhere { get; }
    public bool ToShare { get; }

    public GearMovedPayload(string item, int slot, string destWhere, bool toShare)
    {
        Item = item ?? "";
        Slot = slot;
        DestWhere = destWhere ?? "";
        ToShare = toShare;
    }
}

public sealed class TidyMovedPayload : IEventPayload
{
    public string Item { get; }
    public int Count { get; }
    public ChestRoleFact ChestRole { get; }
    public string DestWhere { get; }

    public TidyMovedPayload(string item, int count, ChestRoleFact chestRole, string destWhere)
    {
        Item = item ?? "";
        Count = count;
        ChestRole = chestRole ?? ChestRoleFact.None;
        DestWhere = destWhere ?? "";
    }
}

public sealed class TidyFailedPayload : IEventPayload
{
    public string Item { get; }
    public TidyFailKind Kind { get; }
    public string SkillReason { get; }

    public TidyFailedPayload(string item, TidyFailKind kind, string skillReason = "")
    {
        Item = item ?? "";
        Kind = kind;
        SkillReason = skillReason ?? "";
    }
}

public sealed class TidySpecialMissingPayload : IEventPayload
{
    public string Item { get; }

    public TidySpecialMissingPayload(string item)
    {
        Item = item ?? "";
    }
}

public sealed class StashPlanKeptPayload : IEventPayload
{
    public string Item { get; }
    public int KeptCount { get; }

    public StashPlanKeptPayload(string item, int keptCount)
    {
        Item = item ?? "";
        KeptCount = keptCount;
    }
}

public sealed class DeferLetGoPayload : IEventPayload
{
    public string Item { get; }

    public DeferLetGoPayload(string item)
    {
        Item = item ?? "";
    }
}

public sealed class DepositNoChestPayload : IEventPayload
{
    public bool CarriedOnly { get; }
    public string Item { get; }
    public int Count { get; }
    public ShareBaseWord BaseWord { get; }

    public DepositNoChestPayload(bool carriedOnly, string item, int count, ShareBaseWord baseWord)
    {
        CarriedOnly = carriedOnly;
        Item = item ?? "";
        Count = count;
        BaseWord = baseWord;   // null: no base words
    }
}

public sealed class DepositOverflowPayload : IEventPayload
{
    public int Group { get; }
    public string Item { get; }
    public int X { get; }
    public int Y { get; }
    public ChestRoleFact DestRole { get; }

    public DepositOverflowPayload(int group, string item, int x, int y, ChestRoleFact destRole)
    {
        Group = group;
        Item = item ?? "";
        X = x;
        Y = y;
        DestRole = destRole ?? ChestRoleFact.None;
    }
}

public sealed class TidyNoChestPayload : IEventPayload
{
    public string Item { get; }
    public int Count { get; }
    public ShareBaseWord BaseWord { get; }
    public string Reason { get; }

    public TidyNoChestPayload(string item, int count, ShareBaseWord baseWord, string reason = "")
    {
        Item = item ?? "";
        Count = count;
        BaseWord = baseWord;   // null: no base words
        Reason = reason ?? "";
    }
}

public sealed class UnusedChestAssignedPayload : IEventPayload
{
    public int X { get; }
    public int Y { get; }
    public ChestRoleFact Role { get; }

    public UnusedChestAssignedPayload(int x, int y, ChestRoleFact role)
    {
        X = x;
        Y = y;
        Role = role ?? ChestRoleFact.None;
    }
}

// one round of the base quick stack: what left the bag, the chests it was seen in, and what was not seen to land
public sealed class TidyQuickStackPayload : IEventPayload
{
    public int Kinds { get; }
    public int Count { get; }
    public int Chests { get; }
    public int UnknownKinds { get; }
    public int UnknownCount { get; }

    public TidyQuickStackPayload(int kinds, int count, int chests, int unknownKinds, int unknownCount)
    {
        Kinds = kinds;
        Count = count;
        Chests = chests;
        UnknownKinds = unknownKinds;
        UnknownCount = unknownCount;
    }
}

public sealed partial class EventRecord
{
    public static EventRecord StorageTidyQuickStack(int kinds, int count, int chests, int unknownKinds, int unknownCount, long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.StorageEvent, unix: unix, goalRev: goalRev, subKind: (int)StorageEventKind.TidyQuickStack, payload: new TidyQuickStackPayload(kinds, count, chests, unknownKinds, unknownCount));

    public static EventRecord StorageBaseWidenNoChest(string item, int count, long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.StorageEvent, unix: unix, goalRev: goalRev, subKind: (int)StorageEventKind.BaseWidenStoreNoChest, payload: new BaseWidenStoreNoChestPayload(item, count));

    public static EventRecord StorageDepositWaitFailed(string cleanedReason, ExecFailKind kind = ExecFailKind.SkillFailed, long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.StorageEvent, unix: unix, goalRev: goalRev, subKind: (int)StorageEventKind.DepositWaitFailed, payload: new DepositWaitFailedPayload(cleanedReason, kind));

    public static EventRecord StorageChestPlace(ChestSkipNote note, string causeId = "", long unix = 0, int goalRev = 0)
    {
        var n = note ?? ChestSkipNote.Silent;
        StorageEventKind sub = n.Kind == ChestPlaceEventKind.Allowed ? StorageEventKind.ChestPlaceAllowed
            : n.Kind == ChestPlaceEventKind.PlacingLost ? StorageEventKind.ChestPlacingLost
            : StorageEventKind.ChestPlaceSkipped;
        return new EventRecord(EventKind.StorageEvent, unix: unix, goalRev: goalRev, causeId: causeId ?? "", subKind: (int)sub, payload: n);
    }

    public static EventRecord StorageStationPlaceReduced(
        string stationKind,
        int origCount,
        int newCount,
        int reportId,
        IReadOnlyList<(string Kind, int X, int Y)> newIdleStations,
        string causeId = "",
        long unix = 0,
        int goalRev = 0)
        => new EventRecord(
            EventKind.StorageEvent,
            unix: unix,
            goalRev: goalRev,
            causeId: causeId ?? "",
            answerReport: reportId > 0 ? reportId : 0,
            subKind: (int)StorageEventKind.StationPlaceReduced,
            payload: new StationPlaceReducedPayload(stationKind, origCount, newCount, newIdleStations));

    public static EventRecord StorageStashPlanRefused(int answerReport, long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.StorageEvent, unix: unix, goalRev: goalRev, answerReport: answerReport, subKind: (int)StorageEventKind.StashPlanRefused);

    public static EventRecord StorageStashApplied(
        int answerReport,
        IReadOnlyList<(string RawKey, int Keep)> taken,
        IReadOnlyList<StashRefusal> refused,
        long unix = 0,
        int goalRev = 0)
        => new EventRecord(EventKind.StorageEvent, unix: unix, goalRev: goalRev, answerReport: answerReport, subKind: (int)StorageEventKind.StashApplied, payload: new StashAppliedPayload(taken, refused));

    public static EventRecord StorageOwedStoreHeld(OwedStoreHeldFact fact, string causeId = "", long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.StorageEvent, unix: unix, goalRev: goalRev, causeId: causeId ?? "", subKind: (int)StorageEventKind.OwedStoreHeld, payload: fact ?? OwedStoreHeldFact.Error);

    public static EventRecord StorageOwedStoreSplitHeld(IReadOnlyList<(string Item, int Held, int Own)> heldList, string causeId = "", long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.StorageEvent, unix: unix, goalRev: goalRev, causeId: causeId ?? "", subKind: (int)StorageEventKind.OwedStoreSplitHeld, payload: new OwedStoreSplitHeldPayload(heldList));

    public static EventRecord StorageDepositOwedPending(IReadOnlyList<OwedBatchSnap> batches, bool atBase, string causeId = "", long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.StorageEvent, unix: unix, goalRev: goalRev, causeId: causeId ?? "", subKind: (int)StorageEventKind.DepositOwedPending, payload: new DepositOwedPendingPayload(batches, atBase));

    public static EventRecord StorageBlockRefillNone(int bagHave, long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.StorageEvent, unix: unix, goalRev: goalRev, subKind: (int)StorageEventKind.BlockRefillNone, payload: new BlockRefillNonePayload(bagHave));

    public static EventRecord StorageBlockRefillTaken(IReadOnlyList<BlockRefillTakeEntry> takes, long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.StorageEvent, unix: unix, goalRev: goalRev, subKind: (int)StorageEventKind.BlockRefillTaken, payload: new BlockRefillTakenPayload(takes));

    public static EventRecord StorageStoreRouted(bool isHost, AIChestSort.StoreRouteSnap snap, string causeId = "", long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.StorageEvent, unix: unix, goalRev: goalRev, causeId: causeId ?? "", subKind: (int)StorageEventKind.StoreRouted, payload: new StoreRoutedPayload(isHost, snap));

    public static EventRecord StorageStoreDeferDone(IReadOnlyList<(string Item, int Count)> items, string causeId = "", long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.StorageEvent, unix: unix, goalRev: goalRev, causeId: causeId ?? "", subKind: (int)StorageEventKind.StoreDeferDone, payload: new StoreDeferDonePayload(items));

    public static EventRecord StorageGearMarkCleared(GearMarkClearedNote note, long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.StorageEvent, unix: unix, goalRev: goalRev, subKind: (int)StorageEventKind.GearMarkCleared, payload: note ?? new GearMarkClearedNote(GearClearReason.Gone, "", false, -1));

    public static EventRecord StorageGearAnswerApplied(
        int answerReport,
        IReadOnlyList<(string U, Judge Judge, string RawWord)> taken,
        IReadOnlyList<GearRefusal> refused,
        long unix = 0,
        int goalRev = 0)
        => new EventRecord(EventKind.StorageEvent, unix: unix, goalRev: goalRev, answerReport: answerReport, subKind: (int)StorageEventKind.GearAnswerApplied, payload: new GearAnswerAppliedPayload(taken, refused));

    public static EventRecord StorageUnusedChestGone(string item, int slot, long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.StorageEvent, unix: unix, goalRev: goalRev, subKind: (int)StorageEventKind.UnusedChestGone, payload: new UnusedChestGonePayload(item, slot));

    public static EventRecord StorageUnusedCarryChanged(string item, long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.StorageEvent, unix: unix, goalRev: goalRev, subKind: (int)StorageEventKind.UnusedCarryChanged, payload: new UnusedCarryChangedPayload(item));

    public static EventRecord StorageUnusedCarryStored(string item, string destWhere, string plannedChest, bool matchedPlanned, long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.StorageEvent, unix: unix, goalRev: goalRev, subKind: (int)StorageEventKind.UnusedCarryStored, payload: new UnusedCarryStoredPayload(item, destWhere, plannedChest, matchedPlanned));

    public static EventRecord StorageGearMoveDeferred(GearMoveDeferredNote note, long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.StorageEvent, unix: unix, goalRev: goalRev, subKind: (int)StorageEventKind.GearMoveDeferred, payload: note ?? new GearMoveDeferredNote(GearDeferKind.ShareNoRoom, "", -1));

    public static EventRecord StorageUnusedNoRoom(int waitingCount, long unix = 0, int goalRev = 0, bool hasUnusedChest = false)
        => new EventRecord(EventKind.StorageEvent, unix: unix, goalRev: goalRev, subKind: (int)StorageEventKind.UnusedNoRoom, payload: new UnusedNoRoomPayload(waitingCount, hasUnusedChest));

    public static EventRecord StorageGearStepSkipped(string item, int slot, AIUnusedMove.StepWhy stepWhy, bool bagRead, long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.StorageEvent, unix: unix, goalRev: goalRev, subKind: (int)StorageEventKind.GearStepSkipped, payload: new GearStepSkippedPayload(item, slot, stepWhy, bagRead));

    public static EventRecord StorageGearMoved(string item, int slot, string destWhere, bool toShare, long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.StorageEvent, unix: unix, goalRev: goalRev, subKind: (int)StorageEventKind.GearMoved, payload: new GearMovedPayload(item, slot, destWhere, toShare));

    public static EventRecord StorageTidyMoved(string item, int count, ChestRoleFact chestRole, string destWhere, long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.StorageEvent, unix: unix, goalRev: goalRev, subKind: (int)StorageEventKind.TidyMoved, payload: new TidyMovedPayload(item, count, chestRole, destWhere));

    public static EventRecord StorageTidyFailed(string item, TidyFailKind kind, string skillReason = "", long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.StorageEvent, unix: unix, goalRev: goalRev, subKind: (int)StorageEventKind.TidyFailed, payload: new TidyFailedPayload(item, kind, skillReason));

    public static EventRecord StorageTidySpecialMissing(string item, long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.StorageEvent, unix: unix, goalRev: goalRev, subKind: (int)StorageEventKind.TidySpecialMissing, payload: new TidySpecialMissingPayload(item));

    public static EventRecord StorageStashPlanKept(string item, int keptCount, long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.StorageEvent, unix: unix, goalRev: goalRev, subKind: (int)StorageEventKind.StashPlanKept, payload: new StashPlanKeptPayload(item, keptCount));

    public static EventRecord StorageDeferLetGo(string item, long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.StorageEvent, unix: unix, goalRev: goalRev, subKind: (int)StorageEventKind.DeferLetGo, payload: new DeferLetGoPayload(item));

    public static EventRecord StorageDepositNoChest(bool carriedOnly, string item, int count, ShareBaseWord baseWord, long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.StorageEvent, unix: unix, goalRev: goalRev, subKind: (int)StorageEventKind.DepositNoChest, payload: new DepositNoChestPayload(carriedOnly, item, count, baseWord));

    public static EventRecord StorageDepositOverflow(int group, string item, int x, int y, ChestRoleFact destRole, long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.StorageEvent, unix: unix, goalRev: goalRev, subKind: (int)StorageEventKind.DepositOverflow, payload: new DepositOverflowPayload(group, item, x, y, destRole));

    public static EventRecord StorageStoreNoRoom(StoreNoRoomSnap snap, string causeId = "", long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.StorageEvent, unix: unix, goalRev: goalRev, causeId: causeId ?? "", subKind: (int)StorageEventKind.StoreNoRoom, payload: snap ?? new StoreNoRoomSnap(false, null, 0, ChestTableAge.None, StoreFullChests.None));

    public static EventRecord StorageTidyNoChest(string item, int count, ShareBaseWord baseWord, long unix = 0, int goalRev = 0, string reason = "")
        => new EventRecord(EventKind.StorageEvent, unix: unix, goalRev: goalRev, subKind: (int)StorageEventKind.TidyNoChest, payload: new TidyNoChestPayload(item, count, baseWord, reason));

    public static EventRecord StorageUnusedChestAssigned(int x, int y, ChestRoleFact role, long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.StorageEvent, unix: unix, goalRev: goalRev, subKind: (int)StorageEventKind.UnusedChestAssigned, payload: new UnusedChestAssignedPayload(x, y, role));
}

public static partial class AIReportEvents
{
    private static string RenderStorageEvent(EventRecord ev)
    {
        switch ((StorageEventKind)ev.SubKind)
        {
            case StorageEventKind.BaseWidenStoreNoChest:
            {
                var p = ev.Payload as BaseWidenStoreNoChestPayload;
                return p == null ? "" : $"캔 블록 {p.Item} {p.Count}개를 넣을 상자가 없어 가방에 둠";
            }
            case StorageEventKind.DepositWaitFailed:
            {
                var p = ev.Payload as DepositWaitFailedPayload;
                return p == null ? "" : $"대기 중 맡기기 못 함 — {p.CleanedReason}(가방의 남의 몫은 그대로, 다음 기회에 맡김)";
            }
            case StorageEventKind.ChestPlaceSkipped:
            case StorageEventKind.ChestPlaceAllowed:
            case StorageEventKind.ChestPlacingLost:
            {
                var p = ev.Payload as ChestSkipNote;
                return p == null ? "" : AIChestSort.FormatPlace(p);
            }
            case StorageEventKind.StationPlaceReduced:
            {
                var p = ev.Payload as StationPlaceReducedPayload;
                return p == null ? "" : AIShareBoard.FormatPlaceReduced(p.StationKind, p.OrigCount, p.NewCount, ev.AnswerReport, p.NewIdleStations);
            }
            case StorageEventKind.StashPlanRefused:
                return "stash: 계획이 거절되어 지정도 받지 않음";
            case StorageEventKind.StashApplied:
            {
                var p = ev.Payload as StashAppliedPayload;
                if (p == null) return "";
                var taken = new List<(string item, int keep)>(p.Taken.Count);
                for (int i = 0; i < p.Taken.Count; i++) taken.Add((p.Taken[i].RawKey, p.Taken[i].Keep));
                return AIBagTidy.StashEvent(taken, p.Refused) ?? "";
            }
            case StorageEventKind.OwedStoreHeld:
            {
                var p = ev.Payload as OwedStoreHeldFact;
                return p == null ? "" : "store: " + AIOwedStore.FormatHeldFact(p);
            }
            case StorageEventKind.OwedStoreSplitHeld:
            {
                var p = ev.Payload as OwedStoreSplitHeldPayload;
                if (p == null) return "";
                var list = new List<(string item, int held, int own)>(p.HeldList.Count);
                for (int i = 0; i < p.HeldList.Count; i++) list.Add((p.HeldList[i].Item, p.HeldList[i].Held, p.HeldList[i].Own));
                string held = AIOwedStore.HeldText(list);
                return held == "" ? "" : "store: " + held;
            }
            case StorageEventKind.DepositOwedPending:
            {
                var p = ev.Payload as DepositOwedPendingPayload;
                if (p == null) return "";
                string owed = AISmeltRules.FormatOwedBatches(p.Batches);
                return $"이번 단계에서 꺼낸 것 중 내 몫이 아닌 것 {owed} — {(p.AtBase ? "기지 공용 상자에 맡김(코드 단계)" : "가방에 두었다가 기지에 돌아가면 공용 상자에 맡김")}";
            }
            case StorageEventKind.BlockRefillNone:
            {
                var p = ev.Payload as BlockRefillNonePayload;
                return p == null ? "" : AIBlockCarry.NoneWords(p.BagHave);
            }
            case StorageEventKind.BlockRefillTaken:
            {
                var p = ev.Payload as BlockRefillTakenPayload;
                if (p == null || p.Takes.Count == 0) return "";
                var parts = new string[p.Takes.Count];
                for (int i = 0; i < p.Takes.Count; i++)
                {
                    var t = p.Takes[i];
                    parts[i] = AIBlockCarry.TakeWords(t.Item, t.Before, t.Count, t.X, t.Y);
                }
                return string.Join("; ", parts);
            }
            case StorageEventKind.StoreRouted:
            {
                var p = ev.Payload as StoreRoutedPayload;
                return p == null ? "" : AIChestSort.FormatStoreRoute(p.Snap, p.IsHost);
            }
            case StorageEventKind.StoreDeferDone:
            {
                var p = ev.Payload as StoreDeferDonePayload;
                if (p == null) return "";
                var items = new List<(string item, int n)>(p.Items.Count);
                for (int i = 0; i < p.Items.Count; i++) items.Add((p.Items[i].Item, p.Items[i].Count));
                return "store: " + AIChestSortDefer.DoneText(items);
            }
            case StorageEventKind.GearMarkCleared:
            {
                var p = ev.Payload as GearMarkClearedNote;
                return p == null ? "" : GearJudged.FormatCleared(p);
            }
            case StorageEventKind.GearAnswerApplied:
            {
                var p = ev.Payload as GearAnswerAppliedPayload;
                if (p == null) return "";
                var taken = new (string u, Judge v, string w)[p.Taken.Count];
                for (int i = 0; i < p.Taken.Count; i++) taken[i] = (p.Taken[i].U, p.Taken[i].Judge, p.Taken[i].RawWord);
                return AIUnusedAsk.FormatEvent(taken, p.Refused) ?? "";
            }
            case StorageEventKind.UnusedChestGone:
            {
                var p = ev.Payload as UnusedChestGonePayload;
                return p == null ? "" : $"unused: {p.Item} 상자 칸 {p.Slot} 표시 지움 — 그 칸에도 같은 상자 다른 칸에도 없음";
            }
            case StorageEventKind.UnusedCarryChanged:
            {
                var p = ev.Payload as UnusedCarryChangedPayload;
                return p == null ? "" : $"unused: {p.Item} 운반 중 바뀜 — 넣지 못함(표시 지움, 정리 운반 끝)";
            }
            case StorageEventKind.UnusedCarryStored:
            {
                var p = ev.Payload as UnusedCarryStoredPayload;
                if (p == null) return "";
                return p.MatchedPlanned
                    ? $"unused: {p.Item} → [안 씀] {p.DestWhere} 옮김(상자 장비 판단대로)"
                    : $"unused: {p.Item} → {p.DestWhere} 넣음([안 씀] {p.PlannedChest} 아님 — 그 상자에 자리가 없었음)";
            }
            case StorageEventKind.GearMoveDeferred:
            {
                var p = ev.Payload as GearMoveDeferredNote;
                return p == null ? "" : AIUnusedMove.FormatDeferred(p);
            }
            case StorageEventKind.UnusedNoRoom:
            {
                var p = ev.Payload as UnusedNoRoomPayload;
                return p == null ? "" : AIUnusedMove.WaitEvent(p.WaitingCount, p.HasUnusedChest);
            }
            case StorageEventKind.GearStepSkipped:
            {
                var p = ev.Payload as GearStepSkippedPayload;
                return p == null ? "" : AIUnusedMove.FormatStepSkipped(p.Item, p.Slot, p.StepWhy, p.BagRead);
            }
            case StorageEventKind.GearMoved:
            {
                var p = ev.Payload as GearMovedPayload;
                if (p == null) return "";
                return p.ToShare
                    ? $"gear: {p.Item} 가방 칸 {p.Slot} 나눔 → 장비 상자 {p.DestWhere} 넣음(씀(나눔))"
                    : $"gear: {p.Item} 가방 칸 {p.Slot} → [안 씀] {p.DestWhere} 넣음";
            }
            case StorageEventKind.TidyMoved:
            {
                var p = ev.Payload as TidyMovedPayload;
                if (p == null) return "";
                string role = p.ChestRole.Text;
                return $"tidy: {p.Item} {p.Count} → {(role == "" ? "" : role + " ")}{p.DestWhere}";
            }
            case StorageEventKind.TidyFailed:
            {
                var p = ev.Payload as TidyFailedPayload;
                if (p == null) return "";
                string why = string.IsNullOrEmpty(p.SkillReason) && p.Kind == TidyFailKind.NoChestRoute ? "넣을 상자 줄을 만들지 못함(길·자리)" : p.SkillReason;
                return $"tidy: {p.Item} 넣기 못 함 — {why}";
            }
            case StorageEventKind.TidySpecialMissing:
            {
                var p = ev.Payload as TidySpecialMissingPayload;
                return p == null ? "" : $"tidy: 상자에 넣었던 {p.Item}이(가) 본 기지 상자에서 안 보임 — 넣은 귀한 물건 목록에서 뺌";
            }
            case StorageEventKind.StashPlanKept:
            {
                var p = ev.Payload as StashPlanKeptPayload;
                return p == null ? "" : $"stash: {p.Item} {p.KeptCount} 남김 — 남은 단계가 씀";
            }
            case StorageEventKind.DeferLetGo:
            {
                var p = ev.Payload as DeferLetGoPayload;
                return p == null ? "" : AIChestSortDefer.LetGoText(p.Item);
            }
            case StorageEventKind.DepositNoChest:
            {
                var p = ev.Payload as DepositNoChestPayload;
                return p == null ? "" : $"{AIChestSortDefer.NoChestWho(p.CarriedOnly)} {p.Item} {p.Count}개를 넣을 공용 상자가 없음(내 기억에 있고 길을 알며 자리가 있는 {p.BaseWord?.Text ?? ""} 상자 없음) — 가방에 둠";
            }
            case StorageEventKind.DepositOverflow:
            {
                var p = ev.Payload as DepositOverflowPayload;
                return p == null ? "" : AIStoreRoute.DepositOverText(p.Group, p.Item, p.X, p.Y, p.DestRole);
            }
            case StorageEventKind.StoreNoRoom:
            {
                var p = ev.Payload as StoreNoRoomSnap;
                return p == null ? "" : AIStoreRoute.FormatNoRoom(p);
            }
            case StorageEventKind.TidyNoChest:
            {
                var p = ev.Payload as TidyNoChestPayload;
                if (!string.IsNullOrEmpty(p?.Reason)) return $"tidy: {p.Reason} — 가방에 둠";
                return p == null ? "" : $"tidy: 정리할 공용 상자 없음 — {p.Item} {p.Count}개는 가방에 둠(내 기억에 있고 길을 아는 {p.BaseWord?.Text ?? ""} 상자 없음)";
            }
            case StorageEventKind.UnusedChestAssigned:
            {
                var p = ev.Payload as UnusedChestAssignedPayload;
                return p == null ? "" : $"unused: 빈 상자 {p.X},{p.Y}을(를) {p.Role.Text} 상자로 정함(안 쓰는 장비 모음, 누구나 꺼내 씀)";
            }
            case StorageEventKind.TidyQuickStack:
            {
                var p = ev.Payload as TidyQuickStackPayload;
                return p == null ? "" : AIQuickStackRules.EventText(p.Kinds, p.Count, p.Chests, p.UnknownKinds, p.UnknownCount);
            }
            default:
                return "";
        }
    }
}
