// AITileBlocker — shared ECS + terrain tile-blocker inspector (frame-cached per player, zero species hardcoding).
using System;
using System.Collections.Generic;
using PugTilemap;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Physics;
using Unity.Transforms;
using UnityEngine;

public static class AITileBlocker
{
    private static readonly Dictionary<Entity, (World world, int frame, float2 mePos, Dictionary<int2, TileBlockerInfo> map)> _frame
        = new Dictionary<Entity, (World, int, float2, Dictionary<int2, TileBlockerInfo>)>();

    private static World _queryWorld;
    private static EntityQuery _entityQuery;

    private static EntityQuery EntityQueryOf(World server)
    {
        if (_queryWorld != server || !_queryWorld.IsCreated || !_queryWorld.EntityManager.IsQueryValid(_entityQuery))
        {
            if (_queryWorld != null && _queryWorld != server && _queryWorld.IsCreated && _queryWorld.EntityManager.IsQueryValid(_entityQuery))
                _entityQuery.Dispose();
            _entityQuery = server.EntityManager.CreateEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<LocalTransform>() },
                Any = new[] { ComponentType.ReadOnly<ObjectDataCD>(), ComponentType.ReadOnly<PlayerGhost>() },
                None = new[] { ComponentType.ReadOnly<TileCD>(), ComponentType.ReadOnly<PickUpItemCD>(), ComponentType.ReadOnly<GroundDecorationCD>() },
            });
            _queryWorld = server;
        }
        return _entityQuery;
    }

    public static void ClearMemory()
    {
        _frame.Clear();
    }

    // Returns a frame-cached map of in-view tiles blocked by entities (movable creatures/players, roots, static objects).
    public static Dictionary<int2, TileBlockerInfo> InspectInView(World server, Entity player)
    {
        if (server == null || !server.IsCreated || player == Entity.Null)
            return new Dictionary<int2, TileBlockerInfo>();

        int frame = Time.frameCount;
        float3 me = AIBody.Pos(server, player);
        if (_frame.TryGetValue(player, out var cached)
            && ReferenceEquals(cached.world, server)
            && cached.frame == frame
            && math.lengthsq(cached.mePos - me.xz) < 1e-4f)
            return cached.map;

        var map = new Dictionary<int2, TileBlockerInfo>();
        bool ok = false;
        try
        {
            var em = server.EntityManager;
            var q = EntityQueryOf(server);
            using (var ents = q.ToEntityArray(Allocator.Temp))
            using (var posArr = q.ToComponentDataArray<LocalTransform>(Allocator.Temp))
            {
                for (int i = 0; i < ents.Length; i++)
                {
                    var e = ents[i];
                    if (e == player || AIObjects.IsDestroyed(em, e)) continue;
                    float3 p = posArr[i].Position;
                    if (!AIVision.CanSee(me, p.xz)) continue;

                    bool isPlayerGhost = em.HasComponent<PlayerGhost>(e);
                    bool isPlantOrGrowing = em.HasComponent<PlantCD>(e) || em.HasComponent<GrowingCD>(e);
                    bool isRoot = em.HasComponent<RootCD>(e);
                    bool hasPhysicsCollider = em.HasComponent<PhysicsCollider>(e) && em.GetComponentData<PhysicsCollider>(e).IsValid;
                    bool hasPhysicsVelocity = em.HasComponent<PhysicsVelocity>(e);
                    bool hasFaction = em.HasComponent<FactionCD>(e);
                    bool isPet = em.HasComponent<PetCD>(e);
                    bool isCritter = em.HasComponent<CritterCD>(e);
                    bool isMovableRole = em.HasComponent<CattleCD>(e)
                        || isPet
                        || em.HasComponent<MountCD>(e)
                        || isCritter
                        || em.HasComponent<EnemyCD>(e);
                    bool isDestructible = em.HasComponent<DestructibleObjectCD>(e);

                    ObjectInfo objInfo = null;
                    string name = isPlayerGhost ? "동료/플레이어" : "";
                    if (em.HasComponent<ObjectDataCD>(e))
                    {
                        var od = em.GetComponentData<ObjectDataCD>(e);
                        objInfo = PugDatabase.GetObjectInfo(od.objectID, od.variation) ?? PugDatabase.GetObjectInfo(od.objectID, 0);
                        if (!isPlayerGhost && od.objectID != ObjectID.None)
                            name = od.objectID.ToString();
                    }
                    bool isPlaceablePrefab = objInfo != null && objInfo.objectType == ObjectType.PlaceablePrefab;

                    var kind = AITileBlockerRules.ClassifyEntity(
                        isPlayerGhost: isPlayerGhost,
                        isPlantOrGrowing: isPlantOrGrowing,
                        isRoot: isRoot,
                        hasPhysicsCollider: hasPhysicsCollider,
                        hasPhysicsVelocity: hasPhysicsVelocity,
                        hasFaction: hasFaction,
                        isMovableRole: isMovableRole,
                        isPlaceablePrefab: isPlaceablePrefab,
                        isDestructible: isDestructible);
                    if (kind == TileBlockerKind.None) continue;

                    bool seederExempt = isPlayerGhost || isCritter || isPet;
                    AIObjects.FootprintOf(em, e, p, objInfo, out int2 baseT, out int2 size);
                    var info = TileBlockerInfo.Of(kind, name, isSeederExempt: seederExempt);
                    int prio = AITileBlockerRules.Priority(kind);
                    for (int x = 0; x < size.x; x++)
                    {
                        for (int y = 0; y < size.y; y++)
                        {
                            var t = baseT + new int2(x, y);
                            if (!map.TryGetValue(t, out var prev) || prio > AITileBlockerRules.Priority(prev.Kind))
                                map[t] = info;
                            else if (prio == AITileBlockerRules.Priority(prev.Kind) && prev.IsSeederExempt && !info.IsSeederExempt)
                                map[t] = info;
                        }
                    }
                }
            }
            ok = true;
        }
        catch (Exception ex)
        {
            AIPlayerSpikeMod.LogError("tile-blocker: InspectInView failed", ex);
        }

        if (ok) _frame[player] = (server, frame, me.xz, map);
        return map;
    }

    // Inspects a single tile for any entity blocker first, then terrain/action preconditions when act is provided.
    public static TileBlockerInfo InspectTile(World server, Entity player, int2 tile, string act = null)
    {
        if (server == null || !server.IsCreated || player == Entity.Null)
            return TileBlockerInfo.None;

        var map = InspectInView(server, player);
        if (map.TryGetValue(tile, out var entInfo) && entInfo.IsBlocked)
            return entInfo;

        if (!string.IsNullOrEmpty(act))
        {
            try
            {
                var tr = new AITileReader(server);
                if (!tr.Ok || !tr.Loaded(tile, out bool bare) || bare)
                    return TileBlockerInfo.None;
                tr.Read(tile, out var cell);
                if (cell.HasWall)
                    return TileBlockerInfo.Of(TileBlockerKind.Terrain, "벽", "벽이 있는 칸");
                if (cell.HasFence)
                    return TileBlockerInfo.Of(TileBlockerKind.Terrain, "울타리", "울타리가 있는 칸");
                if (cell.HasRoot)
                    return TileBlockerInfo.Of(TileBlockerKind.Root, "큰 뿌리", "큰 뿌리가 덮고 있는 칸");
                if (act != "fill" && cell.Top.tileType == TileType.pit)
                    return TileBlockerInfo.Of(TileBlockerKind.Terrain, "구덩이", "구덩이 칸");
                if (act != "fill" && cell.HasWater && !cell.HasBridge)
                    return TileBlockerInfo.Of(TileBlockerKind.Terrain, "물", "물 칸");
                if ((act == "plant" || act == "water" || act == "harvest") && !cell.HasDug)
                    return TileBlockerInfo.Of(TileBlockerKind.Terrain, "미경작 바닥", "괭이로 일구지 않은 땅");
                if (act == "hoe" && cell.HasDug)
                    return TileBlockerInfo.Of(TileBlockerKind.Terrain, "이미 일군 땅", "이미 일군 땅");
            }
            catch (Exception ex)
            {
                AIPlayerSpikeMod.LogError("tile-blocker: InspectTile terrain check failed", ex);
            }
        }

        return TileBlockerInfo.None;
    }

    public static List<int2> FilterTransientBlocked(
        World server,
        Entity player,
        List<int2> targets,
        string act,
        bool useSeeder,
        out List<int2> blockedTiles,
        out string summary)
    {
        if (targets == null || targets.Count == 0)
        {
            blockedTiles = new List<int2>();
            summary = "";
            return targets ?? new List<int2>();
        }
        var map = InspectInView(server, player);
        return AITileBlockerRules.FilterTransientBlocked(
            targets,
            t => map.TryGetValue(t, out var info) ? info : TileBlockerInfo.None,
            act,
            useSeeder,
            out blockedTiles,
            out summary);
    }
}
