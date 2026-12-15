// AIBaseWidenStore — 기지 넓히기 1차 X5 (plan-6 3.9 · 3.10 · HEAD 덧붙임 상자분류 맞물림; 4.2 X5): where the store step puts the dug blocks.
// Unity-free: core-tests BASEWIDENSTORE.
//   WidenPlaceFacts  상자분류 on: the chest check of the widen store — PlaceAllowed's facts with want = the dug blocks to put in (group 블록,
//                    HEAD ②: not the T1 want KeepFor would take them out of) and the Widen mark
//   StorePick        the chest for the blocks: 상자분류 on (HEAD ①~③) — a chest of the role [블록] with room → that; an empty chest (the
//                    spare PlaceAllowed gives, or any) → that; PlaceAllowed allows one → make one; another base chest with room → that;
//                    else the bag. 상자분류 off (plan-6 3.9) — the block chest (block_chest, the design's 블록 slot) with room → that; full or
//                    none → make one (Q1, 결정 19); another base chest with room → that; else the bag
using System;
using System.Collections.Generic;

/// <summary>A base chest as the store step reads it (the game fills it).</summary>
public sealed class StoreChestView
{
    public string Key = ""; public int X, Y;
    public bool Room;          // it takes the block (a free slot, or a stack of it with room)
    public bool Empty;         // opened and nothing in it
    public bool Block;         // 상자분류 on: its role is [블록]; off: the block chest (block_chest / the design's 블록 slot)
    public float Dist;
}

public static partial class AIBaseWiden
{
    public const string StoreChest = "chest", StoreMake = "make", StoreBag = "bag";
    public const float ChestNear = 6f;   // 3.9 ②: a new block chest within 6 of the block chest

    /// <summary>plan-6 3.9 하1: the store step's start, once (phase_said) — the leftover doors still held go to door_store by holder (each holder
    /// puts its own in, StoreTimeUp's table). Returns how many doors; 0 when begun before.</summary>
    public static int StoreBegin(BasePlanDig d, BasePlanRecord rec, long unix)
    {
        if (d == null || d.Phase != PhStore || d.PhaseSaid) return 0;
        d.PhaseSaid = true;
        return StoreTimeUp(d, rec, unix);
    }

    /// <summary>HEAD 덧붙임 ②: the facts PlaceAllowed judges a widen store's new chest by — want = the dug blocks to put in (블록), Widen set.</summary>
    public static ChestPlaceFacts WidenPlaceFacts(List<SortChest> rows, ChestRoleTable roles, bool live, string baseId, string blockItem, int want, int stack, int placing)
    {
        var f = new ChestPlaceFacts { IsChest = true, InBase = true, Widen = true, Count = 1, Chests = rows ?? new List<SortChest>(), Roles = roles, TableLive = live, BaseId = baseId ?? "", Placing = placing };
        if (want > 0) f.Want.Add(new ChestWant { Item = blockItem ?? "", Group = ChestGroup.Block, N = want, Stack = stack });
        return f;
    }

    /// <summary>X13 (review-impl1 하7): the chest decision is taken (ChestTaken: the base's '놓는 중', a spare given [블록]) only when the pick uses it — a new
    /// chest made (allowed), or the spare it named chosen (not allowed); judging alone takes nothing.</summary>
    public static bool StoreTakes(ChestPlaceDecision dec, (string kind, string key) pick) =>
        dec != null && dec.Checked && (dec.Allow ? pick.kind == StoreMake : pick.kind == StoreChest && dec.Assign != null && dec.Assign == pick.key);

    /// <summary>
    /// plan-6 3.9 · HEAD 덧붙임: where the dug blocks go — (kind, chest key). sortOn: 상자분류 on with dec its PlaceAllowed (null: not judged —
    /// the table not read: as off). want 0: nothing to put in (no chest made).
    /// </summary>
    public static (string kind, string key) StorePick(IList<StoreChestView> chests, int want, bool sortOn, ChestPlaceDecision dec, bool canMake)
    {
        if (want <= 0) return ("", "");
        var l = new List<StoreChestView>(chests ?? new List<StoreChestView>());
        l.Sort((a, b) => a.Dist.CompareTo(b.Dist));
        var block = l.Find(c => c.Block && c.Room);
        if (block != null) return (StoreChest, block.Key);
        if (sortOn && (dec == null || !dec.Checked))   // X13 (review-impl1 하15): on but not judged (the table not read) — no new chest without PlaceAllowed
        {
            var r0 = l.Find(c => c.Room);
            return r0 != null ? (StoreChest, r0.Key) : (StoreBag, "");
        }
        if (sortOn)
        {
            if (!dec.Allow)
            {
                var spare = dec.Assign != null ? l.Find(c => c.Key == dec.Assign) : null;
                var empty = spare ?? l.Find(c => c.Empty);
                if (empty != null) return (StoreChest, empty.Key);
                var room = l.Find(c => c.Room);
                return room != null ? (StoreChest, room.Key) : (StoreBag, "");
            }
            return canMake ? (StoreMake, "") : l.Find(c => c.Room) is StoreChestView r1 ? (StoreChest, r1.Key) : (StoreBag, "");
        }
        if (canMake) return (StoreMake, "");
        var any = l.Find(c => c.Room);
        return any != null ? (StoreChest, any.Key) : (StoreBag, "");
    }
}
