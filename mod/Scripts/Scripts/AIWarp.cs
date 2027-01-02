using System;
using System.Collections.Generic;
using PlayerEquipment;
using PlayerState;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;
using Unity.Physics;
using Unity.Transforms;
using Time = UnityEngine.Time;

internal static class AIWarpWorld
{
    internal struct Site
    {
        internal Entity Entity;
        internal ObjectID Id;
        internal int Amount;
        internal bool Core;
        internal WarpPoint Point;
        internal int2 Tile => Point.Tile;
        internal string Key => AIPlaces.ObjectId("warp", Id.ToString(), Tile.x, Tile.y);
        internal string Location(World server) => AIWarpRules.LocationTag(AIBasePlanPlace.InMain(Tile), Core, AIExperience.BiomeAt(server, Tile));

        internal int LiveAmount(World server)
        {
            var em = server.EntityManager;
            if (!em.Exists(Entity) || em.HasComponent<EntityDestroyedCD>(Entity) && em.IsComponentEnabled<EntityDestroyedCD>(Entity)) return -1;
            return em.GetComponentData<ObjectDataCD>(Entity).amount;
        }
    }

    private static World _world;
    private static EntityQuery _query;
    private static float _refresh;
    private static readonly List<Site> Sites = new List<Site>();
    private static readonly Dictionary<int2, Site> ByTile = new Dictionary<int2, Site>();
    private static readonly HashSet<Entity> Announced = new HashSet<Entity>();
    internal static readonly List<WarpPoint> Points = new List<WarpPoint>();
    internal static int ActiveCount { get; private set; }

    internal static void Invalidate() => _refresh = -1f;

    internal static void Reset()
    {
        if (_world != null && _world.IsCreated) _query.Dispose();
        _world = null;
        Sites.Clear(); Points.Clear(); ByTile.Clear(); Announced.Clear();
        ActiveCount = 0;
        Invalidate();
    }

    internal static List<Site> Snapshot(World server)
    {
        if (_world != server)
        {
            Reset();
            _query = server.EntityManager.CreateEntityQuery(new EntityQueryDesc
            {
                Options = EntityQueryOptions.IncludeDisabledEntities,
                All = new[] { ComponentType.ReadOnly<PortalCD>(), ComponentType.ReadOnly<ObjectDataCD>(), ComponentType.ReadOnly<LocalTransform>() },
                None = new[] { ComponentType.ReadOnly<EntityDestroyedCD>() }
            });
            _world = server;
        }
        float now = Time.realtimeSinceStartup;
        if (now < _refresh) return Sites;
        var em = server.EntityManager;
        Sites.Clear(); Points.Clear(); ByTile.Clear(); ActiveCount = 0;
        using (var entities = _query.ToEntityArray(Allocator.Temp))
        foreach (var e in entities)
        {
            var data = em.GetComponentData<ObjectDataCD>(e);
            var id = data.objectID;
            if (id != ObjectID.WayPoint && id != ObjectID.Portal && id != ObjectID.AFPortal) continue;
            var pos = em.GetComponentData<LocalTransform>(e).Position;
            bool has = em.HasComponent<WayPointCD>(e);
            var wp = has ? em.GetComponentData<WayPointCD>(e) : default;
            var point = new WarpPoint { Pos = pos.xz, Tile = AIBody.TileOf(pos), WayPoint = id == ObjectID.WayPoint,
                State = AIWarpRules.ClassifyState(has, wp.isCoreWaypoint, data.amount) };
            var w = new Site { Entity = e, Id = id, Amount = data.amount, Point = point,
                Core = wp.isCoreWaypoint };
            Sites.Add(w); Points.Add(point); ByTile[w.Tile] = w;
            if (point.State == WarpStateKind.Active) ActiveCount++;
            else Announced.Remove(e);
        }
        _refresh = now + 0.5f;
        return Sites;
    }

    internal static bool Find(World server, int2 tile, out Site site)
    {
        Snapshot(server);
        return ByTile.TryGetValue(tile, out site);
    }

    internal static void Unlocked(World server, Site site)
    {
        if (!Announced.Add(site.Entity)) return;
        Invalidate();
        AIMemory.PruneActivatedWarps(server);
        AIPlanner.AddWarpUnlockedEvent(site.Id, site.Tile.x, site.Tile.y, site.Location(server));
        AIPlayerSpikeMod.Log($"WARP-UNLOCK {site.Key} amount=360");
    }
}

internal static class AIWarpRuntime
{
    private enum Phase { Idle, Queued, Entered, Arrived, Failed }
    private sealed class State
    {
        internal Phase Phase;
        internal bool External, PreChecked, PostAdjusted, Aborted, HostStop, Hard;
        internal float PostedAt, EnteredAt;
        internal NetworkTick PostedTick;
        internal float3 Destination, Departure;
        internal World Server;
        internal Entity Anchor, Player;
        internal string Stop, Failure;
        internal readonly WarpApproachBlocks ApproachBlocks = new WarpApproachBlocks();
        internal MoveScriptState Owner;
        internal int Revision = -1;
        internal MoveRow Row;
        internal AISkill Skill;
        internal bool ApproachInvalid;
        internal bool Locked => Phase == AIWarpRuntime.Phase.Queued || Phase == AIWarpRuntime.Phase.Entered;
    }

    private static readonly Dictionary<string, State> States = new Dictionary<string, State>();
    private static State S
    {
        get
        {
            string id = AIAgent.Cur.Id;
            if (!States.TryGetValue(id, out var s)) States[id] = s = new State();
            return s;
        }
    }

    internal static bool IsTeleportLockedFor(AIAgent a) => a != null && States.TryGetValue(a.Id, out var s) && s.Locked;
    internal static bool IsTeleportLocked => IsTeleportLockedFor(AIAgent.Cur);
    internal static bool HoldsReport => IsTeleportLocked;
    internal static bool IsWarpPursuingFor(AIAgent a) => a != null && States.TryGetValue(a.Id, out var s)
        && s.Revision == AIGoals.PeekGoalRevision(a) && s.Row?.WarpApproach == true
        && (s.Locked || s.Skill?.Status == SkillStatus.Running || s.Row.Kind == "dig" && s.Skill?.Status == SkillStatus.Done);

    internal static bool IsTeleporting(World server, Entity player)
    {
        var ps = server.EntityManager.GetComponentData<PlayerStateCD>(player);
        return ps.HasAnyState(PlayerStateEnum.Teleporting) || ps.IsNextState(PlayerStateEnum.Teleporting);
    }

    private static bool Combat => AIBrain.InCombatNow || AICombatChoices.On;
    internal static bool BlockedByBoat(World server, Entity player)
        => AIBoat.IsTransitionActive || AIBoat.IsRiding(server, player);
    private static string PairKey(int2 a, int2 b) => $"warp_src:{a.x},{a.y}>{b.x},{b.y}";
    private static string UnlockKey(int2 t) => $"warp_unlock:{t.x},{t.y}";
    private static int2 Source(MoveRow r) => new int2(r.WarpSrcX, r.WarpSrcY);
    private static int2 Destination(MoveRow r) => new int2(r.WarpDstX, r.WarpDstY);

    private static bool Unsafe(World server, Entity player, float2 me, int2 tile, float now, bool path)
    {
        var zones = AIPlanner.AvoidZonesNow();
        float2 start = path ? me : (float2)tile;
        if (zones != null && zones.Count > 0 && AIAvoidRules.CrossedZone(zones, start.x, start.y, tile.x, tile.y, AIAvoidRules.GeneralMarginTiles) != null) return true;
        if (!AIWayLayer.Memory.HasFledSpots) return false;
        AIBrain.ReadLiveDangerInput(server, player, out int hp, out int maxHp, out float hot, out bool food);
        return AIWayLayer.Memory.HasActiveDangerForPoint(AIAgent.Cur.Id, me.x, me.y, tile.x, tile.y, now, hp, maxHp, hot, food);
    }

    private static bool TryEvaluateWarp(World server, Entity player, int2 target, float total, float seconds,
        bool blocked, MoveScriptState owner, float now, out WarpRoute route)
    {
        route = default;
        if (Combat || AIDetonate.Locked || IsTeleportLocked || owner?.Fleeing == true || BlockedByBoat(server, player)) return false;
        AIWarpWorld.Snapshot(server);
        if (AIWarpWorld.ActiveCount < 2 || server.EntityManager.GetComponentData<HealthCD>(player).health <= 0) return false;
        var me = AIBody.Pos(server, player).xz;
        var blocks = S.ApproachBlocks;
        int revision = AIGoals.GoalRevision, walkOpenRev = AITravel.WalkOpenRev, digPower = AIBrain.PlanDamageNow;
        return AIWarpRules.EvaluateBestPair(AIWarpWorld.Points, me, target, total, seconds, blocked,
            t => Unsafe(server, player, me, t, now, false),
            src => blocks.IsBlocked(revision, src, me, walkOpenRev, digPower),
            (a, b) => owner?.Excluded(PairKey(a, b), now) == true, out route);
    }

    internal static bool HasAdvantageousWarp(World server, Entity player, int2 target, float total, float seconds, bool blocked)
        => TryEvaluateWarp(server, player, target, total, seconds, blocked,
            S.Revision == AIGoals.GoalRevision ? S.Owner : null, Time.realtimeSinceStartup, out _);

    internal static bool HasAdvantageousWarp(World server, Entity player, int2 target, bool blocked)
    {
        AIBrain.TryCachedPlan(server, player, target, out var plan);
        return HasAdvantageousWarp(server, player, target, plan, blocked);
    }

    internal static bool HasAdvantageousWarp(World server, Entity player, int2 target, TunnelPlan plan, bool blocked)
    {
        var direct = EstimateDirect(server, player, target, plan);
        return HasAdvantageousWarp(server, player, target, direct.Dist, direct.Seconds, blocked || plan?.ShutLeg == true);
    }

    internal static (float Dist, float Seconds) EstimateDirect(World server, Entity player, int2 target, TunnelPlan plan)
    {
        if (plan == null) return default;
        var pos = AIBody.Pos(server, player);
        int count = plan.path.Count;
        AIWarpRules.EstimateDirectFromPlan(pos.xz, target, count, count > 0 ? plan.path[0] : default,
            count > 0 ? plan.path[count - 1] : default, plan.partial, plan.fills.Count, plan.totalHits,
            out float dist, out float seconds);
        return (dist, seconds);
    }

    internal static void SetDirectPlan(World server, Entity player, int2 target, MoveRow row, TunnelPlan plan)
    {
        (row.WarpDirectEst, row.WarpDirectSeconds) = EstimateDirect(server, player, target, plan);
        row.WarpDirectBlocked = !AIBrain.CanUseDirectMovePlan(plan);
    }

    internal static bool TryBuildWarpRow(World server, Entity player, int2 target, MoveScriptState owner,
        float now, MoveRow row, bool frontier, string farKey)
    {
        var s = S;
        if (s.Revision != AIGoals.GoalRevision) ReleaseCompletedApproach();
        s.Owner = owner;
        s.Revision = AIGoals.GoalRevision;
        if (row.WarpDirectEst < 0 && AIBrain.TryCachedPlan(server, player, target, out var plan) && plan != null)
            SetDirectPlan(server, player, target, row, plan);
        HashSet<int2> occupied = null;
        var pos = AIBody.Pos(server, player);
        while (TryEvaluateWarp(server, player, target, row.WarpDirectEst, row.WarpDirectSeconds,
            frontier || row.WarpDirectEst < 0 || row.WarpDirectBlocked, owner, now, out var route))
        {
            var src = route.Src;
            string key = PairKey(src.Tile, route.Dst.Tile);
            var stand = src.Tile;
            float arrive = 0f;
            float2 me = pos.xz;
            if (!AIWarpRules.InInteractRange(src, me))
            {
                var tr = new AITileReader(server);
                bool CanStand(int2 t)
                {
                    if (AIWarpRules.PortalOccupied(src, t) || Unsafe(server, player, me, t, now, path: true)) return false;
                    if (AIVision.CanSee(pos, t) && (occupied ??= AIObjects.BlockedInView(server, player, out _)).Contains(t)) return false;
                    return tr.Loaded(t, out _) ? tr.Walkable(t) : AITravel.KnownWalkable(t);
                }
                if (!AIWarpRules.PickInteractStand(AIWarpRules.InteractCenter(src), AIWarpRules.InteractRadius(src), CanStand, out stand, out arrive))
                {
                    RecordApproachBlock(s, src, me, true, "출발 워프 보행 칸 없음");
                    continue;
                }
            }
            row.WarpApproach = true; row.WarpFarKey = farKey;
            row.Key = row.ExKey = key; row.Kind = arrive == 0 ? "warp" : "dig";
            row.WarpSrcX = src.Tile.x; row.WarpSrcY = src.Tile.y;
            row.WarpDstX = route.Dst.Tile.x; row.WarpDstY = route.Dst.Tile.y;
            row.X = stand.x; row.Y = stand.y; row.WarpArrive = arrive;
            AIPlayerSpikeMod.Log($"WARP-ROUTE pick {key} direct={route.DirectDist:F1} walk={route.WalkDist:F1} saved={route.Saved:F1} blocked={route.Blocked}");
            return true;
        }
        return false;
    }

    internal static bool TryUnlockRow(World server, Entity player, AIObservation o, MoveScriptState owner,
        float now, MoveRow row, bool wakeOnly = false)
    {
        if (Combat || owner.Fleeing || AIDetonate.Locked || IsTeleportLocked || BlockedByBoat(server, player)) return false;
        if (S.Skill is WarpUnlockSkill && S.Skill.Status == SkillStatus.Running && S.Revision == AIGoals.GoalRevision)
        {
            if (wakeOnly) return false;
            row.Key = row.ExKey = S.Row.Key; row.WarpUnlock = true; row.Kind = "warp_unlock";
            return true;
        }
        var p = MoveRunParams.For(AIAgent.Cur.Id);
        if (o.health <= o.maxHealth * p.FleeHpStart || AIBrain.CombatScriptInBossRetreatDisengage(o.pos.x, o.pos.z, now)) return false;
        AIWarpWorld.Snapshot(server);
        int2 stand = default;
        float arrive = 0;
        bool Safe(WarpPoint point)
        {
            if (AIBrain.Goal.kind == GoalKind.Goto && AIPlaces.Parse(AIBrain.Goal.where, out var goal, out _)
                && goal.Kind == "warp" && goal.X == point.Tile.x && goal.Y == point.Tile.y) return false;
            if (!AIVision.CanSee(o.pos, point.Pos) || owner.Excluded(UnlockKey(point.Tile), now)
                || AICombatBossRead.HasActiveCombatBossNear(server, o.pos)) return false;
            var tr = new AITileReader(server);
            bool Clear(int2 t)
            {
                AIApproachRules.RowEnemies(true, t, o, p.DangerTiles, out float dist, out bool oneHit);
                return !oneHit && (dist < 0 || dist > p.DangerTiles)
                    && !AIContinuousHazard.IsTileDamageFloor(tr, t.x, t.y)
                    && !Unsafe(server, player, o.pos.xz, t, now, true);
            }
            if (!Clear(point.Tile) || !Clear(AIBody.TileOf(o.pos))) return false;
            if (math.distance(o.pos.xz, point.Pos) <= AIWarpRules.UnlockStandRadius)
            {
                stand = AIBody.TileOf(o.pos); arrive = AIPlaces.StandWalkArrive;
                return true;
            }
            bool Reachable(int2 t)
            {
                if (!tr.Walkable(t) || !Clear(t)) return false;
                var plan = AITunnel.Plan(server, player, t, out _, walkOnly: AIBrain.DestApproachWalkOnly, noExplosive: true);
                if (plan == null || plan.partial || plan.walls.Count > 2) return false;
                foreach (var step in plan.path) if (!Clear(step)) return false;
                return true;
            }
            if (!AIWarpRules.PickInteractStand(point.Pos, AIWarpRules.UnlockStandRadius, Reachable, out var at, out float tolerance))
            {
                MarkWarpPairDeferred(owner, UnlockKey(point.Tile), now, true, "미해금 워프 안전 접근 경로 없음");
                return false;
            }
            stand = at; arrive = tolerance;
            return true;
        }
        if (!AIWarpRules.PickAutoUnlock(AIWarpWorld.Points, o.pos.xz, false, Safe, out var pick)) return false;
        row.WarpUnlock = true; row.Key = row.ExKey = UnlockKey(pick.Tile); row.Kind = "warp_unlock";
        row.WarpSrcX = pick.Tile.x; row.WarpSrcY = pick.Tile.y;
        row.X = stand.x; row.Y = stand.y; row.WarpArrive = arrive;
        return true;
    }

    internal static void Apply(World server, Entity player, float now, MoveRow row, MoveScriptState owner)
    {
        if (IsTeleportLocked || Combat || BlockedByBoat(server, player)) return;
        var s = S;
        var stand = new int2((int)row.X, (int)row.Y);
        if (s.Skill?.Status == SkillStatus.Running && s.Skill.Key == row.Key && (row.Kind != "warp" || s.Skill is WarpSkill)) return;
        owner.ClearCommit();
        if (row.WarpFarKey != null) AIFarExplore.HoldForWarp(row.WarpFarKey);
        AISkill skill;
        if (row.WarpUnlock) skill = new WarpUnlockSkill(stand, Source(row), row.WarpArrive);
        else if (row.Kind == "warp") skill = new WarpSkill(Source(row), Destination(row));
        else skill = new TunnelSkill(stand, false, false, "출발 워프") { Arrive = row.WarpArrive, AvoidFled = true, NoExplosive = true, AvoidExplosive = true, WalkOnly = AIBrain.DestApproachWalkOnly };
        skill.SetWorkKey(row.Key, FailureWorkKeyFact.Plain(row.Key));
        s.Server = server; s.Player = player;
        s.Owner = owner; s.Row = row; s.Skill = skill; s.Revision = AIGoals.GoalRevision;
        s.ApproachInvalid = false;
        AIBody.StartSkill(server, player, skill, now);
    }

    private static void RecordApproachBlock(State s, WarpPoint src, float2 me, bool standUnavailable, string why)
    {
        int walkOpenRev = AITravel.WalkOpenRev, digPower = AIBrain.PlanDamageNow;
        s.ApproachBlocks.Record(s.Revision, src.Tile, me, src.Pos, walkOpenRev, digPower, standUnavailable);
        AIPlayerSpikeMod.Log($"WARP-APPROACH-BLOCK src={src.Tile.x},{src.Tile.y} from=({me.x:F1},{me.y:F1}) rev={walkOpenRev} dmg={digPower} stand={standUnavailable} reason={why}");
    }

    internal static void MarkWarpPairDeferred(MoveScriptState owner, string key, float now, bool unlock, string why)
    {
        owner.DeferWarp(key, now, unlock, why);
        float until = now + (unlock ? AIWarpRules.WarpUnlockDeferSeconds : AIWarpRules.WarpPairDeferSeconds);
        AIPlayerSpikeMod.Log($"WARP-DEFER {key} until={until:F1} reason={why}");
    }

    internal static void Ended(AISkill skill, float now)
    {
        if (!States.TryGetValue(AIAgent.Cur.Id, out var s) || skill != s.Skill) return;
        if (!s.ApproachInvalid && s.Row.Kind == "dig" && skill.Status == SkillStatus.Done && s.Revision == AIGoals.GoalRevision) return;
        if (s.Row.WarpFarKey != null && (s.ApproachInvalid || skill.Status != SkillStatus.Done)) AIFarExplore.EndWarp(s.Row.WarpFarKey);
        if (!s.ApproachInvalid && s.Phase != Phase.Failed && s.Revision == AIGoals.GoalRevision &&
            AIWarpRules.DeferOnEnd(skill.Status == SkillStatus.Failed, skill.Status == SkillStatus.Cancelled, s.Row.WarpUnlock))
        {
            if (s.Row.Kind == "dig")
            {
                if (s.Server.IsCreated && s.Server.EntityManager.Exists(s.Player) && AIWarpWorld.Find(s.Server, Source(s.Row), out var src))
                    RecordApproachBlock(s, src.Point, AIBody.Pos(s.Server, s.Player).xz, false, skill.Reason);
            }
            else MarkWarpPairDeferred(s.Owner, skill.Key, now, s.Row.WarpUnlock, skill.Reason);
        }
        s.Skill = null; s.Row = null;
        if (!s.Locked) s.Phase = Phase.Idle;
    }

    internal static void ReleaseCompletedApproach()
    {
        if (!States.TryGetValue(AIAgent.Cur.Id, out var s) || s.Skill?.Status != SkillStatus.Done) return;
        if (s.Row.WarpFarKey != null) AIFarExplore.EndWarp(s.Row.WarpFarKey);
        s.Skill = null; s.Row = null;
    }

    internal static void Away(string member, float now)
    {
        if (!States.TryGetValue(member, out var s) || s.Locked || s.Row == null) return;
        if (s.Row.WarpFarKey != null) AIFarExplore.EndWarp(s.Row.WarpFarKey);
        if (s.Row.WarpUnlock) MarkWarpPairDeferred(s.Owner, s.Row.Key, now, true, "전투 개입");
        s.Skill = null; s.Row = null;
    }

    private static void EnsureNoAnchorLeak(State s)
    {
        if (s.Anchor == Entity.Null) return;
        if (s.Server.IsCreated && s.Server.EntityManager.Exists(s.Anchor)) s.Server.EntityManager.DestroyEntity(s.Anchor);
        AIPlayerSpikeMod.Log($"WARP-PRELOAD destroy {s.Anchor}");
        s.Anchor = Entity.Null;
    }

    internal static void ClearAgent(string agentId)
    {
        if (!States.TryGetValue(agentId, out var s)) return;
        EnsureNoAnchorLeak(s);
        States.Remove(agentId);
    }

    internal static void ResetWorld()
    {
        foreach (var s in States.Values) EnsureNoAnchorLeak(s);
        States.Clear();
        AIWarpWorld.Reset();
    }

    private static void Preload(World server, float3 pos)
    {
        var s = S;
        EnsureNoAnchorLeak(s);
        var em = server.EntityManager;
        s.Server = server;
        s.Anchor = em.CreateEntity(typeof(LocalTransform), typeof(KeepAreaLoadedCD), typeof(EnableEntitiesInCircleCD));
        em.SetComponentData(s.Anchor, new LocalTransform { Position = pos, Scale = 1f, Rotation = quaternion.identity });
        em.SetComponentData(s.Anchor, new KeepAreaLoadedCD { KeepLoadedRadius = 48f, StartLoadRadius = 48f, ImmediateLoadRadius = 48f });
        em.SetComponentData(s.Anchor, new EnableEntitiesInCircleCD { Center = pos.xz, Radius = 12f });
        AIPlayerSpikeMod.Log($"WARP-PRELOAD spawn {s.Anchor} at={pos}");
    }

    private static float3 WorldPos(float2 p) => new float3(p.x, 0f, p.y);

    private static bool Landing(World server, Entity player, float3 desired, bool post, out float3 safe)
    {
        var em = server.EntityManager;
        var tr = new AITileReader(server);
        using (var physics = em.CreateEntityQuery(ComponentType.ReadOnly<PhysicsWorldSingleton>()))
        using (var cache = em.CreateEntityQuery(ComponentType.ReadOnly<ColliderCacheCD>()))
        {
            var cw = physics.GetSingleton<PhysicsWorldSingleton>().CollisionWorld;
            var colliders = cache.GetSingleton<ColliderCacheCD>();
            bool Blocked(float3 p)
            {
                var from = p + new float3(0, 0.5f, 0);
                return PhysicsManager.IsSphereBlocked(from, from, 0.01f, 131329u, in colliders, cw);
            }
            bool Walk(int2 t) => tr.Loaded(t, out _) && tr.Walkable(t);
            var tile = AIBody.TileOf(desired);
            safe = desired;
            if ((post || Walk(tile)) && !Blocked(desired)) return true;
            float2 me = AIBody.Pos(server, player).xz;
            float now = Time.realtimeSinceStartup;
            if (!AIWarpRules.PickSafeLandingTile(tile, 2, t => Walk(t) && !Blocked(WorldPos(t))
                && !Unsafe(server, player, me, t, now, false), out var landing)) return false;
            safe = WorldPos(landing);
            return true;
        }
    }

    internal static bool IsWarpStateBlocked(PlayerStateCD ps)
        => ps.isStateLocked || ps.HasAnyState(PlayerStateEnum.Death | PlayerStateEnum.SpawningFromCore);

    private static bool Mounted(PlayerStateCD ps)
        => ps.HasAnyState(PlayerStateEnum.MountRiding | PlayerStateEnum.VehicleRiding | PlayerStateEnum.MinecartRiding);

    internal static bool CanWaitForWarp(World server, Entity player, int2 source, PlayerStateCD ps)
        => !Combat && !S.Owner.Fleeing && !BlockedByBoat(server, player) && !Mounted(ps)
            && !AIDetonate.Locked && !IsTeleportLocked && server.EntityManager.GetComponentData<HealthCD>(player).health > 0
            && AIWarpWorld.Find(server, source, out var src)
            && AIWarpRules.InInteractRange(src.Point, AIBody.Pos(server, player).xz);

    internal static bool Trigger(World server, Entity player, float now, int2 source, int2 destination, out string why)
    {
        why = "워프 발동 조건 미충족";
        var em = server.EntityManager;
        var me = AIBody.Pos(server, player);
        AIWarpWorld.Invalidate();
        if (IsTeleportLocked || AIBoat.IsTransitionActive || !AIWarpWorld.Find(server, source, out var src) || !AIWarpWorld.Find(server, destination, out var dst)) return false;
        var ps = em.GetComponentData<PlayerStateCD>(player);
        if (!AIWarpRules.CanTriggerWarp(AIWarpWorld.ActiveCount, src.Point, dst.Point, me.xz,
            em.GetComponentData<HealthCD>(player).health > 0, AIBed.Asleep(server, player),
            ps.HasAnyState(PlayerStateEnum.BoatRiding), Mounted(ps), IsTeleporting(server, player),
            ps.nextStateLocked, AIDetonate.Locked, Combat || S.Owner.Fleeing, IsWarpStateBlocked(ps))) return false;
        var target = WorldPos(dst.Point.Pos + AIWarpRules.LandingOffset(dst.Point.WayPoint));
        if (Unsafe(server, player, me.xz, source, now, false) || Unsafe(server, player, me.xz, destination, now, false)
            || Unsafe(server, player, me.xz, AIBody.TileOf(target), now, false)) return false;
        bool loaded = AILoadArea.TileIn(AIBaseStockReader.Circles(server), destination.x, destination.y, LoadRing.Start)
            && new AITileReader(server).Loaded(destination, out _);
        var landing = target;
        if (loaded && !Landing(server, player, target, false, out landing))
        {
            why = "WARP-DEST-BLOCKED " + dst.Key;
            AIPlayerSpikeMod.Log(why);
            return false;
        }
        if (!landing.Equals(target)) AIPlayerSpikeMod.Log($"WARP-LANDING-ADJUST {target} -> {landing}");
        try
        {
            if (!loaded) Preload(server, target);
            if (!AICraft.QueueTeleportAction(server, player, landing, out var tick, out why)) return false;
            BeginWarpTeleport(now, me, target, tick);
            AIPlayerSpikeMod.Log($"WARP-TRIGGER {src.Key} -> {dst.Key} tick={tick} loaded={loaded} anchor={S.Anchor}");
            return true;
        }
        finally { if (!S.Locked) EnsureNoAnchorLeak(S); }
    }

    private static void BeginWarpTeleport(float now, float3 from, float3 destination, NetworkTick tick)
    {
        var s = S;
        s.PostedAt = now; s.PostedTick = tick; s.Departure = from; s.Destination = destination;
        s.External = s.PreChecked = s.PostAdjusted = s.Aborted = false;
        s.Phase = Phase.Queued;
    }

    internal static void BeginExternalTeleport(float now, float2 destination)
    {
        var s = S;
        s.EnteredAt = now; s.Destination = WorldPos(destination);
        s.External = true; s.Phase = Phase.Entered;
    }

    internal static void EndExternalTeleport()
    {
        if (!States.TryGetValue(AIAgent.Cur.Id, out var s)) return;
        s.External = false;
        s.Phase = Phase.Idle;
    }

    internal static bool RefuseStart(AISkill skill, float now)
    {
        if (!IsTeleportLocked) return false;
        skill.Status = SkillStatus.Cancelled;
        skill.Reason = "텔레포트 완료 대기 중";
        return true;
    }

    internal static void MarkHostStopDuringTeleport()
    {
        if (IsTeleportLocked) S.HostStop = true;
    }

    internal static bool DeferStop(World server, Entity player, float now, string reason, bool hard)
    {
        if (!IsTeleportLocked) return false;
        var s = S;
        if (reason != null && reason.StartsWith("AI leaving", StringComparison.Ordinal))
        {
            ClearAgent(AIAgent.Cur.Id);
            return false;
        }
        s.Stop = reason; s.Hard |= hard;
        return true;
    }

    private static float TeleportElapsed(World server, TeleportingStateCD tp, float fallback)
    {
        var clock = AIReadQuery<NetworkTime>.Of(server);
        var rates = AIReadQuery<ClientServerTickRate>.Of(server);
        if (clock.IsEmptyIgnoreFilter || rates.IsEmptyIgnoreFilter) return fallback;
        var rate = rates.GetSingleton<ClientServerTickRate>();
        rate.ResolveDefaults();
        return tp.teleportingTimer.GetElapsedSeconds(clock.GetSingleton<NetworkTime>().ServerTick, (uint)rate.SimulationTickRate);
    }

    private static void VerifyLanding(State s, World server, Entity player, TeleportingStateCD tp, float elapsed)
    {
        var em = server.EntityManager;
        bool moved = !em.GetComponentData<DeathStateCD>(player).isDyingOrDead;
        var check = AIWarpRules.LandingCheck(true, moved, elapsed, s.PreChecked, s.PostAdjusted, s.Aborted);
        if (check == WarpLandingCheck.BeforeMove)
        {
            float3 target = tp.targetPosition;
            bool clear = Landing(server, player, target, false, out var safe);
            if (!clear || !safe.Equals(target))
            {
                s.Aborted = !clear;
                tp.targetPosition = clear ? safe : s.Departure;
                em.SetComponentData(player, tp);
                AIPlayerSpikeMod.Log(clear ? $"WARP-LANDING-ADJUST {safe}" : $"WARP-LANDING-ABORT-SEALED {s.Departure}");
            }
            s.PreChecked = true;
        }
        if (check != WarpLandingCheck.AfterMove) return;
        var tr = em.GetComponentData<LocalTransform>(player);
        bool ok = Landing(server, player, tr.Position, true, out var next);
        if (ok && next.Equals(tr.Position)) return;
        tr.Position = ok ? next : s.Departure;
        em.SetComponentData(player, tr);
        s.PostAdjusted = true; s.Aborted = !ok;
        AIPlayerSpikeMod.Log(ok ? $"WARP-LANDING-POST-ADJUST {next}" : $"WARP-LANDING-POST-ABORT-SEALED {s.Departure}");
    }

    private static void Tick(State s, World server, Entity player, float now)
    {
        if (!s.Locked || s.External) return;
        var em = server.EntityManager;
        bool alive = em.GetComponentData<HealthCD>(player).health > 0;
        bool teleporting = em.GetComponentData<PlayerStateCD>(player).HasAnyState(PlayerStateEnum.Teleporting);
        string failure = null;
        if (alive && s.Phase == Phase.Queued && teleporting && AICraft.UIActionSettled(server, player, s.PostedTick))
        {
            s.Phase = Phase.Entered;
            s.EnteredAt = now;
        }
        if (!alive) failure = "워프 도중 사망";
        else if (s.Phase == Phase.Queued)
        {
            if (now - s.PostedAt < 1.5f) return;
            failure = "텔레포트 미진입";
        }
        else if (teleporting)
        {
            var tp = em.GetComponentData<TeleportingStateCD>(player);
            float elapsed = TeleportElapsed(server, tp, now - s.EnteredAt);
            VerifyLanding(s, server, player, tp, elapsed);
            if (elapsed < 12f) return;
            failure = "텔레포트 시간 초과";
        }
        else if (s.Aborted) failure = "착지 봉쇄로 출발지 복귀";
        else if (math.distance(AIBody.Pos(server, player).xz, s.Destination.xz) > 8f) failure = "워프 목적지 미도착";

        EnsureNoAnchorLeak(s);
        s.Failure = failure;
        s.Phase = failure == null ? Phase.Arrived : Phase.Failed;
        if (failure != null && s.Revision == AIGoals.GoalRevision)
            MarkWarpPairDeferred(s.Owner, s.Row.Key, now, false, failure);
        if (failure == null)
        {
            AIBrain.ForgetPlace("워프 도착");
            if (!s.HostStop && s.Row?.WarpFarKey != null) AIFarExplore.OnWarpArrived(server, player, now);
            AIPlayerSpikeMod.Log($"WARP-ARRIVED {AIBody.Pos(server, player)} elapsed={now - s.EnteredAt:F2} ForgetPlace");
        }
    }

    internal static bool TickAndBlocksBrain(World server, Entity player, float now)
    {
        if (!States.TryGetValue(AIAgent.Cur.Id, out var s)) return false;
        bool locked = s.Locked;
        Tick(s, server, player, now);
        if (!s.Locked && (s.Stop != null || s.HostStop))
        {
            string why = s.HostStop ? "/ai stop" : s.Stop;
            bool hard = s.Hard || s.HostStop;
            s.Stop = null; s.Hard = s.HostStop = false;
            AIBody.Stop(server, player, now, why, hard);
            return true;
        }
        if (s.Revision != AIGoals.GoalRevision) ReleaseCompletedApproach();
        if (!locked && s.Row?.WarpApproach == true && s.Row.Kind == "dig" && s.Skill.Status == SkillStatus.Running &&
            (s.ApproachInvalid || !AIWarpWorld.Find(server, Source(s.Row), out var a) || !AIWarpWorld.Find(server, Destination(s.Row), out var b)
                || a.Point.State != WarpStateKind.Active || b.Point.State != WarpStateKind.Active))
        {
            if (!s.ApproachInvalid && s.Revision == AIGoals.GoalRevision)
                MarkWarpPairDeferred(s.Owner, s.Row.Key, now, false, "워프 비활성화");
            s.ApproachInvalid = true;
            if (!AIBoat.IsTransitionActive && AIBody.Current == s.Skill)
                AIBody.Stop(server, player, now, "워프 비활성화");
        }
        return locked;
    }

    internal static SkillStatus Result(out string reason)
    {
        var s = S;
        reason = s.Failure ?? "워프 도착";
        return s.Phase == Phase.Arrived ? SkillStatus.Done : s.Phase == Phase.Failed ? SkillStatus.Failed : SkillStatus.Running;
    }
}

internal sealed class WarpSkill : AISkill
{
    private readonly int2 _src, _dst;
    private bool _waiting;
    internal WarpSkill(int2 src, int2 dst) { Name = "워프"; _src = src; _dst = dst; }

    public override bool Start(World server, Entity player, float now)
    {
        var ps = server.EntityManager.GetComponentData<PlayerStateCD>(player);
        _waiting = AIWarpRuntime.IsWarpStateBlocked(ps) && AIWarpRuntime.CanWaitForWarp(server, player, _src, ps);
        return _waiting || Trigger(server, player, now);
    }

    private bool Trigger(World server, Entity player, float now)
    {
        if (AIWarpRuntime.Trigger(server, player, now, _src, _dst, out string why)) return true;
        Finish(SkillStatus.Failed, why);
        return false;
    }

    public override BodyInput Tick(World server, Entity player, float now)
    {
        if (_waiting)
        {
            if (AIGoals.GoalRevision != ObservationGoalRevision)
                return Finish(SkillStatus.Cancelled, "목표 변경");
            var ps = server.EntityManager.GetComponentData<PlayerStateCD>(player);
            if (!AIWarpRuntime.CanWaitForWarp(server, player, _src, ps))
                return Finish(SkillStatus.Cancelled, "워프 대기 조건 상실");
            if (AIWarpRuntime.IsWarpStateBlocked(ps))
                return now - StartTime > 3f ? Finish(SkillStatus.Cancelled, "워프 상태 잠금 대기 초과") : BodyInput.Idle;
            _waiting = false;
            Trigger(server, player, now);
            return BodyInput.Idle;
        }
        var status = AIWarpRuntime.Result(out string why);
        return status == SkillStatus.Running ? BodyInput.Idle : Finish(status, why);
    }

    public override void Cleanup(World server)
    {
        // AIBody ends a downed player's skill before its next Tick.
        if (_waiting && End == SkillEnd.Down) Finish(SkillStatus.Cancelled, Reason);
    }
}

internal sealed class WarpUnlockSkill : TunnelSkill
{
    private readonly int2 _tile;
    private AIWarpWorld.Site _site;
    private float _waitAt = -1f;
    private bool _walking;

    internal WarpUnlockSkill(int2 stand, int2 tile, float tolerance) : base(stand, false, false, "워프 해금")
    {
        Name = "워프 해금"; _tile = tile; Arrive = tolerance;
        AvoidFled = true; AvoidExplosive = true; NoExplosive = true; WalkOnly = AIBrain.DestApproachWalkOnly;
    }

    private bool Near(World server, Entity player)
        => !AIWarpRuntime.BlockedByBoat(server, player)
            && math.distance(AIBody.Pos(server, player).xz, _site.Point.Pos) <= AIWarpRules.UnlockStandRadius;

    public override bool Start(World server, Entity player, float now)
    {
        if (!AIWarpWorld.Find(server, _tile, out _site) || _site.Point.State != WarpStateKind.UnlockReady)
        {
            Finish(SkillStatus.Failed, "워프 해금 대상 변경");
            return false;
        }
        AIPlayerSpikeMod.Log($"WARP-UNLOCK start {_site.Key}");
        _walking = !Near(server, player);
        return !_walking || base.Start(server, player, now);
    }

    public override BodyInput Tick(World server, Entity player, float now)
    {
        if (AIBrain.InCombatNow || AICombatChoices.On) return Finish(SkillStatus.Failed, "전투 개입");
        if (Near(server, player) && _site.LiveAmount(server) >= AIWarpRules.ChargeFull)
        {
            AIWarpWorld.Unlocked(server, _site);
            return Finish(SkillStatus.Done, "워프 지점 해금");
        }
        if (_walking && !Near(server, player))
        {
            var input = base.Tick(server, player, now);
            if (Status != SkillStatus.Done) return input;
            if (!Near(server, player)) return Finish(SkillStatus.Failed, "워프 해금 반경 미진입");
            Status = SkillStatus.Running;
        }
        if (_waitAt < 0) _waitAt = now;
        return now - _waitAt >= 1.5f ? Finish(SkillStatus.Failed, "워프 해금 미확인") : BodyInput.Idle;
    }

    public override void Cleanup(World server)
    {
        if (_walking) base.Cleanup(server);
    }
}
