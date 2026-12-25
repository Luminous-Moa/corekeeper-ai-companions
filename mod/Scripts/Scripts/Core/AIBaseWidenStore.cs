// AIBaseWidenStore — 기지 넓히기 1차 X5 (plan-6 3.9 · 3.10 · HEAD 덧붙임 상자분류 맞물림; 4.2 X5): where the store step puts the dug blocks.
// Unity-free: core-tests BASEWIDENSTORE.
//   BlockOrder       상자분류 on: the base's chests in the order a store of the block goes into them (AIChestSort.RoleOrder: [블록] → a spare →
//                    its pair → the others); [안 씀] · [뺌] left out
//   StorePick        the chest for the blocks: 상자분류 on — a chest of the role [블록] with room → that; another base chest with room, in that
//                    order → that; none has room → make one (another member is placing one, or the table is not read: the bag). 상자분류 off
//                    (plan-6 3.9) — the block chest (block_chest, the design's 블록 slot) with room → that; full or none → make one (Q1,
//                    결정 19); another base chest with room → that; else the bag
using System;
using System.Collections.Generic;

/// <summary>A base chest as the store step reads it (the game fills it).</summary>
public sealed class StoreChestView
{
    public string Key = ""; public int X, Y;
    public bool Room;          // it takes the block (a free slot, or a stack of it with room)
    public bool Block;         // 상자분류 on: its role is [블록]; off: the block chest (block_chest / the design's 블록 slot)
    public int Order;          // 상자분류 on: its place in BlockOrder, -1 left out (0 for every chest when not known)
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

    public static Dictionary<(int x, int y), int> BlockOrder(IList<SortChest> rows, ChestRoleTable roles, string block, float fromX, float fromY, Func<int, int, int> wayRank = null)
    {
        var res = new Dictionary<(int x, int y), int>();
        if (rows == null) return res;
        foreach (var c in rows) if (c != null) res[(c.X, c.Y)] = -1;
        int i = 0;
        foreach (var (c, _) in AIChestSort.RoleOrder(rows, roles, ChestGroup.Block, block, 1, fromX, fromY, anyRoom: true, wayRank: wayRank)) res[(c.X, c.Y)] = i++;
        return res;
    }

    /// <summary>
    /// plan-6 3.9: where the dug blocks go — (kind, chest key). sortOn: 상자분류 on; judged: its table was read; placing: another member is
    /// placing a chest at the base. want 0: nothing to put in (no chest made).
    /// </summary>
    public static (string kind, string key) StorePick(IList<StoreChestView> chests, int want, bool sortOn, bool judged, bool placing, bool canMake)
    {
        if (want <= 0) return ("", "");
        var l = new List<StoreChestView>(); if (chests != null) foreach (var c in chests) if (c != null && c.Order >= 0 && c.Room) l.Add(c);
        l.Sort((a, b) => a.Order != b.Order ? a.Order.CompareTo(b.Order) : a.Dist.CompareTo(b.Dist));
        var to = l.Find(c => c.Block);
        if (to != null) return (StoreChest, to.Key);
        bool make = canMake && (!sortOn || judged && !placing);
        if (l.Count > 0 && (sortOn || !make)) return (StoreChest, l[0].Key);
        return make ? (StoreMake, "") : (StoreBag, "");
    }
}
