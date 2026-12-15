// AIGearSlotHistory — monotonic per-member ring of confirmed gear slot changes and cleared-alert resolution.
// Unity-free (compiled by core-tests, execution-tests, report-capture-tests).
using System;
using System.Collections.Generic;

public enum GearSlotChangeKind
{
    Repaired,          // confirmed repair completion on this slot
    StoredToChest,     // confirmed move or swap out to a chest
    TakenFromChest,    // confirmed move or swap in from a chest
    MovedInBag,        // confirmed bag/hotbar/equipment slot move or direct swap
    Dropped,           // confirmed drop or give to the ground
    MovedToStation,    // confirmed put into own upgrade slot or salvage station slot
    TakenFromStation,  // confirmed return from upgrade or salvage station slot
}

public struct GearSlotChange
{
    public int Slot;
    public string ItemId;
    public int Variation;
    public GearSlotChangeKind Kind;
    public int OtherSlot;
    public int Amount;
    public long Seq;
    public long Unix;
}

public enum SlotDepartureKind
{
    Unknown,
    DepartedBag,
    MovedInBag,
}

public struct SlotDepartureResolution
{
    public SlotDepartureKind Kind;
    public int DestinationSlot;
    public GearSlotChange Change;
}

public sealed class GearSlotHistorySnapshot
{
    public List<GearSlotChange> Entries = new List<GearSlotChange>();
    public long EvictedMaxSeq;
}

public sealed class GearSlotHistoryRing
{
    public const int Capacity = 64;
    private readonly List<GearSlotChange> _entries = new List<GearSlotChange>(Capacity);

    public long CurrentSeq { get; private set; }
    public long EvictedMaxSeq { get; private set; }
    public int Count => _entries.Count;

    public void Record(GearSlotChange change)
    {
        change.ItemId = change.ItemId ?? "";
        if (_entries.Count > 0)
        {
            var last = _entries[_entries.Count - 1];
            if (last.Slot == change.Slot
                && string.Equals(last.ItemId, change.ItemId, StringComparison.Ordinal)
                && last.Variation == change.Variation
                && last.Kind == change.Kind
                && last.OtherSlot == change.OtherSlot
                && change.Unix >= last.Unix
                && change.Unix - last.Unix <= 2)
            {
                return;
            }
        }
        change.Seq = ++CurrentSeq;
        if (_entries.Count >= Capacity)
        {
            long evicted = _entries[0].Seq;
            if (evicted > EvictedMaxSeq) EvictedMaxSeq = evicted;
            _entries.RemoveAt(0);
        }
        _entries.Add(change);
    }

    public bool HasChangeAfter(int slot, long afterSeq)
    {
        for (int i = _entries.Count - 1; i >= 0; i--)
        {
            var e = _entries[i];
            if (e.Seq <= afterSeq) break;
            if (e.Slot == slot) return true;
        }
        return false;
    }

    public GearSlotHistorySnapshot Snapshot()
    {
        var snap = new GearSlotHistorySnapshot
        {
            Entries = new List<GearSlotChange>(_entries.Count),
            EvictedMaxSeq = EvictedMaxSeq,
        };
        for (int i = 0; i < _entries.Count; i++)
            snap.Entries.Add(_entries[i]);
        return snap;
    }

    public void Clear()
    {
        _entries.Clear();
        CurrentSeq = 0;
        EvictedMaxSeq = 0;
    }
}

public enum ClearedAlertKind
{
    ObservedOnly,
    Repaired,
    ReplacedOut,
    ReplacedIn,
}

public struct ClearedAlertResolution
{
    public ClearedAlertKind Kind;
    public GearSlotChange Change;
}

public struct InventoryMoveSlotInfo
{
    public bool IsFloorMove;
    public bool IsBagAmountMove;
    public bool UsesSingleSlotQuantity;
    public bool FromIsPlayer;
    public bool ToIsPlayer;
    public bool SameEntity;
    public int FromSlot;
    public int ToSlot;
    public string BeforeFromId;
    public int BeforeFromVariation;
    public int BeforeFromAmount;
    public bool BeforeFromHasDurability;
    public string BeforeToId;
    public int BeforeToVariation;
    public int BeforeToAmount;
    public bool BeforeToHasDurability;
}

public static class AIGearSlotHistory
{
    private static bool TryMakeChange(int slot, string itemId, int variation, GearSlotChangeKind kind, int otherSlot, int amount, bool hasDurability, long unix, out GearSlotChange change)
    {
        if (!hasDurability || slot < 0 || string.IsNullOrEmpty(itemId))
        {
            change = default;
            return false;
        }
        change = new GearSlotChange
        {
            Slot = slot,
            ItemId = itemId,
            Variation = variation,
            Kind = kind,
            OtherSlot = otherSlot,
            Amount = amount,
            Unix = unix,
        };
        return true;
    }

    // Classifies confirmed inventory moves by endpoint ownership and pre-move slot contents.
    public static void ClassifyInventoryMove(InventoryMoveSlotInfo m, long unix, out GearSlotChange first, out bool hasFirst, out GearSlotChange second, out bool hasSecond)
    {
        first = default;
        second = default;
        hasFirst = false;
        hasSecond = false;

        if (m.IsFloorMove)
        {
            if (m.FromIsPlayer)
                hasFirst = TryMakeChange(m.FromSlot, m.BeforeFromId, m.BeforeFromVariation, GearSlotChangeKind.Dropped, -1, m.BeforeFromAmount, m.BeforeFromHasDurability, unix, out first);
            return;
        }

        if (m.IsBagAmountMove)
        {
            if (m.FromIsPlayer && !m.ToIsPlayer)
                hasFirst = TryMakeChange(m.FromSlot, m.BeforeFromId, m.BeforeFromVariation, GearSlotChangeKind.StoredToChest, -1, m.BeforeFromAmount, m.BeforeFromHasDurability, unix, out first);
            else if (!m.FromIsPlayer && m.ToIsPlayer)
                hasFirst = TryMakeChange(m.ToSlot, m.BeforeFromId, m.BeforeFromVariation, GearSlotChangeKind.TakenFromChest, -1, m.BeforeFromAmount, m.BeforeFromHasDurability, unix, out first);
            else if (m.FromIsPlayer && m.ToIsPlayer && m.FromSlot != m.ToSlot)
                hasFirst = TryMakeChange(m.FromSlot, m.BeforeFromId, m.BeforeFromVariation, GearSlotChangeKind.MovedInBag, m.ToSlot, m.BeforeFromAmount, m.BeforeFromHasDurability, unix, out first);
            return;
        }

        if (m.UsesSingleSlotQuantity)
        {
            if (m.SameEntity && m.FromSlot == m.ToSlot) return;
            if (m.FromIsPlayer && m.ToIsPlayer)
            {
                hasFirst = TryMakeChange(m.FromSlot, m.BeforeFromId, m.BeforeFromVariation, GearSlotChangeKind.MovedInBag, m.ToSlot, m.BeforeFromAmount, m.BeforeFromHasDurability, unix, out first);
                hasSecond = TryMakeChange(m.ToSlot, m.BeforeToId, m.BeforeToVariation, GearSlotChangeKind.MovedInBag, m.FromSlot, m.BeforeToAmount, m.BeforeToHasDurability, unix, out second);
            }
            else if (!m.FromIsPlayer && m.ToIsPlayer)
            {
                hasFirst = TryMakeChange(m.ToSlot, m.BeforeToId, m.BeforeToVariation, GearSlotChangeKind.StoredToChest, -1, m.BeforeToAmount, m.BeforeToHasDurability, unix, out first);
                hasSecond = TryMakeChange(m.ToSlot, m.BeforeFromId, m.BeforeFromVariation, GearSlotChangeKind.TakenFromChest, -1, m.BeforeFromAmount, m.BeforeFromHasDurability, unix, out second);
            }
            else if (m.FromIsPlayer && !m.ToIsPlayer)
            {
                hasFirst = TryMakeChange(m.FromSlot, m.BeforeFromId, m.BeforeFromVariation, GearSlotChangeKind.StoredToChest, -1, m.BeforeFromAmount, m.BeforeFromHasDurability, unix, out first);
                hasSecond = TryMakeChange(m.FromSlot, m.BeforeToId, m.BeforeToVariation, GearSlotChangeKind.TakenFromChest, -1, m.BeforeToAmount, m.BeforeToHasDurability, unix, out second);
            }
        }
    }

    public static void RecordGearMove(GearSlotHistoryRing ring, int slot, string itemId, int variation, bool hasDurability, GearSlotChangeKind kind, int otherSlot, int amount, long unix)
    {
        if (ring == null) return;
        if (TryMakeChange(slot, itemId, variation, kind, otherSlot, amount, hasDurability, unix, out var change))
            ring.Record(change);
    }

    public static void RecordSwap(GearSlotHistoryRing ring,
        int slotA, string idA, int varA, bool hasDurA, int amtA,
        int slotB, string idB, int varB, bool hasDurB, int amtB,
        long unix)
    {
        if (ring == null || slotA == slotB) return;
        RecordGearMove(ring, slotA, idA, varA, hasDurA, GearSlotChangeKind.MovedInBag, slotB, amtA, unix);
        RecordGearMove(ring, slotB, idB, varB, hasDurB, GearSlotChangeKind.MovedInBag, slotA, amtB, unix);
    }

    public static void RecordInventoryMove(GearSlotHistoryRing ring, InventoryMoveSlotInfo m, long unix)
    {
        if (ring == null) return;
        ClassifyInventoryMove(m, unix, out var first, out bool hasFirst, out var second, out bool hasSecond);
        if (hasFirst) ring.Record(first);
        if (hasSecond) ring.Record(second);
    }

    private static bool IsPairedSwapPartner(GearSlotChange outflow, GearSlotChange next, GearAlertItemFact it)
    {
        if (next.Unix != outflow.Unix) return false;
        if (CompatibleAmount(next, it)) return false;
        if (outflow.Kind == GearSlotChangeKind.MovedInBag && next.Kind == GearSlotChangeKind.MovedInBag)
            return outflow.OtherSlot >= 0 && next.Slot == outflow.OtherSlot && next.OtherSlot == it.Slot;
        if (outflow.Kind == GearSlotChangeKind.StoredToChest && next.Kind == GearSlotChangeKind.TakenFromChest)
            return next.Slot == it.Slot;
        return false;
    }
    private static bool IsOutgoing(GearSlotChangeKind kind)
        => kind == GearSlotChangeKind.StoredToChest
        || kind == GearSlotChangeKind.Dropped
        || kind == GearSlotChangeKind.MovedToStation
        || kind == GearSlotChangeKind.MovedInBag;

    private static bool IsIncoming(GearSlotChangeKind kind)
        => kind == GearSlotChangeKind.TakenFromChest
        || kind == GearSlotChangeKind.TakenFromStation;

    private static bool MatchesItem(GearSlotChange c, GearAlertItemFact it)
        => c.Slot == it.Slot
        && string.Equals(c.ItemId, it.ItemId, StringComparison.Ordinal)
        && c.Variation == it.Variation;

    private static bool CompatibleAmount(GearSlotChange c, GearAlertItemFact it)
        => c.Amount < 0 || c.Amount <= it.AmountAtEvent;

    private static bool IsPairedSwapPartnerAt(GearSlotChange outflow, GearSlotChange next, int slot, int maxAmount)
    {
        if (next.Unix != outflow.Unix) return false;
        if (next.Amount < 0 || next.Amount <= maxAmount) return false;
        if (outflow.Kind == GearSlotChangeKind.MovedInBag && next.Kind == GearSlotChangeKind.MovedInBag)
            return outflow.OtherSlot >= 0 && next.Slot == outflow.OtherSlot && next.OtherSlot == slot;
        if (outflow.Kind == GearSlotChangeKind.StoredToChest && next.Kind == GearSlotChangeKind.TakenFromChest)
            return next.Slot == slot;
        return false;
    }

    // Resolves what happened to an alerted slot that no longer holds the alerted item.
    public static SlotDepartureResolution ResolveSlotDeparture(GearAlertItemFact it, GearSlotHistorySnapshot snap)
    {
        if (it == null || it.Slot < 0 || snap == null || snap.Entries == null)
            return new SlotDepartureResolution { Kind = SlotDepartureKind.Unknown, DestinationSlot = -1 };
        if (snap.EvictedMaxSeq > 0 && snap.EvictedMaxSeq >= it.DetectedSeq)
            return new SlotDepartureResolution { Kind = SlotDepartureKind.Unknown, DestinationSlot = -1 };

        var entries = snap.Entries;
        int count = entries.Count;
        int trackedSlot = it.Slot;
        long afterSeq = it.DetectedSeq;
        int maxAmount = it.AmountAtEvent;
        bool moved = false;
        GearSlotChange lastMove = default;

        for (int hop = 0; hop < count; hop++)
        {
            int outIndex = -1;
            for (int i = 0; i < count; i++)
            {
                var c = entries[i];
                if (c.Seq <= afterSeq) continue;
                if (moved
                    && c.Seq == lastMove.Seq + 1
                    && c.Unix == lastMove.Unix
                    && c.Kind == GearSlotChangeKind.MovedInBag
                    && c.Slot == lastMove.OtherSlot
                    && c.OtherSlot == lastMove.Slot)
                {
                    continue;
                }
                if (c.Slot == trackedSlot)
                {
                    if (c.Kind == GearSlotChangeKind.Repaired || IsIncoming(c.Kind))
                        return new SlotDepartureResolution { Kind = SlotDepartureKind.Unknown, DestinationSlot = -1 };
                    if (IsOutgoing(c.Kind))
                    {
                        bool sameItem = string.Equals(c.ItemId, it.ItemId, StringComparison.Ordinal)
                            && c.Variation == it.Variation
                            && (c.Amount < 0 || c.Amount <= maxAmount);
                        if (!sameItem)
                            return new SlotDepartureResolution { Kind = SlotDepartureKind.Unknown, DestinationSlot = -1 };
                        outIndex = i;
                        break;
                    }
                    continue;
                }
                if (c.Kind == GearSlotChangeKind.MovedInBag && c.OtherSlot == trackedSlot)
                {
                    bool pairedBagSwap = i + 1 < count
                        && entries[i + 1].Unix == c.Unix
                        && entries[i + 1].Kind == GearSlotChangeKind.MovedInBag
                        && entries[i + 1].Slot == trackedSlot
                        && entries[i + 1].OtherSlot == c.Slot;
                    if (!pairedBagSwap)
                        return new SlotDepartureResolution { Kind = SlotDepartureKind.Unknown, DestinationSlot = -1 };
                }
            }
            if (outIndex < 0)
            {
                return moved
                    ? new SlotDepartureResolution { Kind = SlotDepartureKind.MovedInBag, DestinationSlot = trackedSlot, Change = lastMove }
                    : new SlotDepartureResolution { Kind = SlotDepartureKind.Unknown, DestinationSlot = -1 };
            }

            var outflow = entries[outIndex];
            if (outflow.Kind == GearSlotChangeKind.StoredToChest
                || outflow.Kind == GearSlotChangeKind.Dropped
                || outflow.Kind == GearSlotChangeKind.MovedToStation)
            {
                for (int j = outIndex + 1; j < count; j++)
                {
                    var later = entries[j];
                    if (later.Seq <= outflow.Seq) continue;
                    if (later.Kind == GearSlotChangeKind.Repaired && later.Slot == trackedSlot)
                        return new SlotDepartureResolution { Kind = SlotDepartureKind.Unknown, DestinationSlot = -1 };
                    bool inflowToSlot = (IsIncoming(later.Kind) && later.Slot == trackedSlot)
                        || (later.Kind == GearSlotChangeKind.MovedInBag && later.OtherSlot == trackedSlot);
                    if (!inflowToSlot) continue;
                    if (j == outIndex + 1 && IsPairedSwapPartnerAt(outflow, later, trackedSlot, maxAmount)) continue;
                    return new SlotDepartureResolution { Kind = SlotDepartureKind.Unknown, DestinationSlot = -1 };
                }
                return new SlotDepartureResolution { Kind = SlotDepartureKind.DepartedBag, DestinationSlot = -1, Change = outflow };
            }

            if (outflow.Kind == GearSlotChangeKind.MovedInBag && outflow.OtherSlot >= 0)
            {
                trackedSlot = outflow.OtherSlot;
                afterSeq = outflow.Seq;
                if (outflow.Amount >= 0 && outflow.Amount < maxAmount) maxAmount = outflow.Amount;
                moved = true;
                lastMove = outflow;
                continue;
            }

            return new SlotDepartureResolution { Kind = SlotDepartureKind.Unknown, DestinationSlot = -1 };
        }

        return moved
            ? new SlotDepartureResolution { Kind = SlotDepartureKind.MovedInBag, DestinationSlot = trackedSlot, Change = lastMove }
            : new SlotDepartureResolution { Kind = SlotDepartureKind.Unknown, DestinationSlot = -1 };
    }

    // Resolves why an alerted slot holds a healthy matching item at report time.
    // Falls back to ObservedOnly when history is missing, possibly evicted, or lacks attribution evidence.
    public static ClearedAlertResolution ResolveClearedAlert(GearAlertItemFact it, GearSlotHistorySnapshot snap)
    {
        if (it == null || snap == null || snap.Entries == null)
            return new ClearedAlertResolution { Kind = ClearedAlertKind.ObservedOnly };
        if (snap.EvictedMaxSeq > 0 && snap.EvictedMaxSeq >= it.DetectedSeq)
            return new ClearedAlertResolution { Kind = ClearedAlertKind.ObservedOnly };

        var entries = snap.Entries;
        int count = entries.Count;

        // 1. Outgoing attribution takes priority: earliest departure compatible with the damaged piece's durability.
        // Demote to ObservedOnly if a later repair or non-paired inflow into the same slot occurs after departure.
        int outIndex = -1;
        for (int i = 0; i < count; i++)
        {
            var c = entries[i];
            if (c.Seq <= it.DetectedSeq) continue;
            if (!MatchesItem(c, it)) continue;
            if (IsOutgoing(c.Kind) && CompatibleAmount(c, it))
            {
                outIndex = i;
                break;
            }
        }
        if (outIndex >= 0)
        {
            var outflow = entries[outIndex];
            for (int j = outIndex + 1; j < count; j++)
            {
                var later = entries[j];
                if (later.Seq <= outflow.Seq) continue;
                if (later.Kind == GearSlotChangeKind.Repaired && later.Slot == it.Slot)
                    return new ClearedAlertResolution { Kind = ClearedAlertKind.ObservedOnly };
                bool inflowToSlot = (IsIncoming(later.Kind) && later.Slot == it.Slot)
                    || (later.Kind == GearSlotChangeKind.MovedInBag && later.OtherSlot == it.Slot);
                if (!inflowToSlot) continue;
                if (j == outIndex + 1 && IsPairedSwapPartner(outflow, later, it)) continue;
                return new ClearedAlertResolution { Kind = ClearedAlertKind.ObservedOnly };
            }
            return new ClearedAlertResolution { Kind = ClearedAlertKind.ReplacedOut, Change = outflow };
        }

        // 2. Confirmed repair of the damaged piece with no subsequent non-repair change on the same slot.
        int repairIndex = -1;
        for (int i = 0; i < count; i++)
        {
            var c = entries[i];
            if (c.Seq <= it.DetectedSeq) continue;
            if (!MatchesItem(c, it)) continue;
            if (c.Kind == GearSlotChangeKind.Repaired && CompatibleAmount(c, it))
            {
                repairIndex = i;
                break;
            }
        }
        if (repairIndex >= 0)
        {
            var repair = entries[repairIndex];
            bool movedAfter = false;
            for (int i = repairIndex + 1; i < count; i++)
            {
                var later = entries[i];
                if (later.Seq > repair.Seq && later.Slot == it.Slot && later.Kind != GearSlotChangeKind.Repaired)
                {
                    movedAfter = true;
                    break;
                }
            }
            if (!movedAfter)
                return new ClearedAlertResolution { Kind = ClearedAlertKind.Repaired, Change = repair };
        }

        // 3. Confirmed incoming replacement when no departure or repair was recorded.
        int incomingIndex = -1;
        for (int i = 0; i < count; i++)
        {
            var c = entries[i];
            if (c.Seq <= it.DetectedSeq) continue;
            if (!MatchesItem(c, it)) continue;
            if (IsIncoming(c.Kind)) incomingIndex = i;
        }
        if (incomingIndex >= 0)
            return new ClearedAlertResolution { Kind = ClearedAlertKind.ReplacedIn, Change = entries[incomingIndex] };

        return new ClearedAlertResolution { Kind = ClearedAlertKind.ObservedOnly };
    }
}
