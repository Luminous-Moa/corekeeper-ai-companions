// AIBreakSkills — extracted from the existing implementation; behavior and state ownership are unchanged.
using System;
using System.Collections.Generic;
using Inventory;
using Pug.Properties;
using PugTilemap;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;

// Cuts a big root (a bigRoot tile layer, the thick roots in the dirt; the game lets any swing hit it:
// EntityUtility.EvaluateCanOnlyHitCertainObjects bigRoot) with the pick: walk next to it, face it, swing until the
// bigRoot layer is gone; reports the bag change and remembers it (Drops).
public class RootSkill : AISkill
{
    private readonly int2 _t;
    private int _slot;
    private readonly AIWalkStep _walk = new AIWalkStep();
    public override bool CanDigOrFill => true;
    public override bool HoldsDoor => _walk.HoldsDoor;
    internal override bool TryGetActiveRootTile(out int2 tile)
    {
        if (Status == SkillStatus.Running) { tile = _t; return true; }
        tile = default;
        return false;
    }
    private float _goneAt = -1f, _lastLog, _hpReadAt = -1f;
    private int _rootHp = -1;
    private readonly AIHandCapabilities.RootCutClock _clock = new AIHandCapabilities.RootCutClock();   // 검수 1 s2
    private string _tool = "";
    // Drops already present at the start, the bag at removal and this cut's timing record.
    private HashSet<long> _pre;   // rootfast
    private Dictionary<ObjectID, int> _atGone;   // rootfast
    private AIRootTimes.Rec _rec;   // rootfast
    public RootSkill(int2 tile) { Name = "뿌리 캐기"; _t = tile; SetWorkKey($"root:{tile.x},{tile.y}", FailureWorkKeyFact.AtTile("root:#,#", tile.x, tile.y)); }

    // 칸 읽기 빠른 길 3 (tileread-review.md T2-1): one pass, no list (Cell.HasRoot: some layer is a big root, as Exists(bigRoot) was)
    public static bool IsRoot(AITileReader tr, int2 t) { tr.Read(t, out var c); return c.HasRoot; }

    public override bool Start(World server, Entity player, float now)
    {
        if (!IsRoot(new AITileReader(server), _t)) { Status = SkillStatus.Failed; End = SkillEnd.TargetGone; Reason = "그 칸에 큰 뿌리가 없음"; return false; }
        var limit = AIGathering.RootLimitFact(server, player, _t, "RootSkill.Start");
        if (limit.HasValue) { ObserveOnce("explicit-max", limit.Value.Text); Status = SkillStatus.Failed; SetFailure(limit.Value); return false; }
        // 가방상자 실기결함 1: a root is cut with a mining tool — a chosen beam weapon passes over it (wall: false)
        _slot = AIBody.HandSlot(server, player, true, out string tool, out string handSwap, wall: false);
        if (!string.IsNullOrEmpty(handSwap)) Facts.Add(handSwap);
        if (_slot < 0) { Status = SkillStatus.Failed; Reason = AIBody.CanHold(server, player, true, out _, out string noHold, wall: false) ? "손에 들 빈 칸이나 곡괭이가 없음" : noHold; return false; }
        _tool = tool;
        Facts.Add($"target=bigRoot ({_t.x},{_t.y}) tool={tool}");
        AIDeathWatch.Breaking(_t, TileType.bigRoot);
        _pre = RootPull.Near(server, _t);   // rootfast
        _rec = RootPull.Begin(server, player, _t, now);   // rootfast: the timing record (never throws: a failure is logged, the cut goes on unrecorded)
        return true;
    }

    public override BodyInput Tick(World server, Entity player, float now)
    {
        float3 me = AIBody.Pos(server, player);
        if (_goneAt > 0f || !IsRoot(new AITileReader(server), _t))
        {
            if (_goneAt < 0f) _goneAt = now;
            AIRootTimes.WentAt(_rec, now);   // rootfast
            var after = AIBody.InventoryCounts(server, player);
            // (가) the root's drops come out pulled to this player (the swing's ForcePickUp) and follow it into the bag:
            // no stand for them. What it gave is noted when its own drops arrive (RootPull.Frame), not from the bag now —
            // an earlier root's wood may be landing meanwhile
            if (_atGone == null) _atGone = after;
            // 검수 F2: only a drop the game already pulls (IsBeingPickedUp toward me) counts; a ForcePickUp one is waited for
            // (the next tick decides it), so a pull the game drops (no room, no sight) leaves the old stand / the group's recovery
            // 뿌리 남은 결함 ② (rootfix2): the room by the units (a Wood stack full at 9999 is none: the old stand, not nodrops);
            // 하4: the drops still ForcePickUp toward me (held) are claimed with the flying ones, so the group's hold counts them
            var pulled = RootPull.NewPulled(server, player, _t, _pre, out int forced, out var held);
            // 검수 하4 (rootfix3): only held ones left after 0.2 s are claimed the same way (by their room), not nodrops
            var step = AIRootFast.AfterGone(now - _goneAt, pulled.Count, forced, RootPull.Room(server, player, pulled.Count > 0 ? pulled : held), RootPull.WoodRoom(server, player));
            if (step == AIRootFast.Gone.Wait) return BodyInput.Idle;
            if (step == AIRootFast.Gone.Pulled)
            {
                string got = RootPull.Claim(_rec, pulled, held);
                AIRootTimes.Ended(_rec, now, "pulled", -1f, got);
                Facts.Add($"rootfast: 없어진 뒤 {AIFmt.F(now - _goneAt, 2)}초, 끌려오는 중 {got} — 서서 기다리지 않음(가방에 들어오면 배움에 적음)");
                string gotWords = got.Replace(",", ", ");
                return Finish(SkillStatus.Done, $"큰 뿌리 ({_t.x},{_t.y}) 캠 · 끌려오는 중 {gotWords} (곧 가방에 들어옴)");
            }
            string since = AIBody.InventoryDiff(_atGone, after);
            if (step == AIRootFast.Gone.NoDrops)
            {
                AIRootTimes.Ended(_rec, now, "nodrops", -1f, "");
                Facts.Add("rootfast: 나한테 끌려오는 드롭이 보이지 않음(다른 이가 캤거나 시야가 막힘) — 서지 않고 끝냄, 배움에 넣지 않음");
                return Finish(SkillStatus.Done, $"큰 뿌리 ({_t.x},{_t.y}) 없어짐 · 나한테 끌려오는 나무 없음 · 가방 {since}");
            }
            // the drops cannot go into the bag (no room): the old stand, against the bag when the root went
            if (AIRootFast.OldStand(since != "변화 없음", now - _goneAt)) return BodyInput.Idle;
            AIDrops.Note(AIDrops.RootSource, _atGone, after);
            AIRootTimes.Ended(_rec, now, since == "변화 없음" ? "wait3" : "bag", since == "변화 없음" ? -1f : now, since == "변화 없음" ? "" : since.Replace(" ", ""));
            return Finish(SkillStatus.Done, $"큰 뿌리 ({_t.x},{_t.y}) 캠 · 가방 {since}");
        }
        var limit = AIGathering.RootLimitFact(server, player, _t, "RootSkill.Tick 파괴 입력 전");
        if (limit.HasValue) { ObserveOnce("explicit-max", limit.Value.Text); return Finish(SkillStatus.Failed, limit.Value); }
        if (now - StartTime > 25f) ObserveOnce("root-duration", "뿌리 캐기 25초 경과");
        float d = math.distance(me.xz, (float2)_t);
        float2 face = AIBody.DirTo(me, (float2)_t);
        if (now - _lastLog >= 1f) { _lastLog = now; AIPlayerSpikeMod.Log($"SKILL 뿌리 캐기: ({_t.x},{_t.y}) d={d:F2}"); }
        // 가방상자 실기결함 1: no cut after swinging this long ends the root cut with the reason (the live run went on 20 times).
        // 검수 1 s2: the clock runs only in reach (pushed out and back: again from 0) and a drop of the root's health resets it
        bool inReach = d <= 1.4f;
        AIRootTimes.Track(_rec, inReach, AIMotion.SwingSeq, AIMotion.SwingLeft, now);   // rootfast
        if (inReach && now - _hpReadAt >= 0.5f) { _hpReadAt = now; try { _rootHp = AIWallData.TileEntityHealth(server, _t, TileType.bigRoot); } catch { _rootHp = -1; } }
        PrepareFailure(AIRailRead.PeekHeldShape(player, now) ?? AIHandCapabilities.RootNoProgressShape(_tool), AIRailRead.PeekHeldTarget(player, now) ?? $"({_t.x},{_t.y})");
        if (_clock.NoProgress(inReach, now, inReach ? _rootHp : -1)) return Finish(SkillStatus.Failed, AIRailRead.HeldRecently(player, now) ?? AIHandCapabilities.RootNoProgressText(_tool, _t.x, _t.y));
        PrepareFailure(null);
        if (inReach && !_walk.Active)
            return new BodyInput { face = face, slot = _slot, primary = true, aim = true };
        if (!_walk.Active) _walk.Start(server, player, StandFor(server, player, me), 0.6f, now);
        var st = _walk.Step(server, player, now, out var walkIn, arriveNow: inReach, holdSlot: _slot, directOk: () => true, directDir: face);
        if (st == WalkStatus.Failed) return FinishWalkFail(_walk, "다가가기 실패: ");
        if (st == WalkStatus.Arrived)
        {
            _walk.Stop();
            return new BodyInput { face = face, slot = _slot, primary = true, aim = true };
        }
        return walkIn;
    }

    private static bool BagChanged(Dictionary<ObjectID, int> before, Dictionary<ObjectID, int> after)
    {
        if (before == null || after == null) return before != after;
        if (before.Count != after.Count) return true;
        foreach (var kv in before)
            if (!after.TryGetValue(kv.Key, out int n) || n != kv.Value) return true;
        return false;
    }

    public override void Cleanup(World server) { _walk.Stop(); RootPull.Cut(_rec); }   // rootfast

    // Finds the nearest walkable cardinal tile adjacent to rootTile with no blocking object or shut door.
    public static bool TryStandFor(AITileReader tr, HashSet<int2> blocked, HashSet<int2> shut, float3 me, int2 rootTile, out int2 stand)
        => TryStandFor(tr, blocked, shut, me, rootTile, out stand, null);

    // Finds the nearest walkable cardinal stand tile adjacent to rootTile; when canReach is supplied, requires canReach(tile).
    public static bool TryStandFor(AITileReader tr, HashSet<int2> blocked, HashSet<int2> shut, float3 me, int2 rootTile, out int2 stand, Func<int2, bool> canReach)
    {
        stand = rootTile;
        float bd = float.MaxValue;
        bool found = false;
        foreach (var d in new[] { new int2(1, 0), new int2(-1, 0), new int2(0, 1), new int2(0, -1) })
        {
            int2 n = rootTile + d;
            if (!AIEdge.StandOk(tr, n, blocked, shut)) continue;
            if (canReach != null && !canReach(n)) continue;
            float dd = math.distance(me.xz, (float2)n);
            if (dd < bd) { bd = dd; stand = n; found = true; }
        }
        return found;
    }

    // The nearest reachable walkable side tile of the root (door-aware in-view flood, then walkOnly PlanC), falling back to any walkable side tile.
    private int2 StandFor(World server, Entity player, float3 me)
    {
        var tr = new AITileReader(server);
        HashSet<int2> ob;
        try { ob = AIObjects.BlockedInView(server, player, out _); } catch { ob = new HashSet<int2>(); }
        var shut = AIEdge.ShutDoorsNear(server, _t, 1);
        int2 meTile = AIBody.TileOf(me);
        var doorReach = AIWayLayer.Cell.ReachInViewDoors(tr, me, meTile, ob);
        if (!TryStandFor(tr, ob, shut, me, _t, out int2 best, n => n.Equals(meTile) || doorReach.Contains((n.x, n.y)))
            && !TryStandFor(tr, ob, shut, me, _t, out best, n => AIBrain.CanUseApproachPlan(AIBrain.PlanC(server, player, n, out _, walkOnly: true))))
            TryStandFor(tr, ob, shut, me, _t, out best);
        if (!math.all(best == _t)) Facts.Add($"stand=({best.x},{best.y})");
        return best;
    }
}

// rootfast (2026-11-15, Core/AIRootFast.cs): a cut root's drops as the game makes them. A tile the player's swing breaks
// drops its loot pulled to that player (PlayerAttackSystem pullAnyLootToPlayer → EntityUtility.DropNewEntity / DropLoot:
// PickUpItemCD.state ForcePickUp, targetEntity = the player, within 0.3 × size of the tile); the next tick its pull starts
// (IsBeingPickedUp) and it follows the player into the bag (PickUpItemSystem). The records (AIRootTimes) are per character
// (BreakSkill's state); Frame runs once a frame from AIBody.Tick: arrivals, the late note of what a root gave, the lines.
internal static class RootPull   // rootfast
{
    internal static AIRootTimes Times => BreakSkill.RootTimes;
    private static long Id(Entity e) => ((long)e.Index << 32) | (uint)e.Version;
    private static Entity Of(long id) => new Entity { Index = (int)(id >> 32), Version = (int)(uint)(id & 0xffffffffL) };
    // 검수 F2: the pull as the game keeps it — only IsBeingPickedUp toward me is flying in; ForcePickUp is not checked yet
    internal static AIRootFast.Pull PullOf(PickUpItemCD p, Entity player) => AIRootFast.PullOf(p.targetEntity == player, p.state == PickUpItemState.ForcePickUp, p.state == PickUpItemState.IsBeingPickedUp);
    internal static bool IsClaimed(AIAgent a, Entity e) => BreakSkill.PeekRootClaimed(a, Id(e));

    // the dropped items within 3 tiles of a root when its cut starts: none of them comes out of this cut
    internal static HashSet<long> Near(World server, int2 t)
    {
        var l = new HashSet<long>();
        var em = server.EntityManager;
        using (var query = em.CreateEntityQuery(ComponentType.ReadOnly<PickUpItemCD>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var entities = query.ToEntityArray(Allocator.Temp))
            foreach (var e in entities)
                if (math.distance(em.GetComponentData<LocalTransform>(e).Position.xz, (float2)t) <= 3f) l.Add(Id(e));
        return l;
    }

    // the root's own drops: new since its cut started, within DropRadius of its tile, flying into this player's bag and not
    // claimed by another cut; forced: those of them still ForcePickUp toward me (the game decides them the next tick).
    // 하4 (review-fix.md): held — the forced ones themselves (claimed with the flying ones when the cut ends: a forced drop
    // the game takes flies in like the others, one it drops to None is lost in RootPull.Frame; the group's hold counts them)
    internal static List<AIRootTimes.Drop> NewPulled(World server, Entity player, int2 t, HashSet<long> pre, out int forced, out List<AIRootTimes.Drop> held)
    {
        var l = new List<AIRootTimes.Drop>(); forced = 0; held = new List<AIRootTimes.Drop>();
        var em = server.EntityManager;
        using (var query = em.CreateEntityQuery(ComponentType.ReadOnly<PickUpItemCD>(), ComponentType.ReadOnly<ContainedObjectsBuffer>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var entities = query.ToEntityArray(Allocator.Temp))
            foreach (var e in entities)
            {
                long id = Id(e);
                if (pre != null && pre.Contains(id) || Times.Claimed(id)) continue;
                var pull = PullOf(em.GetComponentData<PickUpItemCD>(e), player);
                if (pull == AIRootFast.Pull.Other) continue;
                if (math.distance(em.GetComponentData<LocalTransform>(e).Position.xz, (float2)t) > AIRootFast.DropRadius) continue;
                if (pull == AIRootFast.Pull.Forced) forced++;
                var c = em.GetBuffer<ContainedObjectsBuffer>(e, true);
                if (c.Length == 0 || c[0].objectID == ObjectID.None) continue;
                ObjectInfo info = PugDatabase.GetObjectInfo(c[0].objectID, c[0].variation);
                int n = info != null && !info.isStackable ? 1 : c[0].amount;   // counted as AIBody.InventoryCounts does
                // 결함 ①: the bag's room for it now (Frame reads it again every frame it still flies; what fits of it is what goes in)
                (pull == AIRootFast.Pull.Forced ? held : l).Add(new AIRootTimes.Drop { Id = id, Item = (int)c[0].objectID, Variation = c[0].variation, Name = c[0].objectID.ToString(), Amount = n, Room = RoomUnits(server, player, c[0].objectID, c[0].variation) });
            }
        return l;
    }
    // 뿌리 남은 결함 ② (rootfix2): room for the flying drops by their units read at NewPulled (a stack of the item full at
    // 9999 is no room; AIRootFast.HasRoom), the slot rule (AIBody.BagHasRoomFor, shared and unchanged) only when not read
    // (검수 하1, rootfix3: the rule is Core's AIRootFast.DropsRoom / UnitsRoom, run by core-tests RF13; RF9 reads these two lines)
    internal static bool Room(World server, Entity player, List<AIRootTimes.Drop> drops) => AIRootFast.DropsRoom(drops, item => AIBody.BagHasRoomFor(server, player, (ObjectID)item));
    // 뿌리 남은 결함 ②: room for wood (no drop of the root seen: NoDrops only with room, else the old stand)
    internal static bool WoodRoom(World server, Entity player) => AIRootFast.UnitsRoom(RoomUnits(server, player, ObjectID.Wood, 0), () => AIBody.BagHasRoomFor(server, player, ObjectID.Wood));
    // A goal item's full stack and no free slot also count as a full bag.
    internal static bool GoalBagFull(World server, Entity player, ObjectID item) => item != ObjectID.None && AIRootFast.BagFullByUnits(RoomUnits(server, player, item, 0));
    // 결함 ① (impl-fix.md): the units of an item the bag can still take — the hotbar and the bag (AIBody.MainEnd, the range of
    // AIBody.BagHasRoomFor), the rule Core's (AIRootFast.RoomUnits, core-tests RF13): an empty slot takes a stack (9999) or
    // one unstackable thing, a stack of the same item and variation the rest up to 9999. -1 when it cannot be read (then a
    // landed drop counts whole, as before)
    internal const int Stack = AIRootFast.Stack;
    internal static int RoomUnits(World server, Entity player, ObjectID id, int variation)
    {
        try
        {
            var em = server.EntityManager;
            if (!em.HasBuffer<ContainedObjectsBuffer>(player)) return -1;
            var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
            int end = AIBody.MainEnd(em, player, buf.Length);
            ObjectInfo info = PugDatabase.GetObjectInfo(id, variation);
            var slots = new AIRootFast.Slot[Math.Max(0, end)];
            for (int i = 0; i < slots.Length; i++)
                slots[i] = new AIRootFast.Slot { Empty = buf[i].objectID == ObjectID.None, Id = (int)buf[i].objectID, Variation = buf[i].variation, Amount = buf[i].amount };
            return AIRootFast.RoomUnits(slots, (int)id, variation, info != null && info.isStackable);
        }
        catch { return -1; }
    }
    // 목표 넘침 (impl-fix.md): the step a group's roots serve — a measured step (AIGoals.MeasuredStep) of the roots' wood: its
    // count, what its completion is measured by now (AIGoals.StepProgress, the number AIGoals.CheckDone completes it by) and
    // the wood still flying in to this player. False without such a step (then the group never holds)
    internal static bool Goal(World server, Entity player, out long count, out long progress, out long flying)
    {
        count = progress = flying = 0;
        try
        {
            var g = AIGoals.Goal;
            if (g == null || !g.IsReal || g.item != ObjectID.Wood || g.count <= 0 || !AIGoals.MeasuredStep(g)) return false;
            if (AIBrain.GatherMoreArmed) return false;   // gathermore: the step goes on past its count — the group does not wait for the goal check (Core/AIGatherMore.cs)
            if (!AIGoals.StepProgress(server, player, out _, out _, out _, out progress)) return false;
            // 하1 (review-fix.md): the wood still flying read from the drops themselves (Look), not from the records alone — the
            // group ticks before Frame, so a drop that landed this frame is in the bag (progress) and not counted again here
            var em = server.EntityManager;
            count = g.count; flying = Times.FlyingAmount((int)ObjectID.Wood, d => Look(em, player, d) == AIRootTimes.Seen.Flying);
            return true;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("root pull: goal read failed", e); return false; }
    }
    internal static void HoldLog(string line) => AIPlayerSpikeMod.Log(line);
    // the drops claimed for the cut (noted when they arrive); what they are, "Wood+2"
    internal static string Claim(AIRootTimes.Rec r, List<AIRootTimes.Drop> drops)
    {
        Times.Claim(r, drops);
        var sum = new List<KeyValuePair<string, int>>();
        foreach (var d in drops)
        {
            int i = sum.FindIndex(kv => kv.Key == d.Name);
            if (i < 0) sum.Add(new KeyValuePair<string, int>(d.Name, d.Amount)); else sum[i] = new KeyValuePair<string, int>(d.Name, sum[i].Value + d.Amount);
        }
        return AIRootFast.Items(sum);
    }
    // 하4: with the drops still ForcePickUp toward me (NewPulled's held), claimed with the flying ones
    internal static string Claim(AIRootTimes.Rec r, List<AIRootTimes.Drop> drops, List<AIRootTimes.Drop> held)
    {
        if (held != null) drops.AddRange(held);
        return Claim(r, drops);
    }
    // 검수 F9: a timing failure must not interrupt RootSkill.Start. src: what the group named for this tick
    // (RootPull.NextStart), else the running skill that starts it (TunnelSkill: a root on a dig's way, AITunnel.cs), else single
    internal static AIRootTimes.Rec Begin(World server, Entity player, int2 t, float now)
    {
        try
        {
            var times = Times;
            string src = times.TakeSource(now) ?? (AIBody.Current is TunnelSkill ts && !ts.IsFastWalk ? "tunnel" : AIBody.Current is AIGatherSkill ? "group" : "single");
            return times.Begin(t.x, t.y, now, math.distance(AIBody.Pos(server, player).xz, (float2)t), AIMotion.SwingSeq, src);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("root pull: timing record start failed", e); return null; }
    }
    // the next target starts (AIBody.StartSkill, the group's next target): the 'next' of the cuts that ended; src names the
    // root cut the group starts now (its line's src=)
    internal static void NextStart(float now, string what, string src = null)
    {
        try { var times = Times; times.NextStart(now, what); times.SourceNext(src, now); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("root pull: next start failed", e); }
    }
    internal static void Cut(AIRootTimes.Rec r) => AIRootTimes.Ended(r, Time.realtimeSinceStartup, "cut", -1f, "");
    // what is still flying into the bag, "Wood+2" ("" when nothing)
    internal static string FlyingText() { var f = Times.FlyingItems(); return f.Count == 0 ? "" : AIRootFast.Items(f); }
    internal static string FlyingShape() { var f = Times.FlyingItems(); return f.Count == 0 ? "" : string.Join(",", f.ConvertAll(kv => kv.Key + "+#")); }

    // a dropped item near a group target (1.5 tiles, in view, not picked up yet) that is not flying into this bag already —
    // the group's recovery test with rootfast (AIGatherRuntime.Recovery without the drops the game pulls in anyway)
    internal static bool DropLeft(World server, Entity player, int2 tile)
    {
        var em = server.EntityManager;
        using (var query = em.CreateEntityQuery(ComponentType.ReadOnly<PickUpItemCD>(), ComponentType.ReadOnly<ContainedObjectsBuffer>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var entities = query.ToEntityArray(Allocator.Temp))
            foreach (var e in entities)
            {
                var pos = em.GetComponentData<LocalTransform>(e).Position;
                if (!AIVision.CanSee(AIBody.Pos(server, player), pos.xz) || math.distance(pos.xz, (float2)tile) > 1.5f) continue;
                var contents = em.GetBuffer<ContainedObjectsBuffer>(e, true);
                var pick = em.GetComponentData<PickUpItemCD>(e);
                if (contents.Length == 0 || contents[0].objectID == ObjectID.None || !AIRootFast.LeftForRecovery(pick.state == PickUpItemState.HasBeenPickedUp, PullOf(pick, player))) continue;
                if (AIHubPolicyGame.ShouldSkipRecoveryDrop(server, player, pos, e, contents[0].objectID)) continue;
                return true;
            }
        return false;
    }

    // once a frame: the flying drops that landed (in the bag: picked up / gone; out of the pull: left lying), the late note
    // when a cut's last drop landed, and the lines of the records due. 검수 F3: wood in the bag asks for the goal check at the
    // next brain tick (AIGoals.CheckSoon, as a skill end does) instead of up to 0.5 s later — the body is already at the next root
    internal static void Frame(World server, Entity player, float now)
    {
        var times = Times;
        if (times.Open.Count == 0) return;
        var em = server.EntityManager;
        // 결함 ① · 하6: the frame's rule is Core's (AIRootTimes.Frame, run by core-tests RF13): where each claimed drop is now
        // (Look), the bag's room for its item read once a frame per item (RoomUnits; a landed drop is in by the room read the
        // frame before, shared in turn by the drops landing in the same frame), the records whose last drop landed
        var landed = times.Frame(d => Look(em, player, d), (item, variation) => RoomUnits(server, player, (ObjectID)item, variation), now, out bool arrived);
        if (arrived) AIGoals.CheckSoon();
        foreach (var r in landed) Note(r);
        foreach (var r in times.Close(now))
        {
            if (r.NotePending) Note(r);
            AIPlayerSpikeMod.Log(AIRootTimes.Line(r));
        }
    }
    // 하6: where a claimed drop is now, from its entity — gone or picked up: in; still pulled to me (IsBeingPickedUp, or
    // ForcePickUp not decided yet): flying; else (lying, another one's): out of the pull
    internal static AIRootTimes.Seen Look(EntityManager em, Entity player, AIRootTimes.Drop d)
    {
        var e = Of(d.Id);
        if (!em.Exists(e) || !em.HasComponent<PickUpItemCD>(e)) return AIRootTimes.Seen.Arrived;
        var pick = em.GetComponentData<PickUpItemCD>(e);
        if (PullOf(pick, player) != AIRootFast.Pull.Other) return AIRootTimes.Seen.Flying;
        return pick.state == PickUpItemState.HasBeenPickedUp ? AIRootTimes.Seen.Arrived : AIRootTimes.Seen.Dropped;
    }
    // what the root gave: its own drops that reached the bag (AIDrops, as the old stand noted the bag change)
    private static void Note(AIRootTimes.Rec r)
    {
        if (!r.NotePending) return;
        r.NotePending = false;
        var got = new Dictionary<ObjectID, int>();
        foreach (var kv in AIRootTimes.ArrivedCounts(r)) got[(ObjectID)kv.Key] = kv.Value;
        AIDrops.Note(AIDrops.RootSource, new Dictionary<ObjectID, int>(), got);
    }
}

// Breaks a destructible object (not a creature): walk next to it, hold the pick (or bare hands) and swing until it is
// gone; reports the bag change and remembers it per object kind ("what does this give").
public class BreakSkill : AISkill
{
    // ---- per-character state (multi-AI): every field below lives in one State per AI character (AIAgent.Cur).
    private sealed class State
    {
        public readonly HashSet<Entity> NoDamage = new HashSet<Entity>();
        public readonly AIRootTimes RootTimes = new AIRootTimes();   // rootfast: the cut roots' timing records and late notes (RootPull)
    }
    private static State StateOf(AIAgent a) => a.Get<State>(AISlot.BreakSkill);
    private static State S => StateOf(AIAgent.Cur);
    internal static AIRootTimes RootTimes => S.RootTimes;   // rootfast
    internal static bool PeekRootClaimed(AIAgent a, long id)
    {
        var s = a?.Peek<State>(AISlot.BreakSkill);
        return s != null && s.RootTimes.Claimed(id);
    }

    public static HashSet<Entity> NoDamage => S.NoDamage;   // legacy session state; current execution reports damage observations without adding exclusions
    private float _inRangeSince = -1f;
    private readonly Entity _target;
    private ObjectID _id;
    private int _slot;
    private readonly AIWalkStep _walk = new AIWalkStep();
    public override bool CanDigOrFill => true;
    public override bool HoldsDoor => _walk.HoldsDoor;
    private Dictionary<ObjectID, int> _before;
    private float _goneAt = -1f;
    private int _hp0;
    private float _lastLog;
    // 버섯 부수기 무진척 (Core/AIBreakStand.cs): the no-damage clock (null for the grave), the side cell walked to, the
    // stands given up, this stand's side cells (read once it stalls) and how long the last stand had swung when the target went
    private AIBreakStand.Clock _clock;
    private bool _standOn;
    private int2 _stand;
    private readonly List<(int x, int y)> _tried = new List<(int x, int y)>();
    private readonly Dictionary<(int x, int y), int> _unreach = new Dictionary<(int x, int y), int>();   // 검수 2 중4: walks that failed, per side cell
    private bool _dropMineSeen, _dropOtherSeen;   // 검수 2 하12: what the drops near the target showed at any look of the pickup wait
    private List<(int x, int y)> _sides;
    private float _goneStalled;
    private float3 _lastTp;                                   // the target's place at the last look (where its drop lands)
    private HashSet<Entity> _dropsBefore;                    // the drops near the target at the start (검수 1 중2 (b))
    // 검수 1 중2 (c): the target went and it was not this body's break (AIBreakStand.Gone.Other) — the skill fails, and a
    // parent that only needs the object out of the way (a tunnel, a base widen, a gather group) goes on as if it were broken
    public bool GoneByOther { get; private set; }
    public static bool GoneOther(AISkill s) => s is BreakSkill b && b.GoneByOther;
    private bool _firstChecked;   // the first reach's diagonal check is done (사용자 결정 2026-11-22)
    // 실기 D9: the own grave (AIGrave). The same walk and swing; a hit of its owner opens it (EntityUtility.PickupGrave sets
    // its health to 0 and moves its items into the bag), so no gather limit, no drop record, and a stop when swinging in
    // reach does not open it (GraveOpenSeconds).
    private bool _grave;
    private readonly bool _fromRecoverGrave;
    public const float GraveOpenSeconds = 10f;
    // 무덤 회수 착각 ①② (사용자 결정 2026-11-23): the grave's items reach the bag a few seconds after it goes (they drop and
    // are picked up) — the skill ends only when AIGraveRules.PickupWaitOver says so (every lost item back, no rise for
    // PickupQuietSeconds, or PickupMaxSeconds). _before is the bag right before the hit (looked at every tick while the
    // grave stands), _lost the down record's items (null: none); AIGrave.GoalDone waits while this runs on its grave.
    private Dictionary<string, int> _lost;
    private int _recUnits;
    private float _riseAt = -1f;
    // 가방 꽉 참 (사용자 결정 2026-11-23): missing lost items and no room for any of them — the existing bag sort (BagTidySkill,
    // the one after a grave's recovery) runs once inside this skill, then the wait again from its end (_waitFrom)
    private BagTidySkill _tidy;
    private bool _tidied;
    private string _tidyEnd = "";
    private float _waitFrom = -1f;
    private Entity _player = Entity.Null;   // 검수1 중요1: for the cut note in Cleanup
    private Dictionary<ObjectID, int> _lastAfter;   // 검수2 중요A: the bag at the wait's last look (a down's cut counts up to it)
    private bool _isPlayerGrave;
    private bool _opened;
    private bool _noRoom;   // 실기 c972ecc8 결함 3: the wait's last look found no room for a missing item
    private bool _beforeFrozen;   // 실기 c4787e5b 결함 1: _before stops at the first swing input (the bag before any hit)                   // the opening was noted (AIGrave.Opened) — a cut after the grave went notes it in Cleanup
    public bool PickupWaitOf(Entity grave) => _grave && _target == grave;
    public bool IsGrave => _grave;   // 합본실기 결함 4: AIGrave.GroundTick credits nothing while a grave's opening waits
    public bool IsPlayerGrave => _isPlayerGrave;
    public bool GraveRecoveryPending => Status == SkillStatus.Running && _grave && !_opened;
    internal Entity Target => _target;
    internal List<int2> ActiveWalkRoute => _walk.Active ? _walk.RemainingPath() : null;
    public int2? SafeStand;
    public bool AvoidFled;
    internal override bool TryFledDetourTarget(out int2 target, out bool walkOnly, out bool avoidExplosive)
    {
        if (!_grave || AvoidFled) { target = default; walkOnly = false; avoidExplosive = false; return false; }
        target = SafeStand ?? AIBody.TileOf(_lastTp);
        walkOnly = true;
        avoidExplosive = false;
        return true;
    }
    // 첫채집 2-2 (2026-11-27): started by a dug way (AITunnel: a natural object on the path) — a rare find the host keeps to
    // break himself (AIRareFinds.TellOnly) broken this way is told with what it gave (AIPlanner.FindGot)
    public bool OnRoute;
    private int2 _findTile; private bool _findTileSet;   // 검수 사소 3: a TellOnly target's base tile (the tile its first sighting named)
    public BreakSkill(Entity target, bool grave = false) { _grave = grave; _fromRecoverGrave = grave; Name = grave ? "내 무덤 열기" : "부수기"; _target = target; string pfx = grave ? "grave:" : "break:"; string rawKey = pfx + target.Index; SetWorkKey(rawKey, FailureWorkKeyFact.Named(rawKey, pfx + "#")); }

    internal static bool IsAlive(EntityManager em, Entity target)
    {
        if (target == Entity.Null || !em.Exists(target) || em.HasComponent<Disabled>(target) || !em.HasComponent<HealthCD>(target)) return false;
        if (em.HasComponent<EntityDestroyedCD>(target) && em.IsComponentEnabled<EntityDestroyedCD>(target)) return false;
        return em.GetComponentData<HealthCD>(target).health > 0;
    }

    private bool Alive(EntityManager em, out float3 p, out int hp)
    {
        p = float3.zero; hp = 0;
        if (!IsAlive(em, _target)) return false;
        hp = em.GetComponentData<HealthCD>(_target).health;
        p = em.GetComponentData<LocalTransform>(_target).Position;
        return hp > 0;
    }

    public override bool Start(World server, Entity player, float now)
    {
        var em = server.EntityManager;
        if (!Alive(em, out float3 p, out _hp0)) { Status = SkillStatus.Failed; End = SkillEnd.TargetGone; Reason = "대상 물체가 없음"; return false; }
        if (em.HasComponent<BoatCD>(_target)) { Status = SkillStatus.Failed; Reason = "보트는 하선 회수 단계에서만 타격 가능"; return false; }
        var limit = _fromRecoverGrave ? (FailureReasonFact?)null : AIGathering.ObjectLimitFact(server, player, _target, "BreakSkill.Start");
        if (limit.HasValue) { ObserveOnce("explicit-max", limit.Value.Text); Status = SkillStatus.Failed; SetFailure(limit.Value); return false; }
        _id = em.HasComponent<ObjectDataCD>(_target) ? em.GetComponentData<ObjectDataCD>(_target).objectID : ObjectID.None;
        _isPlayerGrave = em.HasComponent<PlayerGraveCD>(_target);
        if (!_grave && _isPlayerGrave && AIGrave.IsOwnGrave(em, player, _target)) _grave = true;
        if (!_grave && OnRoute && AIRareKinds.TellOnly(_id))
        {
            // 첫채집 검수 사소 3: the base tile as AIMemory.ScanFinds names it (prefab size and corner, or the centre at the entity)
            ObjectInfo info = PugDatabase.GetObjectInfo(_id, em.GetComponentData<ObjectDataCD>(_target).variation);
            int2 sz = info != null ? AIRareFinds.Size(info.prefabTileSize.x, info.prefabTileSize.y) : new int2(1, 1);
            int2 cr = info != null ? new int2(info.prefabCornerOffset.x, info.prefabCornerOffset.y) : int2.zero;
            _findTile = AIRareFinds.BaseTile(AIBody.TileOf(p), sz, cr, info != null && info.centerIsAtEntityPosition); _findTileSet = true;
        }
        // the weapon, as for attacking (both the pick and the sword failed at first; the real cause was a Torch left in
        // the cursor slot, which blocks every tool: AICraft.StowCursorItem, report §2)
        // 가방상자 실기결함 1: a beam weapon's ray passes over an object (it stops at walls): the object is hit with a pick
        // (or bare hands) instead — a Mushroom took 5 s of LaserDrillTool unhurt while the walls behind it were dug (live t=816).
        // 검수 1 F2: one rule with the farm's hit harvest (AIBody.ObjectHitSlot)
        string tool;
        if (!_grave && AIRareKinds.PickFarm(_id))
        {
            // 첫채집 1-2 (다)(라): a rare grind material (sea shell, scarab wingcover, ancient feather) — the game lets a melee weapon pass
            // over it (PlayerController.cs:5292), so it is hit with what RootSkill takes: a pick, else a free hand
            _slot = AIBody.HandSlot(server, player, true, out tool, out string pswap, wall: false);
            if (!string.IsNullOrEmpty(pswap)) Facts.Add(pswap);
            if (_slot < 0) { Status = SkillStatus.Failed; Reason = (AIBody.CanHold(server, player, true, out _, out string noPick, wall: false) ? "손에 들 빈 칸이나 곡괭이가 없음" : noPick) + " — 조가비·날개덮깃·깃털은 칼·무기로는 맞지 않음"; return false; }
        }
        else
        {
            _slot = AIBody.ObjectHitSlot(server, player, out tool, out string swap, out string beamFact);
            if (!string.IsNullOrEmpty(swap)) Facts.Add(swap);
            if (beamFact != "") Facts.Add(beamFact);
            if (_slot < 0) { Status = SkillStatus.Failed; Reason = AIBody.CanHitObject(server, player, out _, out string noHold) ? "손에 들 빈 칸이나 무기가 없음" : noHold; return false; }
        }
        _before = AIBody.InventoryCounts(server, player);
        _lastTp = p; try { _dropsBefore = DropsNear(server, player, p, out _, out _); } catch { _dropsBefore = new HashSet<Entity>(); }
        Facts.Add($"target={_id} at ({p.x:F1},{p.z:F1}) hp={_hp0} tool={tool}");
        if (!_isPlayerGrave) AIDeathWatch.Breaking(_target);
        if (!_grave) _clock = new AIBreakStand.Clock(_hp0);
        else
        {
            _lost = AIGrave.LostOf(_target, p);
            _player = player;
            if (AvoidFled)
            {
                int2 graveTile = AIBody.TileOf(p);
                _walk.ZonesOverride = () => TunnelSkill.MergeAvoidZones(AIWalkStep.AvoidZonesFor?.Invoke(), TunnelSkill.ExtraAvoidZonesNowFor(server, player, graveTile, graveApproach: true));
            }
            AIBrain.WakeEscortLeadersForGraveOpen(AIAgent.Cur);
        }
        return true;
    }

    public override BodyInput Tick(World server, Entity player, float now)
    {
        var em = server.EntityManager;
        float3 me = AIBody.Pos(server, player);
        if (_goneAt > 0f || !Alive(em, out float3 tp, out int hp))
        {
            if (_goneAt < 0f) { _goneAt = now; _waitFrom = now; _goneStalled = _clock != null ? _clock.Stalled(now) : 0f; if (_grave) AIGrave.GraveGone(_target, _lastTp, _lost, _before, now); }
            if (_tidy != null)   // 가방 꽉 참: the one bag sort runs
            {
                var ti = _tidy.Tick(server, player, now);
                if (_tidy.Status == SkillStatus.Running) return ti;
                _tidyEnd = $"{_tidy.Status}: {_tidy.Reason}"; Facts.AddRange(_tidy.Facts); _tidy.Cleanup(server); _tidy = null;
                _waitFrom = now; _riseAt = -1f;   // the wait again (① as it is) from the sort's end
                AIPlayerSpikeMod.Log($"SKILL {Name}: bag sort for the grave's items ended — {_tidyEnd}; room for a missing item now: {(AIGrave.RoomForMissing(server, player, _lost, AIGrave.RecoveredOf(_lost, _before, AIBody.InventoryCounts(server, player))) ? "yes" : "no")}");
                return BodyInput.Idle;
            }
            var after = AIBody.InventoryCounts(server, player);
            if (_grave) _lastAfter = after;
            string diff = AIBody.InventoryDiff(_before, after);
            // 검수 2 하12: the drops are looked at every tick of the pickup wait — a drop pulled to another player flies into
            // that bag within it and is gone by its end; once seen pulled away it stays seen
            if (_clock != null) { try { DropsNear(server, player, _lastTp, out bool dm, out bool dot, _dropsBefore); _dropMineSeen |= dm; _dropOtherSeen |= dot; } catch { } }
            if (_grave)
            {
                var rec = AIGrave.RecoveredOf(_lost, _before, after);
                if (!_opened)
                {
                    int units = AIGraveRules.Units(rec);
                    if (_riseAt < 0f || units > _recUnits) { _recUnits = units; _riseAt = now; }
                    bool room = AIGrave.RoomForMissing(server, player, _lost, rec);
                    _noRoom = !room;
                    var step = AIGraveRules.PickupNext(_lost, rec, room, _tidied, now - _waitFrom, now - _riseAt, out string waitWhy);
                    if (step == AIGraveRules.PickupStep.Wait) return BodyInput.Idle;   // the grave's items still coming
                    if (step == AIGraveRules.PickupStep.Tidy)
                    {
                        _tidied = true;
                        AIPlayerSpikeMod.Log($"SKILL {Name}: missing {AIGraveRules.CountText(AIGraveRules.Missing(_lost, rec))} and no room in the bag — one bag sort before waiting again");
                        _tidy = new BagTidySkill(AIGoals.GoalRevision);
                        if (!_tidy.Start(server, player, now)) { _tidyEnd = $"{_tidy.Status}: {_tidy.Reason}"; _tidy = null; _waitFrom = now; _riseAt = -1f; }
                        return BodyInput.Idle;
                    }
                    bool full = waitWhy == AIGraveRules.BagFullWhy;
                    _opened = true;
                    AIGrave.SetWorld(server);
                    if (AIGrave.Opened(_target, _lastTp, _lost, _before, after, waitWhy, full, _tidyEnd, _goneAt))
                        Facts.Add($"{AIGraveRules.BagFullWhy}: 못 들어온 잃은 물건은 무덤 칸 근처 바닥에 있음");
                }
                if (!_fromRecoverGrave && !_noRoom && !AIGraveRules.LostKnown(_lost) && !BagChanged(_before, after) && now - _goneAt < 3f)
                    return BodyInput.Idle;
                string back = AIGraveRules.CountText(rec);
                return Finish(SkillStatus.Done, _lost == null ? $"내 무덤 열림 · 가방 {diff}"
                    : $"내 무덤 열림 · 가방 {diff} · 잃은 물건 돌아옴 {back} / 안 돌아옴 {AIGraveRules.CountText(AIGraveRules.Missing(_lost, rec))}");
            }
            bool sawSkipped = false, sawNonSkipped = false;
            bool noneComes = !_isPlayerGrave && diff == "변화 없음" && now - _goneAt >= 0.25f
                && AIHubPolicyGame.AllVisibleDropsSkippedNear(server, player, _lastTp.xz, 2.5f, out sawSkipped, out sawNonSkipped, _dropsBefore);
            bool allSkippedDrops = noneComes && !sawNonSkipped;
            if (!noneComes)
            {
                if (diff == "변화 없음" && now - _goneAt < 3f) return BodyInput.Idle; // auto pickup
            }
            // 버섯 부수기 무진척 (실플레이 2026-11-22 t=516.6): gone after 22.8 s of swings that never took its health, no bag
            // change — not this body's break (was reported "Mushroom 부숨 · 가방 변화 없음")
            if (_clock != null)
            {
                // 검수 1 중2 (b): a new drop by the target (left on the ground by a full bag, or pulled to another player) says whose break it was
                bool dropMine = _dropMineSeen, dropOther = _dropOtherSeen;
                if (sawSkipped) dropMine = true;
                if (AIBreakStand.WhoseBreak(_clock.Damaged, diff != "변화 없음", dropMine, dropOther, _goneStalled) == AIBreakStand.Gone.Other)
                {
                    GoneByOther = true;
                    return Finish(SkillStatus.Failed, FailureReasonFact.Fixed(AIBreakStand.GoneNotMineText(_id.ToString(), _hp0, _clock.LowestHp, _goneStalled, dropOther), AIBreakStand.GoneNotMineShape(_id.ToString(), dropOther)), SkillEnd.TargetGone);
                }
                if (!allSkippedDrops && dropMine && diff == "변화 없음") Facts.Add("가방 변화 없이 대상 자리 근처에 새로 떨어진 것이 있음(가방이 가득 찼을 수 있음)");
            }
            // drops vary per break (Wood, ScrapPart, MechanicalPart from the same crate kind): count every result seen,
            // per world across restarts (AIDrops in memory.json); never pollute AIDrops with grave contents.
            if (!allSkippedDrops)
            {
                if (!_isPlayerGrave) AIDrops.Note((int)_id, _before, after);
            }
            if (OnRoute && AIRareKinds.TellOnly(_id))
            {
                var gains = new List<(ObjectID id, int count)>();
                foreach (var kv in after)
                {
                    _before.TryGetValue(kv.Key, out int prev);
                    if (kv.Value > prev) gains.Add((kv.Key, kv.Value - prev));
                }
                AIPlanner.FindGot(_id, _findTileSet ? _findTile : AIBody.TileOf(_lastTp), gains, _clock != null && _dropMineSeen && diff == "변화 없음");
            }
            return Finish(SkillStatus.Done, $"{_id} 부숨 · 가방 {diff}");
        }
        var limit = _fromRecoverGrave ? (FailureReasonFact?)null : AIGathering.ObjectLimitFact(server, player, _target, "BreakSkill.Tick 파괴 입력 전");
        if (limit.HasValue) { ObserveOnce("explicit-max", limit.Value.Text); return Finish(SkillStatus.Failed, limit.Value); }
        if (now - StartTime > 30f) ObserveOnce("break-duration", $"부수기 30초 경과(체력 {_hp0}→{hp})");
        _lastTp = tp;
        // ②: the bag right before the hit — frozen at the first swing (실기 c4787e5b 결함 1: with room the game puts the items
        // back into their slots in the hit's tick, while the grave entity still stands; a look every tick took them in)
        if (_grave && AIGraveRules.BeforeLook(_beforeFrozen)) _before = AIBody.InventoryCounts(server, player);
        float d = math.distance(me.xz, tp.xz);
        float2 face = AIBody.DirTo(me, tp.xz);
        if (now - _lastLog >= 1f)
        {
            _lastLog = now;
            AIPlayerSpikeMod.Log($"SKILL 부수기: {_id} hp={hp} d={d:F2}{(_standOn ? $" → 옆 칸 ({_stand.x},{_stand.y})" : "")}");
        }
        // 버섯 부수기 무진척: walking to a side cell of the target after a stand where the swings did not take its health
        if (_standOn)
        {
            var sst = _walk.Step(server, player, now, out var standIn, arriveNow: math.distance(me.xz, (float2)_stand) <= AIBreakStand.StandArrive, holdSlot: _slot, directOk: () => true, directDir: face);
            if (sst == WalkStatus.Arrived) { _walk.Stop(); _standOn = false; }
            else if (sst == WalkStatus.Failed) { Facts.Add($"옆 칸 ({_stand.x},{_stand.y})로 못 감: {_walk.FailReason}"); UnreachableStand(); _walk.Stop(); _standOn = false; }
            else return standIn;
        }
        // Report observed damage without inferring permanent immunity or removing the target from future choices.
        bool inReach = d <= AIBreakStand.Reach;
        if (inReach && _inRangeSince < 0f) _inRangeSince = now;
        if (_grave && _inRangeSince > 0f && now - _inRangeSince > GraveOpenSeconds)
            return Finish(SkillStatus.Failed, FailureReasonFact.Fixed($"{GraveOpenSeconds:F0}초 동안 휘둘러도 무덤이 열리지 않음(거리 {d:F2}칸)", "#초 동안 휘둘러도 무덤이 열리지 않음(거리 #칸)"));
        if (!_grave && _inRangeSince > 0f && hp == _hp0 && now - _inRangeSince > 5f)
        {
            ObserveOnce("break-no-progress", $"5초 동안 휘둘러도 체력이 줄지 않음(체력 {_hp0}→{hp})");
        }
        if (_clock != null && inReach && !_firstChecked && !_walk.HoldsDoor)
        {
            _firstChecked = true;
            if (AIBreakStand.Diagonal(tp.x - me.x, tp.z - me.z))
            {
                int2 cur = AIBody.TileOf(me);
                if (AIBreakStand.FirstStand(tp.x - me.x, tp.z - me.z, SideCells(server, player, me, tp), out var to))
                {
                    string line = AIBreakStand.FirstStandText(cur.x, cur.y, to.x, to.y);
                    Facts.Add(line);
                    AIPlayerSpikeMod.Log($"SKILL 부수기 FIRSTSTAND: {_id} hp={hp}: {line}");
                    _tried.Add((cur.x, cur.y)); _tried.Add(to);
                    _stand = new int2(to.x, to.y); _clock.Restart(); _inRangeSince = -1f;
                    _walk.Stop();
                    _walk.Start(server, player, _stand, 0.3f, now); _standOn = true;
                    return new BodyInput { face = face, slot = _slot };
                }
                Facts.Add(AIBreakStand.FirstStandNoneText);
            }
        }
        if (_clock != null && !_walk.HoldsDoor)
        {
            // the side cells are read once per stand, only when this stand has gone RestandSeconds without a drop
            if (_sides == null && inReach && _clock.Stalled(now) >= AIBreakStand.RestandSeconds) _sides = SideCells(server, player, me, tp);
            var v = _clock.Tick(inReach, hp, _sides == null || _sides.Count > 0, now, AIMotion.SwingSeq);
            if (v == AIBreakStand.Verdict.Restand && _sides != null && _sides.Count > 0)
            {
                int2 cur = AIBody.TileOf(me), tt = AIBody.TileOf(tp);
                var to = _sides[0];
                string line = AIBreakStand.RestandText(cur.x, cur.y, to.x, to.y, _clock.Stalled(now), AIBreakStand.Diagonal(tp.x - me.x, tp.z - me.z));
                Facts.Add(line);
                AIPlayerSpikeMod.Log($"SKILL 부수기 RESTAND: {_id} at ({tt.x},{tt.y}) hp={hp}: {line}");
                _tried.Add((cur.x, cur.y)); _tried.Add(to);
                _stand = new int2(to.x, to.y); _clock.Moved(); _sides = null; _inRangeSince = -1f;
                _walk.Stop();
                _walk.Start(server, player, _stand, 0.3f, now); _standOn = true;
                return new BodyInput { face = face, slot = _slot };
            }
            if (v == AIBreakStand.Verdict.Fail)
            {
                PrepareFailure(AIBreakStand.FailShape(_id.ToString()));
                return Finish(SkillStatus.Failed, AIBreakStand.FailText(_id.ToString(), _hp0, hp, Math.Max(1, _clock.Stands), _clock.Stalled(now)));
            }
        }
        bool useSafeStand = _grave && SafeStand.HasValue;
        bool meHazardous = false;
        if (_grave)
        {
            var tr = new AITileReader(server);
            int2 meTile = AIBody.TileOf(me);
            meHazardous = AIContinuousHazard.IsTileHazardous(server, tr, meTile.x, meTile.y);
        }
        if (inReach && !_walk.Active)
        {
            if (_grave && AIBoat.IsRiding(server, player) && AIBoat.SpeedSq(server, player) > 9f) return BodyInput.Idle;
            if (_grave && meHazardous && !useSafeStand)
                return Finish(SkillStatus.Cancelled, HazardStepSkill.NameContHazard + ": 위험 바닥 위라 무덤 열기 중단", SkillEnd.None);
            if (!meHazardous)
            {
                bool press = (now - _inRangeSince) % 0.5f < 0.3f;
                if (_grave && !_beforeFrozen && AIGraveRules.FreezeBefore(_beforeFrozen, press)) { _beforeFrozen = true; AIPlayerSpikeMod.Log($"SKILL {Name}: the bag before the hit fixed at the first swing (base for the recovered count)"); }
                return new BodyInput { face = face, slot = _slot, primary = press, aim = true };
            }
        }
        int2 walkTarget = useSafeStand ? SafeStand.Value : AIBody.TileOf(tp);
        float walkTol = useSafeStand ? 0.35f : 1.2f;
        if (!_walk.Active) _walk.Start(server, player, walkTarget, walkTol, now, boatMode: _grave && AIBoat.IsRiding(server, player));
        bool arriveNow = useSafeStand ? math.distance(me.xz, (float2)SafeStand.Value) <= 0.35f : inReach;
        var st = _walk.Step(server, player, now, out var walkIn, arriveNow: arriveNow, holdSlot: _slot, directOk: useSafeStand ? (Func<bool>)(() => !meHazardous) : () => true, directDir: face);
        if (st == WalkStatus.Moving && AvoidFled && _walk.ThroughZones && TunnelSkill.WalkPathCrossesActiveFled(server, player, SafeStand ?? AIBody.TileOf(tp), _walk, now, graveApproach: true))
        {
            _walk.Stop();
            int2 graveTile = AIBody.TileOf(tp);
            long sig = AITravelRules.AvoidZonesHash(TunnelSkill.ExtraAvoidZonesNowFor(server, player, graveTile, graveApproach: true));
            AIBrain.InvalidateMoveFledRound(graveTile, guardCancelled: true, fledSig: sig, now: now);
            return Finish(SkillStatus.Cancelled, "위험 구역을 피해 가는 무덤 접근 경로가 막힘", SkillEnd.None);
        }
        if (st == WalkStatus.Failed) return FinishWalkFail(_walk, "다가가기 실패: ");
        if (st == WalkStatus.Arrived)
        {
            _walk.Stop();
            if (_grave && meHazardous)
                return Finish(SkillStatus.Cancelled, HazardStepSkill.NameContHazard + ": 위험 바닥 위라 무덤 열기 중단", SkillEnd.None);
            bool press = (now - _inRangeSince) % 0.5f < 0.3f;
            if (_grave && !_beforeFrozen && AIGraveRules.FreezeBefore(_beforeFrozen, press)) { _beforeFrozen = true; AIPlayerSpikeMod.Log($"SKILL {Name}: the bag before the hit fixed at the first swing (base for the recovered count)"); }
            return new BodyInput { face = face, slot = _slot, primary = press, aim = true };
        }
        return walkIn;
    }

    // 버섯 부수기 무진척: the side cells of the target tile a swing may be tried from (AIBreakStand.SideCells: the one stand
    // rule of RootSkill.StandFor — walkable, no object, no shut door), the stands already left out
    private List<(int x, int y)> SideCells(World server, Entity player, float3 me, float3 tp)
    {
        var tr = new AITileReader(server);
        HashSet<int2> ob;
        try { ob = AIObjects.BlockedInView(server, player, out _); } catch { ob = new HashSet<int2>(); }
        int2 tt = AIBody.TileOf(tp), cur = AIBody.TileOf(me);
        var shut = AIEdge.ShutDoorsNear(server, tt, 1);
        var tried = new List<(int x, int y)>(_tried) { (cur.x, cur.y) };
        return AIBreakStand.SideCells(tt.x, tt.y, me.x, me.z, (x, y) => AIEdge.StandOk(tr, new int2(x, y), ob, shut), tried, _unreach.Keys);
    }

    // 검수 2 중4: the walk to the side cell failed — kept for after every other side cell (once), given up after UnreachTries
    private void UnreachableStand()
    {
        var c = (_stand.x, _stand.y);
        int n = _unreach.TryGetValue(c, out int k) ? k + 1 : 1;
        _unreach[c] = n;
        if (n < AIBreakStand.UnreachTries) _tried.Remove(c);
    }

    // 검수 1 중2 (b): the drops (PickUpItemCD) within 1.5 tiles of the target's place; with 'before': whether one not there at
    // the start is being pulled to another entity (a break by another player) or not (lying there, or coming to this body)
    private static HashSet<Entity> DropsNear(World server, Entity player, float3 at, out bool newMine, out bool newOther, HashSet<Entity> before = null)
    {
        newMine = false; newOther = false;
        var em = server.EntityManager; var res = new HashSet<Entity>();
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<PickUpItemCD>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
            foreach (var e in ents)
            {
                if (math.distance(em.GetComponentData<LocalTransform>(e).Position.xz, at.xz) > 1.5f) continue;
                res.Add(e);
                if (before == null || before.Contains(e)) continue;
                var pu = em.GetComponentData<PickUpItemCD>(e);
                bool pulled = pu.state == PickUpItemState.IsBeingPickedUp || pu.state == PickUpItemState.ForcePickUp || pu.state == PickUpItemState.HasBeenPickedUp;
                if (pulled && pu.targetEntity != player && pu.targetEntity != Entity.Null) newOther = true; else newMine = true;
            }
        return res;
    }

    private static bool BagChanged(Dictionary<ObjectID, int> before, Dictionary<ObjectID, int> after)
    {
        if (before == null || after == null) return before != after;
        if (before.Count != after.Count) return true;
        foreach (var kv in before)
            if (!after.TryGetValue(kv.Key, out int n) || n != kv.Value) return true;
        return false;
    }

    public override void Cleanup(World server)
    {
        _walk.Stop();
        bool sortCut = _tidy != null;   // the one sort cut unfinished: the step may sort once (not counted as done)
        if (_tidy != null) { _tidy.Cleanup(server); _tidy = null; }
        // 검수1 중요1: cut after the grave went (a fight, another action) — what came so far is noted, the step's wait goes on in AIGrave
        if (_grave && _goneAt > 0f && !_opened && _player != Entity.Null)
        {
            _opened = true;
            AIGrave.SetWorld(server);
            AIGrave.SkillCut(server, _player, _target, _lastTp, _lost, _before, UnityEngine.Time.realtimeSinceStartup, _tidied && !sortCut, _waitFrom, _riseAt, _recUnits, _tidyEnd, End == SkillEnd.Down, _lastAfter, _noRoom, _goneAt);
        }
        if (_grave) AIBrain.WakeEscortLeadersForGraveOpen(AIAgent.Cur);
    }
}
