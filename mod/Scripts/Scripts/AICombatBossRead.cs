// Reads boss ECS state, host engagement signals, single-source attempt tracking, arena hazards, and priority targets.
using System;
using System.Collections.Generic;
using Pug.Properties;
using PugTilemap;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;

public static class AICombatBossRead
{
    public struct ActiveBossMarker
    {
        public ObjectID BossId;
        public float3 Pos;
    }

    public static float MaxBossScanRange => AICombatBoss.MaxBossScanRange;

    private const float AttemptMatchRadius = 25f;
    private const float RecoveryRetryCooldownSeconds = 60f;
    private const float RecoveryRetryMinHpFrac = 0.70f;
    private const float HostHitMemorySeconds = 15f;
    private const float AllowGraceSeconds = 5f;
    private const float ApproachBlockedSeconds = 5f;
    private const float HostCacheSeconds = 0.5f;

    private const int PropContinuousHitRadius = 2123037233;

    private static readonly (float distSq, BossHazard hazard)[] _contHazardBuf = new (float, BossHazard)[32];

    private sealed class AttemptRecord
    {
        public ObjectID BossId;
        public int2 ArenaTile;
        public Entity BossEntity;
        public int Downs;
        public bool GaveUp;
        public float GaveUpAt;
        public string Why = "";
        public BossPatrolPassTracker PassTracker;
    }

    private static World _combatQWorld;
    private static EntityQuery _mortarQ;
    private static EntityQuery _contHazardQ;
    private static EntityQuery _projQ;
    private static bool _hasCombatQ;

    private static World _markerQWorld;
    private static EntityQuery _mapMarkerQ;
    private static bool _hasMarkerQ;

    private static World _hostWorld;
    private static Entity _hostCached = Entity.Null;
    private static float _hostCachedAt = -99f;

    private static string _stateWorld = "";
    private static readonly Dictionary<string, List<AttemptRecord>> _attempts = new Dictionary<string, List<AttemptRecord>>(StringComparer.Ordinal);
    private static readonly Dictionary<(string agent, int entityIndex), float> _hostHitAt = new Dictionary<(string, int), float>();
    private static readonly Dictionary<(string agent, int entityIndex), float> _allowGraceUntil = new Dictionary<(string, int), float>();
    private static readonly Dictionary<(string agent, int entityIndex), float> _approachBlockedUntil = new Dictionary<(string, int), float>();
    private static readonly Dictionary<string, (float checkedAt, bool ok)> _recoveryRetryCache = new Dictionary<string, (float, bool)>(StringComparer.Ordinal);

    private static string AgentKey() => AIAgent.Cur != null ? (AIAgent.Cur.Id ?? "") : "";

    private static void EnsureWorldState()
    {
        string world = AIPlayerSpikeMod.WorldId ?? "";
        if (world == _stateWorld) return;
        _stateWorld = world;
        _attempts.Clear();
        _hostHitAt.Clear();
        _allowGraceUntil.Clear();
        _approachBlockedUntil.Clear();
        _recoveryRetryCache.Clear();
        _passByTrack.Clear();
    }

    private static void SafeDisposeQuery(ref EntityQuery q)
    {
        try { q.Dispose(); } catch { }
        q = default;
    }

    private static void EnsureMarkerQuery(World server)
    {
        if (_hasMarkerQ && _markerQWorld == server && server != null && server.IsCreated) return;
        if (_hasMarkerQ)
        {
            if (_markerQWorld != null && _markerQWorld.IsCreated)
                SafeDisposeQuery(ref _mapMarkerQ);
            else
                _mapMarkerQ = default;
            _hasMarkerQ = false;
            _markerQWorld = null;
        }
        var em = server.EntityManager;
        _mapMarkerQ = em.CreateEntityQuery(new EntityQueryDesc
        {
            All = new[]
            {
                ComponentType.ReadOnly<MapMarkerCD>(),
                ComponentType.ReadOnly<LocalTransform>(),
            },
            None = new[]
            {
                ComponentType.ReadOnly<EntityDestroyedCD>(),
            },
        });
        _markerQWorld = server;
        _hasMarkerQ = true;
    }

    private static void EnsureCombatQueries(World server)
    {
        if (_hasCombatQ && _combatQWorld == server && server != null && server.IsCreated) return;
        if (_hasCombatQ)
        {
            if (_combatQWorld != null && _combatQWorld.IsCreated)
            {
                SafeDisposeQuery(ref _mortarQ);
                SafeDisposeQuery(ref _contHazardQ);
                SafeDisposeQuery(ref _projQ);
            }
            else
            {
                _mortarQ = default;
                _contHazardQ = default;
                _projQ = default;
            }
            _hasCombatQ = false;
            _combatQWorld = null;
        }
        var em = server.EntityManager;
        EntityQuery mortarQ = default, contHazardQ = default, projQ = default;
        try
        {
            mortarQ = em.CreateEntityQuery(ComponentType.ReadOnly<MortarProjectileCD>(), ComponentType.ReadOnly<LocalTransform>());
            contHazardQ = em.CreateEntityQuery(ComponentType.ReadOnly<AttackContinuouslyCD>(), ComponentType.ReadOnly<LocalTransform>());
            projQ = em.CreateEntityQuery(ComponentType.ReadOnly<ProjectileCD>(), ComponentType.ReadOnly<LocalTransform>());
            _mortarQ = mortarQ;
            _contHazardQ = contHazardQ;
            _projQ = projQ;
            _combatQWorld = server;
            _hasCombatQ = true;
        }
        catch
        {
            SafeDisposeQuery(ref mortarQ);
            SafeDisposeQuery(ref contHazardQ);
            SafeDisposeQuery(ref projQ);
            throw;
        }
    }

    // Finds the first active UniqueBoss map marker matching bossId (Disabled and destroyed markers are excluded by the query).
    public static bool TryFindActiveBossMarker(World server, ObjectID bossId, out float3 pos)
    {
        pos = float3.zero;
        if (server == null || !server.IsCreated || bossId == ObjectID.None) return false;
        try
        {
            EnsureMarkerQuery(server);
            using (var markers = _mapMarkerQ.ToComponentDataArray<MapMarkerCD>(Allocator.Temp))
            using (var xfs = _mapMarkerQ.ToComponentDataArray<LocalTransform>(Allocator.Temp))
            {
                int n = math.min(markers.Length, xfs.Length);
                for (int i = 0; i < n; i++)
                {
                    var m = markers[i];
                    if (m.mapMarkerType == MapMarkerType.UniqueBoss && m.uniqueMarkerId == bossId)
                    {
                        float3 p = xfs[i].Position;
                        if (!math.all(math.isfinite(p.xz))) continue;
                        pos = p;
                        return true;
                    }
                }
            }
        }
        catch { }
        return false;
    }

    // Finds the nearest active UniqueBoss map marker matching bossId within maxRadius of nearTile.
    public static bool TryFindActiveBossMarkerNear(World server, ObjectID bossId, int2 nearTile, float maxRadius, out float3 pos)
    {
        pos = float3.zero;
        if (server == null || !server.IsCreated || bossId == ObjectID.None || maxRadius < 0f) return false;
        try
        {
            EnsureMarkerQuery(server);
            bool found = false;
            float bestDist = maxRadius + 1e-3f;
            float2 center = (float2)nearTile;
            using (var markers = _mapMarkerQ.ToComponentDataArray<MapMarkerCD>(Allocator.Temp))
            using (var xfs = _mapMarkerQ.ToComponentDataArray<LocalTransform>(Allocator.Temp))
            {
                int n = math.min(markers.Length, xfs.Length);
                for (int i = 0; i < n; i++)
                {
                    var m = markers[i];
                    if (m.mapMarkerType != MapMarkerType.UniqueBoss || m.uniqueMarkerId != bossId) continue;
                    float3 p = xfs[i].Position;
                    if (!math.all(math.isfinite(p.xz))) continue;
                    float d = math.distance(p.xz, center);
                    if (d <= bestDist)
                    {
                        bestDist = d;
                        pos = p;
                        found = true;
                    }
                }
            }
            return found;
        }
        catch { }
        return false;
    }

    // Collects active UniqueBoss map markers for supported bosses; mobile single bosses deduplicate by ID while static bosses keep distinct locations beyond SameRadius.
    public static void CollectActiveBossMarkers(World server, List<ActiveBossMarker> dst)
    {
        if (dst == null) return;
        dst.Clear();
        if (server == null || !server.IsCreated) return;
        try
        {
            EnsureMarkerQuery(server);
            using (var markers = _mapMarkerQ.ToComponentDataArray<MapMarkerCD>(Allocator.Temp))
            using (var xfs = _mapMarkerQ.ToComponentDataArray<LocalTransform>(Allocator.Temp))
            {
                int n = math.min(markers.Length, xfs.Length);
                for (int i = 0; i < n; i++)
                {
                    var m = markers[i];
                    if (m.mapMarkerType != MapMarkerType.UniqueBoss) continue;
                    if (!AICombatBoss.IsSupported((int)m.uniqueMarkerId)) continue;
                    float3 p = xfs[i].Position;
                    if (!math.all(math.isfinite(p.xz))) continue;
                    bool isMobileSingle = AICombatBoss.IsMobileSingle((int)m.uniqueMarkerId);
                    bool dup = false;
                    for (int j = 0; j < dst.Count; j++)
                    {
                        if (dst[j].BossId != m.uniqueMarkerId) continue;
                        if (isMobileSingle || math.distance(dst[j].Pos.xz, p.xz) <= AIBossMemRules.SameRadius)
                        {
                            dup = true;
                            break;
                        }
                    }
                    if (dup) continue;
                    dst.Add(new ActiveBossMarker { BossId = m.uniqueMarkerId, Pos = p });
                }
            }
        }
        catch { }
    }

    private static Entity CachedHostEntity(World server, float now)
    {
        if (server == null || !server.IsCreated) return Entity.Null;
        var em = server.EntityManager;
        if (_hostWorld == server && now - _hostCachedAt < HostCacheSeconds && now >= _hostCachedAt)
        {
            if (_hostCached == Entity.Null || em.Exists(_hostCached))
                return _hostCached;
        }
        _hostWorld = server;
        _hostCachedAt = now;
        _hostCached = AIBody.HostEntity(server);
        return _hostCached;
    }

    // Returns true when an entity has DontDropLootCD enabled (e.g. non-combat despawn).
    public static bool IsDespawnNoLoot(EntityManager em, Entity e)
    {
        try
        {
            return e != Entity.Null && em.Exists(e) && em.HasComponent<DontDropLootCD>(e) && em.IsComponentEnabled<DontDropLootCD>(e);
        }
        catch
        {
            return false;
        }
    }

    // ------------------------------------------------------------------ sense range and effective distance

    // Checks whether a boss entity is within its sense range, expanding for multi-segment bosses whose body reaches within sense range.
    public static bool IsBossInSenseRange(EntityManager em, Entity e, ObjectID id, float3 me, float3 headPos, float headDist)
    {
        if (AICombatBoss.TryGetSpec((int)id, out var spec))
        {
            float senseRange = spec.SenseRange > 0f ? spec.SenseRange : AICombatBoss.BossSenseRange;
            if (headDist <= senseRange) return true;
            if (spec.HasMultiSegments || spec.SegmentHeadSlack > 0f)
            {
                if (headDist > senseRange + spec.SegmentHeadSlack) return false;
                return MinSegmentDist(em, e, me, headPos, headDist) <= senseRange;
            }
            return false;
        }
        return headDist <= AICombatBoss.BossSenseRange;
    }

    // Frame-isolated segment position tracking for non-target multi-segment boss pass-by sweep detection.
    // Reuses the same (PrevPos, CurPos) pair across multiple calls or AI agents within the same frame.
    private struct PassByTrack { public int LastFrame; public float2 PrevPos; public float2 CurPos; }
    private static readonly Dictionary<(int idx, int ver), PassByTrack> _passByTrack = new Dictionary<(int, int), PassByTrack>();
    private static readonly List<AICombatBoss.PassBySegment> _passBySegScratch = new List<AICombatBoss.PassBySegment>(16);

    private static float2 ReadPassByPrev(Entity seg, float2 curPos, int frame)
    {
        var key = (seg.Index, seg.Version);
        if (_passByTrack.TryGetValue(key, out var tr))
        {
            if (tr.LastFrame == frame) return tr.PrevPos;
            float2 prev = math.distancesq(tr.CurPos, curPos) > 25f ? curPos : tr.CurPos;
            _passByTrack[key] = new PassByTrack { LastFrame = frame, PrevPos = prev, CurPos = curPos };
            return prev;
        }
        if (_passByTrack.Count > 128) _passByTrack.Clear();
        _passByTrack[key] = new PassByTrack { LastFrame = frame, PrevPos = curPos, CurPos = curPos };
        return curPos;
    }

    // Evaluates whether a non-target patrolling multi-segment boss (e.g., Ghorm) intersects the character's position
    // or travel sweep, returning a lateral sidestep direction without triggering boss combat or boss-flee reporting.
    public static bool TryReadNonTargetPassByDodge(
        World server, Entity player, AICombatSense.Reads sense, float now,
        out float2 dodgeMove, out Entity bossEntity, out string bossName,
        bool includeNonAllowedTargets = false)
    {
        dodgeMove = float2.zero;
        bossEntity = Entity.Null;
        bossName = "";
        if (sense == null || sense.Foes == null || sense.Foes.Count == 0) return false;
        EnsureWorldState();
        var em = server.EntityManager;
        float3 me = sense.Me;
        int frame = Time.frameCount;
        CombatGround g = sense.Ground != null && sense.Ground.Built ? sense.Ground : AICombatSense.Ground(server, player, sense, now);

        for (int i = 0; i < sense.Foes.Count; i++)
        {
            var f = sense.Foes[i];
            if (f == null || f.Hp <= 0 || f.E == Entity.Null || !em.Exists(f.E)) continue;
            if (!AICombatBoss.TryGetSpec((int)f.Id, out var spec) || !spec.HasMultiSegments) continue;
            if (f.TargetsMe && (!includeNonAllowedTargets || IsBossAllowed(server, f.E, f.Id, f.Pos))) continue;

            float3 headPos = f.Pos;
            bool headValid = math.all(math.isfinite(headPos.xz));
            bool hasSnake = em.HasComponent<SnakeMovementStateCD>(f.E);
            SnakeMovementStateCD snake = hasSnake ? em.GetComponentData<SnakeMovementStateCD>(f.E) : default;
            float segRadius = AICombatBoss.GhormSegmentHazardRadius;
            if (hasSnake && math.isfinite(snake.attackRadius) && snake.attackRadius > 0.5f)
                segRadius = math.max(segRadius, snake.attackRadius + 0.9f);

            bool hasDir = false;
            float2 dir = float2.zero;
            if (hasSnake && headValid)
            {
                dir = snake.facingDirection.xz;
                if (!math.all(math.isfinite(dir)) || math.lengthsq(dir) <= 1e-4f) dir = snake.currentDirection.xz;
                if (math.all(math.isfinite(dir)) && math.lengthsq(dir) > 1e-4f) { dir = math.normalize(dir); hasDir = true; }
            }

            _passBySegScratch.Clear();
            if (em.HasBuffer<SnakeSegmentsBuffer>(f.E))
            {
                var segs = em.GetBuffer<SnakeSegmentsBuffer>(f.E, true);
                for (int s = 0; s < segs.Length; s++)
                {
                    Entity se = segs[s].segment;
                    if (se == Entity.Null || !em.Exists(se) || !em.HasComponent<LocalTransform>(se)) continue;
                    float3 sp = em.GetComponentData<LocalTransform>(se).Position;
                    if (!math.all(math.isfinite(sp.xz))) continue;
                    float2 prev = ReadPassByPrev(se, sp.xz, frame);
                    _passBySegScratch.Add(new AICombatBoss.PassBySegment { X = sp.x, Y = sp.z, PrevX = prev.x, PrevY = prev.y, Radius = segRadius });
                }
            }
            if (_passBySegScratch.Count == 0 && headValid)
            {
                float2 prev = ReadPassByPrev(f.E, headPos.xz, frame);
                _passBySegScratch.Add(new AICombatBoss.PassBySegment { X = headPos.x, Y = headPos.z, PrevX = prev.x, PrevY = prev.y, Radius = segRadius });
            }

            float lineLen = AICombatBoss.GhormPatrolLineLen;
            float lineHalfW = AICombatBoss.GhormLineHalfW;
            float backCorridorLen = (spec.HasMultiSegments && _passBySegScratch.Count < 2) ? 18f : 2.5f;
            if (AICombatBoss.EvaluateNonTargetPassBy(
                me.x, me.z, headPos.x, headPos.z, dir.x, dir.y, hasDir, lineLen, lineHalfW,
                _passBySegScratch, g, out float mx, out float my, backCorridorLen))
            {
                dodgeMove = new float2(mx, my);
                bossEntity = f.E;
                bossName = f.Name ?? f.Id.ToString();
                return true;
            }
        }
        return false;
    }

    // Returns the shortest distance from me to the boss, checking body segments when present.
    public static float EffectiveBossDist(EntityManager em, Entity e, ObjectID id, float3 me, float3 headPos, float headDist)
        => MinSegmentDist(em, e, me, headPos, headDist);

    private static float MinSegmentDist(EntityManager em, Entity e, float3 me, float3 headPos, float headDist)
    {
        float best = math.isfinite(headDist)
            ? headDist
            : (math.all(math.isfinite(headPos.xz)) ? math.distance(me.xz, headPos.xz) : float.MaxValue);
        try
        {
            if (e != Entity.Null && em.Exists(e) && em.HasBuffer<SnakeSegmentsBuffer>(e))
            {
                var segs = em.GetBuffer<SnakeSegmentsBuffer>(e, true);
                for (int i = 0; i < segs.Length; i++)
                {
                    Entity seg = segs[i].segment;
                    if (seg == Entity.Null || !em.Exists(seg) || !em.HasComponent<LocalTransform>(seg)) continue;
                    float3 sp = em.GetComponentData<LocalTransform>(seg).Position;
                    if (!math.all(math.isfinite(sp.xz))) continue;
                    float d = math.distance(me.xz, sp.xz);
                    if (d < best) best = d;
                }
            }
        }
        catch { }
        return best;
    }

    // ------------------------------------------------------------------ single-source boss attempt state

    private static int2 NormalizeAttemptTile(ObjectID bossId, int2 arenaTile)
        => AICombatBoss.IsMobileSingle((int)bossId) ? int2.zero : arenaTile;

    private static bool IsSameLiveBoss(EntityManager em, Entity e, ObjectID bossId)
    {
        try
        {
            if (e == Entity.Null || !em.Exists(e)) return false;
            if (!em.HasComponent<ObjectDataCD>(e) || em.GetComponentData<ObjectDataCD>(e).objectID != bossId) return false;
            if (em.HasComponent<EntityDestroyedCD>(e) && em.IsComponentEnabled<EntityDestroyedCD>(e)) return false;
            if (em.HasComponent<HealthCD>(e) && em.GetComponentData<HealthCD>(e).health <= 0) return false;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void ResetAttemptState(AttemptRecord rec, Entity newEntity)
    {
        rec.BossEntity = newEntity;
        rec.Downs = 0;
        rec.GaveUp = false;
        rec.GaveUpAt = 0f;
        rec.Why = "";
        rec.PassTracker.Reset();
    }

    private static void SyncMobileBossEntity(AttemptRecord rec, Entity bossEntity)
    {
        if (rec == null || !AICombatBoss.IsMobileSingle((int)rec.BossId)) return;
        if (bossEntity != Entity.Null)
        {
            if (rec.BossEntity != Entity.Null && rec.BossEntity != bossEntity)
                ResetAttemptState(rec, bossEntity);
            else
                rec.BossEntity = bossEntity;
            return;
        }
        if (rec.BossEntity != Entity.Null)
        {
            var server = Manager.ecs != null ? Manager.ecs.ServerWorld : null;
            if (server != null && server.IsCreated && !IsSameLiveBoss(server.EntityManager, rec.BossEntity, rec.BossId))
                ResetAttemptState(rec, Entity.Null);
        }
    }

    private static AttemptRecord FindAttempt(string agent, ObjectID bossId, int2 arenaTile)
    {
        if (!_attempts.TryGetValue(agent, out var list) || list.Count == 0) return null;
        AttemptRecord best = null;
        float bestDist = AttemptMatchRadius + 1e-3f;
        for (int i = 0; i < list.Count; i++)
        {
            var r = list[i];
            if (!AICombatBoss.AttemptMatches((int)bossId, arenaTile.x, arenaTile.y, (int)r.BossId, r.ArenaTile.x, r.ArenaTile.y, AttemptMatchRadius, out float d))
                continue;
            if (d <= bestDist)
            {
                bestDist = d;
                best = r;
            }
        }
        return best;
    }

    private static AttemptRecord GetOrCreateAttempt(string agent, ObjectID bossId, int2 arenaTile, Entity bossEntity = default)
    {
        if (!_attempts.TryGetValue(agent, out var list))
        {
            list = new List<AttemptRecord>(4);
            _attempts[agent] = list;
        }
        var rec = FindAttempt(agent, bossId, arenaTile);
        if (rec != null)
        {
            if (rec.BossId == ObjectID.None && bossId != ObjectID.None) rec.BossId = bossId;
            SyncMobileBossEntity(rec, bossEntity);
            return rec;
        }
        if (list.Count >= 32) list.RemoveAt(0);
        rec = new AttemptRecord
        {
            BossId = bossId,
            ArenaTile = NormalizeAttemptTile(bossId, arenaTile),
            BossEntity = AICombatBoss.IsMobileSingle((int)bossId) ? bossEntity : Entity.Null,
        };
        list.Add(rec);
        return rec;
    }

    public static int GetAttemptDowns(ObjectID bossId, int2 arenaTile, Entity bossEntity = default)
    {
        EnsureWorldState();
        var rec = FindAttempt(AgentKey(), bossId, arenaTile);
        if (rec == null) return 0;
        SyncMobileBossEntity(rec, bossEntity);
        return rec.Downs;
    }

    public static void NoteAttemptDown(ObjectID bossId, int2 arenaTile, Entity bossEntity = default)
    {
        EnsureWorldState();
        var rec = GetOrCreateAttempt(AgentKey(), bossId, arenaTile, bossEntity);
        if (AICombatBoss.HasCap((int)bossId, BossCapabilities.PatrolToEnrage)) rec.PassTracker.SawPatrol = false;
        rec.Downs++;
        if (rec.Downs >= AICombatBoss.GiveUpDowns)
        {
            rec.GaveUp = true;
            rec.GaveUpAt = Time.realtimeSinceStartup;
            rec.Why = "연속 2회 쓰러짐";
        }
    }

    public static void MarkAttemptGaveUp(ObjectID bossId, int2 arenaTile, float now, string why, Entity bossEntity = default)
    {
        EnsureWorldState();
        var rec = GetOrCreateAttempt(AgentKey(), bossId, arenaTile, bossEntity);
        rec.GaveUp = true;
        rec.GaveUpAt = now;
        rec.Why = string.IsNullOrEmpty(why) ? "전투 지속 불가" : why;
    }

    public static bool IsAttemptGaveUp(ObjectID bossId, int2 arenaTile, float now, out string why, Entity bossEntity = default)
    {
        EnsureWorldState();
        return IsAttemptGaveUpCore(AgentKey(), bossId, arenaTile, now, out why, bossEntity);
    }

    private static bool IsAttemptGaveUpCore(string agent, ObjectID bossId, int2 arenaTile, float now, out string why, Entity bossEntity)
    {
        why = "";
        var rec = FindAttempt(agent, bossId, arenaTile);
        if (rec == null) return false;
        SyncMobileBossEntity(rec, bossEntity);
        if (!rec.GaveUp) return false;
        if (rec.Downs >= AICombatBoss.GiveUpDowns)
        {
            why = string.IsNullOrEmpty(rec.Why) ? "연속 2회 쓰러짐" : rec.Why;
            return true;
        }
        if (now - rec.GaveUpAt >= RecoveryRetryCooldownSeconds && HasRecoveredForRetry(agent, now))
        {
            rec.GaveUp = false;
            rec.Why = "";
            rec.PassTracker.Reset();
            return false;
        }
        why = string.IsNullOrEmpty(rec.Why) ? "전투 지속 불가" : rec.Why;
        return true;
    }

    // Clears active patrol pass hysteresis when the player goes down.
    public static void OnPlayerDowned()
    {
        EnsureWorldState();
        if (!_attempts.TryGetValue(AgentKey(), out var list)) return;
        for (int i = 0; i < list.Count; i++)
        {
            var rec = list[i];
            if (!AICombatBoss.HasCap((int)rec.BossId, BossCapabilities.PatrolToEnrage)) continue;
            SyncMobileBossEntity(rec, Entity.Null);
            rec.PassTracker.SawPatrol = false;
        }
    }

    // Clears patrol pass count and hysteresis when a new hunt starts while preserving active give-up cooldowns.
    public static void OnHuntGoalStarted(ObjectID bossId)
    {
        if (bossId == ObjectID.None || !AICombatBoss.HasCap((int)bossId, BossCapabilities.PatrolToEnrage)) return;
        EnsureWorldState();
        string agent = AgentKey();
        if (AICombatBoss.IsMobileSingle((int)bossId))
        {
            var rec = FindAttempt(agent, bossId, int2.zero);
            if (rec != null)
                rec.PassTracker.Reset();
            return;
        }
        if (!_attempts.TryGetValue(agent, out var list)) return;
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i].BossId == bossId)
                list[i].PassTracker.Reset();
        }
    }

    // Updates patrol/enrage tracking for the active boss frame.
    public static void OnBossFrame(ObjectID bossId, Entity bossEntity, in BossFrameIn frame, float effectiveDist)
    {
        if (!frame.Spec.HasPatrolToEnrage) return;
        EnsureWorldState();
        int2 arenaTile = NormalizeAttemptTile(bossId, AIBody.TileOf(new float3(frame.ArenaX, 0f, frame.ArenaY)));
        if (frame.BossEnraged)
        {
            var rec = GetOrCreateAttempt(AgentKey(), bossId, arenaTile, bossEntity);
            rec.PassTracker.NoteEnraged();
            return;
        }
        if (frame.Spec.PassReengageDist <= 0f) return;
        bool isHuntTarget = false;
        try { isHuntTarget = AIBossHunt.IsHuntTarget(bossId, new float3(frame.BossX, 0f, frame.BossY)); } catch { isHuntTarget = false; }
        if (isHuntTarget)
        {
            var rec = GetOrCreateAttempt(AgentKey(), bossId, arenaTile, bossEntity);
            rec.PassTracker.NoteEngage(enraged: false, dist: effectiveDist, reengageDist: frame.Spec.PassReengageDist);
        }
    }

    private static bool NotePatrolPassOut(
        ObjectID bossId,
        int2 arenaTile,
        Entity bossEntity,
        in BossSpec spec,
        bool isSameHuntTarget,
        bool enraged,
        float minDist,
        float now,
        out int failCount,
        out string giveUpWhy,
        out bool counted)
    {
        giveUpWhy = "";
        if (spec.PassOutDist <= 0f || spec.PatrolPassLimit <= 0)
        {
            failCount = 0;
            counted = false;
            return false;
        }
        EnsureWorldState();
        var rec = GetOrCreateAttempt(AgentKey(), bossId, arenaTile, bossEntity);
        int prevFails = rec.PassTracker.FailCount;
        bool reachedLimit = rec.PassTracker.TryNotePassOut(isSameHuntTarget, enraged, minDist, spec.PassOutDist, spec.PatrolPassLimit, out failCount);
        counted = failCount > prevFails;
        if (reachedLimit)
        {
            string bossLabel = !string.IsNullOrEmpty(spec.Name) ? spec.Name : bossId.ToString();
            giveUpWhy = $"{bossLabel}이(가) {spec.PatrolPassLimit}번 지나가는 동안 분노 단계(체력 80% 미만)에 진입시키지 못함(원거리 무기·화력 부족)";
            rec.GaveUp = true;
            rec.GaveUpAt = now;
            rec.Why = giveUpWhy;
            return true;
        }
        return false;
    }

    private static void TryEvaluatePatrolPassOut(
        EntityManager em,
        ObjectID bossId,
        Entity bossEntity,
        in BossSpec spec,
        float effectiveDist,
        float now,
        string phaseTag)
    {
        if (!spec.HasPatrolToEnrage || spec.PassOutDist <= 0f || spec.PatrolPassLimit <= 0
            || bossEntity == Entity.Null || !em.Exists(bossEntity))
            return;
        if (em.HasComponent<HealthCD>(bossEntity) && em.GetComponentData<HealthCD>(bossEntity).health <= 0) return;
        if (IsDespawnNoLoot(em, bossEntity)) return;

        float3 bossPos = em.HasComponent<LocalTransform>(bossEntity)
            ? em.GetComponentData<LocalTransform>(bossEntity).Position
            : float3.zero;
        bool isSameHuntTarget = false;
        try { isSameHuntTarget = AIBossHunt.IsHuntTarget(bossId, bossPos); } catch { isSameHuntTarget = false; }
        bool enraged = IsBossEnraged(em, bossEntity);
        int2 arenaTile = NormalizeAttemptTile(bossId, AIBody.TileOf(bossPos));

        if (NotePatrolPassOut(bossId, arenaTile, bossEntity, in spec, isSameHuntTarget, enraged, effectiveDist, now, out int failCount, out string giveUpWhy, out bool counted))
        {
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT boss patrol pass limit ({phaseTag}) {bossId} fails={failCount} dist={effectiveDist:F1}: {giveUpWhy}");
            ClearAllowGrace(bossEntity);
            AIBrain.CombatScriptSuppressBossFleeReport(bossEntity, now);
            try { AIBossHunt.NotifyBossRetreat(bossId, bossPos, giveUpWhy); } catch (Exception e) { AIPlayerSpikeMod.LogError("boss patrol retreat notify failed", e); }
            return;
        }
        if (counted)
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT boss patrol pass out ({phaseTag}) {bossId} fails={failCount}/{spec.PatrolPassLimit} dist={effectiveDist:F1} — hunt continues");
    }

    // Evaluates patrol pass-out on stall exit for patrol-to-enrage bosses.
    public static void OnBossStallExit(EntityManager em, ObjectID bossId, Entity bossEntity, float effectiveDist, float now)
    {
        if (!AICombatBoss.TryGetSpec((int)bossId, out var spec) || !spec.HasPatrolToEnrage) return;
        TryEvaluatePatrolPassOut(em, bossId, bossEntity, in spec, effectiveDist, now, "stall");
    }

    // Updates patrol pass state when the active boss leaves view or the player goes down.
    public static void OnBossGone(World server, EntityManager em, ObjectID bossId, Entity bossEntity, bool playerDied, float lastDist, float now)
    {
        if (!AICombatBoss.TryGetSpec((int)bossId, out var spec) || !spec.HasPatrolToEnrage) return;
        if (playerDied)
        {
            EnsureWorldState();
            string agent = AgentKey();
            if (AICombatBoss.IsMobileSingle((int)bossId))
            {
                var rec = FindAttempt(agent, bossId, int2.zero);
                if (rec != null)
                {
                    SyncMobileBossEntity(rec, bossEntity);
                    rec.PassTracker.SawPatrol = false;
                }
            }
            else if (_attempts.TryGetValue(agent, out var list))
            {
                for (int i = 0; i < list.Count; i++)
                {
                    if (list[i].BossId == bossId)
                        list[i].PassTracker.SawPatrol = false;
                }
            }
            return;
        }
        float evalDist = lastDist;
        try
        {
            var cur = AIAgent.Cur;
            Entity player = cur != null ? AIPlayerSpikeMod.ServerPlayerOf(cur) : Entity.Null;
            if (server != null && server.IsCreated && player != Entity.Null && em.Exists(player)
                && bossEntity != Entity.Null && em.Exists(bossEntity) && em.HasComponent<LocalTransform>(bossEntity))
            {
                float3 bossPos = em.GetComponentData<LocalTransform>(bossEntity).Position;
                float3 me = AIBody.Pos(server, player);
                float headDist = math.all(math.isfinite(bossPos.xz)) ? math.distance(me.xz, bossPos.xz) : float.MaxValue;
                evalDist = EffectiveBossDist(em, bossEntity, bossId, me, bossPos, headDist);
            }
        }
        catch { }
        TryEvaluatePatrolPassOut(em, bossId, bossEntity, in spec, evalDist, now, "gone");
    }

    // Evaluates pending patrol pass-out when boss combat skill cleans up.
    public static void OnBossCleanup(EntityManager em, ObjectID bossId, Entity bossEntity, float3 me, float now)
    {
        if (!AICombatBoss.TryGetSpec((int)bossId, out var spec) || !spec.HasPatrolToEnrage) return;
        if (bossEntity == Entity.Null || !em.Exists(bossEntity) || !em.HasComponent<LocalTransform>(bossEntity)) return;
        float3 bossPos = em.GetComponentData<LocalTransform>(bossEntity).Position;
        float headDist = math.all(math.isfinite(bossPos.xz)) ? math.distance(me.xz, bossPos.xz) : float.MaxValue;
        float effDist = EffectiveBossDist(em, bossEntity, bossId, me, bossPos, headDist);
        TryEvaluatePatrolPassOut(em, bossId, bossEntity, in spec, effDist, now, "cleanup");
    }

    // Completes pending patrol pass-outs for patrol-to-enrage bosses after combat exits early.
    public static void TickOutOfCombatBossState(World server, Entity player, float now)
    {
        if (server == null || !server.IsCreated || player == Entity.Null) return;
        EnsureWorldState();
        if (!_attempts.TryGetValue(AgentKey(), out var list) || list.Count == 0) return;
        bool hasPending = false;
        for (int i = 0; i < list.Count; i++)
        {
            var r = list[i];
            if (!r.GaveUp && r.PassTracker.SawPatrol && r.BossEntity != Entity.Null)
            {
                hasPending = true;
                break;
            }
        }
        if (!hasPending) return;
        try
        {
            var em = server.EntityManager;
            if (!em.Exists(player)) return;
            float3 me = AIBody.Pos(server, player);
            for (int i = 0; i < list.Count; i++)
            {
                var rec = list[i];
                if (rec.GaveUp || !rec.PassTracker.SawPatrol || rec.BossEntity == Entity.Null) continue;
                if (!AICombatBoss.TryGetSpec((int)rec.BossId, out var spec)
                    || !spec.HasPatrolToEnrage || spec.PassOutDist <= 0f || spec.PatrolPassLimit <= 0)
                    continue;
                if (!IsSameLiveBoss(em, rec.BossEntity, rec.BossId) || IsDespawnNoLoot(em, rec.BossEntity))
                {
                    rec.PassTracker.SawPatrol = false;
                    continue;
                }
                if (IsBossEnraged(em, rec.BossEntity))
                {
                    rec.PassTracker.NoteEnraged();
                    continue;
                }
                if (!em.HasComponent<LocalTransform>(rec.BossEntity)) continue;
                float3 bossPos = em.GetComponentData<LocalTransform>(rec.BossEntity).Position;
                float headDist = math.all(math.isfinite(bossPos.xz)) ? math.distance(me.xz, bossPos.xz) : float.MaxValue;
                float minDist = EffectiveBossDist(em, rec.BossEntity, rec.BossId, me, bossPos, headDist);
                if (minDist <= spec.PassOutDist) continue;
                TryEvaluatePatrolPassOut(em, rec.BossId, rec.BossEntity, in spec, minDist, now, "post-combat");
            }
        }
        catch { }
    }

    public static void ClearAttempt(ObjectID bossId, int2 arenaTile)
    {
        EnsureWorldState();
        string agent = AgentKey();
        if (!_attempts.TryGetValue(agent, out var list) || list.Count == 0) return;
        for (int i = list.Count - 1; i >= 0; i--)
        {
            var r = list[i];
            if (AICombatBoss.AttemptMatches((int)bossId, arenaTile.x, arenaTile.y, (int)r.BossId, r.ArenaTile.x, r.ArenaTile.y, AttemptMatchRadius, out _))
                list.RemoveAt(i);
        }
    }

    private static bool HasRecoveredForRetry(string agent, float now)
    {
        if (_recoveryRetryCache.TryGetValue(agent, out var cached) && now - cached.checkedAt < 2.0f && now >= cached.checkedAt)
            return cached.ok;

        bool ok = false;
        try
        {
            var server = Manager.ecs != null ? Manager.ecs.ServerWorld : null;
            var cur = AIAgent.Cur;
            Entity player = cur != null ? AIPlayerSpikeMod.ServerPlayerOf(cur) : Entity.Null;
            if (server != null && server.IsCreated && player != Entity.Null)
            {
                var em = server.EntityManager;
                if (em.Exists(player) && em.HasComponent<HealthCD>(player))
                {
                    var hc = em.GetComponentData<HealthCD>(player);
                    int maxHp = AIExperience.MaxHp(em, player, hc);
                    float hpFrac = maxHp > 0 ? (float)hc.health / maxHp : 0f;
                    if (hpFrac >= RecoveryRetryMinHpFrac)
                    {
                        var foods = AICombatArms.Foods(server, player, maxHp, AICombatArms.HealEffectiveness(server, player));
                        ok = AICombatBoss.HasEmergencyRecovery(foods, maxHp, CombatScriptParams.Default);
                    }
                }
            }
        }
        catch
        {
            ok = false;
        }

        if (_recoveryRetryCache.Count > 32) _recoveryRetryCache.Clear();
        _recoveryRetryCache[agent] = (now, ok);
        return ok;
    }

    public static bool IsBossEnraged(EntityManager em, Entity bossEntity)
    {
        if (bossEntity == Entity.Null || !em.Exists(bossEntity)) return false;
        if (em.HasComponent<EnrageStateCD>(bossEntity) && em.GetComponentData<EnrageStateCD>(bossEntity).isEnraged)
            return true;
        return em.HasComponent<SnakeMovementStateCD>(bossEntity)
            && em.GetComponentData<SnakeMovementStateCD>(bossEntity).currentPhase == SnakeMovementPhaseType.COMBAT;
    }

    // Populates missing arena radii from ECS leash components while preserving calibrated spec values.
    private static BossSpec ResolveEffectiveSpec(EntityManager em, Entity boss, in BossSpec baseSpec)
    {
        BossSpec spec = baseSpec;
        if (spec.ResetRadius > 0f || boss == Entity.Null || !em.Exists(boss)) return spec;
        float ecsReset = 0f;
        if (em.HasComponent<SnakeMovementStateCD>(boss))
        {
            float sq = em.GetComponentData<SnakeMovementStateCD>(boss).distanceSqAllowedToMoveAwayFromCombatStartPosition;
            if (math.isfinite(sq) && sq > 1f)
                ecsReset = math.sqrt(sq);
        }
        else if (em.HasComponent<IdleInCombatStateCD>(boss))
        {
            float sq = em.GetComponentData<IdleInCombatStateCD>(boss).sqrDistanceToLeaveCombat;
            if (math.isfinite(sq) && sq > 1f)
                ecsReset = math.sqrt(sq);
        }
        if (ecsReset > 1f)
        {
            spec.ResetRadius = ecsReset;
            if (spec.SafeRadius <= 0f)
                spec.SafeRadius = math.max(1f, ecsReset * 0.8f);
        }
        return spec;
    }

    public static int2 ResolveBossArenaTile(World server, Entity boss, float3 bossPos)
    {
        int2 arenaTile = AIBody.TileOf(bossPos);
        if (server == null || !server.IsCreated || boss == Entity.Null) return arenaTile;
        try
        {
            var em = server.EntityManager;
            if (em.Exists(boss))
            {
                bool hasPatrolToEnrage = em.HasComponent<ObjectDataCD>(boss)
                    && AICombatBoss.HasCap((int)em.GetComponentData<ObjectDataCD>(boss).objectID, BossCapabilities.PatrolToEnrage);
                if (hasPatrolToEnrage || em.HasComponent<SnakeMovementStateCD>(boss))
                {
                    if (em.HasComponent<SnakeMovementStateCD>(boss))
                    {
                        var snake = em.GetComponentData<SnakeMovementStateCD>(boss);
                        if ((snake.currentPhase == SnakeMovementPhaseType.COMBAT || IsBossEnraged(em, boss))
                            && math.all(math.isfinite(snake.phase2Position.xz))
                            && math.lengthsq(snake.phase2Position.xz) > 0.01f)
                        {
                            return AIBody.TileOf(snake.phase2Position);
                        }
                    }
                    return arenaTile;
                }
                if (em.HasComponent<SpawnPointCD>(boss))
                    return AIBody.TileOf(em.GetComponentData<SpawnPointCD>(boss).position);
                if (em.HasComponent<TeleportStateCD>(boss))
                {
                    float3 stay = em.GetComponentData<TeleportStateCD>(boss).positionToStayWithin;
                    if (math.lengthsq(stay.xz) > 1e-4f)
                        return AIBody.TileOf(stay);
                }
            }
        }
        catch { }
        return arenaTile;
    }

    // ------------------------------------------------------------------ grace, approach-blocked cooldown, and proactive entry

    public static void ClearAllowGrace(Entity boss)
    {
        if (boss == Entity.Null) return;
        EnsureWorldState();
        _allowGraceUntil.Remove((AgentKey(), boss.Index));
    }

    public static void MarkApproachBlocked(Entity boss, float now)
    {
        if (boss == Entity.Null) return;
        EnsureWorldState();
        if (_approachBlockedUntil.Count > 64) _approachBlockedUntil.Clear();
        _approachBlockedUntil[(AgentKey(), boss.Index)] = now + ApproachBlockedSeconds;
    }

    public static bool IsApproachBlocked(Entity boss, float now)
    {
        if (boss == Entity.Null) return false;
        EnsureWorldState();
        return _approachBlockedUntil.TryGetValue((AgentKey(), boss.Index), out float until) && now < until;
    }

    public static void ClearApproachBlocked(Entity boss)
    {
        if (boss == Entity.Null) return;
        EnsureWorldState();
        _approachBlockedUntil.Remove((AgentKey(), boss.Index));
    }

    public static bool CanEnterBossProactive(
        World server,
        Entity player,
        Entity boss,
        ObjectID bossId,
        float3 bossPos,
        float dist,
        bool targetsMe,
        bool hurtNow)
    {
        if (server == null || !server.IsCreated || player == Entity.Null || boss == Entity.Null) return false;
        if (targetsMe || hurtNow) return true;
        if (IsApproachBlocked(boss, Time.realtimeSinceStartup)) return false;
        if (!AICombatBoss.TryGetSpec((int)bossId, out var spec)) return false;

        try
        {
            var em = server.EntityManager;
            var effSpec = ResolveEffectiveSpec(em, boss, in spec);
            float3 me = AIBody.Pos(server, player);
            float3 arena = ArenaCenter(em, boss, bossPos, null);
            float arenaDist = math.distance(me.xz, arena.xz);
            if (arenaDist <= effSpec.SafeRadius + 1f && !IsLineBlockedToBoss(server, me.xz, boss, bossPos.xz))
                return true;

            if (arenaDist <= effSpec.SafeRadius + 1f && em.Exists(boss) && em.HasBuffer<SnakeSegmentsBuffer>(boss))
            {
                var tr = new AITileReader(server);
                var segs = em.GetBuffer<SnakeSegmentsBuffer>(boss, true);
                for (int i = 0; i < segs.Length; i++)
                {
                    Entity seg = segs[i].segment;
                    if (seg == Entity.Null || !em.Exists(seg) || !em.HasComponent<LocalTransform>(seg)) continue;
                    float3 sp = em.GetComponentData<LocalTransform>(seg).Position;
                    if (!math.all(math.isfinite(sp.xz))) continue;
                    if (math.distance(me.xz, sp.xz) <= AICombatBoss.BossSenseRange && IsSegmentLineOpen(tr, null, me.xz, sp.xz, meleeOnly: true))
                        return true;
                }
            }

            var reach = AIEdge.ReachOf(server, player, AIEdge.EnemyTile(server, bossPos), bossId, boss);
            if (reach.comes && reach.known)
                return true;
        }
        catch { }

        return false;
    }

    private static bool IsLineBlockedToBoss(World server, float2 me, Entity boss, float2 bossPos)
    {
        var sense = AICombatSense.Cur;
        if (sense != null && sense.By.TryGetValue(boss, out var sf) && sf.SlowRead)
            return sf.Blocked;
        try
        {
            var tr = new AITileReader(server);
            float len = math.distance(me, bossPos);
            for (float s = 0.5f; s < len - 0.3f; s += 0.5f)
            {
                float2 p = math.lerp(me, bossPos, s / math.max(len, 0.01f));
                if (tr.HasWall(new int2((int)math.round(p.x), (int)math.round(p.y)), out _, out _, out _))
                    return true;
            }
        }
        catch { }
        return false;
    }

    public static float3 ArenaCenter(EntityManager em, Entity boss, float3 bossPos, BossMemory mem)
    {
        try
        {
            if (boss != Entity.Null && em.Exists(boss))
            {
                bool hasPatrolToEnrage = em.HasComponent<ObjectDataCD>(boss)
                    && AICombatBoss.HasCap((int)em.GetComponentData<ObjectDataCD>(boss).objectID, BossCapabilities.PatrolToEnrage);
                if (hasPatrolToEnrage || em.HasComponent<SnakeMovementStateCD>(boss))
                {
                    bool enraged = IsBossEnraged(em, boss);
                    if (enraged && em.HasComponent<SnakeMovementStateCD>(boss))
                    {
                        var snake = em.GetComponentData<SnakeMovementStateCD>(boss);
                        if (math.all(math.isfinite(snake.phase2Position.xz)) && math.lengthsq(snake.phase2Position.xz) > 0.01f)
                        {
                            if (mem != null)
                            {
                                mem.HasArenaFallback = true;
                                mem.FallbackArenaX = snake.phase2Position.x;
                                mem.FallbackArenaY = snake.phase2Position.z;
                            }
                            return snake.phase2Position;
                        }
                    }
                    if (!enraged)
                    {
                        if (mem != null) mem.HasArenaFallback = false;
                        return em.HasComponent<LocalTransform>(boss) ? em.GetComponentData<LocalTransform>(boss).Position : bossPos;
                    }
                    // Enraged before phase2Position is initialized: latch once in BossMemory fallback below so the center stays fixed.
                    if (mem != null)
                    {
                        if (!mem.HasArenaFallback)
                        {
                            float3 latch = em.HasComponent<LocalTransform>(boss) ? em.GetComponentData<LocalTransform>(boss).Position : bossPos;
                            if (math.all(math.isfinite(latch.xz)))
                            {
                                mem.HasArenaFallback = true;
                                mem.FallbackArenaX = latch.x;
                                mem.FallbackArenaY = latch.z;
                            }
                        }
                        if (mem.HasArenaFallback)
                            return new float3(mem.FallbackArenaX, bossPos.y, mem.FallbackArenaY);
                    }
                    return em.HasComponent<LocalTransform>(boss) ? em.GetComponentData<LocalTransform>(boss).Position : bossPos;
                }
                if (em.HasComponent<SpawnPointCD>(boss))
                    return em.GetComponentData<SpawnPointCD>(boss).position;
                if (em.HasComponent<TeleportStateCD>(boss))
                {
                    float3 stay = em.GetComponentData<TeleportStateCD>(boss).positionToStayWithin;
                    if (math.lengthsq(stay.xz) > 1e-4f) return stay;
                }
            }
        }
        catch { }
        if (mem != null)
        {
            if (!mem.HasArenaFallback)
            {
                mem.HasArenaFallback = true;
                mem.FallbackArenaX = bossPos.x;
                mem.FallbackArenaY = bossPos.z;
            }
            return new float3(mem.FallbackArenaX, bossPos.y, mem.FallbackArenaY);
        }
        return bossPos;
    }

    // Allocation-free boss-only targeting check gated by active attack state.
    private static bool BossTargetsEntity(EntityManager em, Entity boss, Entity target, bool bossInCombat)
        => AIEdge.BossTargetsEntity(em, boss, target, bossInCombat);

    // Evaluates whether the human host is actively engaged with a supported boss.
    public static bool EvaluateHostEngaged(World server, Entity boss, ObjectID bossId)
    {
        if (server == null || !server.IsCreated || boss == Entity.Null) return false;
        if (!AICombatBoss.TryGetSpec((int)bossId, out var spec)) return false;
        try
        {
            var em = server.EntityManager;
            if (!em.Exists(boss)) return false;

            bool patrolBoss = spec.HasPatrolToEnrage;
            bool bossEnraged = patrolBoss && IsBossEnraged(em, boss);

            bool bossDamaged = false;
            if (em.HasComponent<HealthCD>(boss))
            {
                var hc = em.GetComponentData<HealthCD>(boss);
                bossDamaged = hc.health > 0 && hc.health < hc.maxHealth;
            }
            bool bossInCombat = em.HasComponent<IsInCombatCD>(boss) && em.GetComponentData<IsInCombatCD>(boss).isInCombat;
            Entity rawLast = em.HasComponent<LastAttackerCD>(boss) ? em.GetComponentData<LastAttackerCD>(boss).Value : Entity.Null;

            // Early exit on full-HP untouched non-patrol boss before querying host entity.
            if (!patrolBoss && !bossDamaged && rawLast == Entity.Null) return false;

            float now = Time.realtimeSinceStartup;
            Entity host = CachedHostEntity(server, now);
            if (host == Entity.Null || !em.Exists(host)) return false;

            EnsureWorldState();
            var key = (AgentKey(), boss.Index);

            bool hostWasLast = false;
            if (rawLast != Entity.Null)
            {
                Entity lastAttacker = AIJumpRead.Resolve(em, rawLast);
                hostWasLast = lastAttacker == host;
            }
            if (!hostWasLast && em.HasBuffer<SnakeSegmentsBuffer>(boss))
            {
                var segs = em.GetBuffer<SnakeSegmentsBuffer>(boss, true);
                for (int i = 0; i < segs.Length; i++)
                {
                    Entity seg = segs[i].segment;
                    if (seg == Entity.Null || seg == boss || !em.Exists(seg) || !em.HasComponent<LastAttackerCD>(seg)) continue;
                    Entity segLast = em.GetComponentData<LastAttackerCD>(seg).Value;
                    if (segLast != Entity.Null && AIJumpRead.Resolve(em, segLast) == host)
                    {
                        hostWasLast = true;
                        break;
                    }
                }
            }
            if (hostWasLast)
            {
                if (_hostHitAt.Count > 64) _hostHitAt.Clear();
                _hostHitAt[key] = now;
                return AICombatBoss.HostEngaged(new BossHostSignal
                {
                    HasHost = true,
                    HostWasLastAttacker = true,
                    BossEnraged = bossEnraged,
                }, spec.Caps);
            }

            if (!patrolBoss && (!bossInCombat || !bossDamaged)) return false;

            bool bossIsReseting = em.HasComponent<SlimeBossJumpStateCD>(boss) && em.GetComponentData<SlimeBossJumpStateCD>(boss).isReseting;
            if (bossIsReseting) return false;

            bool hostHitRecently = _hostHitAt.TryGetValue(key, out float hitAt) && now - hitAt <= HostHitMemorySeconds;
            bool bossTargetsHost = BossTargetsEntity(em, boss, host, bossInCombat);

            bool hostInArena = false;
            if ((hostHitRecently || bossEnraged) && em.HasComponent<LocalTransform>(host) && em.HasComponent<LocalTransform>(boss))
            {
                var effSpec = ResolveEffectiveSpec(em, boss, in spec);
                float3 hostPos = em.GetComponentData<LocalTransform>(host).Position;
                float3 bossPos = em.GetComponentData<LocalTransform>(boss).Position;
                float3 arena = ArenaCenter(em, boss, bossPos, null);
                hostInArena = math.distance(hostPos.xz, arena.xz) <= effSpec.ResetRadius;
            }

            var sig = new BossHostSignal
            {
                HasHost = true,
                HostWasLastAttacker = false,
                HostHitRecently = hostHitRecently,
                BossInCombat = bossInCombat,
                BossDamaged = bossDamaged,
                BossTargetsHost = bossTargetsHost,
                HostInArena = hostInArena,
                BossIsReseting = bossIsReseting,
                BossEnraged = bossEnraged,
            };
            return AICombatBoss.HostEngaged(in sig, spec.Caps);
        }
        catch
        {
            return false;
        }
    }

    // Single allow gate combining hunt target, host engagement, attempt give-up state, and 5s grace window.
    public static bool IsBossAllowed(World server, Entity boss, ObjectID bossId, float3 bossPos)
    {
        if (!AICombatBoss.IsSupported((int)bossId)) return false;
        EnsureWorldState();
        string agent = AgentKey();
        float now = Time.realtimeSinceStartup;
        int2 arenaTile = ResolveBossArenaTile(server, boss, bossPos);
        if (IsAttemptGaveUpCore(agent, bossId, arenaTile, now, out _, boss))
        {
            if (boss != Entity.Null) _allowGraceUntil.Remove((agent, boss.Index));
            return false;
        }

        bool isHunt = false;
        try { isHunt = AIBossHunt.IsHuntTarget(bossId, bossPos); } catch { isHunt = false; }
        bool hostEngaged = !isHunt && EvaluateHostEngaged(server, boss, bossId);
        bool allowedNow = AICombatBoss.BossAllowed((int)bossId, hostEngaged, isHunt);

        var key = (agent, boss.Index);
        if (allowedNow)
        {
            if (boss != Entity.Null)
            {
                if (_allowGraceUntil.Count > 64) _allowGraceUntil.Clear();
                _allowGraceUntil[key] = now + AllowGraceSeconds;
            }
            return true;
        }

        return boss != Entity.Null && _allowGraceUntil.TryGetValue(key, out float graceUntil) && now < graceUntil;
    }

    // Fills a BossFrameIn snapshot and reusable hazard buffer for the current frame.
    public static void FillBossFrame(
        World server,
        AICombatSense.Reads sense,
        AICombatSense.Foe boss,
        in BossSpec spec,
        BossMemory mem,
        float now,
        BossHazard[] hazards,
        out int hazardCount,
        out bool hasPriority,
        out BossPriorityTarget priority,
        out Entity priorityEntity,
        out BossFrameIn frame,
        bool meleeOnly = false)
    {
        hazardCount = 0;
        hasPriority = false;
        priority = default;
        priorityEntity = Entity.Null;

        var em = server.EntityManager;
        var effSpec = ResolveEffectiveSpec(em, boss.E, in spec);
        float3 me = sense.Me;
        float3 bossPos = boss.Pos;
        float3 arena = ArenaCenter(em, boss.E, bossPos, mem);

        frame = new BossFrameIn
        {
            Now = now,
            Spec = effSpec,
            MeX = me.x,
            MeY = me.z,
            BossX = bossPos.x,
            BossY = bossPos.z,
            ArenaX = arena.x,
            ArenaY = arena.z,
            ArenaUnbound = effSpec.HasPatrolToEnrage,
            Hazards = hazards,
        };

        try
        {
            if (em.Exists(boss.E))
            {
                StateID curState = em.HasComponent<StateInfoCD>(boss.E) ? em.GetComponentData<StateInfoCD>(boss.E).currentState : StateID.Idle;

                if (em.HasComponent<PhaseTransitionStateCD>(boss.E))
                {
                    var pt = em.GetComponentData<PhaseTransitionStateCD>(boss.E);
                    frame.PhaseInvulnerable = pt.isInvulnerable || curState == StateID.PhaseTransition;
                }
                else if (curState == StateID.PhaseTransition)
                {
                    frame.PhaseInvulnerable = true;
                }

                frame.BossEnraged = IsBossEnraged(em, boss.E);
                frame.ArenaUnbound = effSpec.HasPatrolToEnrage && !frame.BossEnraged;

                if (em.HasComponent<SlimeBossJumpStateCD>(boss.E) && (curState == StateID.SlimeBossJump || curState == StateID.SlimeBossTauntJump))
                {
                    var jmp = em.GetComponentData<SlimeBossJumpStateCD>(boss.E);
                    switch (jmp.internalState)
                    {
                        case SlimeBossJumpStateCD.InternalState.Anticipation:
                            frame.SlimePhase = BossSlimePhase.Anticipation;
                            break;
                        case SlimeBossJumpStateCD.InternalState.InAir:
                            frame.SlimePhase = BossSlimePhase.InAir;
                            break;
                        case SlimeBossJumpStateCD.InternalState.Landing:
                        case SlimeBossJumpStateCD.InternalState.FinishLanding:
                            frame.SlimePhase = BossSlimePhase.Landing;
                            break;
                        case SlimeBossJumpStateCD.InternalState.IdleAfterLanding:
                            frame.SlimePhase = BossSlimePhase.IdleAfterLanding;
                            break;
                    }

                    if (frame.SlimePhase == BossSlimePhase.Anticipation || frame.SlimePhase == BossSlimePhase.InAir || frame.SlimePhase == BossSlimePhase.Landing)
                    {
                        float3 land = jmp.targetPos;
                        if (frame.SlimePhase == BossSlimePhase.Anticipation)
                        {
                            Entity jt = AIJumpRead.Resolve(em, jmp.target);
                            if (jt != Entity.Null && em.Exists(jt) && em.HasComponent<LocalTransform>(jt))
                                land = em.GetComponentData<LocalTransform>(jt).Position;
                        }
                        AddHazard(hazards, ref hazardCount, BossHazard.Box(land.x, land.z - 0.5f, AICombatBoss.SlimeLandingHalfW, AICombatBoss.SlimeLandingHalfH));
                    }
                }

                if (em.HasComponent<MeleeAttackStateCD>(boss.E) && (curState == StateID.MeleeAttack || curState == StateID.MeleeAttackContinuous))
                {
                    var m = em.GetComponentData<MeleeAttackStateCD>(boss.E);
                    frame.BossMeleeWinding = true;
                    float2 dir = m.hitDirection.xz;
                    if (math.lengthsq(dir) > 1e-4f)
                    {
                        dir = math.normalize(dir);
                        frame.BossFaceX = dir.x;
                        frame.BossFaceY = dir.y;
                    }
                }

                if (em.HasComponent<ShootMortarProjectileStateCD>(boss.E) && curState == StateID.ShootMortarProjectile)
                    frame.BossMortarActive = true;

                if (effSpec.HasMultiSegments || em.HasBuffer<SnakeSegmentsBuffer>(boss.E))
                    FillSegmentData(server, em, sense, boss.E, bossPos, me, meleeOnly, hazards, ref hazardCount, ref frame);

                if (mem != null)
                {
                    bool tpNow = curState == StateID.Teleport && em.HasComponent<TeleportStateCD>(boss.E) && (int)em.GetComponentData<TeleportStateCD>(boss.E).internalState == 2;
                    if (!tpNow && mem.HasBossPos && effSpec.DetectPositionJumpTeleport && effSpec.TeleportJumpSq > 0f)
                    {
                        float jumpSq = (bossPos.x - mem.LastBossX) * (bossPos.x - mem.LastBossX) + (bossPos.z - mem.LastBossY) * (bossPos.z - mem.LastBossY);
                        if (jumpSq >= effSpec.TeleportJumpSq) tpNow = true;
                    }
                    if (tpNow) mem.LastTeleportAt = now;
                    mem.LastBossX = bossPos.x;
                    mem.LastBossY = bossPos.z;
                    mem.HasBossPos = true;
                    frame.BossJustTeleported = now - mem.LastTeleportAt <= 0.8f;
                }
            }
        }
        catch { }

        bool queriesReady = false;
        try { EnsureCombatQueries(server); queriesReady = true; } catch { }
        if (queriesReady)
        {
            try { CollectMortars(em, me, hazards, ref hazardCount); } catch { }
            try { CollectProjectilesAndOrbs(em, me, hazards, ref hazardCount, ref hasPriority, ref priority, ref priorityEntity); } catch { }
            try { CollectContinuousHazards(em, me, hazards, ref hazardCount); } catch { }
        }

        if (!hasPriority)
        {
            try
            {
                float minionDist = (effSpec.HasPatrolToEnrage && !frame.BossEnraged && effSpec.PatrolMinionPriorityDist > 0f)
                    ? effSpec.PatrolMinionPriorityDist
                    : AICombatBoss.MinionPriorityDist;
                CollectNearestMinion(sense, boss.E, minionDist, ref hasPriority, ref priority, ref priorityEntity);
            }
            catch { }
        }

        frame.HazardCount = hazardCount;
        frame.HasPriority = hasPriority;
        frame.Priority = priority;
    }

    private static void FillSegmentData(
        World server,
        EntityManager em,
        AICombatSense.Reads sense,
        Entity bossEntity,
        float3 bossPos,
        float3 me,
        bool meleeOnly,
        BossHazard[] hazards,
        ref int hazardCount,
        ref BossFrameIn frame)
    {
        bool hasSnake = em.HasComponent<SnakeMovementStateCD>(bossEntity);
        SnakeMovementStateCD snake = hasSnake ? em.GetComponentData<SnakeMovementStateCD>(bossEntity) : default;
        float baseSegRadius = AICombatBoss.GhormSegmentHazardRadius;
        float meleeSegRadius = AICombatBoss.GhormMeleeSegmentHazardRadius;
        if (hasSnake && math.isfinite(snake.attackRadius) && snake.attackRadius > 0.5f)
        {
            baseSegRadius = math.max(AICombatBoss.GhormSegmentHazardRadius, snake.attackRadius + 0.9f);
            meleeSegRadius = math.max(AICombatBoss.GhormMeleeSegmentHazardRadius, snake.attackRadius + 0.05f);
        }

        bool headValid = math.all(math.isfinite(bossPos.xz));
        bool hasMoveDir = false;
        float2 moveDir = float2.zero;
        if (hasSnake && headValid)
        {
            float2 dir = snake.facingDirection.xz;
            if (!math.all(math.isfinite(dir)) || math.lengthsq(dir) <= 1e-4f) dir = snake.currentDirection.xz;
            if (math.all(math.isfinite(dir)) && math.lengthsq(dir) > 1e-4f)
            {
                dir = math.normalize(dir);
                hasMoveDir = true;
                moveDir = dir;
                frame.BossFaceX = dir.x;
                frame.BossFaceY = dir.y;
                float lineLen = frame.BossEnraged ? AICombatBoss.GhormCombatLineLen : AICombatBoss.GhormPatrolLineLen;
                AddHazard(hazards, ref hazardCount, BossHazard.Line(bossPos.x, bossPos.z, dir.x, dir.y, AICombatBoss.GhormLineHalfW, lineLen));
            }
        }

        AITileReader tr = null;
        try { tr = new AITileReader(server); } catch { tr = null; }
        CombatGround ground = sense != null ? sense.Ground : null;

        bool foundAnySeg = false;
        bool addedHeadSeg = false;
        int bestRank = -1;
        float bestDist = float.MaxValue;
        float3 bestPos = bossPos;
        bool bestOpen = false;

        if (em.HasBuffer<SnakeSegmentsBuffer>(bossEntity))
        {
            var segs = em.GetBuffer<SnakeSegmentsBuffer>(bossEntity, true);
            for (int i = 0; i < segs.Length; i++)
            {
                Entity seg = segs[i].segment;
                if (seg == Entity.Null || !em.Exists(seg) || !em.HasComponent<LocalTransform>(seg)) continue;
                float3 sp = em.GetComponentData<LocalTransform>(seg).Position;
                if (!math.all(math.isfinite(sp.xz))) continue;
                bool isHead = i == 0 || seg == bossEntity;
                if (isHead) addedHeadSeg = true;
                float segRadius = (meleeOnly && !isHead) ? meleeSegRadius : baseSegRadius;
                AddHazard(hazards, ref hazardCount, BossHazard.Circle(sp.x, sp.z, segRadius));
                foundAnySeg = true;

                float d = math.distance(me.xz, sp.xz);
                bool open = IsSegmentLineOpen(tr, ground, me.xz, sp.xz, meleeOnly);
                int rank;
                if (meleeOnly)
                    rank = (open ? 2 : 0) + (!isHead ? 1 : 0);
                else
                    rank = (open ? 2 : 0) + (i <= 2 ? 1 : 0);

                if (rank > bestRank || (rank == bestRank && d < bestDist))
                {
                    bestRank = rank;
                    bestDist = d;
                    bestPos = sp;
                    bestOpen = open;
                }
            }
        }

        if (!addedHeadSeg && headValid)
        {
            AddHazard(hazards, ref hazardCount, BossHazard.Circle(bossPos.x, bossPos.z, baseSegRadius));
            if (!foundAnySeg)
            {
                bestPos = bossPos;
                bestOpen = IsSegmentLineOpen(tr, ground, me.xz, bossPos.xz, meleeOnly);
            }
        }

        float2 aimPos = bestPos.xz;
        if (!meleeOnly && bestOpen && hasMoveDir && (foundAnySeg || headValid))
        {
            float baseLead = frame.BossEnraged ? 2.2f : 1.5f;
            float dAim = math.distance(me.xz, bestPos.xz);
            float lead = baseLead * math.clamp(dAim / 8.0f, 0.4f, 1.3f);
            float2 leadPos = bestPos.xz + moveDir * lead;
            if (math.all(math.isfinite(leadPos)) && IsSegmentLineOpen(tr, ground, me.xz, leadPos, false))
                aimPos = leadPos;
        }

        frame.HasAimPoint = foundAnySeg || headValid;
        frame.AimX = aimPos.x;
        frame.AimY = aimPos.y;
        frame.AimLineOpen = bestOpen;
    }

    private static bool IsSegmentLineOpen(AITileReader tr, CombatGround g, float2 me, float2 target, bool meleeOnly)
    {
        float len = math.distance(me, target);
        if (len < 0.8f) return true;
        bool groundBuilt = g != null && g.Built;
        float end = math.max(0.5f, len - 0.5f);
        for (float s = 0.5f; s < end; s += 0.5f)
        {
            float2 p = math.lerp(me, target, s / len);
            int tx = (int)math.round(p.x);
            int ty = (int)math.round(p.y);
            if (groundBuilt)
            {
                byte c = g.Cell(tx, ty);
                if (c == CombatGround.Open) continue;
                if (c == CombatGround.Door || (!meleeOnly && c == CombatGround.Object)) return false;
            }
            if (tr != null && tr.Ok)
            {
                tr.Read(new int2(tx, ty), out var cl);
                var t = cl.Top.tileType;
                if (cl.HasWall || t == TileType.wall || t == TileType.thinWall || t == TileType.greatWall || t == TileType.ancientCrystal)
                    return false;
            }
        }
        return true;
    }

    private static void AddHazard(BossHazard[] hazards, ref int count, in BossHazard h)
    {
        if (hazards == null || count >= hazards.Length) return;
        hazards[count++] = h;
    }

    private static bool IsEntityDestroyed(EntityManager em, Entity e)
        => em.HasComponent<EntityDestroyedCD>(e) && em.IsComponentEnabled<EntityDestroyedCD>(e);

    private static void CollectMortars(EntityManager em, float3 me, BossHazard[] hazards, ref int count)
    {
        using (var ents = _mortarQ.ToEntityArray(Allocator.Temp))
        using (var mortars = _mortarQ.ToComponentDataArray<MortarProjectileCD>(Allocator.Temp))
        {
            int n = math.min(ents.Length, mortars.Length);
            for (int i = 0; i < n; i++)
            {
                var m = mortars[i];
                if (m.internalState == MortarProjectileState.Explode) continue;
                float3 tp = m.targetPosition;
                if (!math.all(math.isfinite(tp.xz)) || !math.isfinite(m.radius)) continue;
                if (math.distance(tp.xz, me.xz) > AICombatBoss.BossSenseRange) continue;

                Entity e = ents[i];
                if (IsEntityDestroyed(em, e)) continue;
                if (em.HasComponent<HealthCD>(e) && em.GetComponentData<HealthCD>(e).health <= 0) continue;
                if (AIEnemyFilter.IsPlayerOwnedOrFriendly(em, e)) continue;

                float r = math.max(AICombatBoss.MortarDangerRadius, m.radius + 0.5f);
                AddHazard(hazards, ref count, BossHazard.Circle(tp.x, tp.z, r));
            }
        }
    }

    // Collects active non-friendly continuous damage hazards into remaining hazard slots, nearest first.
    private static void CollectContinuousHazards(EntityManager em, float3 me, BossHazard[] hazards, ref int count)
    {
        if (hazards == null) return;
        int cap = math.min(hazards.Length - count, _contHazardBuf.Length);
        if (cap <= 0) return;

        int kept = 0;
        using (var ents = _contHazardQ.ToEntityArray(Allocator.Temp))
        using (var attacks = _contHazardQ.ToComponentDataArray<AttackContinuouslyCD>(Allocator.Temp))
        using (var xfs = _contHazardQ.ToComponentDataArray<LocalTransform>(Allocator.Temp))
        {
            int n = math.min(ents.Length, math.min(attacks.Length, xfs.Length));
            for (int i = 0; i < n; i++)
            {
                float3 p = xfs[i].Position;
                if (!math.all(math.isfinite(p.xz)) || math.distance(p.xz, me.xz) > 19f) continue;

                Entity e = ents[i];
                if (IsEntityDestroyed(em, e)) continue;
                if (em.HasComponent<DrillCD>(e)) continue;
                if (em.HasComponent<HealthCD>(e) && em.GetComponentData<HealthCD>(e).health <= 0) continue;

                bool active = em.HasComponent<AlwaysAttackContinuously>(e)
                    || (em.HasComponent<AttackContinuouslyStateAttackEnabledCD>(e)
                        && em.IsComponentEnabled<AttackContinuouslyStateAttackEnabledCD>(e));
                if (!active) continue;

                ContinuousDamage cd = em.HasComponent<ContinuousDamageSyncedCD>(e)
                    ? em.GetComponentData<ContinuousDamageSyncedCD>(e).continuousDamage
                    : attacks[i].continuousDamage;
                if (cd.disableDamage || cd.damage <= 0 || (cd.requiresRunningTimer && !cd.timer.isRunning)) continue;

                if (AIEnemyFilter.IsPlayerOwnedOrFriendly(em, e)) continue;

                if (em.HasComponent<DirectionBasedOnVariationCD>(e))
                {
                    int2 dir = em.GetComponentData<DirectionBasedOnVariationCD>(e).direction;
                    p += new float3(dir.x, 0f, dir.y);
                }
                if (!math.all(math.isfinite(p.xz))) continue;
                float distSq = math.distancesq(p.xz, me.xz);
                if (distSq > 18f * 18f) continue;

                if (kept == cap && distSq >= _contHazardBuf[cap - 1].distSq) continue;

                float r = AICombatBoss.MinContinuousHazardRadius;
                if (em.HasComponent<ObjectPropertiesCD>(e))
                {
                    var pr = em.GetComponentData<ObjectPropertiesCD>(e);
                    if (pr.TryGet<float>(PropContinuousHitRadius, out float rawR) && math.isfinite(rawR) && rawR > 0.1f)
                        r = math.max(AICombatBoss.MinContinuousHazardRadius, rawR + AICombatBoss.ContinuousHazardPad);
                }
                var h = BossHazard.Circle(p.x, p.z, r);

                int pos = kept < cap ? kept++ : cap - 1;
                while (pos > 0 && distSq < _contHazardBuf[pos - 1].distSq)
                {
                    _contHazardBuf[pos] = _contHazardBuf[pos - 1];
                    pos--;
                }
                _contHazardBuf[pos] = (distSq, h);
            }
        }

        for (int i = 0; i < kept; i++)
            AddHazard(hazards, ref count, in _contHazardBuf[i].hazard);
    }

    private static void CollectProjectilesAndOrbs(
        EntityManager em,
        float3 me,
        BossHazard[] hazards,
        ref int count,
        ref bool hasPriority,
        ref BossPriorityTarget priority,
        ref Entity priorityEntity)
    {
        float bestOrbDist = float.MaxValue;
        using (var ents = _projQ.ToEntityArray(Allocator.Temp))
        using (var projs = _projQ.ToComponentDataArray<ProjectileCD>(Allocator.Temp))
        using (var xfs = _projQ.ToComponentDataArray<LocalTransform>(Allocator.Temp))
        {
            int n = math.min(ents.Length, math.min(projs.Length, xfs.Length));
            for (int i = 0; i < n; i++)
            {
                float3 p = xfs[i].Position;
                if (!math.all(math.isfinite(p.xz))) continue;
                float dist = math.distance(p.xz, me.xz);
                if (dist > 20f) continue;

                var e = ents[i];
                if (IsEntityDestroyed(em, e)) continue;
                bool hasHealth = em.HasComponent<HealthCD>(e);
                int hp = hasHealth ? em.GetComponentData<HealthCD>(e).health : 0;
                if (hasHealth && hp <= 0) continue;
                if (AIEnemyFilter.IsPlayerOwnedOrFriendly(em, e)) continue;

                if (hasHealth && hp > 0
                    && em.HasComponent<HealingProjectileCD>(e)
                    && em.GetComponentData<HealingProjectileCD>(e).sameFactionHealingPercentage > 0f)
                {
                    if (dist < bestOrbDist)
                    {
                        bestOrbDist = dist;
                        hasPriority = true;
                        priorityEntity = e;
                        priority = new BossPriorityTarget
                        {
                            X = p.x,
                            Y = p.z,
                            Dist = dist,
                            IsHealingOrb = true,
                            LineOpen = true,
                        };
                    }
                    continue;
                }

                if (dist > 16f) continue;

                float2 dir = projs[i].GetDirection();
                if (!math.all(math.isfinite(dir)) || math.lengthsq(dir) < 1e-4f) continue;
                dir = math.normalize(dir);
                float2 toMe = me.xz - p.xz;
                if (math.dot(dir, toMe) <= -0.5f) continue;

                float dmgR = math.isfinite(projs[i].damageRadius) ? projs[i].damageRadius : 0f;
                float halfW = math.max(1.0f, dmgR + 0.5f);
                AddHazard(hazards, ref count, BossHazard.Line(p.x, p.z, dir.x, dir.y, halfW, 12f));
            }
        }
    }

    // Collects live hostile projectiles within maxDist into dst using the cached projectile query (zero allocation after warmup).
    // Returns false when an unexpected ECS read exception occurred so callers do not treat read failures as clear frames.
    public static bool CollectEnemyProjectiles(World server, float3 me, float maxDist, List<LiveProjectile> dst)
    {
        if (dst == null) return false;
        dst.Clear();
        if (server == null || !server.IsCreated || !math.all(math.isfinite(me.xz))) return false;
        try
        {
            EnsureCombatQueries(server);
            if (_projQ.IsEmpty) return true;
            var em = server.EntityManager;
            using (var ents = _projQ.ToEntityArray(Allocator.Temp))
            using (var projs = _projQ.ToComponentDataArray<ProjectileCD>(Allocator.Temp))
            using (var xfs = _projQ.ToComponentDataArray<LocalTransform>(Allocator.Temp))
            {
                int n = math.min(ents.Length, math.min(projs.Length, xfs.Length));
                for (int i = 0; i < n; i++)
                {
                    float3 p = xfs[i].Position;
                    if (!math.all(math.isfinite(p.xz))) continue;
                    float dist = math.distance(p.xz, me.xz);
                    if (dist > maxDist) continue;

                    var e = ents[i];
                    if (IsEntityDestroyed(em, e)) continue;
                    if (em.HasComponent<HealthCD>(e) && em.GetComponentData<HealthCD>(e).health <= 0) continue;
                    if (AIEnemyFilter.IsPlayerOwnedOrFriendly(em, e)) continue;
                    if (em.HasComponent<HealingProjectileCD>(e) && em.GetComponentData<HealingProjectileCD>(e).sameFactionHealingPercentage > 0f) continue;

                    float2 dir = projs[i].GetDirection();
                    if ((!math.all(math.isfinite(dir)) || math.lengthsq(dir) < 1e-4f) && em.HasComponent<ProjectileSetupCD>(e))
                    {
                        float rad = em.GetComponentData<ProjectileSetupCD>(e).directionRadians;
                        if (math.isfinite(rad)) dir = new float2(math.cos(rad), math.sin(rad));
                    }
                    if (!math.all(math.isfinite(dir)) || math.lengthsq(dir) < 1e-4f) continue;
                    dir = math.normalize(dir);

                    float spd = 10f;
                    if (em.HasComponent<MovementSpeedCD>(e))
                    {
                        float rawSpd = em.GetComponentData<MovementSpeedCD>(e).speed;
                        float mod = em.HasComponent<MovementSpeedModifierCD>(e) ? em.GetComponentData<MovementSpeedModifierCD>(e).Value : 1f;
                        if (math.isfinite(rawSpd) && math.isfinite(mod))
                        {
                            float effSpd = rawSpd * mod;
                            if (effSpd > 0.05f) spd = effSpd;
                        }
                    }
                    float dmgR = math.isfinite(projs[i].damageRadius) && projs[i].damageRadius > 0.05f ? projs[i].damageRadius : 0.5f;
                    int ownerId = -1;
                    if (em.HasComponent<OwnerReferenceCD>(e))
                    {
                        Entity ow = em.GetComponentData<OwnerReferenceCD>(e).owner;
                        if (ow != Entity.Null) ownerId = ow.Index;
                    }
                    dst.Add(new LiveProjectile
                    {
                        OwnerId = ownerId,
                        X = p.x,
                        Y = p.z,
                        DirX = dir.x,
                        DirY = dir.y,
                        Speed = spd,
                        Radius = dmgR,
                    });
                }
            }
            return true;
        }
        catch { return false; }
    }

    private static void CollectNearestMinion(
        AICombatSense.Reads sense,
        Entity bossEntity,
        float maxDist,
        ref bool hasPriority,
        ref BossPriorityTarget priority,
        ref Entity priorityEntity)
    {
        float bestDist = maxDist + 1e-3f;
        foreach (var f in sense.Foes)
        {
            if (f.E == bossEntity || f.Hp <= 0) continue;
            if (!AICombatBoss.IsBossMinion((int)f.Id)) continue;
            if (f.Dist < bestDist)
            {
                bestDist = f.Dist;
                hasPriority = true;
                priorityEntity = f.E;
                priority = new BossPriorityTarget
                {
                    X = f.Pos.x,
                    Y = f.Pos.z,
                    Dist = f.Dist,
                    IsHealingOrb = false,
                    LineOpen = !f.Blocked,
                };
            }
        }
    }
}
