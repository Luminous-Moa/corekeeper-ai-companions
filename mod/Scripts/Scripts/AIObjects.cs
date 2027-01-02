// AIObjects — extracted from the existing implementation; behavior and state ownership are unchanged.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using PugTilemap;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;

// --------------------------------------------------------------------------------------------- objects as obstacles

// Tiles covered by placed/natural objects that have a physics collider (what a player bumps into: the core, wires,
// plants, workbenches), from the object's tile footprint in the game data (prefabTileSize / prefabCornerOffset).
// Only objects in the AI's view (AIVision) are used. Excludes players, creatures, dropped items and tile entities.
public static class AIObjects
{
    // "Under the AI" (2026-11-04 막힘-멈춤-정리, U.tunnel-objects): an object counted as passable because the AI stands
    // on it must have the AI's centre well inside its footprint. The old test used the AI's rounded tile: an AI pressed
    // against a small object (its centre 0.05 inside the object's tile, e.g. (-62.00,67.55) against an object on
    // (-62,68)) "stood on" it, so the whole object was dropped from the blocked tiles, the tile A* planned straight
    // through it and the walk stuck three times on the same spot, over and over (memory test t=957-1226: (-63,55.55),
    // (-62,67.55), (-61,52.45), every SEND there said "1 under the AI"; the game's own path search said "no path"
    // because the AI's start was inside the object's tile).
    private const float UnderMargin = 0.35f;
    private static readonly Dictionary<Entity, (int frame, int2 me, float2 mePos, HashSet<int2> set, string note)> _frame = new Dictionary<Entity, (int, int2, float2, HashSet<int2>, string)>();
    private static readonly Dictionary<Entity, (int frame, int2 me, HashSet<int2> set)> _staticFrame = new Dictionary<Entity, (int, int2, HashSet<int2>)>();
    private static readonly Dictionary<Entity, (int frame, int2 me, HashSet<int2> set)> _occFrame = new Dictionary<Entity, (int, int2, HashSet<int2>)>();

    internal static bool IsDestroyed(EntityManager em, Entity e)
        => em.HasComponent<EntityDestroyedCD>(e) && em.IsComponentEnabled<EntityDestroyedCD>(e);

    // A thing of the game that is there with its components: a networked one taken out of the world still Exists for a while, with nothing
    // but the network's cleanup mark on it, and reading a component of it throws.
    internal static bool IsThere(EntityManager em, Entity e) => em.Exists(e) && em.HasComponent<ObjectDataCD>(e);

    // Identifies living, non-destroyed EnemyCD entities that cannot move on their own.
    internal static bool IsImmobileEnemy(EntityManager em, Entity e)
    {
        if (!em.HasComponent<EnemyCD>(e)) return false;
        bool destroyed = IsDestroyed(em, e);
        bool hasHealth = em.HasComponent<HealthCD>(e);
        int health = hasHealth ? em.GetComponentData<HealthCD>(e).health : 0;
        bool hasSpeed = em.HasComponent<MovementSpeedCD>(e);
        float originalSpeed = hasSpeed ? em.GetComponentData<MovementSpeedCD>(e).originalSpeed : 0f;
        bool hasAltMovement = em.HasComponent<BossCD>(e)
            || em.HasComponent<SlimeBossJumpStateCD>(e)
            || em.HasComponent<JumpAttackStateCD>(e)
            || em.HasComponent<ChargeAttackStateCD>(e)
            || em.HasComponent<SnakeMovementStateCD>(e)
            || em.HasComponent<TeleportStateCD>(e)
            || em.HasComponent<ChaseStateCD>(e)
            || em.HasComponent<RandomWalkStateCD>(e)
            || em.HasComponent<RoamingStateCD>(e);
        return AIWalkStepRules.IsImmobileEnemy(true, destroyed, hasHealth, health, hasSpeed, originalSpeed, hasAltMovement);
    }

    // Computes an object's tile footprint origin and size with DirectionCD rotation applied.
    internal static void FootprintOf(EntityManager em, Entity e, float3 pos, ObjectInfo info, out int2 baseT, out int2 size)
    {
        size = info != null ? new int2(math.max(1, info.prefabTileSize.x), math.max(1, info.prefabTileSize.y)) : new int2(1, 1);
        int2 corner = info != null ? new int2(info.prefabCornerOffset.x, info.prefabCornerOffset.y) : int2.zero;
        if (em.HasComponent<DirectionCD>(e))
        {
            em.GetComponentData<DirectionCD>(e).GetPrefabOffsetAndTileSize(corner, size, out corner, out size);
            size = new int2(math.max(1, size.x), math.max(1, size.y));
        }
        baseT = AIBody.TileOf(pos) + corner;
    }

    // A living player, mobile enemy, or cattle body within ~1 tile of t (excludes destroyed, dead, and immobile EnemyCD entities).
    public static bool BodyNear(World server, Entity player, int2 t)
    {
        var em = server.EntityManager;
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<LocalTransform>(), ComponentType.ReadOnly<HealthCD>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
        {
            foreach (var e in ents)
            {
                if (e == player || IsDestroyed(em, e)) continue;
                bool isPlayer = em.HasComponent<PlayerGhost>(e);
                bool isEnemy = !isPlayer && em.HasComponent<EnemyCD>(e);
                bool isCattle = !isPlayer && !isEnemy && em.HasComponent<CattleCD>(e);
                if (!isPlayer && !isEnemy && !isCattle) continue;
                if (em.GetComponentData<HealthCD>(e).health <= 0) continue;
                if (isEnemy && IsImmobileEnemy(em, e)) continue;
                if (math.distance(em.GetComponentData<LocalTransform>(e).Position.xz, (float2)t) <= 1.2f) return true;
            }
        }
        return false;
    }

    // A living player or mobile blocking creature body actually occupying tile t.
    public static bool BodyAtTile(World server, Entity player, int2 t)
    {
        var em = server.EntityManager;
        List<AICritterWalk.Leaf> playerLeaves = null;
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<LocalTransform>(), ComponentType.ReadOnly<HealthCD>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
        {
            foreach (var e in ents)
            {
                if (e == player || IsDestroyed(em, e)) continue;
                bool isPlayer = em.HasComponent<PlayerGhost>(e);
                bool isEnemy = !isPlayer && em.HasComponent<EnemyCD>(e);
                if (!isPlayer && !isEnemy) continue;
                if (em.GetComponentData<HealthCD>(e).health <= 0) continue;
                if (isEnemy && IsImmobileEnemy(em, e)) continue;
                float3 p = em.GetComponentData<LocalTransform>(e).Position;
                if (!math.all(AIBody.TileOf(p) == t) && math.distance(p.xz, (float2)t) > 0.65f) continue;
                if (isEnemy && em.HasComponent<Unity.Physics.PhysicsCollider>(e) && em.HasComponent<ObjectDataCD>(e))
                {
                    if (playerLeaves == null) playerLeaves = Leaves(em, player);
                    if (!ObjectBlocksPlayer(em, playerLeaves, e, em.GetComponentData<ObjectDataCD>(e))) continue;
                }
                return true;
            }
        }
        return false;
    }

    // combat stage 2 review F2: what blocks a tile of the last BlockedInView of this character (the object id, for the
    // charge prediction sentence); null when it is not an object tile of that result.
    private static readonly Dictionary<Entity, Dictionary<int2, ObjectID>> _what = new Dictionary<Entity, Dictionary<int2, ObjectID>>();
    public static bool ObjectAt(Entity player, int2 t, out ObjectID id) { id = ObjectID.None; return _what.TryGetValue(player, out var m) && m.TryGetValue(t, out id); }
    // Tiles held only by critters (CritterCD: fireflies and the like, they move and fly; R3 live run: a YellowFirefly tile in
    // front of the brute made the charge prediction stop after 0.6 tiles). The charge prediction leaves them out. critterpass
    // (2026-11-26, Core/AICritterWalk): a critter whose body does not collide with the player's is not in the blocked tiles at all
    // (CritterOpen, per kind from the colliders' leaf filters); a critter that collides still is. Both stay named here.
    private static readonly Dictionary<Entity, HashSet<int2>> _critterOnly = new Dictionary<Entity, HashSet<int2>>();
    public static bool CritterOnly(Entity player, int2 t) => _critterOnly.TryGetValue(player, out var s) && s.Contains(t);
    // walkfix B (조사 B: what blocks a walk newly is not in the log): what holds tile t for this character's walk — in blocked (its last
    // BlockedInView) the object's id (critter: CritterCD only); else the travel map's state of it. Log words only
    public static string BlockWhat(Entity player, int2 t, HashSet<int2> blocked)
    {
        if (blocked != null && blocked.Contains(t))
            return ObjectAt(player, t, out var id) ? $"object {id}{(CritterOnly(player, t) ? " (critter)" : "")}" : "an object (id not read)";
        byte m = AITravel.MapState(t);
        return $"no object in view; travel map {(m == AITravel.MapBlocked ? "blocked" : m == AITravel.MapWalk ? "walkable" : "unknown")}";
    }
    // 재실측 N-b: large objects seen before, per character (AIBaseGuard.BigObjectMemory): their tiles stay closed for the
    // reach map while out of view
    private static readonly Dictionary<Entity, BigObjectMemory> _bigSeen = new Dictionary<Entity, BigObjectMemory>();
    public static BigObjectMemory BigSeen(Entity player) { if (!_bigSeen.TryGetValue(player, out var m)) _bigSeen[player] = m = new BigObjectMemory(); return m; }
    private static long EntKey(Entity e) => ((long)e.Index << 32) | (uint)e.Version;
    // 검수 F5: another world (AIMemory.Ensure): the large objects and per-frame results of the last one go
    // (the keys are entities, which a new world numbers again)
    public static void ClearMemory() { _bigSeen.Clear(); _frame.Clear(); _staticFrame.Clear(); _occFrame.Clear(); _what.Clear(); _critterOnly.Clear(); _objBlocksKind.Clear(); _craftable = null; CraftableComplete = false; AITileBlocker.ClearMemory(); }

    // 폭발 벽 2차 C1 (detonate2-design 4-2): every object id someone can make — the hand recipes and the recipe list of every
    // station prefab in the game data (all ObjectIDs, like AISmelt.Catalog). Built once per world (ClearMemory).
    private static HashSet<ObjectID> _craftable;
    // 기지 설계 review-b8b 확인 3 (HEAD): false when building the catalogue threw (the list kept is a part only). The base design then
    // takes the catalogue as not read (CraftableCatalog -1: every object unknown, no dig facts); S2 and the blast judge keep the part.
    public static bool CraftableComplete { get; private set; }
    public static HashSet<ObjectID> Craftable(World server, Entity player)
    {
        if (_craftable != null) return _craftable;
        var res = new HashSet<ObjectID>();
        CraftableComplete = true;
        try
        {
            foreach (var id in AICraft.HandRecipes(server, player)) res.Add(id);
            var em = server.EntityManager;
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<PugDatabase.DatabaseBankCD>()))
            {
                if (q.CalculateEntityCount() == 1)
                {
                    var bank = q.GetSingleton<PugDatabase.DatabaseBankCD>().databaseBankBlob;
                    foreach (ObjectID id in Enum.GetValues(typeof(ObjectID)))
                    {
                        if (id == ObjectID.None) continue;
                        Entity p = PugDatabase.GetPrimaryPrefabEntity(id, bank, 0);
                        if (p == Entity.Null || !em.HasBuffer<CanCraftObjectsBuffer>(p)) continue;
                        var b = em.GetBuffer<CanCraftObjectsBuffer>(p, true);
                        for (int i = 0; i < b.Length; i++) if (b[i].objectID != ObjectID.None) res.Add(b[i].objectID);
                    }
                }
                else CraftableComplete = false;   // review-b9 좋음 14 (HEAD): no database bank (or more than one) — the hand recipes only, a part
            }
        }
        catch (Exception e) { CraftableComplete = false; AIPlayerSpikeMod.LogError("objects: craftable catalog failed (kept what was read)", e); }
        _craftable = res;
        AIPlayerSpikeMod.Log($"OBJECTS: craftable catalog {res.Count} ids (hand recipes + every station prefab's recipe list){(CraftableComplete ? "" : " — a part only")}");
        return res;
    }

    // 폭발 벽 2차 C1 (4-2): the tiles in view held by an object people placed (AIDetonateRules.PlacedByPeople: a chest, a
    // station, a door, anything someone can make, a crop on tilled ground) and its id. Nature (mushrooms, fish, dig spots,
    // fireflies) is not here. Only the blast judge reads this; walking keeps BlockedInView, placing OccupiedInView.
    public static Dictionary<int2, ObjectID> PlacedByPeopleInView(World server, Entity player)
    {
        var res = new Dictionary<int2, ObjectID>();
        var em = server.EntityManager;
        float3 me = AIBody.Pos(server, player);
        var craftable = Craftable(server, player);
        var tr = new AITileReader(server);
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<ObjectDataCD>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
            foreach (var e in ents)
            {
                if (e == player || em.HasComponent<PlayerGhost>(e) || em.HasComponent<EnemyCD>(e) || em.HasComponent<PickUpItemCD>(e) || em.HasComponent<TileCD>(e) || IsDestroyed(em, e)) continue;
                float3 p = em.GetComponentData<LocalTransform>(e).Position;
                if (!AIVision.CanSee(me, p.xz)) continue;
                var od = em.GetComponentData<ObjectDataCD>(e);
                int2 t = AIBody.TileOf(p);
                bool crop = (em.HasComponent<PlantCD>(e) || em.HasComponent<GrowingCD>(e)) && AIFarm.IsDug(tr, t);
                bool placed = AIDetonateRules.PlacedByPeople(em.HasBuffer<ContainedObjectsBuffer>(e) || em.HasBuffer<InventoryBuffer>(e), em.HasBuffer<CanCraftObjectsBuffer>(e),
                    em.HasComponent<DoorCD>(e) || em.HasComponent<GateCD>(e), craftable.Contains(od.objectID), crop,
                    em.HasComponent<RootCD>(e) || em.HasComponent<DestructibleObjectCD>(e), em.HasComponent<CritterCD>(e));
                if (!placed) continue;
                ObjectInfo info = PugDatabase.GetObjectInfo(od.objectID, od.variation) ?? PugDatabase.GetObjectInfo(od.objectID, 0);
                FootprintOf(em, e, p, info, out int2 baseT, out int2 size);
                for (int x = 0; x < size.x; x++) for (int y = 0; y < size.y; y++) res[baseT + new int2(x, y)] = od.objectID;
            }
        return res;
    }

    // 코어-안전지대 단계 2 live run: tiles a placed object occupies although it has no blocking collider (a torch): the
    // game refuses placing there and its path search does not walk onto them. For placing and fill planning (walking keeps
    // BlockedInView); with the blocked tiles.
    public static HashSet<int2> OccupiedInView(World server, Entity player)
    {
        int frame = Time.frameCount;
        float3 me = AIBody.Pos(server, player);
        int2 meTile = AIBody.TileOf(me);
        if (_occFrame.TryGetValue(player, out var fc) && fc.frame == frame && math.all(fc.me == meTile)) return fc.set;
        var res = OccupiedInViewAt(server, player, me, BlockedInView(server, player, out _));
        _occFrame[player] = (frame, meTile, res);
        return res;
    }

    public static HashSet<int2> OccupiedInViewAt(World server, Entity player, float3 position, HashSet<int2> blocked = null)
    {
        var res = blocked != null ? new HashSet<int2>(blocked) : new HashSet<int2>(BlockedInViewAt(server, player, position));
        var em = server.EntityManager;
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<ObjectDataCD>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
            foreach (var e in ents)
            {
                if (e == player || em.HasComponent<PlayerGhost>(e) || em.HasComponent<EnemyCD>(e) || em.HasComponent<PickUpItemCD>(e) || em.HasComponent<TileCD>(e) || em.HasComponent<CritterCD>(e) || IsDestroyed(em, e)) continue;
                float3 p = em.GetComponentData<LocalTransform>(e).Position;
                if (!AIVision.CanSee(position, p.xz)) continue;
                if (em.HasComponent<BoatCD>(e) && (AIBoat.IsOwnBoat(AIAgent.Cur, e) || AIBoat.Controlled(em, player) == e)) continue;
                var od = em.GetComponentData<ObjectDataCD>(e);
                ObjectInfo info = PugDatabase.GetObjectInfo(od.objectID, od.variation) ?? PugDatabase.GetObjectInfo(od.objectID, 0);
                if (info == null || info.objectType != ObjectType.PlaceablePrefab) continue;
                FootprintOf(em, e, p, info, out int2 baseT, out int2 size);
                for (int x = 0; x < size.x; x++) for (int y = 0; y < size.y; y++) res.Add(baseT + new int2(x, y));
            }
        return res;
    }

    // Tiles occupied for walking and stand reach: same as OccupiedInView, except walkable pseudo-tile entities (e.g. wires)
    // and planted crops without a blocking collider are passable unless another obstacle shares the tile.
    public static HashSet<int2> PassOccupiedInView(World server, Entity player)
    {
        var res = new HashSet<int2>(BlockedInView(server, player, out _));
        var em = server.EntityManager;
        float3 me = AIBody.Pos(server, player);
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<ObjectDataCD>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
            foreach (var e in ents)
            {
                if (e == player || em.HasComponent<PlayerGhost>(e) || em.HasComponent<EnemyCD>(e) || em.HasComponent<PickUpItemCD>(e) || em.HasComponent<TileCD>(e) || em.HasComponent<CritterCD>(e)) continue;
                if (IsDestroyed(em, e)) continue;
                bool walkablePseudo = em.HasComponent<PseudoTileCD>(e) && em.GetComponentData<PseudoTileCD>(e).tileType.IsWalkableTile();
                if (AIPlaceGrid.PassOccupiedSkipsEntity(walkablePseudo, em.HasComponent<PlantCD>(e) || em.HasComponent<GrowingCD>(e), em.HasComponent<RootCD>(e))) continue;
                float3 p = em.GetComponentData<LocalTransform>(e).Position;
                if (!AIVision.CanSee(me, p.xz)) continue;
                var od = em.GetComponentData<ObjectDataCD>(e);
                ObjectInfo info = PugDatabase.GetObjectInfo(od.objectID, od.variation) ?? PugDatabase.GetObjectInfo(od.objectID, 0);
                if (info == null || info.objectType != ObjectType.PlaceablePrefab) continue;
                FootprintOf(em, e, p, info, out int2 baseT, out int2 size);
                for (int x = 0; x < size.x; x++) for (int y = 0; y < size.y; y++) res.Add(baseT + new int2(x, y));
            }
        return res;
    }

    private static void ComputeForCurrentFrame(World server, Entity player, out HashSet<int2> walkSet, out HashSet<int2> staticSet, out string note)
    {
        int frame = Time.frameCount;
        float3 me = AIBody.Pos(server, player);
        int2 meTile = AIBody.TileOf(me);
        if (_frame.TryGetValue(player, out var fc) && fc.frame == frame && math.all(fc.me == meTile) && math.lengthsq(fc.mePos - me.xz) < 1e-4f
            && _staticFrame.TryGetValue(player, out var sc) && sc.frame == frame && math.all(sc.me == meTile))
        {
            walkSet = fc.set;
            staticSet = sc.set;
            note = fc.note;
            return;
        }
        var brk = new Dictionary<int2, Breakable>(_breakFrame.TryGetValue(player, out var lastBrk) ? Room(lastBrk.Count) : 0);
        walkSet = Compute(server, player, me, true, out note, brk, out staticSet);
        _frame[player] = (frame, meTile, me.xz, walkSet, note);
        _staticFrame[player] = (frame, meTile, staticSet);
        _breakFrame[player] = brk;
    }

    public static HashSet<int2> BlockedInView(World server, Entity player, out string note)
    {
        ComputeForCurrentFrame(server, player, out var walkSet, out _, out note);
        return walkSet;
    }

    // Full static solid-object occupancy in view, without exempting the player's current stand tile.
    public static HashSet<int2> BlockedStaticInView(World server, Entity player)
    {
        ComputeForCurrentFrame(server, player, out _, out var staticSet, out _);
        return staticSet;
    }

    // A planning batch owns its original observation position. Always read current colliders in that scope;
    // neither the current-position frame cache nor object-memory side effects belong to this validation read.
    public static HashSet<int2> BlockedInViewAt(World server, Entity player, float3 position) =>
        Compute(server, player, position, false, out _, null, out _);

    public struct Breakable { public Entity e; public ObjectID id; public int hp, red, span; }
    private static readonly Dictionary<Entity, Dictionary<int2, Breakable>> _breakFrame = new Dictionary<Entity, Dictionary<int2, Breakable>>();
    public static Dictionary<int2, Breakable> BreakableInView(World server, Entity player)
    {
        BlockedInView(server, player, out _);
        return _breakFrame.TryGetValue(player, out var b) ? b : new Dictionary<int2, Breakable>();
    }
    public static HashSet<int2> BlockedInViewAt(World server, Entity player, float3 position, Dictionary<int2, Breakable> breakable) =>
        Compute(server, player, position, false, out _, breakable, out _);

    private static World _blockedQueryWorld;
    private static EntityQuery _blockedQuery;
    private static EntityQuery BlockedQueryOf(World server)
    {
        if (_blockedQueryWorld != server || !_blockedQueryWorld.IsCreated || !_blockedQueryWorld.EntityManager.IsQueryValid(_blockedQuery))
        {
            if (_blockedQueryWorld != null && _blockedQueryWorld != server && _blockedQueryWorld.IsCreated && _blockedQueryWorld.EntityManager.IsQueryValid(_blockedQuery))
                _blockedQuery.Dispose();
            _blockedQuery = server.EntityManager.CreateEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<ObjectDataCD>(), ComponentType.ReadOnly<LocalTransform>(), ComponentType.ReadOnly<Unity.Physics.PhysicsCollider>() },
                None = new[] { ComponentType.ReadOnly<PlayerGhost>(), ComponentType.ReadOnly<PickUpItemCD>(), ComponentType.ReadOnly<TileCD>() }
            });
            _blockedQueryWorld = server;
        }
        return _blockedQuery;
    }

    /// <summary>The first size of a list or set that held last entries the time before: a little more, so it seldom grows.</summary>
    internal static int Room(int last) => last + (last >> 3);

    // What one Compute works with and nobody reads after it (main thread; emptied at its start)
    private static readonly HashSet<int2> _solidWork = new HashSet<int2>(), _unbreakableWork = new HashSet<int2>();
    private static readonly HashSet<long> _seenIdsWork = new HashSet<long>();
    private static readonly List<string> _bigWork = new List<string>(), _pressedWork = new List<string>();

    private static HashSet<int2> Compute(World server, Entity player, float3 me, bool remember, out string note, Dictionary<int2, Breakable> breakable, out HashSet<int2> staticSet)
    {
        var res = new HashSet<int2>(_staticFrame.TryGetValue(player, out var lastSet) ? Room(lastSet.set.Count) : 0);
        var what = new Dictionary<int2, ObjectID>();
        if (remember && !_what.TryGetValue(player, out what)) _what[player] = what = new Dictionary<int2, ObjectID>();
        what.Clear();
        var critters = new HashSet<int2>();
        if (remember && !_critterOnly.TryGetValue(player, out critters)) _critterOnly[player] = critters = new HashSet<int2>();
        critters.Clear(); var solid = _solidWork; solid.Clear();
        var unbreakable = breakable != null ? _unbreakableWork : null; _unbreakableWork.Clear();
        var em = server.EntityManager;
        int2 meT = AIBody.TileOf(me);
        var playerLeaves = Leaves(em, player);
        int n = 0, triggers = 0, underMe = 0, pressed = 0;
        var big = _bigWork; big.Clear(); var pressedLog = _pressedWork; pressedLog.Clear();
        var bigMem = remember ? BigSeen(player) : new BigObjectMemory(); var seenIds = _seenIdsWork; seenIds.Clear();
        HashSet<int2> otherBoats = null;
        var q = BlockedQueryOf(server);
        using (var ents = q.ToEntityArray(Allocator.Temp))
        using (var posArr = q.ToComponentDataArray<LocalTransform>(Allocator.Temp))
        {
            for (int i = 0; i < ents.Length; i++)
            {
                var e = ents[i];
                if (e == player || IsDestroyed(em, e)) continue;
                bool isEnemy = em.HasComponent<EnemyCD>(e);
                if (isEnemy && !IsImmobileEnemy(em, e)) continue;
                float3 p = posArr[i].Position;
                if (!AIVision.CanSee(me, p.xz)) continue;
                if (em.HasComponent<BoatCD>(e))
                {
                    if (!AIBoat.IsOwnBoat(AIAgent.Cur, e) && AIBoat.Controlled(em, player) != e)
                        (otherBoats ?? (otherBoats = new HashSet<int2>())).Add(AIBody.TileOf(p));
                    continue;
                }
                var od = em.GetComponentData<ObjectDataCD>(e);
                ObjectInfo info = PugDatabase.GetObjectInfo(od.objectID, od.variation) ?? PugDatabase.GetObjectInfo(od.objectID, 0);
                FootprintOf(em, e, p, info, out int2 baseT, out int2 size);
                bool critter = em.HasComponent<CritterCD>(e);
                if (!critter && !ObjectBlocksPlayer(em, playerLeaves, e, od)) { triggers++; continue; }
                bool inTile = math.all(meT >= baseT) && math.all(meT < baseT + size);
                if (inTile && !critter)
                {
                    float2 lo = (float2)baseT - 0.5f, hi = (float2)(baseT + size) - 0.5f;
                    float margin = math.cmin(math.min(me.xz - lo, hi - me.xz));
                    if (margin >= UnderMargin) underMe++;
                    else
                    {
                        pressed++;
                        if (pressedLog.Count < 2) pressedLog.Add($"{od.objectID} at ({baseT.x},{baseT.y}) {size.x}x{size.y}, AI centre {margin:F2} inside its edge");
                    }
                }
                bool critterOpen = critter && CritterOpen(em, player, e, od.objectID);
                if (breakable != null)
                {
                    int bhp = em.HasComponent<HealthCD>(e) ? em.GetComponentData<HealthCD>(e).health : 0;
                    bool natural = !isEnemy && (em.HasComponent<RootCD>(e) || em.HasComponent<DestructibleObjectCD>(e));
                    if (AIPathBreak.NaturalBreakable(info != null && info.objectType == ObjectType.PlaceablePrefab, em.HasComponent<DoorCD>(e), em.HasComponent<GateCD>(e),
                        em.HasBuffer<CanCraftObjectsBuffer>(e), critter, natural, bhp, em.HasComponent<PlantCD>(e) || em.HasComponent<GrowingCD>(e)))
                    {
                        int bred = em.HasComponent<DamageReductionCD>(e) ? em.GetComponentData<DamageReductionCD>(e).reduction : 0;
                        int span = math.max(1, math.min(size.x, size.y));
                        var entry = new Breakable { e = e, id = od.objectID, hp = bhp, red = bred, span = span };
                        for (int x = 0; x < size.x; x++) for (int y = 0; y < size.y; y++) AIPathBreak.RecordFootprint(baseT + new int2(x, y), critter, true, entry, breakable, unbreakable);
                    }
                    else
                    {
                        for (int x = 0; x < size.x; x++) for (int y = 0; y < size.y; y++) AIPathBreak.RecordFootprint(baseT + new int2(x, y), critter, false, default(Breakable), breakable, unbreakable);
                    }
                }
                AICritterWalk.Footprint(baseT, size, critter, critterOpen, od.objectID, res, critters, solid, what);
                n++;
                if (size.x * size.y > 1 && big.Count < 4) big.Add($"{od.objectID} {size.x}x{size.y} at ({baseT.x},{baseT.y})");
                if (size.x * size.y > 1 && !critter && !isEnemy)
                {
                    long entKey = EntKey(e);
                    seenIds.Add(entKey);
                    var ft = new List<(int x, int y)>();
                    for (int x = 0; x < size.x; x++) for (int y = 0; y < size.y; y++) ft.Add((baseT.x + x, baseT.y + y));
                    bigMem.Seen(entKey, od.objectID.ToString(), p.x, p.z, ft);
                }
            }
        }
        AIPathBreak.RemoveUnbreakable(breakable, unbreakable);
        bigMem.Forget(seenIds, (x, y) => AIVision.CanSee(me, new float2(x, y)));
        note = $"objects {n} (+{triggers} trigger-only, {underMe} under the AI{(pressed > 0 ? $", {pressed} pressed against: {string.Join("; ", pressedLog)}" : "")}), blocked tiles {res.Count}{(big.Count > 0 ? ", large: " + string.Join("; ", big) : "")}";
        staticSet = res;
        if (otherBoats != null) { res = new HashSet<int2>(res); res.UnionWith(otherBoats); }
        if (underMe > 0 && res.Contains(meT))
        {
            var walkRes = new HashSet<int2>(res);
            walkRes.Remove(meT);
            return walkRes;
        }
        return res;
    }

    private const float FallbackSeconds = 10f;
    private static readonly Dictionary<(ObjectID id, int variation), (bool blocks, bool fallback, float until)> _objBlocksKind = new Dictionary<(ObjectID, int), (bool, bool, float)>();
    private static readonly Dictionary<ObjectID, (bool open, bool fallback, float until)> _critterOpenKind = new Dictionary<ObjectID, (bool, bool, float)>();
    private static readonly HashSet<ObjectID> _critterFallbackSaid = new HashSet<ObjectID>();

    // Checks whether any solid leaf of an object's collider collides with the player's collider.
    // Entities with SwapColliderCD are evaluated live because their collider can swap without a variation change.
    private static bool ObjectBlocksPlayer(EntityManager em, List<AICritterWalk.Leaf> playerLeaves, Entity e, ObjectDataCD od)
    {
        var pc = em.GetComponentData<Unity.Physics.PhysicsCollider>(e);
        if (!pc.IsValid) return false;
        bool dynamicCollider = em.HasComponent<SwapColliderCD>(e);
        float now = Time.realtimeSinceStartup;
        var cacheKey = (od.objectID, od.variation);
        if (!dynamicCollider && _objBlocksKind.TryGetValue(cacheKey, out var cached) && (!cached.fallback || now < cached.until))
            return cached.blocks;
        bool blocks;
        bool fallback;
        try
        {
            var objLeaves = Leaves(em, e);
            blocks = AIWalkStepRules.ObjectCollidesWithPlayer(
                playerLeaves,
                objLeaves,
                (a, b) => Unity.Physics.CollisionFilter.IsCollisionEnabled(Filter(a), Filter(b)),
                out fallback);
        }
        catch
        {
            blocks = true;
            fallback = true;
        }
        if (!dynamicCollider) _objBlocksKind[cacheKey] = (blocks, fallback, now + FallbackSeconds);
        return blocks;
    }

    internal static List<AICritterWalk.Leaf> PlayerLeaves(EntityManager em, Entity player) => Leaves(em, player);

    private static bool CritterOpen(EntityManager em, Entity player, Entity e, ObjectID kind)
    {
        float now = Time.realtimeSinceStartup;
        if (_critterOpenKind.TryGetValue(kind, out var k) && (!k.fallback || now < k.until)) return k.open;
        AICritterWalk.Verdict v;
        try
        {
            v = AICritterWalk.Decide(kind.ToString(), Leaves(em, player), Leaves(em, e),
                (a, b) => Unity.Physics.CollisionFilter.IsCollisionEnabled(Filter(a), Filter(b)));
        }
        catch (Exception ex) { v = AICritterWalk.Decide(kind.ToString(), null, null); v.Line += $" ({ex.GetType().Name})"; }
        _critterOpenKind[kind] = (v.Open, v.Fallback, now + FallbackSeconds);
        if (!v.Fallback || _critterFallbackSaid.Add(kind)) AIPlayerSpikeMod.Log(v.Line);
        return v.Open;
    }
    private static Unity.Physics.CollisionFilter Filter(AICritterWalk.Leaf l) => new Unity.Physics.CollisionFilter { BelongsTo = l.BelongsTo, CollidesWith = l.CollidesWith, GroupIndex = l.Group };
    // the leaves of an entity's collider (a compound's children; a convex collider: itself), null when not read
    private static List<AICritterWalk.Leaf> Leaves(EntityManager em, Entity e)
    {
        try
        {
            if (e == Entity.Null || !em.HasComponent<Unity.Physics.PhysicsCollider>(e)) return null;
            var pc = em.GetComponentData<Unity.Physics.PhysicsCollider>(e);
            if (!pc.IsValid) return null;
            var keys = new LeafKeys { Keys = new List<Unity.Physics.ColliderKey>() };
            pc.Value.Value.GetLeaves(ref keys);
            if (keys.Keys.Count == 0) keys.Keys.Add(Unity.Physics.ColliderKey.Empty);
            var res = new List<AICritterWalk.Leaf>();
            foreach (var key in keys.Keys)
            {
                var f = pc.Value.Value.GetCollisionFilter(key);
                var r = pc.Value.Value.GetCollisionResponse(key);
                res.Add(new AICritterWalk.Leaf { BelongsTo = f.BelongsTo, CollidesWith = f.CollidesWith, Group = f.GroupIndex,
                    Solid = r == Unity.Physics.CollisionResponsePolicy.Collide || r == Unity.Physics.CollisionResponsePolicy.CollideRaiseCollisionEvents });
            }
            return res;
        }
        catch { return null; }
    }
    private struct LeafKeys : Unity.Physics.ILeafColliderCollector
    {
        public List<Unity.Physics.ColliderKey> Keys;
        public void AddLeaf(Unity.Physics.ColliderKey key, ref Unity.Physics.ChildCollider leaf) { if (Keys.Count < 64) Keys.Add(key); }
        public void PushCompositeCollider(Unity.Physics.ColliderKeyPath compositeKey, Unity.Physics.Math.MTransform parentFromComposite, out Unity.Physics.Math.MTransform worldFromParent) { worldFromParent = parentFromComposite; }
        public void PopCompositeCollider(uint numCompositeKeyBits, Unity.Physics.Math.MTransform worldFromParent) { }
    }
}
