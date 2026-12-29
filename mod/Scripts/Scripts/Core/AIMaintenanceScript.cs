// Maintenance step script rules, repair queue state, slot ordering, and station selection (Unity-free).
using System;
using System.Collections.Generic;

public sealed class MaintenanceScriptParams : StepScriptParams
{
    public float RetrySeconds = 1.5f;
    public int MaxConsecutiveErrors = 3;
    public float MaxPostedWaitSeconds = 15f;
    public int MaxNoConfirmRetries = 2;
    public float ExcludedRetryCapSeconds = 3f;
    public int MaxStandRetries = 12;
    public int MaxSameKeyRepeats = 5;

    public static readonly MaintenanceScriptParams Default = new MaintenanceScriptParams();
    public static MaintenanceScriptParams For(string memberId) => CombatRetreatStepHook.Apply(memberId, Default);
}

public enum MaintRole
{
    None,
    Recover,
    Repair,
    Reinforce,
    Upgrade,
    Salvage,
    UnusedTake,
    ScrapFetch,
    StationWalk,
}

public sealed class MaintRow : StepRow
{
    public MaintRole Role;
    public string StationWhere = "";
    public int TargetSlot = -1;
}

public sealed class MaintScriptFacts : StepFacts
{
    public string StepKey = "";
    public string Mode = "";
    public string NamedStationWhere = "";
    public bool Running;
    public bool RunningMaintWork;
    public bool GoalDoneNow;
    public string GoalDoneWhy = "";
    public MaintenanceGoalDoneFact GoalDoneFact;
    public bool SalvageUnconfirmed;
    public bool PostedWaiting;
    public float PostedWaitElapsed;
    public bool MinimalBuild;
    public bool UpgradePendingHold;
    public string UpgradePendingWhy = "";
    public string UpgradePendingItem = "";
    public bool AllSkippedFull;
    public bool ReadFailed;
    public int ReadFailCount;
    public bool BlockedNow;
    public bool UnconfirmedLimitBlocked;
    public string BlockedWhy = "";
    public StepWhy BlockedKind;
    public bool MoveBlocked;
    public ChestBlock ScrapFailure;
    public string ScrapFailureItem = AIRepairFacts.ScrapItemName;   // the item of ScrapFailure's errand
    public List<string> RelatedItems;
    public bool CheckDoneDeferred;
    public bool FilteredAllRows;
    public int ConfirmedCount;
}

public enum MaintPickKind
{
    Action,
    StandRetry,
    TriggerCheckDone,
    Complete,
    Block,
}

public sealed class MaintPick : StepPick
{
    public MaintPickKind Kind;
    public float RetrySeconds;
    public string CompletedWhy = "";
    public string BlockedWhy = "";
    public StepWhy BlockedKind;
    public bool MoveBlocked;
    public bool FacilityAccess;
    public List<string> RelatedItems;
}

public sealed class MaintSlotRank
{
    public int Slot = -1;
    public string ItemId = "";
    public int Id;
    public int Variation;
    public int AuxDataIndex;
    public int Level;
    public int Rarity;
    public int Amount;
    public int MaxDurability;
    public bool Broken => Amount <= 0;
}

public struct MaintStationOption
{
    public string Where;
    public int X;
    public int Y;
    public bool InView;
    public bool CanActNow;
    public bool HasCachedRoute;
    public int RouteSteps;
    public float Dist;
    public bool Exhausted;
}

public struct RepairSlotProbe
{
    public bool Eligible;
    public bool ReadFailed;
    public bool AlreadyFull;
    public string ItemId;
    public int Variation;
    public int AuxDataIndex;
}

// One target of a repair queue. id 0: the slot is the target, whatever piece stands in it; else the piece is followed to its slot now.
public struct RepairPin
{
    public readonly SlotPin Pin;
    public bool PendingRead;
    public bool FullAtStart;
    public int Shown => Pin?.Shown ?? -1;
    public int Slot => Pin?.Slot ?? -1;
    public string ItemId => Pin?.Item ?? "";
    public int Variation => Pin?.Variation ?? 0;
    public int AuxDataIndex => Pin?.Aux ?? 0;

    public RepairPin(int slot, string itemId, int variation, int auxDataIndex, bool pendingRead = false, bool fullAtStart = false, int id = 0)
    {
        Pin = new SlotPin(slot, itemId, variation, id, auxDataIndex);
        PendingRead = pendingRead;
        FullAtStart = fullAtStart;
    }

    public bool Matches(string itemId, int variation, int auxDataIndex)
        => string.Equals(ItemId ?? "", itemId ?? "", StringComparison.Ordinal)
        && Variation == variation
        && AuxDataIndex == auxDataIndex;
}

// Single progress source of truth for the in-place goals: repair and reinforce, one piece or a batch.
public sealed class GoalRepairState
{
    public int GoalRev = -1;
    public string Mode = "repair";
    public string Word => AIMaintenanceRules.ModeWord(Mode);
    public bool IsBatch;
    public readonly List<RepairPin> Queue = new List<RepairPin>();
    public int Cursor;
    public readonly List<(int Slot, string ItemId)> DoneItems = new List<(int, string)>();
    public readonly List<(int Slot, string ItemId)> SkippedFull = new List<(int, string)>();
    public readonly List<(int Slot, string ItemId)> SkippedChanged = new List<(int, string)>();
    public readonly List<(int Slot, string ItemId, string Why)> SkippedShort = new List<(int, string, string)>();   // its materials cannot be had
    public StepWhy ShortKind;   // of the first piece of SkippedShort
    public readonly List<string> ShortItems = new List<string>();   // the materials lacking over SkippedShort
    public readonly HashSet<long> ConfirmedRuns = new HashSet<long>();
    public readonly HashSet<long> UnconfirmedRuns = new HashSet<long>();
    public string PinnedWhere = "";
    public readonly Dictionary<int, int> NoConfirmRetriesBySlot = new Dictionary<int, int>();   // by RepairPin.Shown
    public bool ReadFailed;
    public int ReadFailCount;
    public bool NeedsQueueRefresh;

    // A goal that leaves out the pieces it cannot do and goes on with the rest.
    public bool LeavesOut => IsBatch && Mode == "reinforce";
    // Nothing a goal started again would not find out by itself: no piece done, short or changed yet.
    public bool NothingToLose => DoneItems.Count == 0 && SkippedShort.Count == 0 && SkippedChanged.Count == 0;
    public bool HasCurrent => Cursor >= 0 && Cursor < Queue.Count;
    public RepairPin CurrentPin => HasCurrent ? Queue[Cursor] : default;
    public bool AllSkippedFull => Queue.Count > 0 && Cursor >= Queue.Count && DoneItems.Count == 0 && SkippedChanged.Count == 0 && SkippedFull.Count == Queue.Count;
    public bool IsCompleted => Queue.Count > 0 && Cursor >= Queue.Count && (LeavesOut || SkippedChanged.Count == 0) && DoneItems.Count >= 1;
    public bool EndedWithSkippedChanged => Queue.Count > 0 && Cursor >= Queue.Count && SkippedChanged.Count > 0;

    public bool CanRunPin(int slot, string itemId, int variation, int auxDataIndex)
        => HasCurrent && Queue[Cursor].Slot == slot && Queue[Cursor].Matches(itemId, variation, auxDataIndex);

    // Records a confirmed repair once per run id within this goal revision. slot: the target's RepairPin.Shown.
    public bool RecordConfirmed(long runId, int postedRev, bool repaired, int slot = -1, string itemId = "")
    {
        if (!repaired || postedRev != GoalRev || runId <= 0 || !ConfirmedRuns.Add(runId))
            return false;
        if (HasCurrent && (slot < 0 || Queue[Cursor].Shown == slot))
        {
            var pin = Queue[Cursor];
            DoneItems.Add((pin.Slot, string.IsNullOrEmpty(pin.ItemId) ? (itemId ?? "") : pin.ItemId));
            NoConfirmRetriesBySlot.Remove(pin.Shown);
            Cursor++;
        }
        else if (slot >= 0)
        {
            int idx = -1;
            for (int i = Cursor; i < Queue.Count; i++)
            {
                if (Queue[i].Shown == slot) { idx = i; break; }
            }
            string id = idx >= 0 ? Queue[idx].ItemId : (itemId ?? "");
            DoneItems.Add((idx >= 0 ? Queue[idx].Slot : slot, id));
            NoConfirmRetriesBySlot.Remove(slot);
            if (idx == Cursor) Cursor++;
        }
        else
        {
            DoneItems.Add((-1, itemId ?? ""));
        }
        return true;
    }

    // Records an unconfirmed repair outcome at most once per run id for a target (slot: its RepairPin.Shown).
    public int NoteUnconfirmedRetry(long runId, int slot)
    {
        NoConfirmRetriesBySlot.TryGetValue(slot, out int count);
        if (runId > 0 && !UnconfirmedRuns.Add(runId))
            return count;
        count++;
        NoConfirmRetriesBySlot[slot] = count;
        return count;
    }

    public void ResolveCurrentPin(string itemId, int variation, int auxDataIndex)
    {
        if (!HasCurrent) return;
        Queue[Cursor] = new RepairPin(Queue[Cursor].Shown, itemId, variation, auxDataIndex);
    }

    public void SkipCurrentFull()
    {
        if (!HasCurrent) return;
        var pin = Queue[Cursor];
        SkippedFull.Add((pin.Slot, pin.ItemId ?? ""));
        Cursor++;
    }

    public void SkipCurrentChanged()
    {
        if (!HasCurrent) return;
        var pin = Queue[Cursor];
        SkippedChanged.Add((pin.Slot, pin.ItemId ?? ""));
        Cursor++;
    }

    // kind, items: the block of the materials that cannot be had.
    public void SkipCurrentShort(string why, StepWhy kind, IList<string> items)
    {
        if (!HasCurrent) return;
        var pin = Queue[Cursor];
        if (SkippedShort.Count == 0) ShortKind = kind;
        SkippedShort.Add((pin.Slot, pin.ItemId ?? "", why ?? ""));
        for (int i = 0; i < items.Count; i++) if (!ShortItems.Contains(items[i])) ShortItems.Add(items[i]);
        Cursor++;
    }

    // Every piece a LeavesOut goal left out so far, with why.
    public (int Slot, string ItemId, string Why)[] NotDoneItems()
    {
        var items = new List<(int, string, string)>(SkippedShort);
        foreach (var x in SkippedChanged) items.Add((x.Slot, x.ItemId, $"다른 장비로 바뀌었거나 {Word}할 수 없음"));
        foreach (var x in SkippedFull) items.Add((x.Slot, x.ItemId, $"이미 최대로 {Word}됨"));
        return items.ToArray();
    }

    public int[] RemainingSlots() => CopyRemainingSlots(this);

    public static int[] CopyRemainingSlots(GoalRepairState rg)
    {
        if (rg == null || !rg.HasCurrent) return new int[0];
        var result = new List<int>(rg.Queue.Count - rg.Cursor);
        for (int i = rg.Cursor; i < rg.Queue.Count; i++) if (!rg.Queue[i].Pin.Out) result.Add(rg.Queue[i].Slot);
        return result.ToArray();
    }

    public string PartialDoneWords()
    {
        string left = LeavesOut ? AIMaintenanceFacts.NotDoneWords(NotDoneItems()) : "";
        if (DoneItems.Count == 0) return left;
        var parts = new List<string>(DoneItems.Count);
        for (int i = 0; i < DoneItems.Count; i++)
            parts.Add($"슬롯 {DoneItems[i].Slot} {DoneItems[i].ItemId}");
        return $"{DoneItems.Count}개 {Word} 완료({string.Join(", ", parts)})" + (left == "" ? "" : ", " + left);
    }

    public string SkippedChangedWords()
    {
        if (SkippedChanged.Count == 0) return "";
        var parts = new List<string>(SkippedChanged.Count);
        for (int i = 0; i < SkippedChanged.Count; i++)
            parts.Add($"슬롯 {SkippedChanged[i].Slot} {SkippedChanged[i].ItemId}");
        return $"교체된 슬롯({string.Join(", ", parts)})";
    }

    public string SkippedFullWords()
    {
        if (SkippedFull.Count == 0) return "";
        var parts = new List<string>(SkippedFull.Count);
        for (int i = 0; i < SkippedFull.Count; i++)
            parts.Add($"슬롯 {SkippedFull[i].Slot} {SkippedFull[i].ItemId}");
        return $"이미 최대 내구도 건너뜀({string.Join(", ", parts)})";
    }
}

public enum UnusedSalvagePhase
{
    Loading = 0,
    Salvaging = 1,
}

public enum UnusedSalvageStep
{
    TakeNext = 0,
    SalvageCarried = 1,
    Done = 2,
    Block = 3,
}

// One piece of a salvage goal: its pin, and its exact values when the goal took it (Stamp.Id 0: not read then).
public struct SalvageBatchPin
{
    public readonly SlotPin Pin;
    public readonly InventoryStamp Stamp;
    public int Slot => Pin?.Slot ?? -1;
    public string ItemId => Pin?.Item ?? "";

    public SalvageBatchPin(SlotPin pin, InventoryStamp stamp) { Pin = pin; Stamp = stamp; }
    public SalvageBatchPin(int slot, string itemId, InventoryStamp stamp)
        : this(new SlotPin(slot, itemId, stamp.Variation, stamp.Id, stamp.Aux), stamp) { }
}

// Single progress source of truth for batch salvage goals (bag slots:[...] and the main base's 안 씀 gear from:"unused").
public sealed class GoalSalvageState
{
    public const int MaxCarryBatch = 6;
    public const int BagReserveEmpty = 2;

    public int GoalRev = -1;
    public bool FromUnused;
    public int TargetCount = -1;
    public int DoneBefore;   // from:"unused" with a count: what this plan step salvaged before it was started again (counts to TargetCount, not in DoneItems)
    public string PinnedWhere = "";

    public readonly List<SalvageBatchPin> Queue = new List<SalvageBatchPin>();
    public int Cursor;

    public UnusedSalvagePhase Phase = UnusedSalvagePhase.Loading;
    public readonly List<SalvageBatchPin> Carried = new List<SalvageBatchPin>();
    public bool UnusedExhausted;
    public string Left = "";   // from:"unused": the pieces left out at the last look, in words
    public bool Rematched;     // from:"unused": every chest's records were matched since the last piece taken, with none to take then

    public readonly List<(int Slot, string ItemId, int Scrap)> DoneItems = new List<(int, string, int)>();
    public int TotalScrapGained;
    public readonly HashSet<long> ConfirmedRuns = new HashSet<long>();

    public bool HasCurrent => FromUnused
        ? (Phase == UnusedSalvagePhase.Salvaging && Carried.Count > 0)
        : (Cursor >= 0 && Cursor < Queue.Count);

    public SalvageBatchPin CurrentPin => FromUnused
        ? (Carried.Count > 0 ? Carried[0] : default)
        : (Cursor >= 0 && Cursor < Queue.Count ? Queue[Cursor] : default);

    public int DoneInAll => DoneBefore + DoneItems.Count;
    public bool TargetReached => TargetCount > 0 && DoneInAll >= TargetCount;

    public bool IsCompleted => FromUnused
        ? (DoneItems.Count >= 1 && (TargetReached || (UnusedExhausted && Carried.Count == 0)))
        : (Queue.Count > 0 && Cursor >= Queue.Count && DoneItems.Count >= 1);

    public bool RecordConfirmed(long runId, int postedRev, int slot, string itemId, int scrapDelta)
    {
        if (postedRev != GoalRev || runId <= 0 || !ConfirmedRuns.Add(runId))
            return false;
        int gained = Math.Max(0, scrapDelta);
        string id = itemId ?? "";
        if (FromUnused)
        {
            if (Carried.Count > 0 && (slot < 0 || Carried[0].Slot == slot))
            {
                if (string.IsNullOrEmpty(id)) id = Carried[0].ItemId;
                if (slot < 0) slot = Carried[0].Slot;
                Carried.RemoveAt(0);
            }
            if (Carried.Count == 0 && !TargetReached)
                Phase = UnusedSalvagePhase.Loading;
        }
        else
        {
            if (Cursor >= 0 && Cursor < Queue.Count && (slot < 0 || Queue[Cursor].Slot == slot))
            {
                if (string.IsNullOrEmpty(id)) id = Queue[Cursor].ItemId;
                if (slot < 0) slot = Queue[Cursor].Slot;
                Cursor++;
            }
        }
        DoneItems.Add((slot, id, gained));
        TotalScrapGained += gained;
        return true;
    }

    public void RecordTaken(int slot, string itemId, InventoryStamp stamp)
    {
        if (!FromUnused || slot < 0 || stamp.Id == 0) return;
        Carried.Add(new SalvageBatchPin(slot, itemId, stamp));
        Rematched = false;
    }

    public UnusedSalvageStep AdvanceUnusedPhase(int nonHeldEmpty, bool hasUnusedCandidate, StepWhy noCandidateWhy, out StepWhy blockWhy)
    {
        blockWhy = StepWhy.None;
        if (!FromUnused) { blockWhy = StepWhy.Stalled; return UnusedSalvageStep.Block; }
        if (TargetReached) return UnusedSalvageStep.Done;

        if (Phase == UnusedSalvagePhase.Salvaging)
        {
            if (Carried.Count > 0) return UnusedSalvageStep.SalvageCarried;
            Phase = UnusedSalvagePhase.Loading;
        }

        bool underTarget = TargetCount < 0 || DoneInAll + Carried.Count < TargetCount;
        bool roomForNext = Carried.Count == 0 ? nonHeldEmpty >= 1 : nonHeldEmpty >= BagReserveEmpty + 1;
        if (Carried.Count < MaxCarryBatch && underTarget && roomForNext && hasUnusedCandidate)
            return UnusedSalvageStep.TakeNext;

        if (Carried.Count > 0)
        {
            Phase = UnusedSalvagePhase.Salvaging;
            return UnusedSalvageStep.SalvageCarried;
        }

        if (!hasUnusedCandidate && noCandidateWhy == StepWhy.NoItem)
        {
            UnusedExhausted = true;
            if (DoneItems.Count >= 1) return UnusedSalvageStep.Done;
            blockWhy = StepWhy.NoItem;
            return UnusedSalvageStep.Block;
        }
        if (!roomForNext)
        {
            blockWhy = StepWhy.BagNoRoom;
            return UnusedSalvageStep.Block;
        }
        blockWhy = noCandidateWhy != StepWhy.None ? noCandidateWhy : StepWhy.Stalled;
        return UnusedSalvageStep.Block;
    }

    public (int Slot, string ItemId)[] DoneSlotItems()
    {
        if (DoneItems.Count == 0) return Array.Empty<(int, string)>();
        var arr = new (int, string)[DoneItems.Count];
        for (int i = 0; i < DoneItems.Count; i++) arr[i] = (DoneItems[i].Slot, DoneItems[i].ItemId ?? "");
        return arr;
    }

    public string PartialDoneWords()
    {
        if (DoneItems.Count == 0) return "";
        var parts = new List<string>(DoneItems.Count);
        for (int i = 0; i < DoneItems.Count; i++)
            parts.Add(DoneItems[i].Slot >= 0 ? $"슬롯 {DoneItems[i].Slot} {DoneItems[i].ItemId}" : DoneItems[i].ItemId);
        return $"{AIMaintenanceFacts.DoneCountWords(DoneItems.Count, DoneBefore)} 분해 완료({string.Join(", ", parts)}), 폐품 +{TotalScrapGained}";
    }
}

public static class AIMaintenanceScript
{
    public const int AutoRepairPercent = 60;

    public static bool NeedsAutoRepair(int amount, int maxDurability)
        => maxDurability > 0 && (long)amount * 100L < (long)maxDurability * AutoRepairPercent;

    public static bool NeedsExplicitRepair(int amount, int maxDurability)
        => maxDurability > 0 && amount < maxDurability;

    public static int[] CopySlots(int[] src)
    {
        if (src == null) return null;
        var dst = new int[src.Length];
        for (int i = 0; i < src.Length; i++) dst[i] = src[i];
        return dst;
    }

    // Order-sensitive equality for repair slot lists (null and empty are equal; [4,51] != [51,4]).
    public static bool SameRepairSlots(int[] a, int[] b)
    {
        int al = a != null ? a.Length : 0;
        int bl = b != null ? b.Length : 0;
        if (al != bl) return false;
        for (int i = 0; i < al; i++) if (a[i] != b[i]) return false;
        return true;
    }

    // Filters and deterministically orders repairable slots: Level desc -> Rarity desc -> Broken desc -> Ratio asc -> Slot asc.
    public static List<MaintSlotRank> PickRepairOrder(List<MaintSlotRank> all, string itemFilter, bool explicitTarget)
    {
        var result = new List<MaintSlotRank>();
        if (all == null || all.Count == 0) return result;
        string filterBase = string.IsNullOrEmpty(itemFilter) ? "" : itemFilter.Split('#')[0];
        for (int i = 0; i < all.Count; i++)
        {
            var r = all[i];
            if (r == null || r.MaxDurability <= 0) continue;
            if (filterBase.Length > 0 && !string.Equals(r.ItemId ?? "", filterBase, StringComparison.Ordinal))
                continue;
            bool ok = explicitTarget ? NeedsExplicitRepair(r.Amount, r.MaxDurability) : NeedsAutoRepair(r.Amount, r.MaxDurability);
            if (!ok) continue;
            result.Add(r);
        }
        result.Sort((a, b) =>
        {
            int c = b.Level.CompareTo(a.Level);
            if (c != 0) return c;
            c = b.Rarity.CompareTo(a.Rarity);
            if (c != 0) return c;
            int ba = a.Amount <= 0 ? 1 : 0;
            int bb = b.Amount <= 0 ? 1 : 0;
            c = bb.CompareTo(ba);
            if (c != 0) return c;
            long ra = (long)a.Amount * b.MaxDurability;
            long rb = (long)b.Amount * a.MaxDurability;
            c = ra.CompareTo(rb);
            if (c != 0) return c;
            return a.Slot.CompareTo(b.Slot);
        });
        return result;
    }

    // The queue's order: a reinforcement keeps the order its targets come in, a repair ranks what needs it.
    public static List<MaintSlotRank> QueueOrder(string mode, List<MaintSlotRank> ranks, string itemFilter, bool explicitTarget)
    {
        if (mode != "reinforce") return PickRepairOrder(ranks, itemFilter, explicitTarget);
        string item = itemFilter.Split('#')[0];
        return ranks.FindAll(r => item == "" || r.ItemId == item);
    }

    // Populates the goal's repair queue while preserving every requested slot across transient read failures and full-durability items.
    public static void InitRepairQueue(
        GoalRepairState rg,
        int[] slots,
        bool all,
        int singleSlot,
        string itemFilter,
        Func<int, RepairSlotProbe> checkSlot,
        Func<(List<MaintSlotRank> ranks, bool readFailed)> collectRanks)
    {
        if (rg == null) return;
        if (slots != null && slots.Length > 0)
        {
            bool anyReadFailed = false;
            for (int i = 0; i < slots.Length; i++)
            {
                int sl = slots[i];
                var probe = checkSlot(sl);
                if (probe.ReadFailed)
                {
                    anyReadFailed = true;
                    rg.Queue.Add(new RepairPin(sl, "", 0, 0, pendingRead: true, fullAtStart: false));
                }
                else if (probe.AlreadyFull && !string.IsNullOrEmpty(probe.ItemId))
                {
                    rg.Queue.Add(new RepairPin(sl, probe.ItemId, probe.Variation, probe.AuxDataIndex, pendingRead: false, fullAtStart: true));
                }
                else
                {
                    rg.Queue.Add(new RepairPin(sl, probe.ItemId ?? "", probe.Variation, probe.AuxDataIndex));
                }
            }
            if (anyReadFailed)
            {
                rg.ReadFailed = true;
                rg.ReadFailCount = 1;
            }
            return;
        }

        if (all)
        {
            var collected = collectRanks();
            var ordered = QueueOrder(rg.Mode, collected.ranks, itemFilter ?? "", explicitTarget: false);
            for (int i = 0; i < ordered.Count; i++)
            {
                var r = ordered[i];
                rg.Queue.Add(new RepairPin(r.Slot, r.ItemId, r.Variation, r.AuxDataIndex, id: r.Id));
            }
            if (ordered.Count == 0 && collected.readFailed)
            {
                rg.ReadFailed = true;
                rg.ReadFailCount = 1;
                rg.NeedsQueueRefresh = true;
            }
            return;
        }

        if (singleSlot >= 0)
        {
            var probe = checkSlot(singleSlot);
            if (probe.ReadFailed)
            {
                rg.Queue.Add(new RepairPin(singleSlot, "", 0, 0, pendingRead: true, fullAtStart: false));
                rg.ReadFailed = true;
                rg.ReadFailCount = 1;
            }
            else if (probe.AlreadyFull && !string.IsNullOrEmpty(probe.ItemId))
            {
                rg.Queue.Add(new RepairPin(singleSlot, probe.ItemId, probe.Variation, probe.AuxDataIndex, pendingRead: false, fullAtStart: true));
            }
            else
            {
                rg.Queue.Add(new RepairPin(singleSlot, probe.ItemId ?? "", probe.Variation, probe.AuxDataIndex));
            }
            return;
        }

        var singleCollected = collectRanks();
        bool explicitTarget = !string.IsNullOrEmpty(itemFilter);
        var singleOrdered = PickRepairOrder(singleCollected.ranks, itemFilter ?? "", explicitTarget);
        if (singleOrdered.Count > 0)
        {
            var top = singleOrdered[0];
            rg.Queue.Add(new RepairPin(top.Slot, top.ItemId, top.Variation, top.AuxDataIndex, id: top.Id));
        }
        else if (singleCollected.readFailed)
        {
            rg.ReadFailed = true;
            rg.ReadFailCount = 1;
            rg.NeedsQueueRefresh = true;
        }
    }

    // Validates and advances the repair queue cursor, re-reading deferred pins and counting read failures only when requested.
    public static bool AdvanceRepairQueue(
        GoalRepairState rg,
        int[] slots,
        bool all,
        int singleSlot,
        string itemFilter,
        bool countReadFailure,
        Func<int, RepairSlotProbe> checkSlot,
        Func<(List<MaintSlotRank> ranks, bool readFailed)> collectRanks,
        int maxNoConfirmRetries,
        out bool allSkippedFull,
        out bool readFailed,
        out int readFailCount,
        out bool unconfirmedLimit,
        out StepWhy blockKind,
        out string blockWhy,
        out List<string> relatedItems)
    {
        allSkippedFull = false;
        readFailed = false;
        readFailCount = 0;
        unconfirmedLimit = false;
        blockKind = StepWhy.None;
        blockWhy = "";
        relatedItems = null;

        if (rg == null)
        {
            blockKind = StepWhy.Stalled;
            blockWhy = "정비 목표 상태를 초기화하지 못함";
            return false;
        }

        if (rg.Queue.Count == 0 && rg.NeedsQueueRefresh)
        {
            var collected = collectRanks();
            bool explicitTarget = !all && !string.IsNullOrEmpty(itemFilter);
            var ordered = QueueOrder(rg.Mode, collected.ranks, itemFilter ?? "", explicitTarget);
            if (ordered.Count > 0)
            {
                int limit = all ? ordered.Count : 1;
                for (int i = 0; i < limit; i++)
                {
                    var r = ordered[i];
                    rg.Queue.Add(new RepairPin(r.Slot, r.ItemId, r.Variation, r.AuxDataIndex, id: r.Id));
                }
                rg.NeedsQueueRefresh = false;
                rg.ReadFailed = false;
                rg.ReadFailCount = 0;
            }
            else if (collected.readFailed)
            {
                rg.ReadFailed = true;
                if (countReadFailure) rg.ReadFailCount++;
                readFailed = true;
                readFailCount = rg.ReadFailCount;
                return false;
            }
            else
            {
                rg.NeedsQueueRefresh = false;
                rg.ReadFailed = false;
                rg.ReadFailCount = 0;
            }
        }

        while (rg.HasCurrent)
        {
            var pin = rg.CurrentPin;
            if (pin.FullAtStart)
            {
                rg.SkipCurrentFull();
                continue;
            }
            if (pin.Pin.Out)
            {
                rg.SkipCurrentChanged();
                continue;
            }
            var probe = checkSlot(pin.Slot);
            if (probe.ReadFailed)
            {
                rg.ReadFailed = true;
                if (countReadFailure) rg.ReadFailCount++;
                readFailed = true;
                readFailCount = rg.ReadFailCount;
                return false;
            }
            if (pin.PendingRead)
            {
                rg.ResolveCurrentPin(probe.ItemId, probe.Variation, probe.AuxDataIndex);
                // the goal named its item: another one in the slot by now is not it
                if (!string.IsNullOrEmpty(itemFilter) && !string.Equals(probe.ItemId, itemFilter, StringComparison.Ordinal))
                {
                    rg.SkipCurrentChanged();
                    continue;
                }
                if (probe.AlreadyFull && !string.IsNullOrEmpty(probe.ItemId))
                {
                    rg.SkipCurrentFull();
                    continue;
                }
                if (!probe.Eligible || string.IsNullOrEmpty(probe.ItemId))
                {
                    rg.SkipCurrentChanged();
                    continue;
                }
                pin = rg.CurrentPin;
            }
            else
            {
                if (string.IsNullOrEmpty(probe.ItemId) || !pin.Matches(probe.ItemId, probe.Variation, probe.AuxDataIndex))
                {
                    rg.SkipCurrentChanged();
                    continue;
                }
                if (probe.AlreadyFull)
                {
                    rg.SkipCurrentFull();
                    continue;
                }
                if (!probe.Eligible)
                {
                    rg.SkipCurrentChanged();
                    continue;
                }
            }
            if (rg.NoConfirmRetriesBySlot.TryGetValue(pin.Shown, out int retries) && retries >= maxNoConfirmRetries)
            {
                string prefix = rg.PartialDoneWords();
                unconfirmedLimit = true;
                blockKind = StepWhy.Stalled;
                blockWhy = (prefix != "" ? prefix + ", " : "") + $"슬롯 {pin.Slot} {pin.ItemId} {rg.Word} 요청 뒤 내구도 변화 미확인 반복({retries}회)";
                relatedItems = string.IsNullOrEmpty(pin.ItemId) ? null : new List<string> { pin.ItemId };
                return false;
            }
            rg.ReadFailed = false;
            rg.ReadFailCount = 0;
            break;
        }

        if (rg.IsCompleted) return true;
        if (rg.AllSkippedFull) { allSkippedFull = true; return false; }
        if (rg.LeavesOut && rg.Queue.Count > 0 && !rg.HasCurrent)
        {
            blockKind = rg.ShortKind == StepWhy.None ? StepWhy.Stalled : rg.ShortKind;
            blockWhy = $"{rg.Word}한 장비가 없음. " + AIMaintenanceFacts.NotDoneWords(rg.NotDoneItems());
            relatedItems = rg.ShortItems.Count == 0 ? null : new List<string>(rg.ShortItems);
            return false;
        }
        if (rg.EndedWithSkippedChanged)
        {
            string prefix = rg.PartialDoneWords();
            blockKind = StepWhy.Stalled;
            blockWhy = (prefix != "" ? prefix + ", " : "") + rg.SkippedChangedWords() + $" — 대상이 바뀌어 {rg.Word}를 마칠 수 없음";
            return false;
        }
        if (rg.Queue.Count == 0)
        {
            if (rg.ReadFailed)
            {
                if (countReadFailure) rg.ReadFailCount++;
                readFailed = true;
                readFailCount = rg.ReadFailCount;
                return false;
            }
            if (rg.SkippedFull.Count > 0 && rg.SkippedChanged.Count == 0)
            {
                allSkippedFull = true;
                return false;
            }
            blockKind = StepWhy.NothingToDo;
            bool isAutoScope = all || (singleSlot < 0 && string.IsNullOrEmpty(itemFilter) && (slots == null || slots.Length == 0));
            blockWhy = rg.LeavesOut ? AIMaintenanceRules.NoReinforceTargetWords : isAutoScope
                ? AIMaintenanceRules.NoAutoRepairTargetWords
                : "수리 대상 장비가 없음";
            return false;
        }
        return true;
    }

    // Formats the repair completion summary, including any full-durability slots skipped during execution.
    public static string FormatRepairDoneNote(GoalRepairState rg, string reportNote)
    {
        var fact = rg != null && rg.IsBatch
            ? new MaintenanceGoalDoneFact(MaintenanceDoneKind.BatchRepairDone, rg.DoneItems, rg.SkippedFull, reportNote, reinforce: rg.LeavesOut, notDone: rg.LeavesOut ? rg.NotDoneItems() : null)
            : new MaintenanceGoalDoneFact(MaintenanceDoneKind.SingleRepairDone, null, rg?.SkippedFull, reportNote);
        return AIMaintenanceFacts.RenderGoalDone(fact);
    }

    // Returns true when an in-view station is already within interaction range or reachable via a walk-only route without digging.
    public static bool CanActAtVisible(float distToStation, float stationRange, bool hasWalkOnlyRoute)
        => distToStation <= stationRange || hasWalkOnlyRoute;

    // Selects a maintenance station: exact coordinate if goalWhere has '@', else keeps pinnedWhere only when it belongs
    // to the highest available reachability tier (in-view usable -> cached route -> other non-exhausted), otherwise nearest in that tier.
    public static int ChooseMaintenanceStation(
        IReadOnlyList<MaintStationOption> options,
        string goalWhere,
        string pinnedWhere,
        out bool directNamed,
        out bool hasAlternative)
    {
        directNamed = !string.IsNullOrEmpty(goalWhere) && goalWhere.IndexOf('@') >= 0;
        hasAlternative = false;
        if (options == null || options.Count == 0) return -1;

        if (directNamed)
        {
            for (int i = 0; i < options.Count; i++)
            {
                if (string.Equals(options[i].Where, goalWhere, StringComparison.Ordinal))
                    return options[i].Exhausted ? -1 : i;
            }
            return -1;
        }

        int OptionTier(MaintStationOption o) => (o.InView && o.CanActNow) ? 0 : o.HasCachedRoute ? 1 : 2;

        int bestTier = int.MaxValue;
        for (int i = 0; i < options.Count; i++)
        {
            if (options[i].Exhausted) continue;
            int t = OptionTier(options[i]);
            if (t < bestTier) bestTier = t;
        }
        if (bestTier == int.MaxValue) return -1;

        bool HasAlt(int chosen)
        {
            for (int j = 0; j < options.Count; j++)
            {
                if (j == chosen || options[j].Exhausted) continue;
                if (options[j].CanActNow || options[j].HasCachedRoute) return true;
            }
            return false;
        }

        if (!string.IsNullOrEmpty(pinnedWhere))
        {
            for (int i = 0; i < options.Count; i++)
            {
                if (!options[i].Exhausted
                    && string.Equals(options[i].Where, pinnedWhere, StringComparison.Ordinal)
                    && OptionTier(options[i]) == bestTier)
                {
                    hasAlternative = HasAlt(i);
                    return i;
                }
            }
        }

        int PickBest(Func<MaintStationOption, bool> match)
        {
            int best = -1;
            for (int i = 0; i < options.Count; i++)
            {
                var o = options[i];
                if (o.Exhausted || !match(o)) continue;
                if (best < 0
                    || o.Dist < options[best].Dist - 1e-4f
                    || (Math.Abs(o.Dist - options[best].Dist) <= 1e-4f
                        && string.Compare(o.Where ?? "", options[best].Where ?? "", StringComparison.Ordinal) < 0))
                {
                    best = i;
                }
            }
            return best;
        }

        int picked = bestTier == 0 ? PickBest(o => o.InView && o.CanActNow)
            : bestTier == 1 ? PickBest(o => o.HasCachedRoute)
            : PickBest(_ => true);
        if (picked >= 0) hasAlternative = HasAlt(picked);
        return picked;
    }
}

public sealed class MaintenanceScriptState : StepScriptState
{
    public const string CatMaint = "maint";

    public int ConsecutiveErrors;
    public int ConsecutiveStandRetries;
    public float PostedWaitSince = -1f;
    public int LastConfirmedCount;
    public string LastDiscardOrFailKey = "";
    public int ConsecutiveSameKeyFails;   // how often LastDiscardOrFailKey failed or was discarded with nothing done in between
    private readonly Dictionary<string, int> _keyFails = new Dictionary<string, int>(StringComparer.Ordinal);

    private string _stepKey = "";
    private bool _initialized;
    private MaintRole _commitRole;
    private bool _lastFailNamedAccess;

    public MaintenanceScriptState(uint seed) : base(seed) { }

    public override void ClearCommit()
    {
        base.ClearCommit();
        _commitRole = MaintRole.None;
    }

    public static bool Progressed(MaintScriptFacts before, MaintScriptFacts now)
        => before != null && now != null && now.ConfirmedCount > before.ConfirmedCount;

    private void CountKeyFail(string key)
    {
        _keyFails.TryGetValue(key, out int n);
        LastDiscardOrFailKey = key;
        ConsecutiveSameKeyFails = _keyFails[key] = n + 1;
    }

    private void ClearKeyFails()
    {
        _keyFails.Clear();
        LastDiscardOrFailKey = "";
        ConsecutiveSameKeyFails = 0;
        _lastFailNamedAccess = false;
    }

    public void NoteDiscard(string key, float now, MaintenanceScriptParams P)
    {
        if (string.IsNullOrEmpty(key)) return;
        _lastFailNamedAccess = false;
        CountKeyFail(key);
    }

    public void NoteEnd(string key, int status, string reason, float now, MaintenanceScriptParams P, bool walkFailure = false)
    {
        if (P == null) P = MaintenanceScriptParams.Default;
        if (string.IsNullOrEmpty(key)) return;
        bool wasNamedWalk = false;
        if (key == CommitRunKey)
        {
            wasNamedWalk = _commitRole == MaintRole.StationWalk
                || ((_commitRole == MaintRole.Repair || _commitRole == MaintRole.Reinforce || _commitRole == MaintRole.Upgrade || _commitRole == MaintRole.Salvage) && walkFailure);
            ClearCommit();
        }
        if (status == 1)
        {
            CountKeyFail(key);
            _lastFailNamedAccess = wasNamedWalk;
            Defer(key, now + P.FailExcludeSeconds, DeferKind.FailRest, "실패 뒤 잠시 쉼", reason);
        }
        else if (status == 0) ClearKeyFails();
    }

    public MaintPick Decide(IList<MaintRow> rows, MaintScriptFacts f, MaintenanceScriptParams P)
    {
        if (rows == null) rows = new List<MaintRow>(0);
        if (f == null) f = new MaintScriptFacts();
        if (P == null) P = MaintenanceScriptParams.Default;

        var pick = new MaintPick { Seed = Seed };
        float now = f.Now;
        string stepKey = f.StepKey ?? "";

        bool stepChanged = !_initialized || _stepKey != stepKey;
        bool returnedFromAway = _away || (LastDecisionAt > -900f && now - LastDecisionAt > P.AwaySeconds);
        if (stepChanged || returnedFromAway)
        {
            if (stepChanged)
            {
                ConsecutiveErrors = 0;
                ConsecutiveStandRetries = 0;
                PostedWaitSince = -1f;
                LastConfirmedCount = f.ConfirmedCount;
                ClearKeyFails();
                if (f.RunningKey != CommitRunKey) ClearCommit();
            }
            else if (_away)
            {
                PostedWaitSince = -1f;
            }
            _stepKey = stepKey;
            _initialized = true;
            _progressAt = now;
        }
        _away = false;
        LastDecisionAt = now;

        if (f.ConfirmedCount > LastConfirmedCount)
        {
            LastConfirmedCount = f.ConfirmedCount;
            ConsecutiveStandRetries = 0;
            ClearKeyFails();
            _progressAt = now;
        }

        if (f.PostedWaiting)
        {
            if (PostedWaitSince < 0f) PostedWaitSince = now;
        }
        else
        {
            PostedWaitSince = -1f;
        }

        int cont = -1;
        for (int i = 0; i < rows.Count; i++)
        {
            if (rows[i].Kind == "continue") { cont = i; break; }
        }

        bool running = !string.IsNullOrEmpty(f.RunningKey);
        bool ownInterrupt = running && f.RunningKey == CommitRunKey && cont >= 0;
        bool UsableInterrupt(MaintRow r) => !Excluded(r.ExKey, now) && !(running && r.Key == f.RunningKey) && (!r.InHotZone || r.Kind == "retreat");
        bool UsableAction(MaintRow r) => !Excluded(r.ExKey, now) && !RowNearEnemy(r, P) && !r.InHotZone && !(running && r.Key == f.RunningKey);
        LastDangerSpotId = -1;
        bool contHot = cont >= 0 && rows[cont].InHotZone;
        if (contHot && ownInterrupt && CommitCat != CatRetreat && CommitCat != CatEat) { ClearCommit(); ownInterrupt = false; }

        string note = "";
        MaintPick Take(int i, string rule, string why, string cat, string tier)
        {
            if (i < 0)
            {
                pick.Index = -1;
                pick.Kind = MaintPickKind.StandRetry;
                pick.RetrySeconds = P.RetrySeconds;
                pick.Rule = rule;
                pick.Why = why + note;
                pick.Tier = tier;
                Count(rule);
                return pick;
            }
            pick.Index = i;
            pick.Kind = MaintPickKind.Action;
            pick.Rule = rule;
            pick.Why = why + note;
            pick.Tier = tier;
            ConsecutiveStandRetries = 0;
            if (cat != null)
            {
                var r = rows[i];
                bool same = r.ExKey == CommitKey;
                CommitKey = r.ExKey;
                CommitCat = cat;
                CommitTier = tier;
                if (!same) CommitAt = now;
                CommitRunKey = r.Key;
                _commitRole = !string.IsNullOrEmpty(f.NamedStationWhere) && r.StationWhere == f.NamedStationWhere ? r.Role : MaintRole.None;
            }
            Count(rule);
            return pick;
        }

        MaintPick StandRetryPick(string rule, string why, float retrySec, bool countTowardLimit = false, bool namedAccessWait = false)
        {
            if (countTowardLimit)
            {
                ConsecutiveStandRetries++;
                if (ConsecutiveStandRetries > P.MaxStandRetries)
                    return RetryBlock("M-재시도초과", $"정비 연속 재시도 {ConsecutiveStandRetries}회(한도 {P.MaxStandRetries}회)", namedAccessWait);
            }
            pick.Index = -1;
            pick.Kind = MaintPickKind.StandRetry;
            pick.RetrySeconds = retrySec;
            pick.Rule = rule;
            pick.Why = why + note;
            Count(rule);
            return pick;
        }

        MaintPick RetryBlock(string rule, string why, bool facilityAccess)
        {
            var tried = f.ScrapFailure;
            if (tried == null) return BlockPick(StepWhy.Stalled, rule, why, false, f.RelatedItems, facilityAccess);
            return BlockPick(tried.Kind, rule, why + " — " + tried.Words, tried.MoveBlocked, new List<string> { f.ScrapFailureItem });
        }

        MaintPick BlockPick(StepWhy kind, string rule, string why, bool moveBlocked, List<string> related, bool facilityAccess = false)
        {
            pick.Index = -1;
            pick.Kind = MaintPickKind.Block;
            pick.Rule = rule;
            pick.Why = (why ?? "") + note;
            pick.BlockedWhy = string.IsNullOrEmpty(why) ? "정비 진행 불가" : why;
            pick.BlockedKind = kind == StepWhy.None ? StepWhy.Stalled : kind;
            pick.MoveBlocked = moveBlocked;
            pick.FacilityAccess = facilityAccess && kind != StepWhy.ChestNoWay;
            pick.RelatedItems = related != null ? new List<string>(related) : null;
            ClearCommit();
            Count(rule);
            return pick;
        }

        // 1. Common safety and survival interrupts (R1 danger retreat, R3 heal eat, R4 hunger eat).
        float hpFrac = f.MaxHp > 0 ? f.Hp / (float)f.MaxHp : 1f;
        if (hpFrac <= P.FleeHpStart) Careful = true;
        else if (hpFrac >= P.FleeHpEnd) Careful = false;

        var interrupt = Interrupts(rows, f, P, hpFrac, ownInterrupt, cont, UsableInterrupt, Take, out string noRetreat, out string noFood);
        if (interrupt != null) return interrupt;
        note = noRetreat + noFood;

        // 2. Hard timeout and unconfirmed-retry cap preempt in-flight continue so stalled requests cannot wait indefinitely.
        if (f.PostedWaiting)
        {
            float waitElapsed = f.PostedWaitElapsed > 0f ? f.PostedWaitElapsed : (PostedWaitSince >= 0f ? now - PostedWaitSince : 0f);
            if (waitElapsed >= P.MaxPostedWaitSeconds)
                return BlockPick(StepWhy.Stalled, "M-게시처리초과", $"게시한 정비 요청 처리 대기가 제한 시간({AIFmt.F(P.MaxPostedWaitSeconds, 0)}초)을 초과함", false, f.RelatedItems);
        }
        if (f.BlockedNow && f.UnconfirmedLimitBlocked)
            return BlockPick(f.BlockedKind, "M-미확인초과", f.BlockedWhy, f.MoveBlocked, f.RelatedItems);

        // 3. Keep an active maintenance skill or ScrapFetch errand running until it finishes.
        bool ownMaintRunning = cont >= 0 && !contHot && (f.RunningMaintWork || (running && f.RunningKey == CommitRunKey && CommitCat == CatMaint));
        if (ownMaintRunning)
            return Take(cont, "M-진행중계속", "진행 중인 정비 작업 계속", null, CommitTier);

        // 4. Goal completion and unconfirmed salvage closure.
        if (f.GoalDoneNow)
        {
            if (f.CheckDoneDeferred)
                return StandRetryPick("M-완료보류대기", "완료 확인 보류 중(전투·다운)", 1f);
            pick.Index = -1;
            pick.Kind = MaintPickKind.Complete;
            pick.Rule = "M-완료";
            string doneWhy = f.GoalDoneFact != null && f.GoalDoneFact.IsDone
                ? AIMaintenanceFacts.RenderGoalDone(f.GoalDoneFact)
                : f.GoalDoneWhy;
            pick.Why = (string.IsNullOrEmpty(doneWhy) ? "정비 단계 완료 조건 충족" : doneWhy) + note;
            pick.CompletedWhy = string.IsNullOrEmpty(doneWhy) ? "정비 완료 확인" : doneWhy;
            ClearCommit();
            Count(pick.Rule);
            return pick;
        }
        if (f.SalvageUnconfirmed)
        {
            pick.Index = -1;
            pick.Kind = MaintPickKind.TriggerCheckDone;
            pick.Rule = "M-분해미확인";
            pick.Why = "분해 요청 결과 미확인으로 단계 확인" + note;
            ClearCommit();
            Count(pick.Rule);
            return pick;
        }

        // 5. Same-key discard/failure stall cap (nothing done in between).
        if (ConsecutiveSameKeyFails >= P.MaxSameKeyRepeats)
            return RetryBlock("M-같은키반복막힘", $"같은 정비 행동이 성공 없이 {ConsecutiveSameKeyFails}회 실패·폐기됨({LastDiscardOrFailKey})", _lastFailNamedAccess);

        // 6. Posted maintenance request processing wait (under timeout cap checked above).
        if (f.PostedWaiting)
            return StandRetryPick("M-게시처리대기", "게시한 정비 요청 처리 확인 대기", 0.5f);

        // 5. Minimal build wait.
        if (f.MinimalBuild)
            return StandRetryPick("M-최소빌드대기", "최소 빌드 — 다음 빌드에 다시 살핌", P.RetrySeconds);

        // 6. Unrecovered upgrade pending hold (must recover before starting a new upgrade).
        if (f.UpgradePendingHold)
        {
            var rel = string.IsNullOrEmpty(f.UpgradePendingItem) ? null : new List<string> { f.UpgradePendingItem };
            string holdWhy = string.IsNullOrEmpty(f.UpgradePendingWhy)
                ? "기존 미회수 업그레이드 물품이 자기 업그레이드 칸에 남아 있음 — recover로 회수 뒤 다시 업그레이드"
                : f.UpgradePendingWhy;
            return BlockPick(StepWhy.Stalled, "M-미회수잔류막힘", holdWhy, false, rel);
        }

        // 7. All repair queue slots already at full durability with zero repairs performed.
        if (f.AllSkippedFull)
            return BlockPick(StepWhy.NothingToDo, "M-전부최대내구도", f.Mode == "reinforce" ? AIMaintenanceRules.ReinforcedFullWords : "수리 대상 장비가 모두 이미 최대 내구도임", false, null);

        // 8. Transient target read failure.
        if (f.ReadFailed)
        {
            if (f.ReadFailCount >= P.MaxConsecutiveErrors)
                return BlockPick(StepWhy.Stalled, "M-조회실패막힘", "정비 대상 슬롯 조회 실패 반복", false, f.RelatedItems);
            return StandRetryPick("M-조회실패대기", "정비 대상 슬롯 조회 실패 — 잠시 뒤 다시 확인", P.RetrySeconds);
        }

        // 9. Pre-confirmed blocked fact.
        if (f.BlockedNow)
            return BlockPick(f.BlockedKind, "M-사전막힘", f.BlockedWhy, f.MoveBlocked, f.RelatedItems, facilityAccess: f.MoveBlocked);

        // 10. Candidate selection in priority order.
        if (PickMaintAction(rows, f.Mode, UsableAction, out int chosenIdx, out string chosenRule, out string chosenWhy, out string chosenTier))
            return Take(chosenIdx, chosenRule, chosenWhy, CatMaint, chosenTier);

        // 11. No usable candidate: retry on transient/replan/excluded/enemy-avoid conditions, otherwise block without model fallback.
        if (f.Running || f.CheckDoneDeferred || f.FilteredAllRows || f.ReplanPending)
        {
            string waitWhy = f.CheckDoneDeferred ? "완료 확인 보류 중(전투·다운)"
                : f.ReplanPending ? "재계획 대기 중 — 잠시 뒤 다시 살핌"
                : f.FilteredAllRows ? "후보가 필터에서 모두 빠져 다음 빌드에 다시 살핌"
                : "현재 행동 실행 중 — 다음 빌드에 다시 살핌";
            string waitRule = f.ReplanPending ? "M-재계획대기" : "M-잠시대기";
            return StandRetryPick(waitRule, waitWhy, P.RetrySeconds, countTowardLimit: !f.Running && !f.CheckDoneDeferred && !f.ReplanPending);
        }

        if (HasExcludedActionRow(rows, now, _lastFailNamedAccess ? LastDiscardOrFailKey : null, out float minExclRem, out bool matchedLastFail))
        {
            float retrySec = minExclRem < P.ExcludedRetryCapSeconds ? minExclRem : P.ExcludedRetryCapSeconds;
            if (retrySec < 0.1f) retrySec = 0.1f;
            return StandRetryPick("M-제외만료대기", $"가능한 정비 행이 잠시 제외됨({AIFmt.F(minExclRem, 0)}초 남음)", retrySec, countTowardLimit: true, namedAccessWait: matchedLastFail);
        }

        if (HasEnemyBlockedActionRow(rows, P, now, running, f.RunningKey))
            return StandRetryPick("M-적회피대기", "정비 대상 근처에 위험한 적이 있어 잠시 대기", P.RetrySeconds, countTowardLimit: true);

        int hotMaintSpotId = contHot ? rows[cont].HotZoneSpotId : -1;
        string hotMaintWhy = contHot ? DangerWhy(rows[cont].HotZoneWhy) : "";
        if (hotMaintWhy == "")
            for (int i = 0; i < rows.Count; i++)
                if (rows[i].InHotZone && rows[i].Role != MaintRole.None)
                { hotMaintWhy = DangerWhy(rows[i].HotZoneWhy); hotMaintSpotId = rows[i].HotZoneSpotId; break; }
        if (hotMaintWhy != "")
        {
            LastDangerSpotId = hotMaintSpotId;
            _progressAt = now;
            ClearCommit();
            return StandRetryPick(RuleDangerWait, $"정비 작업 위험 구역 대기({hotMaintWhy})", P.RetrySeconds, countTowardLimit: false);
        }

        return BlockPick(
            f.BlockedKind == StepWhy.None ? StepWhy.Stalled : f.BlockedKind,
            "M-후보없음",
            string.IsNullOrEmpty(f.BlockedWhy) ? "실행 가능한 정비 후보 없음" : f.BlockedWhy,
            f.MoveBlocked,
            f.RelatedItems,
            facilityAccess: f.MoveBlocked);
    }

    static bool PickMaintAction(IList<MaintRow> rows, string mode, Func<MaintRow, bool> usable,
        out int index, out string rule, out string why, out string tier)
    {
        int foundIndex = -1;
        string foundRule = "";
        string foundWhy = "";
        string foundTier = "";

        bool PickRole(MaintRole role, string rRule, string rWhy)
        {
            int best = -1;
            for (int i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                if (r.Role != role || !usable(r)) continue;
                if (best < 0 || r.Dist < rows[best].Dist) best = i;
            }
            if (best < 0) return false;
            foundIndex = best;
            foundRule = rRule;
            foundWhy = rWhy;
            foundTier = role.ToString();
            return true;
        }

        bool ok = PickRole(MaintRole.Recover, "M-회수", "자기 업그레이드 칸 pending 물품 회수")
            || PickRole(MaintRole.Repair, "M-수리", "장비 일반 수리 실행")
            || PickRole(MaintRole.Reinforce, "M-강화", "장비 강화 실행")
            || PickRole(MaintRole.Upgrade, "M-업그레이드", "장비 단일 레벨 업그레이드 실행")
            || PickRole(MaintRole.Salvage, "M-분해", "장비 분해 실행")
            || PickRole(MaintRole.UnusedTake, "M-안씀꺼내기", "본 기지 상자에서 분해할 안 씀 장비 꺼냄")
            || (mode == "reinforce"
                ? PickRole(MaintRole.ScrapFetch, "M-재료꺼내기", "강화에 부족한 재료를 상자에서 꺼냄")
                : PickRole(MaintRole.ScrapFetch, "M-폐품꺼내기", "수리에 부족한 폐품 조각을 상자에서 꺼냄"))
            || PickRole(MaintRole.StationWalk, "M-시설이동", "기억한 정비 시설로 이동");
        index = foundIndex;
        rule = foundRule;
        why = foundWhy;
        tier = foundTier;
        return ok;
    }

    bool HasExcludedActionRow(IList<MaintRow> rows, float now, string matchKey, out float minRemaining, out bool matched)
    {
        minRemaining = float.MaxValue;
        bool found = false;
        matched = false;
        bool checkKey = !string.IsNullOrEmpty(matchKey);
        for (int i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            if (r.Role == MaintRole.None) continue;
            if (!TryGetDefer(r.ExKey, now, out var ex)) continue;
            float rem = ex.Until - now;
            if (rem < minRemaining) minRemaining = rem;
            if (checkKey && string.Equals(r.Key, matchKey, StringComparison.Ordinal)) matched = true;
            found = true;
        }
        return found;
    }

    bool HasEnemyBlockedActionRow(IList<MaintRow> rows, MaintenanceScriptParams P, float now, bool running, string runningKey)
    {
        for (int i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            if (r.Role == MaintRole.None) continue;
            if (Excluded(r.ExKey, now) || (running && r.Key == runningKey)) continue;
            if (RowNearEnemy(r, P)) return true;
        }
        return false;
    }
}

// The goal kinds the maintenance rules run.
public sealed class MaintenanceStepRules
{
    public static readonly MaintenanceStepRules It = new MaintenanceStepRules();
    MaintenanceStepRules() { }

    public bool Owns(GoalKind kind) => kind == GoalKind.Maintenance;
}
