using System;
using System.Collections.Generic;
using Interaction;
using PlayerState;
using PugTilemap;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Physics;
using Unity.Transforms;
using Time = UnityEngine.Time;

internal static class AIBoat
{
    internal static void Bind()
    {
        FollowSkill.Riding = AIFastWalkRunner.RidingBoat = AIInventory.RidingBoat = AIGoals.RidingBoat = IsRiding;
        FollowSkill.HasBoat = HasAnyBoatOption;
        FollowSkill.Transition = AIGoals.BoatTransitionActive = () => IsTransitionActive;
        FollowSkill.WaterAt = WaterAt;
        FollowSkill.WaterStand = AIFastWalkRunner.KnownWater = AITravel.KnownWater;
        AIGoals.BoatBlockEvent = BlockEvent;
        AIGoals.WaterStand = AITravel.Navigable = IsNavigableWaterTile;
        AITravel.Steer = Steer;
        AITravel.SeaBiome = (w, t) => AIExperience.BiomeAt(w, t) == "Sea";
        AITravel.BoatMode = (w, p) => HasBagBoat(w, p) || IsRidingOwnBoat(w, p) ? 2 : HasBoardableInWindow(w, AIBody.Pos(w, p)) ? 1 : 0;
        AITravel.OwnBoatAt = HasBoardableBoatAt;
        AITravel.WaterFrontier = t => new AICandidate
        {
            kind = "dig", key = $"dig:{t.x},{t.y}", tile = t, targetLabel = "수면 탐험", digOut = true,
            progress = AIBrain.Goal.kind == GoalKind.Explore, exploreDig = AIExploreJudge.DigNew, digMaxFills = 0, digArrive = 0.5f
        };
        AIGoals.ClearBoatBlock = ClearBlock;
        AIBrain.BoatPlanStale = (w, p, plan) => plan?.usesBoat == true || IsRiding(w, p) || plan == null && HasAnyBoatOption(w, p);
    }

    internal sealed class OwnBoatRecord
    {
        public Entity Entity;
        public ObjectID ObjectId;
        public int2 Tile;
        public float3 Pos;
        public float PlacedAt, RetryAt, DropMissingSince = -1f;
        public bool Unrecovered, DroppedAsItem, Notified, WasOutOfView, Unavailable;
        public bool Boardable => !DroppedAsItem && !Unavailable && Entity != Unity.Entities.Entity.Null;
        public int BagCount;
        public string Reason = "";
    }

    internal sealed class PendingLaunch
    {
        public Entity Player;
        public ObjectID Item;
        public int2 Tile;
        public HashSet<Entity> Before;
        public int CountBefore;
        public float Until;
        public bool ForTravel, Interrupted;
        public OwnBoatRecord Placed;
    }

    internal sealed class State
    {
        public readonly List<OwnBoatRecord> OwnBoats = new List<OwnBoatRecord>(AIBoatRules.MaxOwnBoatRecords);
        public OwnBoatRecord ActiveRiding;
        public bool TransitionActive, NeedsForeignDisembark;
        public float ForeignRetryAt;
        public PendingLaunch Pending;
        public ObjectID RecoveringBoatId;
        public int2 RecoveringTile;
        public float3 RecoveringDropPos;
        public float RecoveringUntil = -99f;
        public HashSet<int2> FilledWater;
        public int SeaFillBudget = AIBoatRules.SeaWaterMaxFillWidth;
        public int BlockRevision = -1;
        public int2 BlockTile;
        public bool WaterGrave;
    }

    internal static State S => AIAgent.Cur.Get<State>(AISlot.Boat);
    internal static bool IsTransitionActive => S.TransitionActive;
    internal static void CleanupChild(World server, Entity player, AISkill child)
    {
        try { child.Cleanup(server); }
        finally { AIHotbarPinGame.RestoreAllBorrows(server, player, "boat-child-end"); }
    }
    internal static bool NeedsForeignDisembark => S.NeedsForeignDisembark;
    internal static int RemainingSeaFillBudget => S.SeaFillBudget;
    internal static readonly int2[] Dirs = { new int2(1, 0), new int2(0, -1), new int2(-1, 0), new int2(0, 1) };
    internal static void Reset() => AIAgent.Cur.Slots[AISlot.Boat] = null;

    internal static bool IsRiding(World server, Entity player)
    {
        try
        {
            var em = server.EntityManager;
            return em.Exists(player) && em.HasComponent<PlayerStateCD>(player)
                && em.GetComponentData<PlayerStateCD>(player).HasAnyState(PlayerStateEnum.BoatRiding);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("boat: player state", e); return false; }
    }

    internal static Entity Controlled(EntityManager em, Entity player) =>
        player != Entity.Null && em.Exists(player) && em.HasComponent<ControllingOtherEntityCD>(player)
            ? em.GetComponentData<ControllingOtherEntityCD>(player).controlledEntity : Entity.Null;
    internal static bool IsOwnBoat(AIAgent agent, Entity e)
    {
        var state = agent?.Peek<State>(AISlot.Boat);
        if (state == null || e == Entity.Null) return false;
        foreach (var r in state.OwnBoats) if (!r.DroppedAsItem && r.Entity == e) return true;
        return false;
    }
    internal static bool IsOwnedByOtherAgent(World server, Entity e)
    {
        foreach (var a in AIAgent.All)
            if (a != AIAgent.Cur && (IsOwnBoat(a, e) || AIPlayerSpikeMod.IsJoined(a)
                && Controlled(server.EntityManager, AIPlayerSpikeMod.ServerPlayerOf(a)) == e)) return true;
        return false;
    }
    internal static bool Occupied(World server, Entity e)
    {
        var em = server.EntityManager;
        return em.HasComponent<ControlledByOtherEntityCD>(e) && em.GetComponentData<ControlledByOtherEntityCD>(e).controlledByEntity != Entity.Null;
    }
    internal static bool IsRidingOwnBoat(World server, Entity player)
        => IsRiding(server, player) && IsOwnBoat(AIAgent.Cur, Controlled(server.EntityManager, player));
    internal static int2 StandTile(World server, Entity player) => IsRiding(server, player)
        ? AIBody.TileOf(AIBody.Pos(server, player)) : AIEdge.StandTile(server, AIBody.Pos(server, player));
    internal static float SpeedSq(World server, Entity player)
    {
        var em = server.EntityManager;
        return em.HasComponent<EffectiveVelocityCD>(player) ? math.lengthsq(em.GetComponentData<EffectiveVelocityCD>(player).Value) : float.MaxValue;
    }
    internal static float2 Steer(World server, Entity player, float2 move, float distance)
    {
        float v = SpeedSq(server, player);
        var d = AIBoatRules.SteerBoat(move.x, move.y, distance, v);
        // A stopped boat may need another short pulse to reach the stand.
        return v < 0.25f ? move : new float2(d.x, d.y);
    }

    internal static int Count(World w, Entity p, ObjectID id)
    {
        var em = w.EntityManager;
        if (!em.Exists(p) || !em.HasBuffer<ContainedObjectsBuffer>(p)) return 0;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(p, true);
        int end = AIBody.MainEnd(em, p, buf.Length), n = 0;
        for (int i = 0; i < end; i++) if (buf[i].objectID == id) n++;
        return n;
    }
    internal static ObjectID Choose(World w, Entity p) => (ObjectID)AIBoatRules.PickBoatItem(
        Count(w, p, ObjectID.Boat) > 0, Count(w, p, ObjectID.SpeederBoat) > 0);
    internal static bool HasBagBoat(World server, Entity player)
    {
        try { return Choose(server, player) != ObjectID.None; }
        catch (Exception e) { AIPlayerSpikeMod.LogError("boat: inventory", e); return false; }
    }
    internal static bool HasBoardableBoatAt(int x, int y)
    {
        foreach (var r in S.OwnBoats)
            if (r.Boardable && r != S.ActiveRiding && r.Tile.x == x && r.Tile.y == y) return true;
        return false;
    }
    private static bool HasAdjacentShore(World w, float3 pos, int2 tile)
    {
        AITileReader reader = null;
        foreach (var dir in Dirs)
        {
            var side = tile + dir;
            if (AIVision.CanSee(pos, side))
            {
                if (reader == null) reader = new AITileReader(w);
                if (reader.Walkable(side)) return true;
            }
            else if (AITravel.KnownWalkable(side)) return true;
        }
        return false;
    }
    internal static bool HasBoardableInWindow(World w, float3 pos)
    {
        foreach (var r in S.OwnBoats)
            if (r.Boardable && r != S.ActiveRiding && math.cmax(math.abs(pos.xz - r.Pos.xz)) <= AIWindowLeg.Radius
                && (w == null || HasAdjacentShore(w, pos, r.Tile))) return true;
        return false;
    }
    internal static bool HasAnyBoatOption(World server, Entity player) =>
        HasBagBoat(server, player) || HasBoardableInWindow(server, AIBody.Pos(server, player));

    internal static bool IsNavigableWaterTile(AITileReader tr, int2 t)
    {
        tr.Read(t, out var c);
        return IsWater(c);
    }
    internal static bool IsWater(AITileReader.Cell c) => c.Top.tileType == TileType.water && c.Top.tileset != AIMapWhy.LavaTileset
        && !c.HasWall && !c.HasBridge && !c.HasRoot && !c.Walkable;
    internal static bool IsSeaWaterTile(World server, AITileReader tr, int2 t)
    {
        tr.Read(t, out var c);
        return IsWater(c) && (c.Top.tileset == AIMapWhy.SeaTileset || AIExperience.BiomeAt(server, t) == "Sea");
    }
    internal static bool WaterAt(World server, Entity player, int2 tile) =>
        AIVision.CanSee(AIBody.Pos(server, player), tile) ? IsNavigableWaterTile(new AITileReader(server), tile) : AITravel.KnownWater(tile);
    internal static AIBoatSearch.Options GlobalOptions(World w, Entity p, int2? target = null)
    {
        bool riding = IsRiding(w, p), bag = HasBagBoat(w, p);
        if (!riding && !bag && !HasBoardableInWindow(w, AIBody.Pos(w, p))) return null;
        var inBase = AIFillCrossGame.BaseTest();
        bool outside = target.HasValue && !inBase(target.Value.x, target.Value.y);
        return new AIBoatSearch.Options { HasBagBoat = bag, RidingBoat = riding,
            Water = (x, y) => AITravel.KnownWater(new int2(x, y)),
            Own = HasBoardableBoatAt, CanLaunch = (x, y) => outside || !inBase(x, y) };
    }
    internal static List<bool> RouteModes(List<bool> modes, List<int2> route)
    {
        if (modes == null || route == null || modes.Count < route.Count) return null;
        int first = modes.Count - route.Count;
        return modes.IndexOf(true, first) < 0 ? null : modes.GetRange(first, route.Count);
    }
    internal static bool KnownEnd(AICandidate c) => c.farRouteOnBoat != null && c.farRouteOnBoat.Count > 0
        && c.farRouteOnBoat[c.farRouteOnBoat.Count - 1] ? AITravel.KnownWater(c.tile) : AITravel.KnownWalkable(c.tile);

    internal static bool Alive(EntityManager em, Entity e) => e != Entity.Null && em.Exists(e)
        && em.HasComponent<BoatCD>(e) && em.HasComponent<LocalTransform>(e) && !AIObjects.IsDestroyed(em, e)
        && (!em.HasComponent<HealthCD>(e) || em.GetComponentData<HealthCD>(e).health > 0);
    internal static PendingLaunch BeginLaunch(World w, Entity player, ObjectID item, int2 tile, HashSet<Entity> before, float now)
    {
        ConfirmLaunch(w, S.Pending, now);
        return S.Pending = new PendingLaunch { Player = player, Item = item, Tile = tile, Before = before,
            CountBefore = Count(w, player, item), Until = now + 3f, ForTravel = IsTransitionActive };
    }

    internal static bool ConfirmLaunch(World w, PendingLaunch launch, float now)
    {
        if (launch == null) return false;
        if (launch.Placed != null) return true;
        if (S.Pending != launch) return false;
        if (now > launch.Until) { S.Pending = null; return false; }
        var em = w.EntityManager;
        if (!em.Exists(launch.Player) || !em.HasBuffer<ContainedObjectsBuffer>(launch.Player)
            || Count(w, launch.Player, launch.Item) >= launch.CountBefore) return false;
        var e = AIPlaceSpot.EntityOn(w, launch.Item, launch.Tile, new int2(1, 1), launch.Before);
        if (!Alive(em, e) || Occupied(w, e) && Controlled(em, launch.Player) != e) return false;
        var pos = em.GetComponentData<LocalTransform>(e).Position;
        if (!NotePlacedBoat(w, e, launch.Item, launch.Tile, pos, now)) return false;
        launch.Placed = S.OwnBoats.Find(b => !b.DroppedAsItem && b.Entity == e);
        S.Pending = null;
        if (launch.Interrupted) MarkInterrupted(launch);
        return true;
    }

    internal static void MarkInterrupted(PendingLaunch launch)
    {
        if (!launch.ForTravel) return;
        launch.Interrupted = true;
        if (launch.Placed == null || launch.Placed == S.ActiveRiding) return;
        launch.Placed.Unrecovered = true;
        launch.Placed.Reason = "진수 후 탑승 중단";
    }

    private static bool NotePlacedBoat(World server, Entity e, ObjectID id, int2 tile, float3 pos, float now)
    {
        if (!AIBoatRules.IsSupportedBoat((int)id) || !Alive(server.EntityManager, e) || IsOwnedByOtherAgent(server, e)) return false;
        if (IsOwnBoat(AIAgent.Cur, e)) return true;
        var boats = S.OwnBoats;
        if (boats.Count >= AIBoatRules.MaxOwnBoatRecords)
        {
            var oldest = boats.Find(r => r.Unrecovered && r != S.ActiveRiding);
            if (oldest == null) oldest = boats.Find(r => r != S.ActiveRiding);
            boats.Remove(oldest);
        }
        boats.Add(new OwnBoatRecord { Entity = e, ObjectId = id, Tile = tile, Pos = pos, PlacedAt = now });
        AIPlayerSpikeMod.Log($"BOAT-LAUNCH {id} {tile} {e}");
        return true;
    }
    internal static bool TryGetOwnAliveBoatAt(World w, int2 tile, out OwnBoatRecord rec)
    {
        foreach (var r in S.OwnBoats)
            if (!r.DroppedAsItem && r.Tile.Equals(tile) && Alive(w.EntityManager, r.Entity)
                && !IsOwnedByOtherAgent(w, r.Entity) && !Occupied(w, r.Entity)) { rec = r; return true; }
        rec = null;
        return false;
    }
    internal static bool TryFindRecoverableUnrecovered(World w, Entity p, float maxDist, out OwnBoatRecord rec)
    {
        rec = null;
        if (S.OwnBoats.Count == 0 || IsTransitionActive || IsRiding(w, p)) return false;
        var me = AIBody.Pos(w, p);
        foreach (var r in S.OwnBoats)
        {
            if (!r.Unrecovered || r.DroppedAsItem || Time.realtimeSinceStartup < r.RetryAt || !AIVision.CanSee(me, r.Tile)) continue;
            float d = math.distance(me.xz, r.Pos.xz);
            if (d <= maxDist && (d <= 2.2f || HasAdjacentShore(w, me, r.Tile))
                && AIBody.BagHasRoomFor(w, p, r.ObjectId) && Alive(w.EntityManager, r.Entity) && !Occupied(w, r.Entity))
            { rec = r; maxDist = d; }
        }
        return rec != null;
    }

    internal static void Frame(World server, Entity player, float now)
    {
        try
        {
            var s = S;
            var em = server.EntityManager;
            s.NeedsForeignDisembark = false;
            ConfirmLaunch(server, s.Pending, now);
            if (em.HasComponent<HealthCD>(player) && em.GetComponentData<HealthCD>(player).health <= 0)
            {
                if (s.ActiveRiding != null) ClearOwnBoat(s.ActiveRiding);
                s.ActiveRiding = null;
                return;
            }
            if (IsRiding(server, player))
            {
                Entity e = Controlled(em, player);
                var r = s.OwnBoats.Find(b => !b.DroppedAsItem && b.Entity == e && e != Entity.Null);
                s.ActiveRiding = r;
                if (r == null) s.NeedsForeignDisembark = now >= s.ForeignRetryAt;
                else
                {
                    s.BlockRevision = -1;
                    r.Unrecovered = r.Notified = r.WasOutOfView = false;
                    r.Pos = AIBody.Pos(server, player);
                    r.Tile = AIBody.TileOf(r.Pos);
                }
            }
            else if (s.ActiveRiding != null)
            {
                var landed = s.ActiveRiding;
                s.ActiveRiding = null;
                landed.Unrecovered = true;
                landed.Reason = "하선 뒤 회수 대기";
                if (!s.TransitionActive && Alive(em, landed.Entity) && !AIBody.BagHasRoomFor(server, player, landed.ObjectId)
                    && !AIBrain.CanStartAutoBagTidyNow(server, player, now))
                    MarkUnrecoveredAndNotify(server, player, landed, "본 가방 가득 참", false);
            }
            if (s.OwnBoats.Count == 0) return;
            var me = AIBody.Pos(server, player);
            for (int i = s.OwnBoats.Count - 1; i >= 0; i--)
            {
                var r = s.OwnBoats[i];
                if (r == s.ActiveRiding) continue;
                if (AIBoatRules.KeepRecovery(now, s.RecoveringUntil, r.Tile.Equals(s.RecoveringTile))) continue;
                bool visible = AIVision.CanSee(me, r.Tile);
                if (r.DroppedAsItem)
                {
                    if (!visible || DropNear(em, r)) r.DropMissingSince = -1;
                    else if (r.DropMissingSince < 0) r.DropMissingSince = now;
                    if (AIBoatRules.DropGone(Count(server, player, r.ObjectId) > r.BagCount, visible,
                        r.DropMissingSince < 0 ? 0 : now - r.DropMissingSince)) s.OwnBoats.RemoveAt(i);
                    continue;
                }
                if (!visible)
                {
                    r.WasOutOfView = true;
                    r.Unavailable = !Alive(em, r.Entity) || Occupied(server, r.Entity);
                    continue;
                }
                if (!Alive(em, r.Entity))
                {
                    if (!r.WasOutOfView) { s.OwnBoats.RemoveAt(i); continue; }
                    var rebound = AIPlaceSpot.EntityOn(server, r.ObjectId, r.Tile, new int2(1, 1), null);
                    if (!Alive(em, rebound) || IsOwnBoat(AIAgent.Cur, rebound) || IsOwnedByOtherAgent(server, rebound)
                        || Occupied(server, rebound) || math.distance(em.GetComponentData<LocalTransform>(rebound).Position.xz, r.Pos.xz) > 1.5f)
                    { s.OwnBoats.RemoveAt(i); continue; }
                    r.Entity = rebound;
                }
                r.WasOutOfView = false;
                r.Unavailable = Occupied(server, r.Entity) || IsOwnedByOtherAgent(server, r.Entity);
                r.Pos = em.GetComponentData<LocalTransform>(r.Entity).Position;
                r.Tile = AIBody.TileOf(r.Pos);
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("boat: frame", e); }
    }

    private static bool DropNear(EntityManager em, OwnBoatRecord rec)
    {
        using var q = em.CreateEntityQuery(ComponentType.ReadOnly<PickUpItemCD>(), ComponentType.ReadOnly<ContainedObjectsBuffer>(), ComponentType.ReadOnly<LocalTransform>());
        using var entities = q.ToEntityArray(Allocator.Temp);
        foreach (var e in entities)
        {
            if (em.GetComponentData<PickUpItemCD>(e).state == PickUpItemState.HasBeenPickedUp || AIObjects.IsDestroyed(em, e)
                || math.distance(em.GetComponentData<LocalTransform>(e).Position.xz, rec.Pos.xz) > 2f) continue;
            var items = em.GetBuffer<ContainedObjectsBuffer>(e, true);
            if (items.Length > 0 && items[0].objectData.objectID == rec.ObjectId) return true;
        }
        return false;
    }
    internal static void MarkRecoveryInProgress(OwnBoatRecord r, float now)
    {
        var s = S;
        s.RecoveringBoatId = r.ObjectId; s.RecoveringDropPos = r.Pos; s.RecoveringTile = r.Tile;
        s.RecoveringUntil = now + 5f;
    }
    internal static void ClearRecoveryGuard() { S.RecoveringBoatId = ObjectID.None; S.RecoveringUntil = -99f; }
    internal static void ClearOwnBoat(OwnBoatRecord rec) { S.OwnBoats.Remove(rec); ClearRecoveryGuard(); }
    internal static bool IsOwnBoatDropNear(AIAgent agent, ObjectID id, float3 pos, float now)
    {
        var s = agent?.Peek<State>(AISlot.Boat);
        return s != null && s.RecoveringBoatId == id && now < s.RecoveringUntil && math.distance(pos.xz, s.RecoveringDropPos.xz) <= 2f;
    }
    internal static void MarkUnrecoveredAndNotify(World w, Entity p, OwnBoatRecord r, string reason, bool droppedAsItem)
    {
        r.Unrecovered = true; r.DroppedAsItem = droppedAsItem;
        r.Reason = reason; r.BagCount = Count(w, p, r.ObjectId);
        r.RetryAt = reason == "본 가방 가득 참" ? 0 : Time.realtimeSinceStartup + (reason == "보트 회수 접근 실패" ? 60f : 8f);
        ClearRecoveryGuard();
        if (r.Notified) return;
        var (free, total) = AIBody.MainBagSlots(w, p);
        var ev = EventRecord.ReplanBoatUnrecovered(r.ObjectId.ToString(), r.Tile.x, r.Tile.y, free, total, reason, droppedAsItem);
        AIPlanner.RequestReplan(w, p, ev, aboutGoal: false);
        r.Notified = true;
        AIPlayerSpikeMod.Log($"BOAT-UNRECOVERED {r.ObjectId} {r.Tile} {reason}");
    }
    internal static string BodyBoatLine(World server, Entity player)
    {
        var left = new List<(string, int, int, string, bool)>();
        foreach (var r in S.OwnBoats)
            if (r.Unrecovered) left.Add((r.ObjectId.ToString(), r.Tile.x, r.Tile.y, r.Reason, r.DroppedAsItem));
        return AIBoatRules.FormatBodyBoatLine(S.ActiveRiding?.ObjectId.ToString(), left);
    }

    internal static Entity Closest(EntityManager em, Entity p) =>
        em.HasComponent<InteractorCD>(p) && em.IsComponentEnabled<InteractorCD>(p)
            ? em.GetComponentData<InteractorCD>(p).currentClosestInteractable : Entity.Null;
    internal static bool CanDisembarkCleanly(EntityManager em, Entity p)
    {
        var e = Closest(em, p);
        return e == Entity.Null || !em.Exists(e) || !em.HasComponent<InteractableCD>(e) && !em.HasBuffer<TriggerUseInteractionBuffer>(e);
    }
    internal static bool TryPredictDisembarkTile(World w, Entity player, float3 me, out int2 landing)
    {
        landing = default;
        if (!AIWalkStep.TryGetCollisionWorld(w, out var cw)) return false;
        var em = w.EntityManager;
        if (!em.HasComponent<PlayerColliderCD>(player)) return false;
        var collider = em.GetComponentData<PlayerColliderCD>(player).defaultCollider;
        if (!collider.IsCreated) return false;
        var filter = collider.Value.GetCollisionFilter();
        var tr = new AITileReader(w);
        int2 at = AIBody.TileOf(me);
        float best = float.MaxValue;
        foreach (var d in Dirs)
        {
            var t = at + d;
            float dist = math.distancesq(me.xz, (float2)t);
            if (dist >= best || !tr.Top(t).tileType.IsWalkableTile()) continue;
            if (cw.CheckSphere(new float3(t.x, math.round(me.y) + 0.5f, t.y), 0.18f, filter)) continue;
            best = dist;
            landing = t;
        }
        return best < float.MaxValue;
    }

    internal static void ClearBlock()
    {
        S.BlockRevision = -1;
        S.WaterGrave = false;
    }

    internal static void NoteBlock(int2 tile, bool waterGrave = false)
    {
        if (!waterGrave && S.BlockRevision == AIGoals.GoalRevision && S.WaterGrave) return;
        S.BlockRevision = AIGoals.GoalRevision;
        S.BlockTile = tile; S.WaterGrave = waterGrave;
    }
    internal static EventRecord BlockEvent(World w, Entity p, string reason)
    {
        var s = S;
        if (s.BlockRevision != AIGoals.GoalRevision) return null;
        if (HasAnyBoatOption(w, p) || IsRiding(w, p)) { ClearBlock(); return null; }
        switch (AIGoals.Goal.kind)
        {
            case GoalKind.Goto: case GoalKind.Home: case GoalKind.Follow: case GoalKind.Gather:
            case GoalKind.Hunt: case GoalKind.Grave: case GoalKind.Explore: break;
            default: return null;
        }
        var t = s.BlockTile;
        s.BlockRevision = -1;
        return s.WaterGrave && AIGoals.Goal?.kind == GoalKind.Grave
            ? EventRecord.ReplanWaterGraveNeedsBoat(t.x, t.y, reason)
            : EventRecord.ReplanSeaNeedsBoat(AIGoals.Goal?.Text ?? "", t.x, t.y, true, reason);
    }
}

internal sealed class BoatTransitionSkill : AISkill
{
    private const float PressInterval = 0.62f;
    private const int MaxPresses = 5;
    private const float BoardSettleSeconds = 0.07f;
    private enum Phase { Launch, Board, PositionForDisembark, Brake, PressDisembark, CheckBagBeforeRecover, AutoSort, RecoverBreak }
    private Phase _phase;
    private AIBoat.OwnBoatRecord _rec;
    private int2 _shore, _water;
    private AISkill _child;
    private readonly AIWalkStep _walk = new AIWalkStep();
    private readonly PickupState _pickup = new PickupState();
    private readonly HashSet<int2> _tried = new HashSet<int2>();
    private bool _foreign, _retried, _failedBoard, _sorted, _afterDrop, _railMoved, _checkRail, _started;
    private float _since, _lastPress = -99f, _approachAt, _collectUntil;
    private int _presses, _slot = -1;
    private int _pressReq;
    private int2? _alternate;
    internal bool Foreign => _foreign;
    private BoatTransitionSkill(Phase phase) { _phase = phase; Name = "보트 승하선"; Key = "boat_transition"; }
    internal static BoatTransitionSkill LaunchAndBoard(int2 shoreTile, int2 waterTile)
        => new BoatTransitionSkill(Phase.Launch) { _shore = shoreTile, _water = waterTile };
    internal static BoatTransitionSkill DisembarkAndRecover(int2 shoreTile)
        => new BoatTransitionSkill(Phase.PositionForDisembark) { _shore = shoreTile };
    internal static BoatTransitionSkill RecoverExisting(AIBoat.OwnBoatRecord rec)
        => new BoatTransitionSkill(Phase.CheckBagBeforeRecover) { _rec = rec };
    internal static BoatTransitionSkill ForeignBoatDisembark()
        => new BoatTransitionSkill(Phase.PositionForDisembark) { _foreign = true };

    private void Enter(Phase phase, float now)
    {
        _phase = phase; _since = now; _presses = 0;
        _pressReq = 0; _lastPress = -99f;
    }
    public override bool Start(World server, Entity player, float now)
    {
        _started = AIBoat.S.TransitionActive = true;
        _since = _approachAt = now;
        if (AIBoat.IsRiding(server, player))
        {
            var e = AIBoat.Controlled(server.EntityManager, player);
            _rec = AIBoat.S.OwnBoats.Find(r => r.Entity == e && !r.DroppedAsItem);
            if (_rec == null) { _foreign = true; Enter(Phase.PositionForDisembark, now); }
            else if (_phase == Phase.Launch) Finish(SkillStatus.Done, "자기 보트 탑승 중");
        }
        if (_foreign) AIPlayerSpikeMod.Log("BOAT-FOREIGN-EXIT");
        if (_phase == Phase.CheckBagBeforeRecover && _rec != null && _rec.Reason == "본 가방 가득 참") _rec.Notified = false;
        return true;
    }
    private bool Child(World w, Entity p, float now, AISkill child)
    {
        _child = child;
        child.StartTime = now; child.StartPos = AIBody.Pos(w, p);
        if (child.Start(w, p, now)) return true;
        AIBoat.CleanupChild(w, p, child); _child = null;
        return false;
    }
    private bool WaitingForPress(float now) =>
        (_pressReq != 0 && AIBody.UseDone < _pressReq) || now - _lastPress < PressInterval;

    private bool PressLimitReached(float now) =>
        _presses >= MaxPresses && AIBody.UseDone >= _pressReq && now - _lastPress >= PressInterval;

    private BodyInput Press(float now, float2 face)
    {
        if (WaitingForPress(now)) return new BodyInput { face = face, slot = -1 };
        _pressReq = AIBody.NextUseId; _lastPress = now; _presses++;
        return new BodyInput { usePress = _pressReq, face = face, slot = -1 };
    }
    private BodyInput LaunchFailed(World w, Entity p, float now)
    {
        if (!_retried && AIBoat.HasBagBoat(w, p))
        {
            _retried = true;
            var tr = new AITileReader(w);
            var taken = AIObjects.OccupiedInViewAt(w, p, AIBody.Pos(w, p));
            foreach (var d in AIBoat.Dirs)
            {
                var t = _shore + d;
                if (t.Equals(_water) || !AIBoat.IsNavigableWaterTile(tr, t) || taken.Contains(t)) continue;
                _water = t;
                Enter(Phase.Launch, now);
                return BodyInput.Idle;
            }
        }
        return Finish(SkillStatus.Failed, "물가에 보트를 놓지 못함");
    }
    public override BodyInput Tick(World w, Entity p, float now)
    {
        var em = w.EntityManager;
        var me = AIBody.Pos(w, p);
        bool riding = AIBoat.IsRiding(w, p);
        if (_foreign && !riding) return Finish(SkillStatus.Done, "타인 보트 하선");
        if (riding && _phase != Phase.Launch && !_foreign && (_rec == null || !AIBoat.IsRidingOwnBoat(w, p) || AIBoat.Controlled(em, p) != _rec.Entity))
        {
            if (_child != null) AIBoat.CleanupChild(w, p, _child);
            _child = null;
            _walk.Stop();
            _foreign = true; _rec = null;
            AIBody.DropPress("조종 보트 불일치", now);
            AIPlayerSpikeMod.Log("BOAT-FOREIGN-EXIT");
            Enter(Phase.PositionForDisembark, now);
        }
        if (_child != null)
        {
            if (_afterDrop) AIBoat.MarkRecoveryInProgress(_rec, now);
            var child = _child;
            bool timeout = child is BagTidySkill && now - child.StartTime > 8f;
            var input = timeout ? BodyInput.Idle : child.Tick(w, p, now);
            if (!timeout && child.Status == SkillStatus.Running) return input;
            AIBoat.CleanupChild(w, p, child); _child = null;
            if (child is PlaceSkill)
            {
                if (child.Status == SkillStatus.Done && riding && AIBoat.S.ActiveRiding != null && AIBoat.S.ActiveRiding.Tile.Equals(_water))
                    return Finish(SkillStatus.Done, "자기 보트 탑승");
                if (child.Status != SkillStatus.Done || !AIBoat.TryGetOwnAliveBoatAt(w, _water, out _rec))
                    return LaunchFailed(w, p, now);
                Enter(Phase.Board, now);
            }
            else if (child is MineSkill)
            {
                if (child.Status != SkillStatus.Done) return Finish(SkillStatus.Failed, Carry(child, "상륙할 해안 벽 채굴 실패: "), child.End);
                Enter(Phase.PositionForDisembark, now);
            }
            else if (_afterDrop) { _collectUntil = now + 1.5f; Enter(Phase.RecoverBreak, now); }
            else Enter(Phase.CheckBagBeforeRecover, now);
            return BodyInput.Idle;
        }

        switch (_phase)
        {
            case Phase.Launch:
                if (riding) return Finish(SkillStatus.Done, "탑승 상태 재확인");
                if (AIBoat.TryGetOwnAliveBoatAt(w, _water, out _rec)) { Enter(Phase.Board, now); return BodyInput.Idle; }
                var id = AIBoat.Choose(w, p);
                if (id == ObjectID.None) return Finish(SkillStatus.Failed, "가방에 보트가 없음");
                if (!Child(w, p, now, new PlaceSkill(id, _water, allowImmune: false, stand: _shore)))
                    return LaunchFailed(w, p, now);
                return BodyInput.Idle;
            case Phase.Board:
                if (riding)
                {
                    _rec.Unrecovered = _rec.Notified = false;
                    _rec.Pos = me;
                    _rec.Tile = AIBody.TileOf(me);
                    AIPlayerSpikeMod.Log($"BOAT-BOARD {_rec.ObjectId} {_rec.Tile}");
                    return Finish(SkillStatus.Done, "자기 보트 탑승");
                }
                if (!AIBoat.IsOwnBoat(AIAgent.Cur, _rec.Entity) || !AIBoat.Alive(em, _rec.Entity))
                    return Finish(SkillStatus.Failed, "자기 보트가 보이지 않음");
                if (now - _since >= 6f || PressLimitReached(now) || (_presses == 0 && now - _since > 2f))
                {
                    _failedBoard = true;
                    AIBody.DropPress("보트 탑승 시간 초과", now);
                    Enter(Phase.CheckBagBeforeRecover, now);
                    return BodyInput.Idle;
                }
                float2 face = AIBody.DirTo(me, _rec.Pos.xz);
                if ((_presses == 0 && now - _since < BoardSettleSeconds) || WaitingForPress(now))
                    return new BodyInput { face = face, slot = -1 };
                if (math.distance(me.xz, _rec.Pos.xz) <= 2.2f && AIBoat.Closest(em, p) == _rec.Entity && !AIBoat.Occupied(w, _rec.Entity))
                    return Press(now, face);
                return new BodyInput { face = face, move = math.distance(me.xz, (float2)_shore) < 0.45f ? face : float2.zero, slot = -1 };
            case Phase.CheckBagBeforeRecover:
                if (_rec == null || !AIBoat.IsOwnBoat(AIAgent.Cur, _rec.Entity)) return Finish(SkillStatus.Failed, "회수할 자기 보트 없음");
                bool room = AIBody.BagHasRoomFor(w, p, _rec.ObjectId);
                bool full = !room && AIInventory.CarriedBagFull(w, p) == true;
                var step = AIBoatRules.RecoveryStepDecide(room, full, full && AIBrain.CanStartAutoBagTidyNow(w, p, now, true), _sorted);
                if (step == AIBoatRules.Recovery.Sort && Sort(w, p, now)) return BodyInput.Idle;
                if (step != AIBoatRules.Recovery.Break) return Leave(w, p, "본 가방 가득 참");
                AIBoat.MarkRecoveryInProgress(_rec, now);
                _checkRail = false;
                _slot = OtherBoatNearby(w.EntityManager, me)
                    ? AIBody.SingleHitHand(w, p)
                    : AIBody.HandSlot(w, p, true, out _, out _, bareBeforeBroken: true, wall: false);
                Enter(Phase.RecoverBreak, now);
                return BodyInput.Idle;
            case Phase.RecoverBreak:
                return Recover(w, p, me, now);
            default:
                return Dock(w, p, me, riding, now);
        }
    }

    private bool Connected(AITileReader tr, int2 land)
    {
        if (AITravel.OverGroundAt(tr, land)) return false;
        if (_foreign || land.Equals(_shore)) return true;
        var seen = new HashSet<int2> { land };
        var q = new Queue<int2>(); q.Enqueue(land);
        while (q.Count > 0)
        {
            var here = q.Dequeue();
            foreach (var d in AIBoat.Dirs)
            {
                var n = here + d;
                if (math.cmax(math.abs(n - _shore)) > 4 || !seen.Add(n) || !tr.Walkable(n) || AITravel.OverGroundAt(tr, n)) continue;
                if (n.Equals(_shore)) return true;
                q.Enqueue(n);
            }
        }
        return false;
    }
    private bool FindSafeDisembarkWaterTile(World w, Entity p, float3 me, AITileReader tr, out int2 tile)
    {
        int2 at = AIBody.TileOf(me);
        tile = default;
        float best = float.MaxValue;
        for (int x = -4; x <= 4; x++) for (int y = -4; y <= 4; y++)
        {
            var t = at + new int2(x, y);
            if (x*x + y*y > 16 || _tried.Contains(t) || t.Equals(at) || !AIBoat.IsNavigableWaterTile(tr, t)) continue;
            float cost = math.distancesq(me.xz, (float2)t);
            if (cost >= best || !AIBoat.TryPredictDisembarkTile(w, p, new float3(t.x, me.y, t.y), out var land) || !Connected(tr, land)) continue;
            best = cost; tile = t;
        }
        return best < float.MaxValue;
    }
    private bool KnownShore(int2 at, out int2 water)
    {
        var seen = new HashSet<int2> { at };
        var queue = new Queue<int2>();
        queue.Enqueue(at);
        while (queue.Count > 0 && seen.Count <= 4096)
        {
            var t = queue.Dequeue();
            foreach (var d in AIBoat.Dirs)
            {
                var n = t + d;
                if (!_tried.Contains(t) && math.cmax(math.abs(t - at)) > 3 && AITravel.KnownWalkable(n))
                { water = t; return true; }
                if (AITravel.KnownWater(n) && seen.Add(n)) queue.Enqueue(n);
            }
        }
        water = default;
        return false;
    }

    private BodyInput Dock(World w, Entity p, float3 me, bool riding, float now)
    {
        var at = AIBody.TileOf(me);
        if (!riding)
        {
            if (_rec == null) return Finish(SkillStatus.Failed, "탑승 중인 보트 없음");
            AIPlayerSpikeMod.Log($"BOAT-DISEMBARK {_rec.ObjectId} {at}");
            _walk.Stop();
            Enter(Phase.CheckBagBeforeRecover, now);
            return BodyInput.Idle;
        }
        if (_phase == Phase.Brake && now - _since > 3f || _phase == Phase.PressDisembark && (PressLimitReached(now) || now - _since > 4f))
        {
            if (_retried) return Finish(SkillStatus.Failed, "보트 하선 실패");
            _retried = true; _tried.Add(at); _approachAt = now;
            AIBody.DropPress("하선 위치 변경", now);
            Enter(Phase.PositionForDisembark, now);
        }
        if (_phase == Phase.PressDisembark && WaitingForPress(now)) return BodyInput.Idle;
        var tr = new AITileReader(w);
        bool clear = AIBoat.CanDisembarkCleanly(w.EntityManager, p);
        bool landOk = AIBoat.TryPredictDisembarkTile(w, p, me, out var land) && Connected(tr, land);
        if (!clear || !landOk || _tried.Contains(at))
        {
            if (now - _approachAt > (_foreign ? 15.0f : 5f)) return Finish(SkillStatus.Failed, "안전한 하선 자리 없음");
            if (_phase != Phase.PositionForDisembark)
            {
                AIBody.DropPress("접안 위치 재확인", now);
                Enter(Phase.PositionForDisembark, now);
            }
            if (!_foreign && !landOk && clear && math.distance(me.xz, (float2)_shore) < 1.55f && now - _since < 0.45f)
                return new BodyInput { move = AIBody.DirTo(me, (float2)_shore), slot = -1 };
            if (!_walk.Active)
            {
                _tried.Add(at);
                if (!FindSafeDisembarkWaterTile(w, p, me, tr, out var t) && !(_foreign && KnownShore(at, out t)))
                {
                    if (_foreign) return Finish(SkillStatus.Failed, "접안 가능한 해안 없음");
                    tr.Read(_shore, out var c);
                    if (c.HasWall && !c.HasImmune && math.distance(me.xz, (float2)_shore) < 1.55f
                        && Child(w, p, now, new MineSkill(_shore, false, fromBoat: true) { NoPickupWait = true })) return BodyInput.Idle;
                    return Finish(SkillStatus.Failed, "접안 가능한 해안 없음");
                }
                _walk.Start(w, p, t, 0.3f, now, boatMode: true);
            }
            var st = _walk.Step(w, p, now, out var input);
            if (st == WalkStatus.Failed) _tried.Add(_walk.Target);
            if (st != WalkStatus.Moving) _walk.Stop();
            return input;
        }
        _walk.Stop();
        if (_phase == Phase.PositionForDisembark) Enter(Phase.Brake, now);
        if (!AIBoatRules.CanDisembark(AIBoat.SpeedSq(w, p))) return BodyInput.Idle;
        if (_phase == Phase.Brake) Enter(Phase.PressDisembark, now);
        return Press(now, AIBody.DirTo(me, (float2)land));
    }

    private bool Sort(World w, Entity p, float now)
    {
        _sorted = true;
        if (!Child(w, p, now, BagTidySkill.Auto(knownFull: true))) return false;
        Enter(Phase.AutoSort, now);
        return true;
    }
    private BodyInput Leave(World w, Entity p, string why, bool drop = false)
    {
        AIBoat.MarkUnrecoveredAndNotify(w, p, _rec, why, drop);
        return Finish(_failedBoard ? SkillStatus.Failed : SkillStatus.Done, why);
    }
    private bool OtherBoatNearby(EntityManager em, float3 me)
    {
        if (!AIBoat.Alive(em, _rec.Entity)) return false;
        var target = em.GetComponentData<LocalTransform>(_rec.Entity).Position.xz;
        using var q = em.CreateEntityQuery(ComponentType.ReadOnly<BoatCD>(), ComponentType.ReadOnly<LocalTransform>());
        using var boats = q.ToEntityArray(Allocator.Temp);
        foreach (var e in boats)
        {
            if (e == _rec.Entity || !AIBoat.Alive(em, e)) continue;
            var pos = em.GetComponentData<LocalTransform>(e).Position.xz;
            if (math.distance(target, pos) <= 2.5f || math.distance(me.xz, pos) <= 2.5f) return true;
        }
        return false;
    }

    private BodyInput Recover(World w, Entity p, float3 me, float now)
    {
        var em = w.EntityManager;
        AIBoat.MarkRecoveryInProgress(_rec, now);
        bool there = AIBoat.Alive(em, _rec.Entity);
        if (there && (!AIBoat.IsOwnBoat(AIAgent.Cur, _rec.Entity) || AIBoat.IsOwnedByOtherAgent(w, _rec.Entity)
            || AIBoat.Occupied(w, _rec.Entity))) return Leave(w, p, "보트 사용 중");
        if (there && !AIBody.BagHasRoomFor(w, p, _rec.ObjectId))
        {
            if (!_sorted && AIBrain.CanStartAutoBagTidyNow(w, p, now, true) && Sort(w, p, now)) return BodyInput.Idle;
            return Leave(w, p, "본 가방 가득 참");
        }
        int hp = there && em.HasComponent<HealthCD>(_rec.Entity) ? em.GetComponentData<HealthCD>(_rec.Entity).health : 0;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(p, true);
        bool hold = _slot >= 0 && _slot < buf.Length;
        bool bare = hold && buf[_slot].objectID == ObjectID.None;
        var type = !hold || bare ? null : PugDatabase.GetObjectInfo(buf[_slot].objectID, buf[_slot].variation)?.objectType;
        if (there && (!hold || !bare && type != ObjectType.MiningPick && type != ObjectType.DrillTool
            && (type != ObjectType.Sledge || OtherBoatNearby(em, me))))
        {
            _slot = AIBody.SingleHitHand(w, p);
            if (_slot < 0) return Leave(w, p, "안전하게 회수할 도구나 빈 손 칸 없음");
            return new BodyInput { slot = _slot };
        }
        bool melee = type == ObjectType.MeleeWeapon;
        var o = AIBaseGuard.PickupStep(_pickup, new PickupObs { holdOk = hold, heldMelee = melee, objectThere = there,
            objHp = hp, dist = math.distance(me.xz, _rec.Pos.xz), bagCount = AIBoat.Count(w, p, _rec.ObjectId), now = now });
        if (_pickup.phase == PickupPhase.Done)
        {
            AIBoat.ClearOwnBoat(_rec);
            AIPlayerSpikeMod.Log($"BOAT-RECOVER {_rec.ObjectId} {_rec.Tile}");
            return Finish(_failedBoard ? SkillStatus.Failed : SkillStatus.Done, _failedBoard ? "탑승 실패 후 보트 회수" : "자기 보트 회수");
        }
        if (_pickup.phase == PickupPhase.Collect)
        {
            if (now < (_afterDrop ? _collectUntil : _pickup.goneAt + 2.5f)) return BodyInput.Idle;
            if (!_sorted && AIBrain.CanStartAutoBagTidyNow(w, p, now, true) && Sort(w, p, now))
            { _afterDrop = true; return BodyInput.Idle; }
            return Leave(w, p, "파괴 후 보트 미수거", true);
        }
        if (!hold || melee || _pickup.phase == PickupPhase.Failed) return Leave(w, p, "회수할 채굴 도구/빈 손 칸 없음");
        if (now - _since > 8f || o.swing && now - _pickup.hitSince > 5f) return Leave(w, p, "보트 파괴 회수 실패");
        bool railBlocked = _checkRail && AIRailRead.HeldRecently(p, now) != null;
        _checkRail = false;
        if (railBlocked)
        {
            if (_railMoved) return Leave(w, p, "레일 보호");
            _railMoved = true;
            var tr = new AITileReader(w);
            foreach (var d in AIBoat.Dirs)
            {
                var t = _rec.Tile + d;
                if (!t.Equals(AIBody.TileOf(me)) && tr.Walkable(t) && !AIRailRead.At(tr, t)) { _alternate = t; break; }
            }
            if (!_alternate.HasValue) return Leave(w, p, "레일 보호");
            _walk.Stop();
        }
        float2 face = AIBody.DirTo(me, _rec.Pos.xz);
        if (_alternate.HasValue || o.walk || _walk.Active)
        {
            if (!_walk.Active) _walk.Start(w, p, _alternate ?? _rec.Tile, _alternate.HasValue ? 0.3f : 1.2f, now);
            var st = _walk.Step(w, p, now, out var input, arriveNow: _alternate.HasValue ? (bool?)null : o.swing,
                holdSlot: _slot, directOk: () => AIEdge.DirectStepOk(w, me, face), directDir: face);
            if (st == WalkStatus.Moving) return input;
            if (st == WalkStatus.Failed)
            {
                AIBoat.MarkUnrecoveredAndNotify(w, p, _rec, "보트 회수 접근 실패", false);
                return FinishWalkFail(_walk, "보트 회수 접근 실패: ");
            }
            _walk.Stop(); _alternate = null;
            return BodyInput.Idle;
        }
        if (AIBody.HeldHotbarSlot(em, p) != _slot || em.GetComponentData<EquippedObjectCD>(p).containedObject.objectID != buf[_slot].objectID)
            return new BodyInput { slot = _slot, face = face };
        _checkRail = o.swing && (now - _pickup.hitSince) % 0.5f < 0.3f;
        return new BodyInput { face = face, slot = _slot, aim = true, primary = _checkRail };
    }

    public override void Cleanup(World server)
    {
        if (!_started) return;
        _started = false;
        _walk.Stop();
        if (_foreign && Status != SkillStatus.Done) AIBoat.S.ForeignRetryAt = Time.realtimeSinceStartup + 3f;
        AIBoat.S.TransitionActive = false;
        AIBody.DropPress("보트 전환 종료", Time.realtimeSinceStartup);
        _child?.Cleanup(server);
        if (!_foreign && _rec != null && _rec != AIBoat.S.ActiveRiding && !_rec.Unrecovered && AIBoat.S.OwnBoats.Contains(_rec))
        { _rec.Unrecovered = true; _rec.Reason = "보트 전환 중단"; }
    }
}
