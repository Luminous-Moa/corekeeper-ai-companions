// AIPlanner — the main base's chest gear marked 안씀, moved into [안 씀] one piece at a time by the idle work: the take of that very chest slot, its
// mark moved onto the bag slot it came into (GearJudged.MoveToBag), then the put into [안 씀] as an idle deposit (a bare store puts it too: it is a
// 안씀 bag piece). A piece taken out of [안 씀] on purpose is 씀(꺼내 씀), never asked again. Nothing here runs unless ChestSortActive.
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

public static partial class AIPlanner
{
    // one member's take in flight: the marked chest piece and its errand's skill key
    private sealed class UnusedTrip { public GearMark Taking; public string TakingKey = ""; }
    private static readonly Dictionary<string, UnusedTrip> _unusedTrips = new Dictionary<string, UnusedTrip>(StringComparer.Ordinal);
    private static readonly SortLease _unusedLease = new SortLease();
    private static readonly Dictionary<string, long> _unusedTakeFail = new Dictionary<string, long>(StringComparer.Ordinal);   // a mark's key → its last failed take
    private static UnusedTrip UTrip { get { string n = AIAgent.Cur?.Name ?? ""; if (!_unusedTrips.TryGetValue(n, out var t)) _unusedTrips[n] = t = new UnusedTrip(); return t; } }
    private static void UnusedTakeFailed(string key) { if (string.IsNullOrEmpty(key)) return; if (_unusedTakeFail.Count > 256) _unusedTakeFail.Clear(); _unusedTakeFail[key] = UnusedNowMs; }
    // the world was left (AIShare.ChestSortClear)
    internal static void UnusedTripClear() { _unusedTrips.Clear(); _unusedLease.Clear(); _unusedTakeFail.Clear(); }

    // the idle work's look in the main base: a piece on its way is one more deposit; with none on its way, the next one may be taken out
    internal static void UnusedIdleFacts(World server, Entity player, AIObservation o, IdleFacts f)
    {
        if (!AITestSwitches.ChestSortActive || server == null || !f.InBase || Idle.DepositRunning) return;
        try
        {
            var j = UnusedJudged(); if (j == null) return;
            if (AIUnusedMove.Moving(j, AIAgent.Cur.Name) != null) UnusedMovingDeposit(server, player, j, f);
            else f.UnusedTake = () => UnusedNextTake(server, player, o);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("unused: the idle facts failed (nothing moved this look)", e); }
    }
    // the piece on its way → a deposit of its very slot into [안 씀]; a guarded piece's mark goes, a plan's piece waits
    private static void UnusedMovingDeposit(World server, Entity player, GearJudged j, IdleFacts f)
    {
        if (!AIShare.MainRoledRows(server, out string mainId, out var rows, out var roles)) return;
        var g = AIUnusedGearFacts.Read(server, player, false, out _);
        if (g.Unread.Contains(g.Me)) return;
        var ev = j.LookNotes(g.Pieces, g.Me, false, null, UnusedUnix, g.NotRead);
        string key = AIUnusedMove.Moving(j, g.Me);
        var p = key == null ? null : g.Pieces.Find(x => x.At == GearAt.Bag && x.Owner == g.Me && x.Key == key);
        if (p != null && p.Guard) { j.Forget(key); ev.Add(new GearMarkClearedNote(GearClearReason.Guarded, p.Item, true, p.Slot)); p = null; }
        if (ev.Count > 0) { foreach (var e in ev) AddEventRecord(EventRecord.StorageGearMarkCleared(e), force: true); _unusedWorld.Dirty = true; UnusedSave(); }
        if (p == null) { AIShare.UnusedChestRoom(mainId, rows, roles, 0, g.Me); return; }
        if (p.PlanUse.Any) return;
        float3 at = AIBody.Pos(server, player);
        var room = new UnusedRoom(rows, roles, at.x, at.z, (cx, cy) => AIWayLayer.Memory.ChestRank(new int2(cx, cy)));
        var to = AIUnusedMove.UnusedTo(room, () => AIShare.UnusedTakeSpare(mainId, rows, roles))();
        AIShare.UnusedChestRoom(mainId, rows, roles, to == null ? 1 : 0, g.Me);
        if (to == null) return;
        f.Deposits.Add((p.Item, 1, AIUnusedMove.Where(to), p.Slot));
    }
    // the next marked chest piece to take out (null: none now)
    private static IdleUnusedPick UnusedNextTake(World server, Entity player, AIObservation o)
    {
        try
        {
            if (!AIShare.MainRoledRows(server, out string mainId, out var rows, out var roles)) return null;
            long ms = UnusedNowMs, age = AIChestSortBase.TableAgeMs(mainId, ms);
            if (age < 0 || age > AIChestSort.FreshMs || AIBody.BagEmptySlots(server, player) < AIChestSort.MinBagFree) return null;
            foreach (var e in o.enemies) if (e.dist <= AIChestSort.EnemyNearTiles) return null;
            var marks = UnusedChestMarks(rows);
            AIShare.UnusedChestRoom(mainId, rows, roles, marks.Count, AIShare.ChestMarks);
            if (marks.Count == 0) return null;
            var chests = new HashSet<string>(StringComparer.Ordinal); var pairs = new HashSet<string>(StringComparer.Ordinal); var why = new List<string>();
            AIUnusedMove.UnusedSkips(AIShare.UnusedSkipFactsOf(server, rows), chests, pairs, why);
            float3 at = AIBody.Pos(server, player);
            var k = AIUnusedMove.NextTake(marks, rows, roles, chests, pairs, at.x, at.z);
            if (k == null || !_unusedLease.Try(mainId, AIAgent.Cur.Name, ms)) return null;
            string from = AIUnusedMove.Where(rows.Find(c => c.Key == k.Chest));
            AIPlayerSpikeMod.Log($"UNUSED-MOVE {AIAgent.Cur.Name}: next {k.Item} ({k.Dur}) from {from} slot {k.Slot}{(why.Count > 0 ? $"; left alone {string.Join(", ", why)}" : "")}");
            return new IdleUnusedPick { Item = k.Item, From = from, Slot = k.Slot, Variation = k.Variation, Dur = k.Dur, GearKey = k.Key };
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("unused: the next take failed (none this look)", e); return null; }
    }
    // the chest pieces marked 안씀 in these chests; one whose take failed rests (TakeRestMs)
    private static List<GearMark> UnusedChestMarks(List<SortChest> rows)
    {
        var res = new List<GearMark>();
        var keys = new HashSet<string>(StringComparer.Ordinal); foreach (var c in rows) if (c != null) keys.Add(c.Key);
        long ms = UnusedNowMs;
        foreach (var k in AIUnusedMove.ChestMarks(UnusedJudged())) if (keys.Contains(k.Chest) && !(_unusedTakeFail.TryGetValue(k.Key, out long at) && ms - at < AIUnusedMove.TakeRestMs)) res.Add(k);
        return res;
    }
    // the take's errand row (null: none — the mark rests)
    internal static AICandidate UnusedTakeRow(World server, Entity player, AIObservation o, IdleUnusedPick p, string currentKey)
    {
        AICandidate row = null; ChestBlock block = null;
        try { if (Enum.TryParse(p.Item, out ObjectID id)) row = AIInventoryMenu.IdleTakeRow(server, player, o, id, 1, p.From, currentKey, out block, p.Slot, p.Variation, p.Dur); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("unused: the take row failed", e); }
        if (row != null) return row;
        UnusedTakeFailed(p.GearKey);
        AIPlayerSpikeMod.Log($"UNUSED-MOVE {AIAgent.Cur.Name}: take {p.Item} from {p.From} — no row ({block?.Words ?? "원인 미확인"}); the mark rests {AIUnusedMove.TakeRestMs / 1000} s");
        return null;
    }
    // the take's errand started; key: its skill's key
    internal static void UnusedTakeApplied(IdleUnusedPick p, string key)
    {
        var t = UTrip; t.TakingKey = key;
        t.Taking = new GearMark { Key = p.GearKey, Chest = GearJudged.ChestOf(p.GearKey), Slot = p.Slot, Item = p.Item, Variation = p.Variation, Dur = p.Dur };
    }
    internal static void UnusedTakeYield() { var t = UTrip; t.Taking = null; t.TakingKey = ""; }
    // the take's errand ended: the piece in no slot of the chest → its mark goes; another failure → the mark rests
    internal static void UnusedTakeEnded(bool ok, string reason)
    {
        var k = UTrip.Taking; UnusedTakeYield();
        AIPlayerSpikeMod.Log($"UNUSED-MOVE {AIAgent.Cur.Name}: take {k?.Item ?? "?"} {(ok ? "done" : "failed: " + (reason ?? ""))}");
        if (ok || k == null) return;
        if ((reason ?? "").Contains(AIUnusedMove.SlotGone)) UnusedTakeGone(k.Key, k.Item, k.Slot); else UnusedTakeFailed(k.Key);
    }
    // a confirmed chest take (AIShare.NoteTaken) into the bag slot toSlot — of the take in flight: its mark goes onto that slot (the slot not
    // read or not in the main bag: the mark only goes)
    internal static void UnusedTakeConfirmed(World server, Entity player, string chestKey, ObjectID item, int toSlot)
    {
        var t = UTrip; var k = t.Taking;
        if (!AITestSwitches.ChestSortActive || server == null || k == null || k.Chest != chestKey || k.Item != item.ToString()) return;
        if (string.IsNullOrEmpty(t.TakingKey) || AIBody.Current?.Key != t.TakingKey) return;
        try
        {
            var j = UnusedJudged(); if (j == null) return;
            string me = AIAgent.Cur.Name, bagKey = null; int dur = 0;
            if (AIInventory.IsMain(server, player, toSlot) && AIInventory.Read(server, player, toSlot, out var x) && x.objectID == item) { bagKey = GearJudged.BagKey(me, toSlot, k.Item, x.variation); dur = x.amount; }
            bool had = j.MoveToBag(k.Key, bagKey, dur, UnusedUnix);
            if (had) { _unusedWorld.Dirty = true; UnusedSave(); }
            AIPlayerSpikeMod.Log($"UNUSED-MOVE {me}: took {k.Item} from {k.Key} into bag slot {toSlot} — {(!had ? "its mark was gone, a plain piece" : bagKey == null ? "that slot not read, a plain piece" : "on its way to [안 씀]")}");
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("unused: the taken piece's mark failed", e); }
    }
    // a confirmed store (AIShare.NoteStored) into an [안 씀] chest out of the bag slot of a piece on its way: its record ends
    internal static void UnusedMovedIn(World server, string chestKey, ObjectID item, int fromSlot, int variation)
    {
        if (!AITestSwitches.ChestSortActive || server == null || fromSlot < 0) return;
        try
        {
            var j = UnusedJudged(); string it = item.ToString(), key = GearJudged.BagKey(AIAgent.Cur.Name, fromSlot, it, variation);
            if (j?.Get(key)?.By != AIUnusedMove.MovingBy) return;
            var roles = AIShare.UnusedMainRoles(server, out _);
            if (roles == null || !roles.IsUnused(chestKey)) return;
            j.Forget(key); _unusedWorld.Dirty = true; UnusedSave();
            string tile = AIPlanCode.TileOf(chestKey, out int x, out int y) ? $"{x},{y}" : chestKey;
            AddEventRecord(EventRecord.StorageGearMoved(it, fromSlot, tile, false), force: true);
            AIPlayerSpikeMod.Log($"UNUSED-MOVE {AIAgent.Cur.Name}: {it} bag slot {fromSlot} put into [안 씀] {chestKey}");
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("unused: the put piece's mark failed", e); }
    }
    // the take failed because the marked piece is in no slot of the chest (AIUnusedMove.SlotGone): the mark goes, one event (5-3)
    internal static void UnusedTakeGone(string key, string item, int slot)
    {
        if (!AITestSwitches.ChestSortActive) return;
        var j = UnusedJudged(); if (j == null || j.Get(key) == null) return;
        j.Forget(key); _unusedWorld.Dirty = true; UnusedSave();
        AddEventRecord(EventRecord.StorageUnusedChestGone(item, slot), force: true);
    }
    // 3-4 (D7, scene 6): a confirmed take of gear out of an [안 씀] chest — the taker's bag piece of that item with no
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
