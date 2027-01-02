// AIBaseWidenStoreRun — 기지 넓히기 1차 X5 (plan-6 3.9 · 3.10 · HEAD 덧붙임; 4.2 X5): the game side of the store step. The rules are Core's
// (AIBaseWiden.StorePick · BlockOrder · ChestSpot, AIHostUse.UseWait); this reads the base chests and acts.
//   Pick        the chest for the dug blocks: the base chests now (ChestsWhere, the contents read), which is the block chest (상자분류 on: the
//               role [블록]; off: block_chest or the design's 블록 slot), their deposit order (상자분류 on) → Core StorePick
//   Spot        a new block chest's tile (Core ChestSpot): within 6 of the block chest (or the base point), in the base, walkable, nothing on
//               it, not beside a door, not the base point or its 4, not a design slot, not the job's door spots nor door_wait spots or their 4
//   WaitOver    3.10 · A8: the host using the chest to put in — that chest only, 30 min at most (then put in: X0-7, said once)
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

public static class AIBaseWidenStoreRun
{
    static void Log(string s) => AIPlayerSpikeMod.Log("BASEWIDEN " + s);
    static readonly HashSet<string> _noMake = new HashSet<string>(StringComparer.Ordinal);
    static readonly Dictionary<string, long> _hostSince = new Dictionary<string, long>(StringComparer.Ordinal);
    /// <summary>A world left: the widen jobs' 'no chest can be made' and host-wait times forgotten (the next world's job ids start at d1 again).</summary>
    internal static void Forget() { _noMake.Clear(); _hostSince.Clear(); }

    internal static string KeyOf(int2 t) => "chest:" + t.x + "," + t.y;
    internal static int2 TileOfKey(string key) { var p = (key ?? "").Replace("chest:", "").Split(','); return p.Length == 2 && int.TryParse(p[0], out int x) && int.TryParse(p[1], out int y) ? new int2(x, y) : new int2(int.MinValue, int.MinValue); }
    internal static Entity ChestAt(World server, Entity player, string key)
    {
        var t = TileOfKey(key);
        var l = AIBase.ChestsWhere(server, player, p => math.all(p == t));
        return l.Count > 0 ? l[0].entity : Entity.Null;
    }
    /// <summary>가방 남김 기본값 후속 (2026-11-24, 위험 2): the nearest main-base chest known to hold the chest item (the door step's known chests:
    /// memory and share board, the share filter, not the host's open one), not tried yet and standing now. null: none.</summary>
    /// review.md 사소-4: the order is Core's (AIChestSort.ChestSource over the rows: StoredOk, not tried); a chest not standing now counts as tried.
    internal static (Entity chest, (int x, int y) tile)? StoredChest(World server, Entity player, ObjectID chestItem, ICollection<(int x, int y)> tried)
    {
        var rows = AIBaseWidenDoorRun.KnownStoredRows(server, player, id => id == chestItem);
        while (AIChestSort.ChestSource(0, true, rows, tried, out var pick) == AIChestSort.FromChest)
        {
            var ent = AIBase.ChestsWhere(server, player, t => t.x == pick.X && t.y == pick.Y);
            if (ent.Count > 0) return (ent[0].entity, (pick.X, pick.Y));
            tried.Add((pick.X, pick.Y));
        }
        return null;
    }

    /// <summary>A new chest could not be made or placed for the job: another base chest or the bag from now on (this session).</summary>
    internal static void NoMake(string id) => _noMake.Add(id ?? "");

    internal static (string kind, string key, AIShare.WidenChestFacts facts) Pick(World server, Entity player, BasePlanDig d, ObjectID block, int n)
    {
        bool sortOn = AITestSwitches.ChestSortActive;
        var w = sortOn ? AIShare.WidenChests(server, player, block) : new AIShare.WidenChestFacts();
        var views = new List<StoreChestView>();
        var parts = AIInventoryMenu.StoreParts(server, player, block);
        var tail = new StackKey((int)block);
        int stack = AIShare.StackOf(block);
        foreach (var c in AIBase.ChestsWhere(server, player, t => AIBasePlanPlace.InMain(t)))
        {
            var t = AIBody.TileOf(c.pos);
            bool room = AIChestRoom.Fits(c.free, c.stacks, parts, tail, stack) > 0;
            bool isBlock = w.BlockTiles.Count > 0 ? w.BlockTiles.Contains((t.x, t.y)) : d.HasBlockChest && d.BlockChestX == t.x && d.BlockChestY == t.y || AIBasePlan.BlockSlotAt(t);
            int order = !w.Judged ? 0 : w.Order.TryGetValue((t.x, t.y), out int at) ? at : int.MaxValue;   // a chest the table does not have yet: after the others
            views.Add(new StoreChestView { Key = KeyOf(t), X = t.x, Y = t.y, Room = room, Block = isBlock, Order = order, Dist = c.dist });
        }
        bool canMake = !_noMake.Contains(d.Id) && AIBase.ChestItem(server, player) != ObjectID.None;
        var pick = AIBaseWiden.StorePick(views, n, sortOn, w.Judged, w.Placing, canMake);
        if (pick.kind == AIBaseWiden.StoreMake) AIShare.WidenMakePicked(w);
        AIBasePlan.WidenChanged($"BASEWIDEN store {d.Id} {block} x{n}: {pick.kind} {pick.key}{(sortOn ? $" (chestsort: {(w.Judged ? w.Placing ? "another member is placing a chest" : "judged" : "table not read")})" : "")}");
        return (pick.kind, pick.key, w);
    }

    /// <summary>plan-6 3.9 ChestSpot: a tile for a new block chest (null: none).</summary>
    internal static (int x, int y)? Spot(World server, Entity player, BasePlanDig d)
    {
        var rec = AIBasePlan.WidenRecord();
        var tr = new AITileReader(server); var objs = AIBaseWidenSteps.Objs(server, player);
        var inBase = AIBasePlan.WidenBaseNow();
        (int x, int y) want = d.HasBlockChest ? (d.BlockChestX, d.BlockChestY) : (rec?.BaseX ?? 0, rec?.BaseY ?? 0);
        var rules = new ChestSpotRules
        {
            Ok = t =>
            {
                var v = new int2(t.x, t.y);
                if (!inBase.Contains(t) || !tr.Walkable(v) || tr.HasWall(v, out _, out _, out _) || objs.Objs.ContainsKey(t) || objs.Doors.Contains(t) || AIPlaceGrid.SpawnPad(t.x, t.y)) return false;
                if (rec != null && Math.Abs(t.x - rec.BaseX) + Math.Abs(t.y - rec.BaseY) <= 1) return false;
                foreach (var n in new[] { (t.x + 1, t.y), (t.x - 1, t.y), (t.x, t.y + 1), (t.x, t.y - 1) }) if (objs.Doors.Contains(n)) return false;
                return !AIBasePlan.SlotAt(v);
            },
            // X13 (review-impl1 하8): a local stand-in for path rule 7 — the chest never cuts its walkable neighbours apart (a corridor 1 wide)
            PathOk = t => AIBaseWiden.ChestSpotLocalOk(t, q => tr.Walkable(new int2(q.x, q.y)) && !objs.Objs.ContainsKey(q)),
        };
        foreach (var e in d.LostDoors) if (e.HasSpot) rules.Avoid.Add((e.SX, e.SY));
        if (rec != null) foreach (var w in rec.DoorWait) rules.Avoid.Add((w.X, w.Y));
        var cands = new List<(int x, int y)>();
        int r = (int)AIBaseWiden.ChestNear;
        for (int x = want.x - r; x <= want.x + r; x++) for (int y = want.y - r; y <= want.y + r; y++) cands.Add((x, y));
        return AIBaseWiden.ChestSpot(want, cands, rules);
    }

    /// <summary>3.10 · A8: the host has had the chest open this long — 30 min over: put in anyway (said once). true: put in now.</summary>
    /// X12 (review-impl1 꼭5): not using now — the start forgotten (a later use counts from its own start); waiting — the store's 10 min held
    internal static bool WaitOver(BasePlanDig d, int2 t, long unix, bool usingNow)
    {
        string k = d.Id + "|" + t.x + "," + t.y;
        if (!usingNow) { AIBaseWiden.StoreHostWait(_hostSince, k, false, unix); return true; }
        bool over = AIBaseWiden.StoreHostWait(_hostSince, k, true, unix);
        _hostSince.TryGetValue(k, out long since);
        if (!over) { AIBasePlan.Widen.StoreWaitAt[d.Id] = unix; return false; }
        if (AIBaseWidenSteps.SayOnce("hostwait|" + k))
        {
            Log($"store {d.Id}: the host has had the chest ({t.x},{t.y}) open {(unix - since) / 60} min — put in anyway (A8)");
            AIBaseTidyRun.Tell($"[기지 설계] ({t.x},{t.y}) 상자를 30분째 쓰고 있어서 그대로 넣을게.");
        }
        return true;
    }
}

/// <summary>
/// 기지 넓히기 1차 X5 (plan-6 3.9 · 3.10 · HEAD 덧붙임): the store step's one turn — the worker puts the dug wall blocks in its bag into the block
/// chest (Core StorePick: 상자분류 on → its [블록] chest / another chest with room / a new one when none has room; off → the block chest / a new
/// one beside it (결정 19, Q1) / another base chest / the bag). A new chest: made by hand (X0-5) from the bag, placed by ChestSpot (the
/// widen's PlaceSkill marked Judged — HEAD ④), its '놓는 중' kept (WidenMakePicked · ChestPlaced). The host using the chest: that chest
/// only waited for, 30 min at most (A8 UseWait: then put in — X0-7 a chest open on the host's screen takes it).
/// </summary>
public class BaseStoreSkill : BaseStepSkill
{
    enum Ph { Next, Craft, Place, Store, Wait, Take }
    readonly HashSet<(int x, int y)> _takeTried = new HashSet<(int x, int y)>();   // 가방 남김 기본값 후속: the chests a chest item was taken from (once each a turn)
    Ph _ph = Ph.Next; AISkill _sub; ObjectID _block = ObjectID.None, _chestItem = ObjectID.None; float _touchAt, _waitAt = -1f;
    readonly List<ObjectID> _done = new List<ObjectID>();
    int2 _spot, _chestAt; int _put, _steps;   // _chestAt: the chest the blocks go into

    public BaseStoreSkill(string jobId) : base(jobId, "store", "캔 블록 넣기") { }

    public override bool Start(World server, Entity player, float now)
    {
        var d = D;
        if (d == null || !d.Open || d.Phase != AIBaseWiden.PhStore) return Fail("넣기 단계의 일감이 아님");
        _touchAt = now;
        return true;
    }

    public override BodyInput Tick(World server, Entity player, float now)
    {
        var d = D; var ws = AIBasePlan.Widen;
        if (d == null || !d.Open || d.Phase != AIBaseWiden.PhStore) { Subs(server); return Finish(SkillStatus.Cancelled, "넣기 단계가 끝남"); }
        if (now >= _touchAt) { _touchAt = now + 1f; AIBaseWiden.Touch(d, ws, AIBasePlan.Unix); }
        if (_sub != null)
        {
            var bi = _sub.Tick(server, player, now);
            if (_sub.Status == SkillStatus.Running) return bi;
            var s = _sub; _sub = null; s.Cleanup(server);
            return Ended(server, player, d, s, s.Status == SkillStatus.Done, now);
        }
        // the host has the picked chest open: only that is looked at until it is over, then the chest is picked again
        if (_ph == Ph.Wait) { if (!HostDone(d)) return Wait(now); _ph = Ph.Next; }
        return Next(server, player, d, now);
    }

    void Sub(World server, Entity player, AISkill s, Ph ph, float now)
    {
        s.StartTime = now; s.StartPos = AIBody.Pos(server, player);
        _sub = s; _ph = ph;
        if (!s.Start(server, player, now)) { _sub = null; Log($"store {_id}: {s.Name} could not start: {s.Reason}"); _done.Add(_block); _ph = Ph.Next; }
    }

    BodyInput Next(World server, Entity player, BasePlanDig d, float now)
    {
        // the dug wall blocks in the bag that are not locked (KeepFor gives 0 in store: T1 would tidy them too — this puts them in once, 결정 21)
        if (++_steps > 12) return Done(d);   // a safety cap on one turn (a chest that keeps no room, chests made one after another)
        _block = ObjectID.None; int n = 0;
        foreach (var b in AIEdge.WallBlocks(server, player)) if (!_done.Contains(b.id) && AIBaseWidenSteps.IsWallItem(b.id) && !AIPlanner.HasStoreProtection(b.id.ToString())) { _block = b.id; n = b.n; break; }
        if (_block == ObjectID.None) return Done(d);
        var pick = AIBaseWidenStoreRun.Pick(server, player, d, _block, n);
        if (pick.kind == AIBaseWiden.StoreChest)
        {
            var ent = AIBaseWidenStoreRun.ChestAt(server, player, pick.key);
            if (ent == Entity.Null) { _done.Add(_block); return BodyInput.Idle; }
            _chestAt = AIBaseWidenStoreRun.TileOfKey(pick.key);
            if (!HostDone(d)) { _steps--; _ph = Ph.Wait; return Wait(now); }   // a wait is no try of the turn
            Sub(server, player, new StoreSkill(ent, _block), Ph.Store, now);
            if (_sub != null) AIShare.WidenStoring(pick.facts, _chestAt.x, _chestAt.y);
            return BodyInput.Idle;
        }
        if (pick.kind == AIBaseWiden.StoreMake)
        {
            _chestItem = AIBase.ChestItem(server, player);
            AIBody.InventoryCounts(server, player).TryGetValue(_chestItem, out int have);
            if (have > 0) return PlaceChest(server, player, d, n, now);
            return TakeOrMake(server, player, d, have, now);
        }
        // the bag: told once (an event), the step goes on
        AIPlanner.AddEventRecord(EventRecord.StorageBaseWidenNoChest(_block.ToString(), n), force: false);
        _done.Add(_block);
        return BodyInput.Idle;
    }

    // 가방 남김 기본값 후속 (2026-11-24, 위험 2): no chest item in the bag — sorting on puts chests away, so a main-base chest known to hold one
    // is taken from first (then placed; not taken → the next stored one, else made); none: made as before. Off: made as before
    BodyInput TakeOrMake(World server, Entity player, BasePlanDig d, int have, float now)
    {
        var stored = AITestSwitches.ChestSortActive && _chestItem != ObjectID.None ? AIBaseWidenStoreRun.StoredChest(server, player, _chestItem, _takeTried) : null;
        if (AIChestSort.ChestFrom(have, AITestSwitches.ChestSortActive, stored.HasValue) == AIChestSort.FromChest)
        {
            _takeTried.Add(stored.Value.tile);
            Log($"store {_id}: a stored {_chestItem} taken from the chest ({stored.Value.tile.x},{stored.Value.tile.y}) — not made");
            Sub(server, player, new TakeSkill(stored.Value.chest, _chestItem, 1), Ph.Take, now);
            return BodyInput.Idle;
        }
        if (_chestItem == ObjectID.None || !AICraft.ReadRecipe(server, player, Entity.Null, _chestItem, 1, out var sel, out string why))
        {
            Log($"store {_id}: no chest made ({why_(_chestItem)}) — another base chest or the bag");
            AIBaseWidenStoreRun.NoMake(d.Id);
            return BodyInput.Idle;
        }
        Sub(server, player, new CraftSkill(sel), Ph.Craft, now);
        return BodyInput.Idle;
    }
    static string why_(ObjectID id) => id == ObjectID.None ? "만들 수 있는 상자 없음" : "재료 부족";

    bool HostDone(BasePlanDig d) => AIBaseWidenStoreRun.WaitOver(d, _chestAt, AIBasePlan.Unix, AIHostUse.Using(AIBaseTidyRun.HostUse(), _chestAt.x, _chestAt.y, 1, 1));
    BodyInput Wait(float now)
    {
        if (_waitAt < 0f || now - _waitAt > 60f) { _waitAt = now; Log($"store {_id}: 호스트가 상자 ({_chestAt.x},{_chestAt.y})를 쓰는 중 — 그 상자만 기다림"); }
        return BodyInput.Idle;
    }

    BodyInput PlaceChest(World server, Entity player, BasePlanDig d, int want, float now)
    {
        var spot = AIBaseWidenStoreRun.Spot(server, player, d);
        if (!spot.HasValue) { Log($"store {_id}: no spot for a new chest — another base chest or the bag"); AIBaseWidenStoreRun.NoMake(d.Id); return BodyInput.Idle; }
        _spot = new int2(spot.Value.x, spot.Value.y);
        Sub(server, player, new PlaceSkill(_chestItem, _spot) { Judged = true }, Ph.Place, now);
        return BodyInput.Idle;
    }

    BodyInput Ended(World server, Entity player, BasePlanDig d, AISkill s, bool ok, float now)
    {
        switch (_ph)
        {
            case Ph.Take:   // 가방 남김 기본값 후속: taken → placed; not taken → another stored one, else made (no new Pick: the decision was taken once)
            {
                AIBody.InventoryCounts(server, player).TryGetValue(_chestItem, out int got);
                if (got > 0) { AIBody.InventoryCounts(server, player).TryGetValue(_block, out int nb); return PlaceChest(server, player, d, nb, now); }
                Log($"store {_id}: the stored chest item not taken: {s.Reason}");
                return TakeOrMake(server, player, d, 0, now);
            }
            case Ph.Craft:
                if (!ok) { AIBaseWidenStoreRun.NoMake(d.Id); return BodyInput.Idle; }
                AIBody.InventoryCounts(server, player).TryGetValue(_block, out int n);
                return PlaceChest(server, player, d, n, now);
            case Ph.Place:
                if (!ok) { AIBaseWidenStoreRun.NoMake(d.Id); Log($"store {_id}: chest not placed: {s.Reason}"); return BodyInput.Idle; }
                d.HasBlockChest = true; d.BlockChestX = _spot.x; d.BlockChestY = _spot.y;
                AIBasePlan.WidenChanged($"BASEWIDEN store {d.Id}: a new block chest at ({_spot.x},{_spot.y})");
                return BodyInput.Idle;
            case Ph.Store:
                if (ok) _put++;
                if (!ok) _done.Add(_block);
                AIBasePlan.WidenChanged($"BASEWIDEN store {d.Id} {_block}: {s.Reason}");
                return BodyInput.Idle;
        }
        return BodyInput.Idle;
    }

    BodyInput Done(BasePlanDig d)
    {
        AIBasePlan.Widen.StoreRan.Add(d.Id);
        return Finish(SkillStatus.Done, $"캔 블록 넣기 끝({_put}번 넣음)");
    }

    void Subs(World server) { if (_sub != null) { _sub.Status = SkillStatus.Cancelled; _sub.Cleanup(server); _sub = null; } }
    public override void Cleanup(World server) { Subs(server); }
}
