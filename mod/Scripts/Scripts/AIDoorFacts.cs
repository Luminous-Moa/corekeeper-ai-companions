using System;
using System.Collections.Generic;
using Pug.Automation;
using PugTilemap;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

public struct DoorFact
{
    public Entity Entity;
    public ObjectID Id;
    public int2 Tile;
    public int Variation;
    public DoorKind Kind;
    public bool IsOpen;
    public bool IsPowered;
    public bool IsActivating;
    public bool IsIndestructible;
    public bool HasAutoTrigger;
    public bool CircuitInspected;
    public int2 TriggerTile;
    public float TriggerRadius;
    public string CircuitNote;
}

// ECS-based door classification, open/closed truth, passage axis, and circuit inspection.
public static class AIDoorFacts
{
    public static bool IsDoorLike(EntityManager em, Entity e) => em.HasComponent<DoorCD>(e) || em.HasComponent<GateCD>(e);

    public static DoorKind ClassifyKind(EntityManager em, Entity e)
    {
        if (em.HasComponent<ActivatedByElectricityStateCD>(e)) return DoorKind.Auto;
        if (em.HasComponent<ChangeVariationTriggerCD>(e)) return DoorKind.Manual;
        return DoorKind.KeyLocked;
    }

    public static bool IsDoorOpen(EntityManager em, Entity e, ObjectDataCD od)
    {
        if (em.HasComponent<ActivatedByElectricityStateCD>(e))
        {
            var st = em.GetComponentData<ActivatedByElectricityStateCD>(e).internalState;
            if (st == ActivatedByElectricityStateCD.State.Activating || st == ActivatedByElectricityStateCD.State.Active) return true;
            return em.HasComponent<SwapColliderCD>(e) && em.GetComponentData<SwapColliderCD>(e).swap;
        }
        if (em.HasComponent<ChangeVariationTriggerCD>(e))
            return AIDoorPass.IsOpen(od.variation);
        if (em.HasComponent<SwapColliderCD>(e) && em.GetComponentData<SwapColliderCD>(e).swap)
            return true;
        if (em.HasComponent<ChangeVariationWhenContainingObjectCD>(e))
        {
            var cv = em.GetComponentData<ChangeVariationWhenContainingObjectCD>(e);
            return AIDoorPass.IsContainingObjectDoorOpen(od.variation, cv.variationToChangeTo, cv.reinstantiateToNewObjectId != ObjectID.None);
        }
        return AIDoorPass.IsOpen(od.variation);
    }

    public static bool IsDoorOpen(EntityManager em, Entity e)
    {
        if (e == Entity.Null || !em.Exists(e) || !em.HasComponent<ObjectDataCD>(e)) return false;
        return IsDoorOpen(em, e, em.GetComponentData<ObjectDataCD>(e));
    }

    public static bool IsDoorActivating(EntityManager em, Entity e)
    {
        if (!em.HasComponent<ActivatedByElectricityStateCD>(e)) return false;
        var st = em.GetComponentData<ActivatedByElectricityStateCD>(e).internalState;
        if (st == ActivatedByElectricityStateCD.State.Activating) return true;
        return st == ActivatedByElectricityStateCD.State.Initializing
            && em.HasComponent<StateInfoCD>(e)
            && em.GetComponentData<StateInfoCD>(e).currentState == StateID.ActivatedByElectricity;
    }

    public static void ApplyAutoState(DoorPassState st, in DoorFact df)
    {
        if (st == null) return;
        st.AutoPowered = df.IsPowered;
        st.AutoActivating = df.IsActivating;
        if (df.CircuitInspected || df.HasAutoTrigger)
        {
            st.HasAutoTrigger = df.HasAutoTrigger;
            st.TriggerX = df.TriggerTile.x;
            st.TriggerY = df.TriggerTile.y;
            st.TriggerRadius = df.TriggerRadius;
        }
    }

    public static bool IsDoorPowered(EntityManager em, Entity e)
        => em.HasComponent<ElectricityCD>(e) && em.GetComponentData<ElectricityCD>(e).hasEnoughElectricityToPowerStuff;

    public static bool PassageEastWest(DoorKind kind, int variation)
        => AIDoorPass.PassageEastWest(kind, variation);

    public static bool PassageEastWest(EntityManager em, Entity e, ObjectDataCD od)
        => AIDoorPass.PassageEastWest(ClassifyKind(em, e), od.variation);

    public static bool IsPassableDoor(in DoorFact d)
    {
        if (d.IsOpen) return true;
        if (d.Kind == DoorKind.Manual) return true;
        if (d.Kind == DoorKind.Auto && (d.IsActivating || d.IsPowered || d.HasAutoTrigger)) return true;
        return false;
    }

    public static DoorFact ReadFact(EntityManager em, Entity e, int2 tile, ObjectDataCD od)
    {
        var kind = ClassifyKind(em, e);
        return new DoorFact
        {
            Entity = e,
            Id = od.objectID,
            Tile = tile,
            Variation = od.variation,
            Kind = kind,
            IsOpen = IsDoorOpen(em, e, od),
            IsPowered = IsDoorPowered(em, e),
            IsActivating = IsDoorActivating(em, e),
            IsIndestructible = em.HasComponent<IndestructibleCD>(e) && em.IsComponentEnabled<IndestructibleCD>(e),
            CircuitNote = "",
        };
    }

    // Legacy shape preserved for callers outside door passability (tile -> entity, item, raw variation).
    public static Dictionary<int2, (Entity e, ObjectID id, int variation)> InWindowLastByTile(World server, int2 center, int radius)
    {
        var res = new Dictionary<int2, (Entity, ObjectID, int)>();
        var em = server.EntityManager;
        foreach (var ct in new[] { ComponentType.ReadOnly<DoorCD>(), ComponentType.ReadOnly<GateCD>() })
            using (var q = em.CreateEntityQuery(ct, ComponentType.ReadOnly<ObjectDataCD>(), ComponentType.ReadOnly<LocalTransform>()))
            using (var ents = q.ToEntityArray(Allocator.Temp))
                foreach (var e in ents)
                {
                    int2 t = AIBody.TileOf(em.GetComponentData<LocalTransform>(e).Position);
                    if (math.abs(t.x - center.x) > radius || math.abs(t.y - center.y) > radius) continue;
                    var od = em.GetComponentData<ObjectDataCD>(e);
                    res[t] = (e, od.objectID, od.variation);
                }
        return res;
    }

    // Full ECS door facts per tile within Chebyshev radius (last entity per tile), filtered by viewer sight when provided.
    public static Dictionary<int2, DoorFact> InWindowFactsLastByTile(World server, int2 center, int radius)
        => InWindowFactsLastByTile(server, center, radius, null);

    public static Dictionary<int2, DoorFact> InWindowFactsLastByTile(World server, int2 center, int radius, float3? viewerPos)
    {
        var res = new Dictionary<int2, DoorFact>();
        var em = server.EntityManager;
        foreach (var ct in new[] { ComponentType.ReadOnly<DoorCD>(), ComponentType.ReadOnly<GateCD>() })
            using (var q = em.CreateEntityQuery(ct, ComponentType.ReadOnly<ObjectDataCD>(), ComponentType.ReadOnly<LocalTransform>()))
            using (var ents = q.ToEntityArray(Allocator.Temp))
                foreach (var e in ents)
                {
                    int2 t = AIBody.TileOf(em.GetComponentData<LocalTransform>(e).Position);
                    if (math.abs(t.x - center.x) > radius || math.abs(t.y - center.y) > radius) continue;
                    if (viewerPos.HasValue && !AIVision.CanSee(viewerPos.Value, (float2)t)) continue;
                    var od = em.GetComponentData<ObjectDataCD>(e);
                    res[t] = ReadFact(em, e, t, od);
                }
        return res;
    }

    public static DoorFact? FirstAt(World server, int2 tile) => FirstAt(server, tile, false, null, null, default);

    public static DoorFact? FirstAt(World server, int2 tile, bool withCircuit, int2? reachFrom = null, float3? viewerPos = null, Entity player = default)
    {
        var em = server.EntityManager;
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<ObjectDataCD>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
            foreach (var e in ents)
            {
                if (!IsDoorLike(em, e)) continue;
                float3 p = em.GetComponentData<LocalTransform>(e).Position;
                if (!math.all(AIBody.TileOf(p) == tile)) continue;
                var od = em.GetComponentData<ObjectDataCD>(e);
                if (withCircuit && viewerPos.HasValue && !AIVision.CanSee(viewerPos.Value, (float2)tile))
                {
                    return new DoorFact
                    {
                        Entity = e,
                        Id = od.objectID,
                        Tile = tile,
                        Variation = od.variation,
                        Kind = ClassifyKind(em, e),
                        IsOpen = false,
                        IsPowered = false,
                        IsActivating = false,
                        IsIndestructible = false,
                        CircuitInspected = true,
                        CircuitNote = "시야 밖이라 상태·회로 미확인",
                    };
                }
                var fact = ReadFact(em, e, tile, od);
                if (withCircuit) InspectCircuit(server, ref fact, reachFrom, viewerPos, player);
                return fact;
            }
        return null;
    }

    public static HashSet<int2> OpenTilesExcept(World server, int2 center, int radius, Func<int2, bool> excluded)
    {
        var openDoors = new HashSet<int2>();
        var em = server.EntityManager;
        using (var dq = em.CreateEntityQuery(ComponentType.ReadOnly<ObjectDataCD>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var dents = dq.ToEntityArray(Allocator.Temp))
            foreach (var e in dents)
            {
                if (!IsDoorLike(em, e)) continue;
                int2 dt = AIBody.TileOf(em.GetComponentData<LocalTransform>(e).Position);
                if (math.abs(dt.x - center.x) > radius || math.abs(dt.y - center.y) > radius || excluded(dt)) continue;
                var od = em.GetComponentData<ObjectDataCD>(e);
                if (IsDoorOpen(em, e, od)) openDoors.Add(dt);
            }
        return openDoors;
    }

    private delegate bool TileWalkCheck(int2 tile, out bool hitObjBlock);

    // Traverses connected circuit tiles/entities in view (up to ElectricityMaxSpreadLength) to locate proximity auto triggers
    // and collect factual circuit clues without peeking unobserved tiles or operating any switch.
    public static void InspectCircuit(World server, ref DoorFact fact, int2? reachFrom = null, float3? viewerPos = null, Entity player = default)
    {
        fact.CircuitInspected = true;
        bool InView(int2 tile) => !viewerPos.HasValue || AIVision.CanSee(viewerPos.Value, (float2)tile);
        if (!InView(fact.Tile))
        {
            fact.CircuitNote = "시야 밖이라 상태·회로 미확인";
            return;
        }
        if (fact.Kind == DoorKind.KeyLocked)
        {
            fact.CircuitNote = fact.IsIndestructible ? "열쇠·장치 잠금, 보호 구역" : "열쇠·장치 잠금";
            return;
        }
        if (fact.Kind != DoorKind.Auto)
        {
            if (fact.IsIndestructible) fact.CircuitNote = "보호 구역";
            return;
        }
        try
        {
            var em = server.EntityManager;
            int maxDist = ElectricityCD.ElectricityMaxSpreadLength;
            var elecByTile = new Dictionary<int2, List<Entity>>();
            using (var eq = em.CreateEntityQuery(
                ComponentType.ReadOnly<ElectricityCD>(),
                ComponentType.ReadOnly<ObjectDataCD>(),
                ComponentType.ReadOnly<LocalTransform>()))
            using (var ents = eq.ToEntityArray(Allocator.Temp))
            {
                for (int i = 0; i < ents.Length; i++)
                {
                    var e = ents[i];
                    if (em.HasComponent<EntityDestroyedCD>(e) && em.IsComponentEnabled<EntityDestroyedCD>(e)) continue;
                    int2 t = AIBody.TileOf(em.GetComponentData<LocalTransform>(e).Position);
                    if (math.abs(t.x - fact.Tile.x) > maxDist || math.abs(t.y - fact.Tile.y) > maxDist) continue;
                    if (!InView(t)) continue;
                    if (!elecByTile.TryGetValue(t, out var list)) elecByTile[t] = list = new List<Entity>(1);
                    list.Add(e);
                }
            }

            var connByTile = new Dictionary<int2, ElectricityConnectionCD>();
            using (var cq = em.CreateEntityQuery(ComponentType.ReadOnly<ElectricityConnectionCD>()))
            using (var cents = cq.ToEntityArray(Allocator.Temp))
            {
                for (int i = 0; i < cents.Length; i++)
                {
                    var e = cents[i];
                    if (em.HasComponent<EntityDestroyedCD>(e) && em.IsComponentEnabled<EntityDestroyedCD>(e)) continue;
                    var conn = em.GetComponentData<ElectricityConnectionCD>(e);
                    if (math.abs(conn.position.x - fact.Tile.x) > maxDist || math.abs(conn.position.y - fact.Tile.y) > maxDist) continue;
                    if (!InView(conn.position)) continue;
                    if (!connByTile.TryGetValue(conn.position, out var prev) || (conn.prioritize && !prev.prioritize))
                        connByTile[conn.position] = conn;
                }
            }

            var pseudoCircuits = new HashSet<int2>();
            using (var pq = em.CreateEntityQuery(ComponentType.ReadOnly<PseudoTileCD>(), ComponentType.ReadOnly<LocalTransform>()))
            using (var pents = pq.ToEntityArray(Allocator.Temp))
            {
                for (int i = 0; i < pents.Length; i++)
                {
                    var e = pents[i];
                    if (em.HasComponent<EntityDestroyedCD>(e) && em.IsComponentEnabled<EntityDestroyedCD>(e)) continue;
                    int2 t = AIBody.TileOf(em.GetComponentData<LocalTransform>(e).Position);
                    if (math.abs(t.x - fact.Tile.x) > maxDist || math.abs(t.y - fact.Tile.y) > maxDist) continue;
                    if (!InView(t)) continue;
                    if (em.GetComponentData<PseudoTileCD>(e).tileType != TileType.circuitPlate) continue;
                    pseudoCircuits.Add(t);
                }
            }

            var tr = new AITileReader(server);
            var layerBuf = new List<TileCD>(8);
            var visited = new HashSet<int2> { fact.Tile };
            var queue = new Queue<(int2 t, int d)>();
            queue.Enqueue((fact.Tile, 0));

            bool hasReachTrig = false;
            int2 bestTrigTile = default;
            float bestTrigRadius = 0f;
            float bestTrigScore = float.MaxValue;

            bool hasUnreachTrig = false;
            int2 unreachTrigTile = default;
            bool trigBlockedByObj = false;

            bool hasSwitch = false;
            int2 switchTile = default;
            bool switchOff = false;
            int switchDist = int.MaxValue;

            bool hasSource = false;
            int2 sourceTile = default;

            bool circuitStoppedAtViewEdge = false;

            HashSet<int2> blockedInView = null;
            if (player != Entity.Null)
            {
                try { blockedInView = AIObjects.BlockedInView(server, player, out _); }
                catch { blockedInView = null; }
            }
            var shut = new HashSet<int2> { fact.Tile };
            var openDoors = new HashSet<int2>();
            var nearDoors = InWindowFactsLastByTile(server, fact.Tile, 16, viewerPos);
            foreach (var kv in nearDoors)
            {
                if (!kv.Value.IsOpen) shut.Add(kv.Key);
                else openDoors.Add(kv.Key);
            }
            bool CanWalk(int2 tile, out bool hitObjBlock)
            {
                hitObjBlock = false;
                if (shut.Contains(tile)) return false;
                bool inView = InView(tile);
                bool liveWalk = inView && tr.Walkable(tile);
                bool liveObjBlocked = inView && blockedInView != null && blockedInView.Contains(tile)
                    && !openDoors.Contains(tile)
                    && (!reachFrom.HasValue || !math.all(tile == reachFrom.Value));
                if (inView && liveWalk && liveObjBlocked) hitObjBlock = true;
                bool obsWalk = !inView && AITravel.KnownWalkable(tile);
                return AIDoorPass.CanWalkTriggerReachTile(inView, liveWalk, liveObjBlocked, obsWalk);
            }

            HashSet<int2> reachSet = null;
            List<int2> approachTiles = null;
            bool floodUncertain = false;
            if (reachFrom.HasValue)
            {
                reachSet = LocalReachWithoutDoor(reachFrom.Value, fact.Tile, viewerPos, InView, CanWalk, shut, out floodUncertain);
                approachTiles = CollectApproachTiles(CanWalk, fact.Tile, reachFrom.Value, reachSet);
            }

            // Direction order matches Pug.Automation.ElectricityDirection: East(0), North(1), South(2), West(3); opposite is 3 - k.
            int2[] dirs = { new int2(1, 0), new int2(0, 1), new int2(0, -1), new int2(-1, 0) };
            while (queue.Count > 0)
            {
                var cur = queue.Dequeue();
                bool curBlockedByEntity = false;
                if (elecByTile.TryGetValue(cur.t, out var list))
                {
                    for (int i = 0; i < list.Count; i++)
                    {
                        var e = list[i];
                        if (e == fact.Entity) continue;
                        var elec = em.GetComponentData<ElectricityCD>(e);
                        var od = em.GetComponentData<ObjectDataCD>(e);
                        if (IsEntityBlockingElectricity(in elec, in od))
                            curBlockedByEntity = true;

                        if (em.HasComponent<ChangeVariationWhenObjectNearbyCD>(e))
                        {
                            var nb = em.GetComponentData<ChangeVariationWhenObjectNearbyCD>(e);
                            if (nb.objectID == ObjectID.None && !nb.ignorePlayerFaction)
                            {
                                float3 rawPos = em.GetComponentData<LocalTransform>(e).Position + nb.offset;
                                int2 rawTile = AIBody.TileOf(rawPos);
                                float rad = math.max(0.50f, nb.radius);
                                if (TryPickTriggerStand(CanWalk, rawPos.xz, rawTile, rad, fact.Tile, reachSet, approachTiles, out int2 standTile, out bool thisTrigObjBlocked))
                                {
                                    float score = math.distance((float2)standTile, (float2)fact.Tile);
                                    if (score < bestTrigScore)
                                    {
                                        hasReachTrig = true;
                                        bestTrigScore = score;
                                        bestTrigTile = standTile;
                                        bestTrigRadius = math.all(standTile == rawTile)
                                            ? rad
                                            : math.clamp(rad - math.distance((float2)standTile, rawPos.xz), 0.40f, 0.65f);
                                    }
                                }
                                else
                                {
                                    if (!hasUnreachTrig)
                                    {
                                        hasUnreachTrig = true;
                                        unreachTrigTile = rawTile;
                                    }
                                    if (thisTrigObjBlocked) trigBlockedByObj = true;
                                }
                            }
                        }

                        if (!IsDoorLike(em, e) && em.HasComponent<ChangeVariationTriggerCD>(e)
                            && (elec.blocksElectricity || elec.blocksElectricityOnSpecificVariation || elec.sourceEnergy > 0))
                        {
                            bool isOff = elec.blocksElectricityOnSpecificVariation
                                ? od.variation == elec.blocksElectricityOnSpecificVariationValue
                                : elec.sourceEnergy > 0 ? od.variation == 0 : elec.blocksElectricity;
                            if (cur.d < switchDist)
                            {
                                hasSwitch = true;
                                switchDist = cur.d;
                                switchTile = cur.t;
                                switchOff = isOff;
                            }
                        }

                        if (!IsDoorLike(em, e) && elec.sourceEnergy > 0 && !elec.blocksElectricityOnSpecificVariation
                            && !em.HasComponent<ChangeVariationTriggerCD>(e))
                        {
                            if (!hasSource) { hasSource = true; sourceTile = cur.t; }
                        }
                    }
                }

                if (cur.d >= maxDist) continue;
                bool hasCurConn = connByTile.TryGetValue(cur.t, out var curConn);
                if (cur.d > 0 && ((hasCurConn && curConn.mode == CircuitConnectionMode.None) || curBlockedByEntity))
                    continue;
                for (int k = 0; k < 4; k++)
                {
                    int revDir = 3 - k;
                    if (cur.d > 0 && hasCurConn && curConn.direction != ElectricityDirectionMask.All
                        && curConn.direction == (ElectricityDirectionMask)(1 << k))
                        continue;
                    int2 nt = cur.t + dirs[k];
                    if (!InView(nt))
                    {
                        circuitStoppedAtViewEdge = true;
                        continue;
                    }
                    if (visited.Contains(nt)) continue;
                    bool hasNtConn = connByTile.TryGetValue(nt, out var ntConn);
                    if (hasNtConn && ntConn.direction != ElectricityDirectionMask.All
                        && ((uint)ntConn.direction & (1u << revDir)) == 0)
                        continue;
                    if (!hasNtConn && !elecByTile.ContainsKey(nt) && !pseudoCircuits.Contains(nt) && !HasCircuitPlate(tr, nt, layerBuf))
                        continue;
                    visited.Add(nt);
                    queue.Enqueue((nt, cur.d + 1));
                }
            }

            if (hasReachTrig)
            {
                fact.HasAutoTrigger = true;
                fact.TriggerTile = bestTrigTile;
                fact.TriggerRadius = bestTrigRadius;
            }

            bool unreachUncertain = floodUncertain || trigBlockedByObj || (blockedInView != null && blockedInView.Contains(unreachTrigTile));
            fact.CircuitNote = AIDoorPass.FormatAutoCircuitNote(
                fact.IsPowered, fact.IsIndestructible,
                hasReachTrig, bestTrigTile.x, bestTrigTile.y,
                hasUnreachTrig, unreachTrigTile.x, unreachTrigTile.y, unreachUncertain,
                hasSwitch, switchTile.x, switchTile.y, switchOff,
                hasSource, sourceTile.x, sourceTile.y,
                circuitStoppedAtViewEdge);
        }
        catch (Exception e)
        {
            AIPlayerSpikeMod.LogError("door facts: circuit inspection failed", e);
            fact.CircuitNote = fact.IsPowered ? "전원 켜짐" : "전원 꺼짐";
            if (fact.IsIndestructible) fact.CircuitNote += ", 보호 구역";
        }
    }

    private static bool HasCircuitPlate(AITileReader tr, int2 tile, List<TileCD> buf)
    {
        buf.Clear();
        tr.Read(tile, out _, buf);
        for (int i = 0; i < buf.Count; i++)
            if (buf[i].tileType == TileType.circuitPlate) return true;
        return false;
    }

    private static HashSet<int2> LocalReachWithoutDoor(
        int2 from, int2 doorTile, float3? viewerPos, Func<int2, bool> inView, TileWalkCheck canWalk, HashSet<int2> shut, out bool floodUncertain)
    {
        int minX = math.min(from.x, doorTile.x) - 8;
        int maxX = math.max(from.x, doorTile.x) + 8;
        int minY = math.min(from.y, doorTile.y) - 8;
        int maxY = math.max(from.y, doorTile.y) + 8;
        if (viewerPos.HasValue)
        {
            var vr = AIVision.ViewRect(viewerPos.Value);
            minX = math.min(minX, vr.X0);
            maxX = math.max(maxX, vr.X1);
            minY = math.min(minY, vr.Y0);
            maxY = math.max(maxY, vr.Y1);
        }

        floodUncertain = false;
        var reached = new HashSet<int2>();
        var q = new Queue<int2>();
        if (!shut.Contains(from)) { reached.Add(from); q.Enqueue(from); }
        int2[] dirs = { new int2(1, 0), new int2(-1, 0), new int2(0, 1), new int2(0, -1) };
        int limit = 900;
        while (q.Count > 0 && reached.Count < limit)
        {
            var cur = q.Dequeue();
            for (int i = 0; i < 4; i++)
            {
                int2 nt = cur + dirs[i];
                if (nt.x < minX || nt.x > maxX || nt.y < minY || nt.y > maxY) continue;
                if (reached.Contains(nt) || shut.Contains(nt)) continue;
                if (!canWalk(nt, out bool hitObj))
                {
                    if (hitObj || (!inView(nt) && !AITravel.Known(nt))) floodUncertain = true;
                    continue;
                }
                reached.Add(nt);
                q.Enqueue(nt);
            }
        }
        if (reached.Count >= limit) floodUncertain = true;
        return reached;
    }

    private static bool IsEntityBlockingElectricity(in ElectricityCD elec, in ObjectDataCD od)
        => elec.blocksElectricity
           || (elec.blocksElectricityOnSpecificVariation && od.variation == elec.blocksElectricityOnSpecificVariationValue);

    private static List<int2> CollectApproachTiles(TileWalkCheck canWalk, int2 doorTile, int2 reachFrom, HashSet<int2> reachSet)
    {
        var list = new List<int2>(4);
        int2[] card = { new int2(1, 0), new int2(-1, 0), new int2(0, 1), new int2(0, -1) };
        for (int i = 0; i < card.Length; i++)
        {
            int2 n = doorTile + card[i];
            if (canWalk(n, out _) && (reachSet == null || reachSet.Contains(n)))
                list.Add(n);
        }
        if (math.distance((float2)reachFrom, (float2)doorTile) <= 2.2f && !math.all(reachFrom == doorTile) && canWalk(reachFrom, out _) && !list.Contains(reachFrom))
            list.Add(reachFrom);
        return list;
    }

    private static bool LineWalkable(TileWalkCheck canWalk, int2 from, int2 to, int2 doorTile, HashSet<int2> reachSet, out bool hitObjBlock)
    {
        hitObjBlock = false;
        if (math.all(from == to)) return true;
        float dist = math.distance((float2)from, (float2)to);
        int steps = math.max(1, (int)math.ceil(dist / 0.25f));
        for (int i = 1; i <= steps; i++)
        {
            float t = i / (float)steps;
            int2 c = new int2((int)math.round(math.lerp(from.x, to.x, t)), (int)math.round(math.lerp(from.y, to.y, t)));
            if (math.all(c == doorTile)) return false;
            if (!canWalk(c, out bool stepObj))
            {
                if (stepObj) hitObjBlock = true;
                return false;
            }
            if (reachSet != null && !reachSet.Contains(c)) return false;
        }
        return true;
    }

    private static bool TryPickTriggerStand(
        TileWalkCheck canWalk, float2 rawPosXZ, int2 rawTile, float radius, int2 doorTile, HashSet<int2> reachSet, List<int2> approachTiles, out int2 standTile, out bool trigBlockedByObj)
    {
        standTile = rawTile;
        trigBlockedByObj = false;
        bool anyObjBlock = false;
        bool DirectReachable(int2 u)
        {
            if (math.all(u == doorTile)) return false;
            if (!canWalk(u, out bool tileObj))
            {
                if (tileObj) anyObjBlock = true;
                return false;
            }
            if (reachSet != null && !reachSet.Contains(u)) return false;
            if (approachTiles != null)
            {
                if (approachTiles.Count == 0) return false;
                for (int i = 0; i < approachTiles.Count; i++)
                {
                    if (LineWalkable(canWalk, approachTiles[i], u, doorTile, reachSet, out bool lineObj)) return true;
                    if (lineObj) anyObjBlock = true;
                }
                return false;
            }
            return true;
        }
        if (math.distance((float2)rawTile, rawPosXZ) <= math.max(0.50f, radius - 0.15f) && DirectReachable(rawTile)) return true;
        if (radius <= 0.7f) { trigBlockedByObj = anyObjBlock; return false; }
        int r = (int)math.floor(math.min(4f, radius - 0.15f));
        float best = float.MaxValue;
        bool found = false;
        for (int dx = -r; dx <= r; dx++)
            for (int dy = -r; dy <= r; dy++)
            {
                int2 u = rawTile + new int2(dx, dy);
                if (math.distance((float2)u, rawPosXZ) > radius - 0.15f) continue;
                if (!DirectReachable(u)) continue;
                float dDoor = math.distance((float2)u, (float2)doorTile);
                if (dDoor < best) { best = dDoor; standTile = u; found = true; }
            }
        trigBlockedByObj = !found && anyObjBlock;
        return found;
    }
}
