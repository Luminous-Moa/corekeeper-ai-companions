// AIPlanner — 안 쓰는 물건 정리 X7b (2026-11-17-안쓰는물건정리 design.md 개정 3.4, 5-2 · 5-3 · 3-4; 묶음 ③): the marked chest gear carried into
// [안 씀] by the sort (K7, AIShare.ChestSortIdle.cs) — the marks the sort plans (AIUnusedMove.ChestMarks: Plan's unused trip, MineGear and the K7
// rules as they are), the take of that very slot (errandSlot; the slot gone → the same chest's slot of the three; none → the mark goes), the
// carry (the chest record ends at the confirmed take; the carrier's slot of the three goes into [안 씀]; none → '운반 중 바뀜', the Sort row
// goes), and a piece taken out of [안 씀] on purpose (씀(꺼내 씀), never asked again). Everything returns 'as before' unless ChestSortActive.
using System;
using System.Collections.Generic;
using Unity.Entities;

public static partial class AIPlanner
{
    // per member: the marked pieces being carried (taken out, not yet put) — item, variation, durability, the chest it goes to
    private static readonly Dictionary<string, List<GearMark>> _unusedCarry = new Dictionary<string, List<GearMark>>(StringComparer.Ordinal);
    // 고침 2 (code-review-3 하-3): a marked take that failed (no row, the errand failed — not SlotGone, which clears the mark) is not planned again
    // for the ping-pong time, so the sort goes on with the misplaced items meanwhile
    private static readonly Dictionary<string, long> _unusedTakeFail = new Dictionary<string, long>(StringComparer.Ordinal);
    internal static void UnusedTakeFailed(string key) { if (!AITestSwitches.ChestSortActive || string.IsNullOrEmpty(key)) return; if (_unusedTakeFail.Count > 256) _unusedTakeFail.Clear(); _unusedTakeFail[key] = UnusedNowMs; }
    private static List<GearMark> UCarry { get { string n = AIAgent.Cur?.Name ?? ""; if (!_unusedCarry.TryGetValue(n, out var l)) _unusedCarry[n] = l = new List<GearMark>(); return l; } }
    // whether a marked piece of this item is being carried — a read only (UnusedCarrySlot drops a carry whose slot is gone)
    internal static bool UnusedCarryHas(string item) => _unusedCarry.TryGetValue(AIAgent.Cur?.Name ?? "", out var l) && l.Exists(x => x.Item == item);

    // the sort's facts (SortPlanFactsOf): the chest pieces marked 안씀 in the base's rows (not [안 씀] chests)
    internal static void UnusedChestMarks(List<SortChest> rows, List<GearMark> into)
    {
        if (!AITestSwitches.ChestSortActive || rows == null || into == null) return;
        try
        {
            var j = UnusedJudged(); if (j == null) return;
            var keys = new HashSet<string>(StringComparer.Ordinal); foreach (var c in rows) if (c != null) keys.Add(c.Key);
            long ms = UnusedNowMs;
            foreach (var k in AIUnusedMove.ChestMarks(j)) if (keys.Contains(k.Chest) && !(_unusedTakeFail.TryGetValue(k.Key, out long at) && ms - at < AIChestSort.PingPongMs)) into.Add(k);   // 고침 2 (하-3): a mark whose take failed rests 10 min
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("unused: the chest marks failed (none this trip)", e); }
    }
    // the sort's take of a marked slot was confirmed (SortTakenNote): the chest record ends (the piece left the chest), the carry is kept
    internal static void UnusedCarryTaken(string key, string item, int variation, int dur, string to)
    {
        if (!AITestSwitches.ChestSortActive) return;
        try
        {
            var j = UnusedJudged();
            if (j == null || j.Get(key) == null) { AIPlayerSpikeMod.Log($"UNUSED-MOVE {AIAgent.Cur.Name}: took {item} from {key} but its mark is gone (another member moved it) — a plain sort carry"); return; }   // 고침 2 (하-4)
            j.Forget(key); _unusedWorld.Dirty = true; UnusedSave();
            UCarry.Add(new GearMark { Key = key ?? "", Item = item ?? "", Variation = variation, Dur = dur, Chest = to ?? "" });
            AIPlayerSpikeMod.Log($"UNUSED-MOVE {AIAgent.Cur.Name}: carry {item} ({dur}) from {key} for [안 씀] {to}");
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("unused: the carry note failed", e); }
    }
    // the sort's take failed because the marked piece is in no slot of the chest (AIUnusedMove.SlotGone): the mark goes, one event (5-3)
    internal static void UnusedTakeGone(string key, string item, int slot)
    {
        if (!AITestSwitches.ChestSortActive) return;
        var j = UnusedJudged(); if (j == null || j.Get(key) == null) return;
        j.Forget(key); _unusedWorld.Dirty = true; UnusedSave();
        AddEventRecord(EventRecord.StorageUnusedChestGone(item, slot), force: true);
    }
    // the deposit of a carry (the idle deposit's store row): the carrier's slot of the three (not the hand, not a chosen hand) — -1 not a
    // marked carry (as before); none → '운반 중 바뀜': the Sort row and the carry go, -2 (no row: never another piece of the name)
    internal static int UnusedCarrySlot(World server, Entity player, string item)
    {
        if (!AITestSwitches.ChestSortActive || server == null) return -1;
        var carry = UCarry; var c = carry.Find(x => x.Item == item); if (c == null) return -1;
        try
        {
            var slots = new List<(int slot, string item, int variation, int amount)>();
            for (int i = AIInventory.MainStart(server, player); i < AIInventory.MainEnd(server, player); i++)
                if (AIInventory.Read(server, player, i, out var x) && x.objectID != ObjectID.None) slots.Add((i, x.objectID.ToString(), x.variation, x.amount));
            var hands = new HashSet<int>(); var em = server.EntityManager;
            int held = AIBody.HeldHotbarSlot(em, player); if (held >= 0) hands.Add(held);
            if (AIInventory.TryChosenHand(server, player, false, out int w, out _, out _) && w >= 0) hands.Add(w);
            if (AIInventory.TryChosenHand(server, player, true, out int pk, out _, out _) && pk >= 0) hands.Add(pk);
            int s = AIUnusedMove.CarrySlot(slots, hands, c.Item, c.Variation, c.Dur);
            if (s >= 0) return s;
            carry.Remove(c);
            int dropped = AIShare.Registry.DropSort(AIAgent.Cur.Name, item, 1, UnusedNowMs);
            AddEventRecord(EventRecord.StorageUnusedCarryChanged(item), force: true);
            AIPlayerSpikeMod.Log($"UNUSED-MOVE {AIAgent.Cur.Name}: carry {item} ({c.Dur}) — no slot of the three now; the Sort row ({dropped}) and the carry go");
            return -2;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("unused: the carry slot failed (no row)", e); return -2; }
    }
    // a confirmed store of item (AIShare.NoteStored): a carry of it ends (into [안 씀], or wherever the deposit went)
    internal static void UnusedCarryStored(string chestKey, ObjectID item, int n)
    {
        if (!AITestSwitches.ChestSortActive || n <= 0) return;
        var carry = UCarry; string it = item.ToString();
        for (int k = 0; k < n; k++)
        {
            var c = carry.Find(x => x.Item == it); if (c == null) return;
            carry.Remove(c);
            string where = AIPlanCode.TileOf(chestKey, out int x, out int y) ? $"{x},{y}" : chestKey;
            AddEventRecord(EventRecord.StorageUnusedCarryStored(it, where, c.Chest, chestKey == c.Chest), force: true);
            AIPlayerSpikeMod.Log($"UNUSED-MOVE {AIAgent.Cur.Name}: carry {it} put into {chestKey} (planned {c.Chest})");
        }
    }
    // 3-4 (D7, scene 6): a confirmed take of gear out of an [안 씀] chest that is not the sort's — the taker's bag piece of that item with no
    // record is 씀(꺼내 씀) (never asked again)
    internal static void UnusedTakenOut(World server, Entity player, string chestKey, ObjectID item, int n)
    {
        if (!AITestSwitches.ChestSortActive || server == null || n <= 0) return;
        try
        {
            var roles = AIShare.UnusedMainRoles(server, out _);
            if (roles == null || !roles.IsUnused(chestKey)) return;
            var j = UnusedJudged(); if (j == null) return;
            var f = AIUnusedGearFacts.Read(server, player, false, out _);
            long unix = UnusedUnix; int done = 0;
            foreach (var p in f.Pieces)
            {
                if (done >= n) break;
                if (p.At != GearAt.Bag || p.Owner != f.Me || p.Item != item.ToString() || j.Get(p.Key) != null) continue;
                j.TakenOut(p, AIUnusedGear.KindBest(f.Pieces, p.Kind), unix); done++;
            }
            if (done > 0) { _unusedWorld.Dirty = true; UnusedSave(); AIPlayerSpikeMod.Log($"UNUSED-MOVE {f.Me}: took {item} {done} out of [안 씀] {chestKey} — 씀(꺼내 씀)"); }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("unused: the taken-out note failed", e); }
    }
}
