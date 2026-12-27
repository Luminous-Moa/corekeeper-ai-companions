// AIPlanner — the main base's chest gear marked 안씀, moved into [안 씀] one piece at a time by the idle work: the take of that very chest slot, its
// mark moved onto the bag slot it came into (GearJudged.MoveToBag), then the put into [안 씀] as an idle deposit (a bare store puts it too: it is a
// 안씀 bag piece). Every confirmed put and take moves the piece's record with it. A piece taken out of [안 씀] on purpose is 씀(꺼내 씀), never asked again. Nothing here runs unless ChestSortActive.
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

public static partial class AIPlanner
{
    // one member's take in flight: the marked chest piece, its record and its errand's skill key
    private sealed class UnusedTrip { public GearMark Taking; public JudgedEntry Mark; public string TakingKey = ""; }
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
        var ev = j.LookNotes(g.LedgerPieces(), g.Me, g.ChestsRead, UnusedUnix, g.Unread);
        string key = AIUnusedMove.Moving(j, g.Me);
        var p = key == null ? null : g.Pieces.Find(x => x.At == GearAt.Bag && x.Owner == g.Me && x.Key == key);
        if (p != null && p.Guard) { j.Forget(key); ev.Add(new GearMarkClearedNote(GearClearReason.Guarded, p.Item, true, p.Slot)); p = null; }
        foreach (var e in ev) AddEventRecord(EventRecord.StorageGearMarkCleared(e), force: true);
        if (j.TakeChanged()) { _unusedWorld.Dirty = true; UnusedSave(); }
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
            var marks = UnusedChestMarks(rows, roles);
            marks.RemoveAll(m => _unusedTakeFail.TryGetValue(m.Key, out long failedAt) && ms - failedAt < AIUnusedMove.TakeRestMs);   // one whose take failed rests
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
    // the chest pieces marked 안씀 in these chests, not those in [안 씀] already nor in one the host left out
    private static List<GearMark> UnusedChestMarks(List<SortChest> rows, ChestRoleTable roles)
    {
        var res = new List<GearMark>();
        var keys = new HashSet<string>(StringComparer.Ordinal); foreach (var c in rows) if (c != null && !roles.Keep(c.Key)) keys.Add(c.Key);
        foreach (var k in AIUnusedMove.ChestMarks(UnusedJudged())) if (keys.Contains(k.Chest)) res.Add(k);
        return res;
    }
    // the marked pieces a batch salvage may take out of the main base's other chests now (ledger keys). item: that item only ("" any). locked: how many of them
    // it leaves alone, lockedWhy: which chests and why (AIUnusedMove.UnusedSkips)
    internal static HashSet<string> UnusedSalvageMarks(World server, string item, out int locked, out string lockedWhy)
    {
        locked = 0; lockedWhy = "";
        var open = new HashSet<string>(StringComparer.Ordinal);
        var roles = AIShare.UnusedMainRoles(server, out _, out var rows);
        if (roles == null || rows == null) return open;
        var marks = UnusedChestMarks(rows, roles);
        if (item != "") marks.RemoveAll(k => k.Item != item);
        if (marks.Count == 0) return open;
        var facts = AIShare.UnusedSkipFactsOf(server, rows.FindAll(c => c != null && marks.Exists(k => k.Chest == c.Key)));
        facts.Shares = new List<(string where, string item)>(facts.Shares).FindAll(s => marks.Exists(k => k.Item == s.item));
        var chests = new HashSet<string>(StringComparer.Ordinal); var pairs = new HashSet<string>(StringComparer.Ordinal); var why = new List<string>();
        AIUnusedMove.UnusedSkips(facts, chests, pairs, why);
        foreach (var k in marks) if (chests.Contains(k.Chest) || pairs.Contains(k.Chest + "|" + k.Item)) locked++; else open.Add(k.Key);
        lockedWhy = string.Join(" · ", why);
        return open;
    }
    // a batch salvage is running: the idle work takes no next marked piece meanwhile, whoever held the base
    internal static void UnusedSalvageHold(World server)
    {
        AIShare.UnusedMainRoles(server, out string mainId);
        if (mainId != null) _unusedLease.Take(mainId, AIAgent.Cur.Name, UnusedNowMs);
    }
    // chest key → its pieces recorded 안씀 (the ledger only: no chest is read)
    internal static Dictionary<string, int> UnusedGearByChest()
    {
        var d = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var k in AIUnusedMove.ChestMarks(UnusedJudged())) d[k.Chest] = (d.TryGetValue(k.Chest, out int n) ? n : 0) + 1;
        return d;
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
        t.Mark = UnusedJudged()?.Get(p.GearKey);
    }
    internal static void UnusedTakeYield() { var t = UTrip; t.Taking = null; t.Mark = null; t.TakingKey = ""; }
    // the take's errand ended: the piece in no slot of the chest → its mark goes (its record went with it to another place: it stays); another
    // failure → the mark rests
    internal static void UnusedTakeEnded(bool ok, string reason)
    {
        var k = UTrip.Taking; string key = UnusedJudged()?.KeyFor(UTrip.Mark); UnusedTakeYield();   // where its record is now
        AIPlayerSpikeMod.Log($"UNUSED-MOVE {AIAgent.Cur.Name}: take {k?.Item ?? "?"} {(ok ? "done" : "failed: " + (reason ?? ""))}");
        if (ok || k == null) return;
        if (!(reason ?? "").Contains(AIUnusedMove.SlotGone)) UnusedTakeFailed(key);
        else if (key != null && GearJudged.ChestOf(key) == k.Chest) UnusedTakeGone(key, k.Item, k.Slot);
    }
    // a confirmed chest take (AIShare.NoteTaken) of chest slot chestSlot into the bag slot toSlot (-1: not known). The record of
    // that chest slot goes along to the bag slot (not in the main bag, or the take in flight's slot not read: it only goes). Of the take in flight: a
    // 안씀 one is on its way to [안 씀]. Any other: taken on purpose out of an [안 씀] chest, or 안씀 in another, it is 씀(꺼내 씀) — not one the deep
    // thought keeps, its judgment stays; forSalvage: 안씀 as it was
    internal static void UnusedTakeConfirmed(World server, Entity player, string chestKey, ObjectID item, int chestSlot, int toSlot, int variation, bool forSalvage)
    {
        if (!AITestSwitches.ChestSortActive || server == null) return;
        try
        {
            var j = UnusedJudged(); if (j == null) return;
            var t = UTrip; var k = t.Taking;
            string me = AIAgent.Cur.Name, it = item.ToString();
            bool inMain = AIInventory.IsMain(server, player, toSlot);
            if (k != null && k.Chest == chestKey && k.Item == it && !string.IsNullOrEmpty(t.TakingKey) && AIBody.Current?.Key == t.TakingKey)
            {
                string bagKey = null; int dur = 0;
                if (inMain && AIInventory.Read(server, player, toSlot, out var x) && x.objectID == item) { bagKey = GearJudged.BagKey(me, toSlot, k.Item, x.variation); dur = x.amount; }
                string from = chestSlot < 0 ? null : GearJudged.ChestKey(chestKey, chestSlot, it, variation);
                bool had = j.MoveToBag(from, bagKey, dur);
                AIPlayerSpikeMod.Log($"UNUSED-MOVE {me}: took {k.Item} from {from ?? chestKey} into bag slot {toSlot} — {(!had ? "no record there, a plain piece" : bagKey == null ? "that slot not read, a plain piece" : j.Get(bagKey).Value != Judge.Unused ? "not 안씀, a plain piece" : "on its way to [안 씀]")}");
            }
            else
            {
                var e = j.Move(chestSlot < 0 ? null : GearJudged.ChestKey(chestKey, chestSlot, it, variation), inMain ? GearJudged.BagKey(me, toSlot, it, variation) : null);
                if (!forSalvage && inMain && !GearJudged.DeepKept(e)) UnusedTakenOnPurpose(server, player, j, chestKey, item, toSlot, e != null && e.Value == Judge.Unused);
            }
            if (j.TakeChanged()) { _unusedWorld.Dirty = true; UnusedSave(); }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("unused: the taken piece's mark failed", e); }
    }
    private static void UnusedTakenOnPurpose(World server, Entity player, GearJudged j, string chestKey, ObjectID item, int toSlot, bool marked)
    {
        var roles = AIShare.UnusedMainRoles(server, out _);
        bool fromUnused = roles != null && roles.IsUnused(chestKey);
        if (!fromUnused && !marked) return;
        if (!AIInventory.Read(server, player, toSlot, out var x) || x.objectID != item) return;
        var p = AIUnusedGearFacts.Piece(server, x); if (p == null) return;
        p.At = GearAt.Bag; p.Owner = AIAgent.Cur.Name; p.Slot = toSlot;
        j.TakenOut(p, -1, UnusedUnix);
        AIPlayerSpikeMod.Log($"UNUSED-MOVE {p.Owner}: took {item} 1 out of {(fromUnused ? "[안 씀] " : "")}{chestKey} — 씀(꺼내 씀)");
    }
    // a confirmed store (AIShare.NoteStored) out of bag slot fromSlot into chest slot chestSlot: the piece's record goes along (chestSlot -1, not known:
    // it only goes); a 나눔 piece is 씀(나눔) there. A piece on its way from a chest has arrived: one event when it went into [안 씀]
    internal static void UnusedMovedIn(World server, string chestKey, ObjectID item, int fromSlot, int variation, int chestSlot)
    {
        if (!AITestSwitches.ChestSortActive || server == null || fromSlot < 0) return;
        try
        {
            var j = UnusedJudged(); if (j == null) return;
            string it = item.ToString();
            var e = j.Move(GearJudged.BagKey(AIAgent.Cur.Name, fromSlot, it, variation), chestSlot < 0 ? null : GearJudged.ChestKey(chestKey, chestSlot, it, variation));
            bool onItsWay = e != null && e.By == AIUnusedMove.MovingBy;
            if (onItsWay) e.By = "";
            if (e != null && e.Value == Judge.Share) e.Value = Judge.UseShared;
            if (j.TakeChanged()) { _unusedWorld.Dirty = true; UnusedSave(); }
            if (!onItsWay) return;
            var roles = AIShare.UnusedMainRoles(server, out _);
            if (roles == null || !roles.IsUnused(chestKey)) return;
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
}
