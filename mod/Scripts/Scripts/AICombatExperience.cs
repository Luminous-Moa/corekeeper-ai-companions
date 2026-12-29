// AICombatExperience — independent 0.25s creature experience observer and combat frame hooks.
// Records fought evidence (self or visible ally hit/damage), sight-gated pattern
// observations (separating cast from landing floor and actual summon/hatch appearance), and variants.
using System;
using System.Collections.Generic;
using PugTilemap;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

public static class AICombatExperience
{
    public const float TickEvery = 0.25f;
    private const float CacheRetentionSec = 2.5f;
    private const float PendingWindowSec = 1.5f;
    private const float AllyLastAttackerFreshTimer = 9.0f;

    private struct AllyHurtCursor
    {
        public long LastHitTick;
        public long LastDamageTick;
    }

    private struct EnemySnap
    {
        public ObjectID Oid;
        public int Variation;
        public int Melee;
        public float3 Pos;
        public float SeenAt;
        public int AcidSlimeBefore;
        public bool HasExplodeOnImpact;
        public bool HasTouch;
        public bool HasContinuous;
        public bool HasSnake;
        public bool IsBoss;
        public bool InView;
    }

    private struct ProjSnap
    {
        public ObjectID ProjOid;
        public Entity Owner;
        public ObjectID OwnerOid;
        public int OwnerVar;
        public int OwnerMelee;
        public float3 TargetPos;
        public float SeenAt;
        public int BeforeTileCount;
        public bool IsMortar;
        public bool HasFloorTileSpec;
        public bool LandRegistered;
    }

    private struct PendingLand
    {
        public ObjectID OwnerOid;
        public ObjectID ProjOid;
        public float3 Pos;
        public float LandedAt;
        public int BeforeTileCount;
        public bool HasFloorTileSpec;
        public bool FloorNoted;
    }

    private struct PendingHatch
    {
        public ObjectID SourceOid;
        public ObjectID BossOid;
        public ObjectID ExpectedSpawnOid;
        public float3 Pos;
        public float TriggeredAt;
        public bool IsEgg;
        public bool IsDeathSpawn;
    }

    private struct HatchTrack
    {
        public ObjectID SourceOid;
        public ObjectID ExpectedSpawnOid;
        public float3 Pos;
        public float SeenAt;
        public int LastInternalState;
        public int LastHealth;
        public bool IsEgg;
        public bool Triggered;
    }

    private struct VoidChaserSnap
    {
        public float3 Pos;
        public float SeenAt;
    }

    private struct NewEntity
    {
        public ObjectID Oid;
        public int Variation;
        public float3 Pos;
    }

    private sealed class Tracker
    {
        public string World;
        public float LastTickAt = -1f;
        public long LastHitTick = -1;
        public long LastDamageTick = -1;
        public readonly Dictionary<Entity, AllyHurtCursor> AllyCursors = new Dictionary<Entity, AllyHurtCursor>();
        public readonly HashSet<Entity> VisibleAllies = new HashSet<Entity>();
        public readonly Dictionary<Entity, EnemySnap> Enemies = new Dictionary<Entity, EnemySnap>();
        public readonly Dictionary<Entity, ProjSnap> Projs = new Dictionary<Entity, ProjSnap>();
        public readonly Dictionary<Entity, HatchTrack> Hatchers = new Dictionary<Entity, HatchTrack>();
        public readonly Dictionary<Entity, VoidChaserSnap> VoidChasers = new Dictionary<Entity, VoidChaserSnap>();
        public readonly HashSet<Entity> KnownEntities = new HashSet<Entity>();
        public readonly HashSet<Entity> LiveEnemies = new HashSet<Entity>();
        public readonly HashSet<Entity> LiveProjs = new HashSet<Entity>();
        public readonly HashSet<Entity> LiveHatchers = new HashSet<Entity>();
        public readonly HashSet<Entity> LiveChasers = new HashSet<Entity>();
        public readonly List<PendingLand> PendingLands = new List<PendingLand>();
        public readonly List<PendingHatch> PendingHatches = new List<PendingHatch>();
        public readonly List<Entity> DeadScratch = new List<Entity>();
        public readonly List<NewEntity> NewEntitiesScratch = new List<NewEntity>();
        public readonly List<TileCD> LayersScratch = new List<TileCD>(8);
        public readonly HashSet<int> ActiveBossIds = new HashSet<int>();

        public void Reset(string world)
        {
            World = world;
            LastTickAt = -1f;
            LastHitTick = -1;
            LastDamageTick = -1;
            AllyCursors.Clear();
            VisibleAllies.Clear();
            Enemies.Clear();
            Projs.Clear();
            Hatchers.Clear();
            VoidChasers.Clear();
            KnownEntities.Clear();
            LiveEnemies.Clear();
            LiveProjs.Clear();
            LiveHatchers.Clear();
            LiveChasers.Clear();
            PendingLands.Clear();
            PendingHatches.Clear();
            DeadScratch.Clear();
            NewEntitiesScratch.Clear();
            ActiveBossIds.Clear();
        }
    }

    private static readonly Dictionary<string, Tracker> _trackers = new Dictionary<string, Tracker>(StringComparer.Ordinal);
    private static World _qWorld;
    private static bool _hasQueries;
    private static EntityQuery _enemyQ, _projQ, _mortarQ, _hatchQ, _eggQ, _objQ;

    private static Tracker GetTracker(string world)
    {
        string id = AIAgent.Cur != null ? AIAgent.Cur.Id : "";
        if (!_trackers.TryGetValue(id, out var t))
            _trackers[id] = t = new Tracker();
        if (t.World != world) t.Reset(world);
        return t;
    }

    public static void ResetCurrent()
    {
        string id = AIAgent.Cur != null ? AIAgent.Cur.Id : "";
        _trackers.Remove(id);
    }

    internal static bool IsAllyPlayer(World server, Entity player, Entity e)
        => e != Entity.Null && e != player && (AIPlayerSpikeMod.IsAiPlayer(e) || AIBody.IsHostEntity(server, e));

    private static void SafeDispose(ref EntityQuery q)
    {
        try { q.Dispose(); } catch { }
        q = default;
    }

    private static bool EnsureQueries(World server)
    {
        if (server == null || !server.IsCreated) return false;
        if (_hasQueries && ReferenceEquals(_qWorld, server)) return true;
        // Server World changed (including rejoin to the same save): reset all per-member trackers and tick cursors.
        _trackers.Clear();
        if (_hasQueries)
        {
            if (_qWorld != null && _qWorld.IsCreated)
            {
                SafeDispose(ref _enemyQ);
                SafeDispose(ref _projQ);
                SafeDispose(ref _mortarQ);
                SafeDispose(ref _hatchQ);
                SafeDispose(ref _eggQ);
                SafeDispose(ref _objQ);
            }
            else
            {
                _enemyQ = default; _projQ = default; _mortarQ = default;
                _hatchQ = default; _eggQ = default; _objQ = default;
            }
            _hasQueries = false;
            _qWorld = null;
        }
        try
        {
            var em = server.EntityManager;
            _enemyQ = em.CreateEntityQuery(ComponentType.ReadOnly<EnemyCD>(), ComponentType.ReadOnly<ObjectDataCD>(), ComponentType.ReadOnly<LocalTransform>());
            _projQ = em.CreateEntityQuery(ComponentType.ReadOnly<ProjectileCD>(), ComponentType.ReadOnly<ObjectDataCD>(), ComponentType.ReadOnly<LocalTransform>());
            _mortarQ = em.CreateEntityQuery(ComponentType.ReadOnly<MortarProjectileCD>(), ComponentType.ReadOnly<ObjectDataCD>(), ComponentType.ReadOnly<LocalTransform>());
            _hatchQ = em.CreateEntityQuery(ComponentType.ReadOnly<HatchWhenPlayerNearbyStateCD>(), ComponentType.ReadOnly<ObjectDataCD>(), ComponentType.ReadOnly<LocalTransform>());
            _eggQ = em.CreateEntityQuery(ComponentType.ReadOnly<LarvaHiveEggHatchStateCD>(), ComponentType.ReadOnly<ObjectDataCD>(), ComponentType.ReadOnly<LocalTransform>());
            _objQ = em.CreateEntityQuery(ComponentType.ReadOnly<ObjectDataCD>(), ComponentType.ReadOnly<LocalTransform>());
            _qWorld = server;
            _hasQueries = true;
            return true;
        }
        catch
        {
            _hasQueries = false;
            _qWorld = null;
            return false;
        }
    }

    private static AITileReader LazyTileReader(World server, ref AITileReader reader, ref bool tried)
    {
        if (tried) return reader;
        tried = true;
        try { reader = new AITileReader(server); } catch { reader = null; }
        return reader;
    }

    private static bool IsDestroyed(EntityManager em, Entity e)
        => !em.Exists(e) || (em.HasComponent<EntityDestroyedCD>(e) && em.IsComponentEnabled<EntityDestroyedCD>(e));

    private static int ReadVariation(EntityManager em, Entity e)
        => em.HasComponent<ObjectDataCD>(e) ? em.GetComponentData<ObjectDataCD>(e).variation : 0;

    private static int ReadMelee(EntityManager em, Entity e)
        => em.HasComponent<MeleeAttackStateCD>(e) ? em.GetComponentData<MeleeAttackStateCD>(e).meleeDamage : 0;

    private static ObjectID ReadObjectId(EntityManager em, Entity e)
        => em.HasComponent<ObjectDataCD>(e) ? em.GetComponentData<ObjectDataCD>(e).objectID : ObjectID.None;

    private static bool TryMortarFloorTile(int projId, out TileType tileType, out int tileset)
    {
        switch (projId)
        {
            case 9300: tileType = TileType.groundSlime; tileset = 6; return true;   // LarvaHive acid slime
            case 9314: tileType = TileType.roofHole; tileset = 0; return true;      // HydraBossNature roofHole
            case 9316: tileType = TileType.roofHole; tileset = 0; return true;      // HydraBossSea roofHole
            case 9317: tileType = TileType.groundSlime; tileset = 3; return true;   // HydraBossDesert lava slime
            default: tileType = TileType.none; tileset = -1; return false;
        }
    }

    private static bool IsMortarSummonPair(int projId, int spawnedId)
    {
        switch (projId)
        {
            case 9301: return spawnedId == 3021;   // PoisonSlimeBoss -> PoisonSlimeBlob
            case 9302: return spawnedId == 6602;   // ShamanBoss -> FireTrap
            case 9304: return spawnedId == 3130;   // ScarabBoss -> BombScarab
            case 9316: return spawnedId == 5851;   // HydraBossSea -> HydraBossIceShard
            case 9318: return spawnedId == 3160;   // HydraBossNature -> Nilipede
            case 6613: return spawnedId == 6612;   // HydraBossVoid -> MovingVoidTrap
            case 9332: return spawnedId == 3195;   // RobotBoss -> RobotBossVoidChaser
            default: return false;
        }
    }

    private static bool IsMortarSummonTarget(int oid)
        => oid == 3021 || oid == 6602 || oid == 3130 || oid == 3160 || oid == 5851 || oid == 6612 || oid == 3195;

    private static int CountMatchingTilesAround(
        AITileReader tr, float3 center, float3 me, float2 half, TileType tileType, int tileset, List<TileCD> scratch)
    {
        if (tr == null || !tr.Ok) return 0;
        int count = 0;
        int2 c = AIBody.TileOf(center);
        for (int dx = -2; dx <= 2; dx++)
        {
            for (int dy = -2; dy <= 2; dy++)
            {
                if (dx * dx + dy * dy > 5) continue;
                int2 t = new int2(c.x + dx, c.y + dy);
                if (!AIVision.CanSee(me, new float2(t.x, t.y), half)) continue;
                try
                {
                    scratch.Clear();
                    tr.Read(t, out _, scratch);
                    for (int l = 0; l < scratch.Count; l++)
                    {
                        var layer = scratch[l];
                        if (layer.tileType == tileType && (tileset < 0 || layer.tileset == tileset))
                        {
                            count++;
                            break;
                        }
                    }
                }
                catch { }
            }
        }
        return count;
    }

    private static bool IsOwnerPlayer(EntityManager em, Entity e)
    {
        try
        {
            if (!em.HasComponent<OwnerReferenceCD>(e)) return false;
            Entity owner = AIJumpRead.Resolve(em, em.GetComponentData<OwnerReferenceCD>(e).owner);
            return owner != Entity.Null && em.Exists(owner) && em.HasComponent<PlayerGhost>(owner);
        }
        catch { return false; }
    }

    private static bool TryBossArenaSummon(
        EntityManager em, Entity e, int summonId, int summonVar, HashSet<int> activeBosses,
        out ObjectID bossOid, out CreaturePatternKind kind, out int arg1, out int arg2)
    {
        bossOid = ObjectID.None;
        kind = 0; arg1 = 0; arg2 = 0;
        switch (summonId)
        {
            case 3092:
                if (activeBosses.Contains(3090) && !IsOwnerPlayer(em, e))
                { bossOid = (ObjectID)3090; kind = CreaturePatternKind.Beam; return true; }
                return false;
            case 3093:
                if (activeBosses.Contains(3090))
                { bossOid = (ObjectID)3090; kind = CreaturePatternKind.Summon; arg1 = 3093; arg2 = summonVar; return true; }
                return false;
            case 3111:
                if (activeBosses.Contains(3110))
                { bossOid = (ObjectID)3110; kind = CreaturePatternKind.Summon; arg1 = 3111; arg2 = summonVar; return true; }
                return false;
            case 3158:
                if (activeBosses.Contains(3157) && !IsOwnerPlayer(em, e))
                { bossOid = (ObjectID)3157; kind = CreaturePatternKind.Beam; return true; }
                return false;
            case 3159:
                if (activeBosses.Contains(3157))
                { bossOid = (ObjectID)3157; kind = CreaturePatternKind.Summon; arg1 = 3159; arg2 = summonVar; return true; }
                return false;
            case 3184:
            case 3182:
            case 3185:
                if (activeBosses.Contains(3183))
                { bossOid = (ObjectID)3183; kind = CreaturePatternKind.Summon; arg1 = summonId; arg2 = summonVar; return true; }
                return false;
            case 3162:
                if (activeBosses.Contains(3157))
                { bossOid = (ObjectID)3157; kind = CreaturePatternKind.Summon; arg1 = 3162; arg2 = summonVar; return true; }
                if (activeBosses.Contains(3183))
                { bossOid = (ObjectID)3183; kind = CreaturePatternKind.Summon; arg1 = 3162; arg2 = summonVar; return true; }
                return false;
            case 3145:
                if (activeBosses.Contains(3149)) { bossOid = (ObjectID)3149; kind = CreaturePatternKind.Summon; arg1 = 3145; return true; }
                if (activeBosses.Contains(3147)) { bossOid = (ObjectID)3147; kind = CreaturePatternKind.Summon; arg1 = 3145; return true; }
                if (activeBosses.Contains(3146)) { bossOid = (ObjectID)3146; kind = CreaturePatternKind.Summon; arg1 = 3145; return true; }
                return false;
            case 3146:
                if (activeBosses.Contains(3149)) { bossOid = (ObjectID)3149; kind = CreaturePatternKind.Summon; arg1 = 3146; return true; }
                if (activeBosses.Contains(3147)) { bossOid = (ObjectID)3147; kind = CreaturePatternKind.Summon; arg1 = 3146; return true; }
                return false;
            case 3147:
                if (activeBosses.Contains(3149)) { bossOid = (ObjectID)3149; kind = CreaturePatternKind.Summon; arg1 = 3147; return true; }
                return false;
            default:
                return false;
        }
    }

    private static void RecordFoughtAndVariant(ObjectID oid, int variation, int melee, long unix)
    {
        if (oid == ObjectID.None) return;
        if (!AIKnowledge.HasFought(oid)) AIKnowledge.NoteFought(oid, unix);
        if (!AIKnowledge.HasVariant(oid, variation, melee)) AIKnowledge.NoteVariant(oid, variation, melee, unix);
    }

    private static void RecordPattern(ObjectID oid, CreaturePatternKind kind, int arg1, int arg2, long unix)
    {
        if (oid == ObjectID.None) return;
        AIKnowledge.NotePatternFast(oid, kind, arg1, arg2, unix);
    }

    private static void ObserveStatePattern(EntityManager em, Entity e, ObjectID oid, StateID st, long unix)
    {
        if (oid == ObjectID.None) return;
        switch (st)
        {
            case StateID.MeleeAttack:
            case StateID.MeleeAttackContinuous:
                RecordPattern(oid, CreaturePatternKind.Melee, 0, 0, unix);
                break;
            case StateID.JumpAttack:
                RecordPattern(oid, CreaturePatternKind.Jump, 0, 0, unix);
                break;
            case StateID.SlimeBossJump:
            case StateID.SlimeBossTauntJump:
                RecordPattern(oid, CreaturePatternKind.BossJump, 0, 0, unix);
                break;
            case StateID.Charge:
            case StateID.ScarabBossCharge:
                RecordPattern(oid, CreaturePatternKind.Charge, 0, 0, unix);
                break;
            case StateID.RangeAttack:
            {
                int projId = 0;
                try { if (em.HasComponent<RangeAttackStateCD>(e)) projId = (int)em.GetComponentData<RangeAttackStateCD>(e).projectileID; } catch { }
                RecordPattern(oid, CreaturePatternKind.Range, projId, 0, unix);
                break;
            }
            case StateID.ShootMortarProjectile:
            {
                int projId = 0;
                try { if (em.HasComponent<ShootMortarProjectileStateCD>(e)) projId = (int)em.GetComponentData<ShootMortarProjectileStateCD>(e).mortarProjectileID; } catch { }
                RecordPattern(oid, CreaturePatternKind.Mortar, projId, 0, unix);
                break;
            }
            case StateID.Explode:
                RecordPattern(oid, CreaturePatternKind.Explode, 0, 0, unix);
                break;
            case StateID.SnakeBossMove:
                RecordPattern(oid, CreaturePatternKind.Snake, 0, 0, unix);
                break;
            case StateID.DamageObject:
                RecordPattern(oid, CreaturePatternKind.DamageObject, 0, 0, unix);
                break;
            case StateID.Enrage:
                RecordPattern(oid, CreaturePatternKind.Enrage, 0, 0, unix);
                break;
            case StateID.PhaseTransition:
            case StateID.StageTransition:
                RecordPattern(oid, CreaturePatternKind.Phase, 0, 0, unix);
                break;
            case StateID.Vulnerable:
                RecordPattern(oid, CreaturePatternKind.Vulnerable, 0, 0, unix);
                break;
            case StateID.Teleport:
                RecordPattern(oid, CreaturePatternKind.Teleport, 0, 0, unix);
                break;
            case StateID.HealOtherEntity:
                RecordPattern(oid, CreaturePatternKind.HealOther, 0, 0, unix);
                break;
            case StateID.BeamAttack:
                RecordPattern(oid, CreaturePatternKind.Beam, 0, 0, unix);
                break;
            case StateID.RayAttack:
                RecordPattern(oid, CreaturePatternKind.Ray, 0, 0, unix);
                break;
            case StateID.ScarabBossBuried:
            case StateID.HydraBossBuriedCombat:
                RecordPattern(oid, CreaturePatternKind.Buried, 0, 0, unix);
                break;
            case StateID.GiantCicadaBossSlamArms:
                RecordPattern(oid, CreaturePatternKind.ArmSlam, 0, 0, unix);
                break;
        }
    }

    // Periodic 0.25s observer called from AIExperience.Tick for all enemies, bosses, projectiles, mortars, and summons.
    public static void Tick(World server, Entity player, float now)
    {
        if (server == null || !server.IsCreated || player == Entity.Null) return;
        string world = AIPlayerSpikeMod.WorldId;
        if (string.IsNullOrEmpty(world)) return;
        if (!EnsureQueries(server)) return;

        var em = server.EntityManager;
        if (!em.Exists(player) || !em.HasComponent<LocalTransform>(player)) return;

        var trk = GetTracker(world);
        if (trk.LastTickAt > 0f && now - trk.LastTickAt > 1.0f)
            trk.AllyCursors.Clear();
        trk.LastTickAt = now;
        float3 me = em.GetComponentData<LocalTransform>(player).Position;
        float2 half = AIVision.HalfExtents();
        long unix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        AITileReader tileReader = null;
        bool tileReaderTried = false;

        // 0. Collect visible allies (AI teammates and host) and drop cursors for allies out of view.
        CollectVisibleAllies(server, em, player, trk, me, half);

        // 1. Scan enemies: refresh short-lived cache, check self/visible-ally hits (including dying/destroyed), and sight-based patterns.
        trk.ActiveBossIds.Clear();
        trk.LiveEnemies.Clear();
        trk.NewEntitiesScratch.Clear();
        try
        {
            using (var ents = _enemyQ.ToEntityArray(Allocator.Temp))
            using (var datas = _enemyQ.ToComponentDataArray<ObjectDataCD>(Allocator.Temp))
            using (var trs = _enemyQ.ToComponentDataArray<LocalTransform>(Allocator.Temp))
            {
                for (int i = 0; i < ents.Length; i++)
                {
                    Entity e = ents[i];
                    ObjectID oid = datas[i].objectID;
                    if (oid == ObjectID.None) continue;
                    int variation = datas[i].variation;
                    float3 pos = trs[i].Position;
                    bool inView = AIVision.CanSee(me, pos.xz, half);
                    bool isBoss = false;
                    try { isBoss = em.HasComponent<BossCD>(e); } catch { }
                    if (isBoss && math.distancesq(me.xz, pos.xz) <= 1600f)
                        trk.ActiveBossIds.Add((int)oid);

                    Entity att = Entity.Null;
                    float attTimer = 0f;
                    try
                    {
                        if (em.HasComponent<LastAttackerCD>(e))
                        {
                            var lastAtt = em.GetComponentData<LastAttackerCD>(e);
                            if (lastAtt.Value != Entity.Null)
                            {
                                att = AIJumpRead.Resolve(em, lastAtt.Value);
                                attTimer = lastAtt.timer;
                            }
                        }
                    }
                    catch { }

                    bool selfHit = att == player;
                    if (!inView && !isBoss && !selfHit) continue;

                    bool allyFreshHit = inView && att != Entity.Null && att != player
                        && trk.VisibleAllies.Contains(att)
                        && math.isfinite(attTimer) && attTimer >= AllyLastAttackerFreshTimer;

                    int melee = 0;
                    bool hasExplode = false, hasTouch = false, hasCont = false, hasSnake = false;
                    try
                    {
                        melee = ReadMelee(em, e);
                        hasExplode = em.HasComponent<ExplodeOnImpactWithEntityCD>(e);
                        hasTouch = em.HasComponent<TouchAttackCD>(e);
                        hasCont = em.HasComponent<AttackContinuouslyCD>(e);
                        hasSnake = em.HasComponent<SnakeMovementStateCD>(e);
                    }
                    catch { }

                    if (selfHit || allyFreshHit) RecordFoughtAndVariant(oid, variation, melee, unix);

                    bool destroyed = IsDestroyed(em, e);
                    int hp = 1;
                    try { if (em.HasComponent<HealthCD>(e)) hp = em.GetComponentData<HealthCD>(e).health; } catch { }

                    if (!destroyed && hp > 0)
                    {
                        trk.LiveEnemies.Add(e);
                        int acidBefore = 0;
                        if (hasExplode && inView)
                        {
                            if (trk.Enemies.TryGetValue(e, out var prevSnap))
                                acidBefore = prevSnap.AcidSlimeBefore;
                            else
                            {
                                var tr = LazyTileReader(server, ref tileReader, ref tileReaderTried);
                                acidBefore = CountMatchingTilesAround(tr, pos, me, half, TileType.groundSlime, 6, trk.LayersScratch);
                            }
                        }
                        trk.Enemies[e] = new EnemySnap
                        {
                            Oid = oid, Variation = variation, Melee = melee, Pos = pos, SeenAt = now,
                            AcidSlimeBefore = acidBefore,
                            HasExplodeOnImpact = hasExplode, HasTouch = hasTouch, HasContinuous = hasCont, HasSnake = hasSnake,
                            IsBoss = isBoss, InView = inView,
                        };

                        if (inView)
                        {
                            if (trk.KnownEntities.Add(e))
                                trk.NewEntitiesScratch.Add(new NewEntity { Oid = oid, Variation = variation, Pos = pos });
                            try
                            {
                                if (em.HasComponent<StateInfoCD>(e))
                                    ObserveStatePattern(em, e, oid, em.GetComponentData<StateInfoCD>(e).currentState, unix);
                            }
                            catch { }
                            try
                            {
                                if (isBoss && AICombatBossRead.IsBossEnraged(em, e))
                                    RecordPattern(oid, CreaturePatternKind.Enrage, 0, 0, unix);
                            }
                            catch { }
                            try
                            {
                                if (em.HasComponent<ShieldCD>(e) && em.GetComponentData<ShieldCD>(e).active)
                                    RecordPattern(oid, CreaturePatternKind.Shield, 0, 0, unix);
                            }
                            catch { }
                        }
                    }
                }
            }
        }
        catch { }

        // 2. Inspect disappeared/dead cached enemies (direct deathSpawn o:3163 + non-hit ExplodeOnImpact witness).
        trk.DeadScratch.Clear();
        foreach (var kv in trk.Enemies)
        {
            Entity e = kv.Key;
            EnemySnap snap = kv.Value;
            if (trk.LiveEnemies.Contains(e)) continue;
            bool goneNow = now - snap.SeenAt <= 0.6f;
            if (goneNow)
            {
                if ((int)snap.Oid == 3163)
                {
                    trk.PendingHatches.Add(new PendingHatch
                    {
                        SourceOid = snap.Oid,
                        ExpectedSpawnOid = (ObjectID)5984,
                        Pos = snap.Pos,
                        TriggeredAt = now,
                        IsDeathSpawn = true,
                    });
                }
                if (snap.HasExplodeOnImpact && snap.InView
                    && !AIKnowledge.HasPatternFast(snap.Oid, CreaturePatternKind.ExplodeOnImpact))
                {
                    bool killedByAnyPlayer = false;
                    try
                    {
                        if (em.Exists(e) && em.HasComponent<LastAttackerCD>(e))
                        {
                            Entity att = AIJumpRead.Resolve(em, em.GetComponentData<LastAttackerCD>(e).Value);
                            if (att != Entity.Null && em.Exists(att) && em.HasComponent<PlayerGhost>(att))
                                killedByAnyPlayer = true;
                        }
                    }
                    catch { }
                    if (!killedByAnyPlayer && HasAnyPlayerNear(server, snap.Pos, 2.5f))
                    {
                        var tr = LazyTileReader(server, ref tileReader, ref tileReaderTried);
                        int acidNow = CountMatchingTilesAround(tr, snap.Pos, me, half, TileType.groundSlime, 6, trk.LayersScratch);
                        if (acidNow > snap.AcidSlimeBefore)
                            RecordPattern(snap.Oid, CreaturePatternKind.ExplodeOnImpact, 0, 0, unix);
                    }
                }
            }
            if (now - snap.SeenAt > CacheRetentionSec) trk.DeadScratch.Add(e);
        }
        for (int i = 0; i < trk.DeadScratch.Count; i++) trk.Enemies.Remove(trk.DeadScratch[i]);

        // 3. Scan projectiles and mortars in flight: record cast patterns and player-owned projectile hits.
        trk.LiveProjs.Clear();
        ScanProjectiles(em, player, trk, me, half, now, unix);
        ScanMortars(server, em, trk, ref tileReader, ref tileReaderTried, me, half, now, unix);

        // 4. Detect landed mortars and register PendingLands before matching newly appeared entities.
        // Keep landed mortar snapshots in trk.Projs until after Step 8 so hit attribution can resolve them.
        trk.DeadScratch.Clear();
        foreach (var kv in trk.Projs)
        {
            Entity e = kv.Key;
            ProjSnap snap = kv.Value;
            if (trk.LiveProjs.Contains(e)) continue;
            if (!snap.LandRegistered && snap.IsMortar && now - snap.SeenAt <= 0.6f && snap.OwnerOid != ObjectID.None)
            {
                trk.PendingLands.Add(new PendingLand
                {
                    OwnerOid = snap.OwnerOid,
                    ProjOid = snap.ProjOid,
                    Pos = snap.TargetPos,
                    LandedAt = now,
                    BeforeTileCount = snap.BeforeTileCount,
                    HasFloorTileSpec = snap.HasFloorTileSpec,
                });
                trk.DeadScratch.Add(e);
            }
        }
        for (int i = 0; i < trk.DeadScratch.Count; i++)
        {
            Entity e = trk.DeadScratch[i];
            if (trk.Projs.TryGetValue(e, out var snap))
            {
                snap.LandRegistered = true;
                trk.Projs[e] = snap;
            }
        }

        // 5. Scan hatching cocoons and LarvaHiveEggs via internalState/health transitions and disappearance.
        ScanHatchers(em, trk, me, half, now);

        // 6. Scan visible non-enemy objects (RobotBossVoidChaser deathSpawn, Napalm, boss arena summons, pending spawns).
        ScanVisibleSummons(em, trk, me, half, now, unix);

        // 7. Match ALL newly visible entities (Step 1 enemies + Step 6 objects) against all PendingLands/PendingHatches,
        //    and check post-landing floor tiles on PendingLands.
        for (int i = 0; i < trk.NewEntitiesScratch.Count; i++)
        {
            var ne = trk.NewEntitiesScratch[i];
            MatchNewEntityToPending(trk, ne.Oid, ne.Variation, ne.Pos, now, unix);
        }
        CheckPendingLandFloors(server, trk, ref tileReader, ref tileReaderTried, me, half, unix);

        // 8a/8b. Process PlayerRecentAttackersBuffer for self and visible allies (excluding dodges and non-hit damage).
        ProcessRecentAttackers(em, player, trk, unix);
        ProcessVisibleAllyAttackers(em, trk, unix);

        // 8c. Clean up expired or already-landed cached projectiles after Step 8 attribution.
        trk.DeadScratch.Clear();
        foreach (var kv in trk.Projs)
        {
            Entity e = kv.Key;
            if (trk.LiveProjs.Contains(e)) continue;
            ProjSnap snap = kv.Value;
            if (snap.LandRegistered || now - snap.SeenAt > CacheRetentionSec)
                trk.DeadScratch.Add(e);
        }
        for (int i = 0; i < trk.DeadScratch.Count; i++) trk.Projs.Remove(trk.DeadScratch[i]);

        // 9. Expire old pending windows.
        for (int i = trk.PendingLands.Count - 1; i >= 0; i--)
            if (now - trk.PendingLands[i].LandedAt > PendingWindowSec) trk.PendingLands.RemoveAt(i);
        for (int i = trk.PendingHatches.Count - 1; i >= 0; i--)
            if (now - trk.PendingHatches[i].TriggeredAt > PendingWindowSec) trk.PendingHatches.RemoveAt(i);
        if (trk.KnownEntities.Count > 2048) trk.KnownEntities.Clear();
    }

    private static void CollectVisibleAllies(World server, EntityManager em, Entity player, Tracker trk, float3 me, float2 half)
    {
        trk.VisibleAllies.Clear();
        try
        {
            var pq = CombatScriptSkill.EnsureAllyPlayerQuery(server);
            using (var ents = pq.ToEntityArray(Allocator.Temp))
            using (var trs = pq.ToComponentDataArray<LocalTransform>(Allocator.Temp))
            {
                for (int i = 0; i < ents.Length && i < trs.Length; i++)
                {
                    Entity ally = ents[i];
                    if (IsDestroyed(em, ally)) continue;
                    if (!IsAllyPlayer(server, player, ally)) continue;
                    if (AIVision.CanSee(me, trs[i].Position.xz, half))
                        trk.VisibleAllies.Add(ally);
                }
            }
        }
        catch { }

        if (trk.AllyCursors.Count > 0)
        {
            trk.DeadScratch.Clear();
            foreach (var kv in trk.AllyCursors)
                if (!trk.VisibleAllies.Contains(kv.Key)) trk.DeadScratch.Add(kv.Key);
            for (int i = 0; i < trk.DeadScratch.Count; i++) trk.AllyCursors.Remove(trk.DeadScratch[i]);
        }
    }

    private static void ScanProjectiles(EntityManager em, Entity player, Tracker trk, float3 me, float2 half, float now, long unix)
    {
        try
        {
            using (var ents = _projQ.ToEntityArray(Allocator.Temp))
            using (var projs = _projQ.ToComponentDataArray<ProjectileCD>(Allocator.Temp))
            using (var datas = _projQ.ToComponentDataArray<ObjectDataCD>(Allocator.Temp))
            using (var trs = _projQ.ToComponentDataArray<LocalTransform>(Allocator.Temp))
            {
                for (int i = 0; i < ents.Length; i++)
                {
                    Entity e = ents[i];
                    float3 pos = trs[i].Position;
                    bool inView = AIVision.CanSee(me, pos.xz, half);
                    Entity hitEnemy = projs[i].lastHitEnemy;
                    if (!inView && hitEnemy == Entity.Null) continue;
                    if (IsDestroyed(em, e)) continue;
                    trk.LiveProjs.Add(e);
                    ObjectID projOid = datas[i].objectID;

                    Entity owner = Entity.Null;
                    try
                    {
                        if (em.HasComponent<OwnerReferenceCD>(e))
                            owner = AIJumpRead.Resolve(em, em.GetComponentData<OwnerReferenceCD>(e).owner);
                    }
                    catch { }

                    // Self or visible-ally projectile hitting a visible enemy counts as fought evidence.
                    bool isSelfProj = owner == player;
                    bool isVisibleAllyProj = !isSelfProj && owner != Entity.Null && trk.VisibleAllies.Contains(owner);
                    if ((isSelfProj || isVisibleAllyProj) && hitEnemy != Entity.Null)
                    {
                        bool canRecord = isSelfProj;
                        if (!canRecord)
                        {
                            try
                            {
                                if (em.Exists(hitEnemy) && em.HasComponent<LocalTransform>(hitEnemy))
                                    canRecord = AIVision.CanSee(me, em.GetComponentData<LocalTransform>(hitEnemy).Position.xz, half);
                                else if (trk.Enemies.TryGetValue(hitEnemy, out var ch))
                                    canRecord = ch.InView && (now - ch.SeenAt) <= 0.5f;
                            }
                            catch { }
                        }
                        if (canRecord)
                        {
                            if (em.Exists(hitEnemy) && em.HasComponent<ObjectDataCD>(hitEnemy) && em.HasComponent<EnemyCD>(hitEnemy))
                                RecordFoughtAndVariant(ReadObjectId(em, hitEnemy), ReadVariation(em, hitEnemy), ReadMelee(em, hitEnemy), unix);
                            else if (trk.Enemies.TryGetValue(hitEnemy, out var cachedHit))
                                RecordFoughtAndVariant(cachedHit.Oid, cachedHit.Variation, cachedHit.Melee, unix);
                        }
                        continue;
                    }

                    if (!inView) continue;
                    if (ResolveEnemyOwner(em, trk, owner, out ObjectID ownerOid, out int ownerVar, out int ownerMelee))
                    {
                        trk.Projs[e] = new ProjSnap
                        {
                            ProjOid = projOid, Owner = owner, OwnerOid = ownerOid, OwnerVar = ownerVar, OwnerMelee = ownerMelee,
                            TargetPos = pos, SeenAt = now, IsMortar = false,
                        };
                        int pid = (int)projOid;
                        RecordPattern(ownerOid, CreaturePatternKind.Range, pid, 0, unix);
                    }
                }
            }
        }
        catch { }
    }

    private static void ScanMortars(
        World server, EntityManager em, Tracker trk, ref AITileReader tileReader, ref bool tileReaderTried,
        float3 me, float2 half, float now, long unix)
    {
        try
        {
            using (var ents = _mortarQ.ToEntityArray(Allocator.Temp))
            using (var mortars = _mortarQ.ToComponentDataArray<MortarProjectileCD>(Allocator.Temp))
            using (var datas = _mortarQ.ToComponentDataArray<ObjectDataCD>(Allocator.Temp))
            using (var trs = _mortarQ.ToComponentDataArray<LocalTransform>(Allocator.Temp))
            {
                for (int i = 0; i < ents.Length; i++)
                {
                    Entity e = ents[i];
                    float3 pos = trs[i].Position;
                    float3 targetPos = mortars[i].targetPosition;
                    if (!AIVision.CanSee(me, pos.xz, half) && !AIVision.CanSee(me, targetPos.xz, half)) continue;
                    if (IsDestroyed(em, e)) continue;
                    trk.LiveProjs.Add(e);
                    ObjectID projOid = datas[i].objectID;

                    Entity owner = Entity.Null;
                    try
                    {
                        if (em.HasComponent<OwnerReferenceCD>(e))
                            owner = AIJumpRead.Resolve(em, em.GetComponentData<OwnerReferenceCD>(e).owner);
                    }
                    catch { }

                    if (ResolveEnemyOwner(em, trk, owner, out ObjectID ownerOid, out int ownerVar, out int ownerMelee))
                    {
                        int pid = (int)projOid;
                        bool hasFloorSpec = TryMortarFloorTile(pid, out TileType tileType, out int tileset);
                        int beforeCount = 0;
                        if (hasFloorSpec)
                        {
                            if (trk.Projs.TryGetValue(e, out var prev))
                                beforeCount = prev.BeforeTileCount;
                            else
                            {
                                var tr = LazyTileReader(server, ref tileReader, ref tileReaderTried);
                                beforeCount = CountMatchingTilesAround(tr, targetPos, me, half, tileType, tileset, trk.LayersScratch);
                            }
                        }
                        trk.Projs[e] = new ProjSnap
                        {
                            ProjOid = projOid, Owner = owner, OwnerOid = ownerOid, OwnerVar = ownerVar, OwnerMelee = ownerMelee,
                            TargetPos = targetPos, SeenAt = now, IsMortar = true,
                            BeforeTileCount = beforeCount, HasFloorTileSpec = hasFloorSpec,
                        };
                        // Cast observation records mortar:<projId> only; floor and summons wait for post-landing evidence.
                        RecordPattern(ownerOid, CreaturePatternKind.Mortar, pid, 0, unix);
                    }
                }
            }
        }
        catch { }
    }

    private static void ScanHatchers(EntityManager em, Tracker trk, float3 me, float2 half, float now)
    {
        trk.LiveHatchers.Clear();
        ObjectID hiveBoss = trk.ActiveBossIds.Contains(3005) ? (ObjectID)3005
            : trk.ActiveBossIds.Contains(3010) ? (ObjectID)3010 : ObjectID.None;

        // Cocoons (o:3007, o:3196): internalState transitions 0 -> 1 -> 2 (spawns) -> 3 (empty shell, stays alive).
        try
        {
            using (var ents = _hatchQ.ToEntityArray(Allocator.Temp))
            using (var hs = _hatchQ.ToComponentDataArray<HatchWhenPlayerNearbyStateCD>(Allocator.Temp))
            using (var datas = _hatchQ.ToComponentDataArray<ObjectDataCD>(Allocator.Temp))
            using (var trs = _hatchQ.ToComponentDataArray<LocalTransform>(Allocator.Temp))
            {
                for (int i = 0; i < ents.Length; i++)
                {
                    Entity e = ents[i];
                    float3 pos = trs[i].Position;
                    if (!AIVision.CanSee(me, pos.xz, half)) continue;
                    if (IsDestroyed(em, e)) continue;
                    trk.LiveHatchers.Add(e);

                    int st = (int)hs[i].internalState;
                    bool triggered = false;
                    if (trk.Hatchers.TryGetValue(e, out var prev))
                    {
                        triggered = prev.Triggered;
                        if (st <= 1) triggered = false;
                        else if (!triggered && (prev.LastInternalState <= 1 || (prev.LastInternalState == 2 && st == 3)))
                        {
                            triggered = true;
                            trk.PendingHatches.Add(new PendingHatch
                            {
                                SourceOid = datas[i].objectID,
                                ExpectedSpawnOid = hs[i].objectToSpawn,
                                Pos = pos,
                                TriggeredAt = now,
                                IsEgg = false,
                            });
                        }
                    }
                    trk.Hatchers[e] = new HatchTrack
                    {
                        SourceOid = datas[i].objectID,
                        ExpectedSpawnOid = hs[i].objectToSpawn,
                        Pos = pos,
                        SeenAt = now,
                        LastInternalState = st,
                        LastHealth = 1,
                        IsEgg = false,
                        Triggered = triggered,
                    };
                }
            }
        }
        catch { }

        // LarvaHiveEgg (o:3006): internalState 0..7 -> 8 (health=0, spawns larvae) -> 0 (reused by boss).
        try
        {
            using (var ents = _eggQ.ToEntityArray(Allocator.Temp))
            using (var eggs = _eggQ.ToComponentDataArray<LarvaHiveEggHatchStateCD>(Allocator.Temp))
            using (var datas = _eggQ.ToComponentDataArray<ObjectDataCD>(Allocator.Temp))
            using (var trs = _eggQ.ToComponentDataArray<LocalTransform>(Allocator.Temp))
            {
                for (int i = 0; i < ents.Length; i++)
                {
                    Entity e = ents[i];
                    float3 pos = trs[i].Position;
                    if (!AIVision.CanSee(me, pos.xz, half)) continue;
                    if (IsDestroyed(em, e)) continue;
                    trk.LiveHatchers.Add(e);

                    int st = (int)eggs[i].internalState;
                    int hp = 1;
                    try { if (em.HasComponent<HealthCD>(e)) hp = em.GetComponentData<HealthCD>(e).health; } catch { }

                    bool triggered = false;
                    if (trk.Hatchers.TryGetValue(e, out var prev))
                    {
                        triggered = prev.Triggered;
                        if (hp > 0 && st >= 1 && st <= 6) triggered = false;
                        bool transitioned = prev.LastInternalState >= 1
                            && (st == 8 || (prev.LastInternalState >= 7 && st == 0) || (prev.LastHealth > 0 && hp <= 0));
                        if (!triggered && transitioned)
                        {
                            triggered = true;
                            trk.PendingHatches.Add(new PendingHatch
                            {
                                SourceOid = datas[i].objectID,
                                BossOid = hiveBoss,
                                Pos = pos,
                                TriggeredAt = now,
                                IsEgg = true,
                            });
                        }
                    }
                    else if (st == 8)
                    {
                        triggered = true;
                        trk.PendingHatches.Add(new PendingHatch
                        {
                            SourceOid = datas[i].objectID,
                            BossOid = hiveBoss,
                            Pos = pos,
                            TriggeredAt = now,
                            IsEgg = true,
                        });
                    }

                    trk.Hatchers[e] = new HatchTrack
                    {
                        SourceOid = datas[i].objectID,
                        Pos = pos,
                        SeenAt = now,
                        LastInternalState = st,
                        LastHealth = hp,
                        IsEgg = true,
                        Triggered = triggered,
                    };
                }
            }
        }
        catch { }

        // Fallback for hatchers that are actually destroyed right as they hatch.
        trk.DeadScratch.Clear();
        foreach (var kv in trk.Hatchers)
        {
            if (trk.LiveHatchers.Contains(kv.Key)) continue;
            var h = kv.Value;
            if (!h.Triggered && now - h.SeenAt <= 0.6f && (h.IsEgg ? h.LastInternalState >= 6 : h.LastInternalState <= 2))
            {
                trk.PendingHatches.Add(new PendingHatch
                {
                    SourceOid = h.SourceOid,
                    BossOid = h.IsEgg ? hiveBoss : ObjectID.None,
                    ExpectedSpawnOid = h.ExpectedSpawnOid,
                    Pos = h.Pos,
                    TriggeredAt = now,
                    IsEgg = h.IsEgg,
                });
            }
            trk.DeadScratch.Add(kv.Key);
        }
        for (int i = 0; i < trk.DeadScratch.Count; i++) trk.Hatchers.Remove(trk.DeadScratch[i]);
    }

    private static void ScanVisibleSummons(EntityManager em, Tracker trk, float3 me, float2 half, float now, long unix)
    {
        bool needScan = trk.ActiveBossIds.Count > 0
            || trk.PendingLands.Count > 0
            || trk.PendingHatches.Count > 0
            || trk.VoidChasers.Count > 0;
        if (!needScan) return;

        trk.LiveChasers.Clear();
        try
        {
            using (var ents = _objQ.ToEntityArray(Allocator.Temp))
            using (var datas = _objQ.ToComponentDataArray<ObjectDataCD>(Allocator.Temp))
            using (var trs = _objQ.ToComponentDataArray<LocalTransform>(Allocator.Temp))
            {
                for (int i = 0; i < ents.Length; i++)
                {
                    int id = (int)datas[i].objectID;
                    if (id <= 0) continue;
                    float3 pos = trs[i].Position;
                    if (!AIVision.CanSee(me, pos.xz, half)) continue;
                    Entity e = ents[i];
                    if (IsDestroyed(em, e)) continue;
                    int variation = datas[i].variation;

                    // Track PlaceablePrefab RobotBossVoidChaser (o:3195) for direct deathSpawn (o:6612:v1).
                    if (id == 3195)
                    {
                        trk.LiveChasers.Add(e);
                        trk.VoidChasers[e] = new VoidChaserSnap { Pos = pos, SeenAt = now };
                    }

                    // Napalm (o:6630) observed near landed RobotBossFireRocketMortarProjectile (o:9333) -> mortarFloor:9333.
                    if (id == 6630 && trk.PendingLands.Count > 0)
                    {
                        for (int p = 0; p < trk.PendingLands.Count; p++)
                        {
                            var land = trk.PendingLands[p];
                            if (land.FloorNoted || (int)land.ProjOid != 9333) continue;
                            if (math.distancesq(pos.xz, land.Pos.xz) <= 6.25f)
                            {
                                RecordPattern(land.OwnerOid, CreaturePatternKind.MortarFloor, 9333, 0, unix);
                                land.FloorNoted = true;
                                trk.PendingLands[p] = land;
                            }
                        }
                    }

                    // Active boss arena summons/beams/shields visible in view (excluding player-owned beams).
                    if (trk.ActiveBossIds.Count > 0
                        && TryBossArenaSummon(em, e, id, variation, trk.ActiveBossIds, out ObjectID bossOid, out CreaturePatternKind kind, out int a1, out int a2))
                    {
                        RecordPattern(bossOid, kind, a1, a2, unix);
                    }

                    // Queue newly visible non-enemy objects (hazards/traps/bombs/chasers) for unified pending matching.
                    if ((IsMortarSummonTarget(id) || id == 5984 || id == 6612) && trk.KnownEntities.Add(e))
                        trk.NewEntitiesScratch.Add(new NewEntity { Oid = datas[i].objectID, Variation = variation, Pos = pos });
                }
            }
        }
        catch { }

        // Detect disappeared RobotBossVoidChaser (o:3195) -> PendingHatch for MovingVoidTrap (o:6612).
        if (trk.VoidChasers.Count > 0)
        {
            trk.DeadScratch.Clear();
            foreach (var kv in trk.VoidChasers)
            {
                if (trk.LiveChasers.Contains(kv.Key)) continue;
                var snap = kv.Value;
                if (now - snap.SeenAt <= 0.6f)
                {
                    trk.PendingHatches.Add(new PendingHatch
                    {
                        SourceOid = (ObjectID)3195,
                        ExpectedSpawnOid = (ObjectID)6612,
                        Pos = snap.Pos,
                        TriggeredAt = now,
                        IsDeathSpawn = true,
                    });
                }
                trk.DeadScratch.Add(kv.Key);
            }
            for (int i = 0; i < trk.DeadScratch.Count; i++) trk.VoidChasers.Remove(trk.DeadScratch[i]);
        }
    }

    private static void CheckPendingLandFloors(
        World server, Tracker trk, ref AITileReader tileReader, ref bool tileReaderTried,
        float3 me, float2 half, long unix)
    {
        for (int i = 0; i < trk.PendingLands.Count; i++)
        {
            var land = trk.PendingLands[i];
            if (land.FloorNoted || !land.HasFloorTileSpec) continue;
            int projId = (int)land.ProjOid;
            if (!TryMortarFloorTile(projId, out TileType tileType, out int tileset)) continue;
            var tr = LazyTileReader(server, ref tileReader, ref tileReaderTried);
            int curCount = CountMatchingTilesAround(tr, land.Pos, me, half, tileType, tileset, trk.LayersScratch);
            if (curCount > land.BeforeTileCount)
            {
                RecordPattern(land.OwnerOid, CreaturePatternKind.MortarFloor, projId, 0, unix);
                land.FloorNoted = true;
                trk.PendingLands[i] = land;
            }
        }
    }

    private static void MatchNewEntityToPending(Tracker trk, ObjectID oid, int variation, float3 pos, float now, long unix)
    {
        int id = (int)oid;
        if (id <= 0) return;

        if (IsMortarSummonTarget(id))
        {
            for (int p = 0; p < trk.PendingLands.Count; p++)
            {
                var land = trk.PendingLands[p];
                if (now - land.LandedAt > PendingWindowSec) continue;
                if (!IsMortarSummonPair((int)land.ProjOid, id)) continue;
                if (math.distancesq(pos.xz, land.Pos.xz) <= 9.0f)
                    RecordPattern(land.OwnerOid, CreaturePatternKind.Summon, id, variation, unix);
            }
        }

        for (int h = 0; h < trk.PendingHatches.Count; h++)
        {
            var ht = trk.PendingHatches[h];
            if (now - ht.TriggeredAt > PendingWindowSec) continue;
            float maxDistSq = ht.IsDeathSpawn ? 4.0f : 9.0f;
            if (math.distancesq(pos.xz, ht.Pos.xz) > maxDistSq) continue;

            if (ht.IsEgg)
            {
                if (id == 3001 || id == 3002 || id == 3004)
                {
                    RecordPattern(ht.SourceOid, CreaturePatternKind.Summon, id, variation, unix);
                    if (ht.BossOid != ObjectID.None)
                        RecordPattern(ht.BossOid, CreaturePatternKind.Summon, id, variation, unix);
                }
            }
            else if (ht.ExpectedSpawnOid != ObjectID.None && oid == ht.ExpectedSpawnOid)
            {
                RecordPattern(ht.SourceOid, CreaturePatternKind.Summon, id, variation, unix);
            }
        }
    }

    private static bool IsNonMeleeAttackState(StateID st)
    {
        switch (st)
        {
            case StateID.JumpAttack:
            case StateID.SlimeBossJump:
            case StateID.SlimeBossTauntJump:
            case StateID.Charge:
            case StateID.ScarabBossCharge:
            case StateID.RangeAttack:
            case StateID.ShootMortarProjectile:
            case StateID.Explode:
            case StateID.BeamAttack:
            case StateID.RayAttack:
            case StateID.ScarabBossBuried:
            case StateID.HydraBossBuriedCombat:
            case StateID.GiantCicadaBossSlamArms:
            case StateID.SnakeBossMove:
            case StateID.BirdBossSpawnBeams:
            case StateID.BirdBossSpawnStones:
            case StateID.ScarabBossSpawnBombScarabs:
            case StateID.OctopusBossSpawnTentacles:
            case StateID.CoreBossSpawnBeams:
            case StateID.CoreBossSpawnVoid:
                return true;
            default:
                return false;
        }
    }

    private static void ProcessPlayerRecentAttackers(
        EntityManager em, Entity targetPlayer, Tracker trk,
        ref long lastDamageTick, ref long lastHitTick, bool primeOnly, long unix)
    {
        if (targetPlayer == Entity.Null || !em.Exists(targetPlayer)) return;
        try
        {
            long dmgTick = -1;
            if (em.HasComponent<LastDamageTakenTimeCD>(targetPlayer))
            {
                var t = em.GetComponentData<LastDamageTakenTimeCD>(targetPlayer).lastDamageTick;
                if (t.IsValid) dmgTick = t.TickIndexForValidTick;
            }
            bool dmgAdvanced = dmgTick > 0 && dmgTick > lastDamageTick;

            if (!em.HasBuffer<PlayerRecentAttackersBuffer>(targetPlayer))
            {
                if (dmgTick > lastDamageTick) lastDamageTick = dmgTick;
                return;
            }

            var rec = em.GetBuffer<PlayerRecentAttackersBuffer>(targetPlayer, true);
            long maxTick = lastHitTick;
            if (primeOnly)
            {
                for (int i = 0; i < rec.Length; i++)
                {
                    if (!rec[i].Tick.IsValid) continue;
                    long tick = rec[i].Tick.TickIndexForValidTick;
                    if (tick > maxTick) maxTick = tick;
                }
                lastHitTick = maxTick;
                if (dmgTick > lastDamageTick) lastDamageTick = dmgTick;
                return;
            }

            for (int i = 0; i < rec.Length; i++)
            {
                if (!rec[i].Tick.IsValid) continue;
                long tick = rec[i].Tick.TickIndexForValidTick;
                if (tick <= lastHitTick) continue;
                if (tick > maxTick) maxTick = tick;

                // Attribute only ticks matching an advancing LastDamageTakenTimeCD (excludes dodges and non-hit damage).
                bool hitDamaged = dmgAdvanced && tick <= dmgTick && dmgTick - tick <= 2;
                if (!hitDamaged) continue;

                AttributeAttackerHit(em, trk, rec[i].attacker, unix);
            }
            lastHitTick = maxTick;
            if (dmgTick > lastDamageTick) lastDamageTick = dmgTick;
        }
        catch { }
    }

    private static void ProcessRecentAttackers(EntityManager em, Entity player, Tracker trk, long unix)
    {
        ProcessPlayerRecentAttackers(em, player, trk, ref trk.LastDamageTick, ref trk.LastHitTick, false, unix);
    }

    private static void ProcessVisibleAllyAttackers(EntityManager em, Tracker trk, long unix)
    {
        foreach (var ally in trk.VisibleAllies)
        {
            try
            {
                if (!trk.AllyCursors.TryGetValue(ally, out var cursor))
                {
                    cursor = new AllyHurtCursor { LastHitTick = -1, LastDamageTick = -1 };
                    ProcessPlayerRecentAttackers(em, ally, trk, ref cursor.LastDamageTick, ref cursor.LastHitTick, true, unix);
                    trk.AllyCursors[ally] = cursor;
                }
                else
                {
                    ProcessPlayerRecentAttackers(em, ally, trk, ref cursor.LastDamageTick, ref cursor.LastHitTick, false, unix);
                    trk.AllyCursors[ally] = cursor;
                }
            }
            catch { }
        }
    }

    private static void AttributeAttackerHit(EntityManager em, Tracker trk, Entity attacker, long unix)
    {
        if (attacker == Entity.Null) return;
        try
        {
            bool exists = em.Exists(attacker);
            // Case 1: Mortar projectile hit.
            if (exists && em.HasComponent<MortarProjectileCD>(attacker))
            {
                ObjectID projOid = ReadObjectId(em, attacker);
                Entity owner = em.HasComponent<OwnerReferenceCD>(attacker) ? AIJumpRead.Resolve(em, em.GetComponentData<OwnerReferenceCD>(attacker).owner) : Entity.Null;
                if (ResolveEnemyOwner(em, trk, owner, out ObjectID oid, out int variation, out int melee))
                {
                    RecordFoughtAndVariant(oid, variation, melee, unix);
                    RecordPattern(oid, CreaturePatternKind.Mortar, (int)projOid, 0, unix);
                }
                else if (trk.Projs.TryGetValue(attacker, out var cp) && cp.OwnerOid != ObjectID.None)
                {
                    RecordFoughtAndVariant(cp.OwnerOid, cp.OwnerVar, cp.OwnerMelee, unix);
                    RecordPattern(cp.OwnerOid, CreaturePatternKind.Mortar, (int)cp.ProjOid, 0, unix);
                }
                return;
            }
            // Case 2: Standard projectile hit.
            if (exists && em.HasComponent<ProjectileCD>(attacker))
            {
                ObjectID projOid = ReadObjectId(em, attacker);
                Entity owner = em.HasComponent<OwnerReferenceCD>(attacker) ? AIJumpRead.Resolve(em, em.GetComponentData<OwnerReferenceCD>(attacker).owner) : Entity.Null;
                if (ResolveEnemyOwner(em, trk, owner, out ObjectID oid, out int variation, out int melee))
                {
                    RecordFoughtAndVariant(oid, variation, melee, unix);
                    RecordPattern(oid, CreaturePatternKind.Range, (int)projOid, 0, unix);
                }
                else if (trk.Projs.TryGetValue(attacker, out var cp) && cp.OwnerOid != ObjectID.None)
                {
                    RecordFoughtAndVariant(cp.OwnerOid, cp.OwnerVar, cp.OwnerMelee, unix);
                    RecordPattern(cp.OwnerOid, CreaturePatternKind.Range, (int)cp.ProjOid, 0, unix);
                }
                return;
            }
            // Case 3: Cached destroyed projectile/mortar hit.
            if (trk.Projs.TryGetValue(attacker, out var cachedProj) && cachedProj.OwnerOid != ObjectID.None)
            {
                RecordFoughtAndVariant(cachedProj.OwnerOid, cachedProj.OwnerVar, cachedProj.OwnerMelee, unix);
                RecordPattern(cachedProj.OwnerOid,
                    cachedProj.IsMortar ? CreaturePatternKind.Mortar : CreaturePatternKind.Range,
                    (int)cachedProj.ProjOid, 0, unix);
                return;
            }
            // Case 4: Live enemy direct hit.
            if (exists && em.HasComponent<EnemyCD>(attacker) && em.HasComponent<ObjectDataCD>(attacker))
            {
                ObjectID oid = ReadObjectId(em, attacker);
                int variation = ReadVariation(em, attacker);
                int melee = ReadMelee(em, attacker);
                RecordFoughtAndVariant(oid, variation, melee, unix);
                bool hasExplode = em.HasComponent<ExplodeOnImpactWithEntityCD>(attacker);
                bool hasTouch = em.HasComponent<TouchAttackCD>(attacker);
                bool hasCont = em.HasComponent<AttackContinuouslyCD>(attacker);
                bool hasSnake = em.HasComponent<SnakeMovementStateCD>(attacker);
                if (hasExplode) RecordPattern(oid, CreaturePatternKind.ExplodeOnImpact, 0, 0, unix);
                if (hasTouch) RecordPattern(oid, CreaturePatternKind.Touch, 0, 0, unix);
                if (hasCont) RecordPattern(oid, CreaturePatternKind.Continuous, 0, 0, unix);
                if (hasSnake) RecordPattern(oid, CreaturePatternKind.Snake, 0, 0, unix);
                bool nonMeleeState = false;
                if (em.HasComponent<StateInfoCD>(attacker))
                {
                    StateID st = em.GetComponentData<StateInfoCD>(attacker).currentState;
                    ObserveStatePattern(em, attacker, oid, st, unix);
                    nonMeleeState = IsNonMeleeAttackState(st);
                }
                if (melee > 0 && !hasExplode && !hasTouch && !hasCont && !hasSnake && !nonMeleeState)
                    RecordPattern(oid, CreaturePatternKind.Melee, 0, 0, unix);
                return;
            }
            // Case 5: Cached enemy that died on impact (e.g. AcidLarva ExplodeOnImpactWithEntityCD).
            if (trk.Enemies.TryGetValue(attacker, out var snap) && snap.Oid != ObjectID.None)
            {
                RecordFoughtAndVariant(snap.Oid, snap.Variation, snap.Melee, unix);
                if (snap.HasExplodeOnImpact) RecordPattern(snap.Oid, CreaturePatternKind.ExplodeOnImpact, 0, 0, unix);
                if (snap.HasTouch) RecordPattern(snap.Oid, CreaturePatternKind.Touch, 0, 0, unix);
                if (snap.HasContinuous) RecordPattern(snap.Oid, CreaturePatternKind.Continuous, 0, 0, unix);
                if (snap.HasSnake) RecordPattern(snap.Oid, CreaturePatternKind.Snake, 0, 0, unix);
                if (snap.Melee > 0 && !snap.HasExplodeOnImpact && !snap.HasTouch && !snap.HasContinuous && !snap.HasSnake)
                    RecordPattern(snap.Oid, CreaturePatternKind.Melee, 0, 0, unix);
            }
        }
        catch { }
    }

    private static bool ResolveEnemyOwner(EntityManager em, Tracker trk, Entity owner, out ObjectID oid, out int variation, out int melee)
    {
        oid = ObjectID.None;
        variation = 0;
        melee = 0;
        if (owner == Entity.Null) return false;
        try
        {
            if (em.Exists(owner) && em.HasComponent<EnemyCD>(owner) && em.HasComponent<ObjectDataCD>(owner))
            {
                oid = ReadObjectId(em, owner);
                variation = ReadVariation(em, owner);
                melee = ReadMelee(em, owner);
                return oid != ObjectID.None;
            }
        }
        catch { }
        if (trk.Enemies.TryGetValue(owner, out var snap) && snap.Oid != ObjectID.None)
        {
            oid = snap.Oid;
            variation = snap.Variation;
            melee = snap.Melee;
            return true;
        }
        return false;
    }

    private static bool HasAnyPlayerNear(World server, float3 pos, float radius)
    {
        try
        {
            float rSq = radius * radius;
            var pq = CombatScriptSkill.EnsureAllyPlayerQuery(server);
            using (var trs = pq.ToComponentDataArray<LocalTransform>(Allocator.Temp))
            {
                for (int i = 0; i < trs.Length; i++)
                    if (math.distancesq(trs[i].Position.xz, pos.xz) <= rSq) return true;
            }
        }
        catch { }
        return false;
    }

    // Per-frame hook from AICombatSense.Read to catch short visible attack states and hits between 0.25s ticks.
    internal static void ObserveCombatSense(EntityManager em, Entity player, AICombatSense.Reads st)
    {
        if (st == null || player == Entity.Null) return;
        string world = AIPlayerSpikeMod.WorldId;
        if (string.IsNullOrEmpty(world)) return;
        long unix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var trk = GetTracker(world);
        float3 me = st.Me;
        float2 half = AIVision.HalfExtents();
        for (int i = 0; i < st.Foes.Count; i++)
        {
            var f = st.Foes[i];
            if (f == null || f.Id == ObjectID.None) continue;
            if (!AIVision.CanSee(me, f.Pos.xz, half)) continue;
            if (!em.Exists(f.E)) continue;
            try
            {
                if (em.HasComponent<StateInfoCD>(f.E))
                    ObserveStatePattern(em, f.E, f.Id, em.GetComponentData<StateInfoCD>(f.E).currentState, unix);
            }
            catch { }
        }
        if (st.Measure != null && st.Measure.FrameRecHits.Count > 0)
            ProcessRecentAttackers(em, player, trk, unix);
    }

    // Per-frame hook from AICombatBossRead.FillBossFrame for visible boss state, enrage, and teleport observation.
    internal static void ObserveBossFrame(
        EntityManager em, float3 mePos, Entity bossEntity, ObjectID bossOid, float3 bossPos,
        StateID curState, bool enraged, bool justTeleported)
    {
        if (bossOid == ObjectID.None) return;
        if (!AIVision.CanSee(mePos, bossPos.xz, AIVision.HalfExtents())) return;
        long unix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        ObserveStatePattern(em, bossEntity, bossOid, curState, unix);
        if (enraged) RecordPattern(bossOid, CreaturePatternKind.Enrage, 0, 0, unix);
        if (justTeleported) RecordPattern(bossOid, CreaturePatternKind.Teleport, 0, 0, unix);
    }

    // Direct melee swing hit hook from CombatScriptSkill.TryAttributeMeleeDamage.
    internal static void NotePlayerMeleeHit(EntityManager em, Entity enemy)
    {
        if (enemy == Entity.Null) return;
        try
        {
            if (!em.Exists(enemy) || !em.HasComponent<ObjectDataCD>(enemy)) return;
            long unix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            RecordFoughtAndVariant(ReadObjectId(em, enemy), ReadVariation(em, enemy), ReadMelee(em, enemy), unix);
        }
        catch { }
    }
}
