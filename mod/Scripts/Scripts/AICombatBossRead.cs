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
    private const float ApproachBlockedSeconds = 10f;
    private const int MaxProactiveApproachSteps = 14;
    private const float HostCacheSeconds = 0.5f;

    private static readonly List<AIHazardStep.NonCombatTellThreat> _bossTellScratch = new List<AIHazardStep.NonCombatTellThreat>(16);
    private static readonly List<(Entity seg, float3 pos, bool isHead)> _snakeSegScratch = new List<(Entity, float3, bool)>(16);

    private sealed class AttemptRecord
    {
        public ObjectID BossId;
        public int2 ArenaTile;
        public Entity BossEntity;
        public int Downs;
        public bool GaveUp;
        public float GaveUpAt;
        public ExpCond GaveUpCond;
        public ExpCond LastAliveCond;
        public string Why = "";
        public StepWhy WhyKind = StepWhy.None;
        public BossPatrolPassTracker PassTracker;
    }

    private static World _combatQWorld;
    private static EntityQuery _mortarQ;
    private static EntityQuery _projQ;
    private static EntityQuery _bossQ;
    private static bool _hasCombatQ;

    private static World _markerQWorld;
    private static EntityQuery _mapMarkerQ;
    private static bool _hasMarkerQ;

    private static World _hostWorld;
    private static Entity _hostCached = Entity.Null;
    private static float _hostCachedAt = -99f;

    private static string _stateWorld = "";
    private static readonly Dictionary<string, List<AttemptRecord>> _attempts = new Dictionary<string, List<AttemptRecord>>(StringComparer.Ordinal);
    private static readonly Dictionary<(int entityIndex, int entityVersion), float> _hostHitAt = new Dictionary<(int, int), float>();
    private static readonly Dictionary<(int entityIndex, int entityVersion), float> _hostEngagedLatch = new Dictionary<(int, int), float>();
    private static readonly Dictionary<(string agent, int entityIndex), float> _allowGraceUntil = new Dictionary<(string, int), float>();
    private static readonly Dictionary<(string agent, int entityIndex, int entityVersion), float> _approachBlockedUntil = new Dictionary<(string, int, int), float>();
    private static readonly Dictionary<string, (float checkedAt, bool ok)> _recoveryRetryCache = new Dictionary<string, (float, bool)>(StringComparer.Ordinal);
    private static readonly Dictionary<string, (float checkedAt, bool alive, bool aliveRecovered, ExpCond cond)> _combatCondCache = new Dictionary<string, (float, bool, bool, ExpCond)>(StringComparer.Ordinal);
    private static readonly Dictionary<string, (float at, ExpCond cond)> _recentBossAliveCond = new Dictionary<string, (float, ExpCond)>(StringComparer.Ordinal);

    private static string AgentKey() => AIAgent.Cur != null ? (AIAgent.Cur.Id ?? "") : "";

    private static AIAgent ResolveAgent(string agent)
    {
        if (AIAgent.Cur != null && string.Equals(AIAgent.Cur.Id ?? "", agent ?? "", StringComparison.Ordinal))
            return AIAgent.Cur;
        return string.IsNullOrEmpty(agent) ? AIAgent.Cur : AIAgent.Find(agent);
    }

    private static void EnsureWorldState()
    {
        string world = AIPlayerSpikeMod.WorldId ?? "";
        if (world == _stateWorld) return;
        _stateWorld = world;
        _attempts.Clear();
        _hostHitAt.Clear();
        _hostEngagedLatch.Clear();
        _allowGraceUntil.Clear();
        _approachBlockedUntil.Clear();
        _recoveryRetryCache.Clear();
        _combatCondCache.Clear();
        _recentBossAliveCond.Clear();
        _passByTrack.Clear();
        _passByMem.Clear();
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
                SafeDisposeQuery(ref _projQ);
                SafeDisposeQuery(ref _bossQ);
            }
            else
            {
                _mortarQ = default;
                _projQ = default;
                _bossQ = default;
            }
            _hasCombatQ = false;
            _combatQWorld = null;
        }
        var em = server.EntityManager;
        EntityQuery mortarQ = default, projQ = default, bossQ = default;
        try
        {
            mortarQ = em.CreateEntityQuery(ComponentType.ReadOnly<MortarProjectileCD>(), ComponentType.ReadOnly<LocalTransform>());
            projQ = em.CreateEntityQuery(ComponentType.ReadOnly<ProjectileCD>(), ComponentType.ReadOnly<LocalTransform>());
            bossQ = em.CreateEntityQuery(ComponentType.ReadOnly<BossCD>(), ComponentType.ReadOnly<HealthCD>(), ComponentType.ReadOnly<LocalTransform>(), ComponentType.ReadOnly<IsInCombatCD>());
            _mortarQ = mortarQ;
            _projQ = projQ;
            _bossQ = bossQ;
            _combatQWorld = server;
            _hasCombatQ = true;
        }
        catch
        {
            SafeDisposeQuery(ref mortarQ);
            SafeDisposeQuery(ref projQ);
            SafeDisposeQuery(ref bossQ);
            throw;
        }
    }

    // Finds the first active UniqueBoss map marker matching bossId (Disabled and destroyed markers are excluded by the query).
    public static bool TryFindActiveBossMarker(World server, ObjectID bossId, out float3 pos)
        => TryFindActiveBossMarker(server, bossId, out pos, out _);

    public static bool TryFindActiveBossMarker(World server, ObjectID bossId, out float3 pos, out bool readOk)
    {
        pos = float3.zero;
        readOk = false;
        if (server == null || !server.IsCreated) return false;
        if (bossId == ObjectID.None) { readOk = true; return false; }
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
                        readOk = true;
                        return true;
                    }
                }
            }
            readOk = true;
            return false;
        }
        catch { readOk = false; return false; }
    }

    // Finds the nearest active UniqueBoss map marker matching bossId within maxRadius of nearTile.
    public static bool TryFindActiveBossMarkerNear(World server, ObjectID bossId, int2 nearTile, float maxRadius, out float3 pos)
        => TryFindActiveBossMarkerNear(server, bossId, nearTile, maxRadius, out pos, out _);

    public static bool TryFindActiveBossMarkerNear(World server, ObjectID bossId, int2 nearTile, float maxRadius, out float3 pos, out bool readOk)
    {
        pos = float3.zero;
        readOk = false;
        if (server == null || !server.IsCreated) return false;
        if (bossId == ObjectID.None || maxRadius < 0f) { readOk = true; return false; }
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
            readOk = true;
            return found;
        }
        catch { readOk = false; return false; }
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
    // The picked side of each character's pass-by dodge: one for the non-combat step, the fight and the flight.
    private static readonly Dictionary<string, PassByMemory> _passByMem = new Dictionary<string, PassByMemory>(StringComparer.Ordinal);

    private static PassByMemory PassByMem()
    {
        string agent = AgentKey();
        if (!_passByMem.TryGetValue(agent, out var mem)) _passByMem[agent] = mem = new PassByMemory();
        return mem;
    }

    // The body that dodges a passing boss says each frame whether it sent a walk: only such a walk can count as not moving.
    public static void NotePassByWalk(float2 move) => PassByMem().Walked(Time.frameCount, math.lengthsq(move) > 1e-6f);

    // The ways of the pass-by dodge read last (TryReadNonTargetPassByDodge), its pick first.
    public static IReadOnlyList<(float x, float y)> PassByWays => PassByMem().Ways;

    // The fields of a pass-by line (the boss, my side and why): due when the side or `pick` changed since the caller's last line, else once a second.
    public static bool PassByLineDue(float now, ref float at, ref int said, out string text, int pick = 0)
    {
        var mem = PassByMem();
        bool due = mem.SayDue(now, ref at, ref said, pick);
        text = due ? mem.Text() : "";
        return due;
    }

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
    // The picked side is kept per character (PassByMemory). True with a zero dodgeMove: every way is shut, stand.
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
        CombatGround g = null;   // the walk map of where I stand now, asked for only with such a boss near
        var mem = PassByMem();
        mem.Frame(frame, now, me.x, me.z);
        if (sense.Hp <= 0) mem.Forget();

        for (int i = 0; i < sense.Foes.Count; i++)
        {
            var f = sense.Foes[i];
            if (f == null || f.Hp <= 0 || f.E == Entity.Null || !em.Exists(f.E)) continue;
            if (!AICombatBoss.TryGetSpec((int)f.Id, out var spec) || !spec.HasMultiSegments) continue;
            if (f.TargetsMe && (!includeNonAllowedTargets || IsBossAllowed(server, f.E, f.Id, f.Pos))) continue;

            float3 headPos = f.Pos;
            bool headValid = math.all(math.isfinite(headPos.xz));
            ReadSnakeMotion(em, f.E, headPos, out float2 dir, out bool hasDir, out float segRadius, out _);

            _passBySegScratch.Clear();
            CollectSnakeSegmentPositions(em, f.E, _snakeSegScratch);
            for (int s = 0; s < _snakeSegScratch.Count; s++)
            {
                var item = _snakeSegScratch[s];
                float2 prev = ReadPassByPrev(item.seg, item.pos.xz, frame);
                _passBySegScratch.Add(new AICombatBoss.PassBySegment { X = item.pos.x, Y = item.pos.z, PrevX = prev.x, PrevY = prev.y, Radius = segRadius });
            }
            if (_passBySegScratch.Count == 0 && headValid)
            {
                float2 prev = ReadPassByPrev(f.E, headPos.xz, frame);
                _passBySegScratch.Add(new AICombatBoss.PassBySegment { X = headPos.x, Y = headPos.z, PrevX = prev.x, PrevY = prev.y, Radius = segRadius });
            }

            float lineLen = AICombatBoss.GhormPatrolLineLen;
            float lineHalfW = AICombatBoss.GhormLineHalfW;
            float backCorridorLen = (spec.HasMultiSegments && _passBySegScratch.Count < 2) ? 18f : 2.5f;
            if (g == null) g = AICombatSense.Ground(server, player, sense, now);
            mem.Asked = AICombatSense.EntityKey(f.E);
            if (AICombatBoss.EvaluateNonTargetPassBy(
                me.x, me.z, headPos.x, headPos.z, dir.x, dir.y, hasDir, lineLen, lineHalfW,
                _passBySegScratch, g, out float mx, out float my, backCorridorLen, mem))
            {
                if (mem.Ways.Count == 0) mem.Ways.Add((mx, my));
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
        rec.GaveUpCond = null;
        rec.Why = "";
        rec.WhyKind = StepWhy.None;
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

    private static void CopyCombatCond(ref ExpCond dst, ExpCond src)
    {
        if (src == null) return;
        if (dst == null) dst = new ExpCond();
        dst.weaponLv = src.weaponLv;
        dst.armorLv = src.armorLv;
        dst.hpMax = src.hpMax;
    }

    private static void MergeMaxCombatCondInPlace(ref ExpCond dst, ExpCond src)
    {
        if (src == null) return;
        if (dst == null)
        {
            dst = new ExpCond { weaponLv = src.weaponLv, armorLv = src.armorLv, hpMax = src.hpMax };
            return;
        }
        if (src.weaponLv > dst.weaponLv) dst.weaponLv = src.weaponLv;
        if (src.armorLv > dst.armorLv) dst.armorLv = src.armorLv;
        if (src.hpMax > dst.hpMax) dst.hpMax = src.hpMax;
    }

    // Returns the latest alive combat snapshot sampled during a recent boss fight (within 10s), or null.
    public static ExpCond PeekRecentBossAliveCond(float now)
    {
        EnsureWorldState();
        if (_recentBossAliveCond.TryGetValue(AgentKey(), out var entry) && now - entry.at <= 10f)
            return entry.cond;
        return null;
    }

    private static ExpCond ReadAgentCombatCond(string agent, float now, bool forceRefresh, out bool alive, out bool aliveRecovered)
    {
        bool hadCache = _combatCondCache.TryGetValue(agent, out var cached);
        if (!forceRefresh && hadCache
            && now >= cached.checkedAt && now - cached.checkedAt < 1.0f)
        {
            alive = cached.alive;
            aliveRecovered = cached.aliveRecovered;
            return cached.cond;
        }
        alive = false;
        aliveRecovered = false;
        ExpCond cond = null;
        try
        {
            var server = Manager.ecs != null ? Manager.ecs.ServerWorld : null;
            var targetAgent = ResolveAgent(agent);
            Entity player = targetAgent != null ? AIPlayerSpikeMod.ServerPlayerOf(targetAgent) : Entity.Null;
            if (server != null && server.IsCreated && player != Entity.Null)
            {
                var em = server.EntityManager;
                if (em.Exists(player) && em.HasComponent<HealthCD>(player))
                {
                    var hc = em.GetComponentData<HealthCD>(player);
                    int maxHp = AIExperience.MaxHp(em, player, hc);
                    float hpFrac = maxHp > 0 ? (float)hc.health / maxHp : 0f;
                    alive = hc.health > 0;
                    aliveRecovered = alive && hpFrac >= RecoveryRetryMinHpFrac;
                    cond = AIExperience.CurrentCombatCondForBoss(server, player, hadCache ? cached.cond : null);
                }
            }
        }
        catch
        {
            alive = false;
            aliveRecovered = false;
            cond = null;
        }
        if (_combatCondCache.Count > 32) _combatCondCache.Clear();
        _combatCondCache[agent] = (now, alive, aliveRecovered, cond);
        return cond;
    }

    private static ExpCond CaptureGiveUpCond(string agent, AttemptRecord rec, float now, bool preferPreDown)
    {
        ExpCond best = rec != null ? rec.LastAliveCond : null;
        if (preferPreDown)
        {
            if (_recentBossAliveCond.TryGetValue(agent, out var recentAlive) && now - recentAlive.at <= 10f)
                best = AICombatBoss.MaxCombatCond(best, recentAlive.cond);
            try { best = AICombatBoss.MaxCombatCond(best, AIExperience.PeekOpenDownCond()); } catch { }
            try { best = AICombatBoss.MaxCombatCond(best, AIVitals.LastDown?.Cond); } catch { }
        }
        var nowCond = ReadAgentCombatCond(agent, now, forceRefresh: true, out _, out _);
        best = AICombatBoss.MaxCombatCond(best, nowCond);
        return best;
    }

    private static void RefreshAttemptAliveCond(string agent, AttemptRecord rec, float now)
    {
        if (rec == null) return;
        var cond = ReadAgentCombatCond(agent, now, forceRefresh: false, out bool alive, out _);
        if (!alive || cond == null || cond.hpMax <= 0) return;
        MergeMaxCombatCondInPlace(ref rec.LastAliveCond, cond);
        ExpCond recent = _recentBossAliveCond.TryGetValue(agent, out var prev) ? prev.cond : null;
        CopyCombatCond(ref recent, rec.LastAliveCond);
        if (_recentBossAliveCond.Count > 32) _recentBossAliveCond.Clear();
        _recentBossAliveCond[agent] = (now, recent);
    }

    private static bool TryReleaseAttemptOnUpgrade(string agent, AttemptRecord rec, float now, bool forceRefresh)
    {
        if (rec == null || !rec.GaveUp || rec.GaveUpCond == null) return false;
        var nowCond = ReadAgentCombatCond(agent, now, forceRefresh, out _, out bool aliveRecovered);
        if (!AICombatBoss.ShouldReleaseAttemptGiveUpOnUpgrade(rec.GaveUpCond, nowCond, aliveRecovered))
            return false;
        rec.Downs = 0;
        rec.GaveUp = false;
        rec.GaveUpAt = 0f;
        rec.GaveUpCond = null;
        CopyCombatCond(ref rec.LastAliveCond, nowCond);
        rec.Why = "";
        rec.WhyKind = StepWhy.None;
        rec.PassTracker.Reset();
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT boss attempt unlocked by gear/HP upgrade ({rec.BossId})");
        return true;
    }

    public static void NoteAttemptDown(ObjectID bossId, int2 arenaTile, Entity bossEntity = default)
    {
        EnsureWorldState();
        string agent = AgentKey();
        float now = Time.realtimeSinceStartup;
        var rec = GetOrCreateAttempt(agent, bossId, arenaTile, bossEntity);
        if (AICombatBoss.HasCap((int)bossId, BossCapabilities.PatrolToEnrage)) rec.PassTracker.SawPatrol = false;
        rec.Downs++;
        if (rec.Downs >= AICombatBoss.GiveUpDowns)
        {
            rec.GaveUp = true;
            rec.GaveUpAt = now;
            rec.GaveUpCond = CaptureGiveUpCond(agent, rec, now, preferPreDown: true);
            rec.Why = "연속 2회 쓰러짐";
            rec.WhyKind = AICombatBoss.StepWhyForBossHuntBlock(BossHuntBlockReason.ConsecutiveDowns);
            try { AIBossHunt.NotifyBossRetreat(bossId, new float3(arenaTile.x, 0f, arenaTile.y), rec.Why, rec.WhyKind); }
            catch (Exception e) { AIPlayerSpikeMod.LogError("boss consecutive down retreat notify failed", e); }
        }
    }

    public static void MarkAttemptGaveUp(ObjectID bossId, int2 arenaTile, float now, string why, Entity bossEntity = default, StepWhy whyKind = StepWhy.BossDefeat)
    {
        EnsureWorldState();
        string agent = AgentKey();
        var rec = GetOrCreateAttempt(agent, bossId, arenaTile, bossEntity);
        rec.GaveUp = true;
        rec.GaveUpAt = now;
        rec.GaveUpCond = CaptureGiveUpCond(agent, rec, now, preferPreDown: false);
        rec.Why = string.IsNullOrEmpty(why) ? "전투 지속 불가" : why;
        rec.WhyKind = whyKind != StepWhy.None ? whyKind : AICombatBoss.StepWhyForBossHuntBlock(BossHuntBlockReason.Retreat);
    }

    public static bool IsAttemptGaveUp(ObjectID bossId, int2 arenaTile, float now, out string why, Entity bossEntity = default)
        => IsAttemptGaveUp(bossId, arenaTile, now, out why, out _, bossEntity);

    public static bool IsAttemptGaveUp(ObjectID bossId, int2 arenaTile, float now, out string why, out StepWhy whyKind, Entity bossEntity = default)
    {
        EnsureWorldState();
        return IsAttemptGaveUpCore(AgentKey(), bossId, arenaTile, now, out why, out whyKind, bossEntity);
    }

    public static bool IsAttemptGaveUpForAgent(string agentId, ObjectID bossId, int2 arenaTile, float now, out string why)
        => IsAttemptGaveUpForAgent(agentId, bossId, arenaTile, now, out why, out _);

    public static bool IsAttemptGaveUpForAgent(string agentId, ObjectID bossId, int2 arenaTile, float now, out string why, out StepWhy whyKind)
    {
        EnsureWorldState();
        return IsAttemptGaveUpCore(agentId ?? "", bossId, arenaTile, now, out why, out whyKind, Entity.Null);
    }

    private static bool IsAttemptGaveUpCore(string agent, ObjectID bossId, int2 arenaTile, float now, out string why, out StepWhy whyKind, Entity bossEntity)
    {
        why = "";
        whyKind = StepWhy.None;
        var rec = FindAttempt(agent, bossId, arenaTile);
        if (rec == null) return false;
        SyncMobileBossEntity(rec, bossEntity);
        if (!rec.GaveUp) return false;
        if (TryReleaseAttemptOnUpgrade(agent, rec, now, forceRefresh: false))
            return false;
        if (rec.Downs >= AICombatBoss.GiveUpDowns)
        {
            why = string.IsNullOrEmpty(rec.Why) ? "연속 2회 쓰러짐" : rec.Why;
            whyKind = rec.WhyKind != StepWhy.None ? rec.WhyKind : AICombatBoss.StepWhyForBossHuntBlock(BossHuntBlockReason.ConsecutiveDowns);
            return true;
        }
        if (now - rec.GaveUpAt >= RecoveryRetryCooldownSeconds && HasRecoveredForRetry(agent, now))
        {
            rec.GaveUp = false;
            rec.GaveUpCond = null;
            rec.Why = "";
            rec.WhyKind = StepWhy.None;
            rec.PassTracker.Reset();
            return false;
        }
        why = string.IsNullOrEmpty(rec.Why) ? "전투 지속 불가" : rec.Why;
        whyKind = rec.WhyKind != StepWhy.None ? rec.WhyKind : AICombatBoss.StepWhyForBossHuntBlock(BossHuntBlockReason.Retreat);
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

    // Releases gear-upgraded give-ups and clears patrol pass hysteresis when a new hunt starts while preserving unchanged give-up blocks.
    public static void OnHuntGoalStarted(ObjectID bossId)
    {
        if (bossId == ObjectID.None) return;
        EnsureWorldState();
        string agent = AgentKey();
        float now = Time.realtimeSinceStartup;
        bool hasPatrol = AICombatBoss.HasCap((int)bossId, BossCapabilities.PatrolToEnrage);
        if (AICombatBoss.IsMobileSingle((int)bossId))
        {
            var rec = FindAttempt(agent, bossId, int2.zero);
            if (rec != null)
            {
                TryReleaseAttemptOnUpgrade(agent, rec, now, forceRefresh: true);
                if (hasPatrol) rec.PassTracker.Reset();
            }
            return;
        }
        if (!_attempts.TryGetValue(agent, out var list)) return;
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i].BossId != bossId) continue;
            TryReleaseAttemptOnUpgrade(agent, list[i], now, forceRefresh: true);
            if (hasPatrol) list[i].PassTracker.Reset();
        }
    }

    private static void RefreshRecentBossAliveCond(string agent, float now)
    {
        var cond = ReadAgentCombatCond(agent, now, forceRefresh: false, out bool alive, out _);
        if (!alive || cond == null) return;
        ExpCond recent = _recentBossAliveCond.TryGetValue(agent, out var prev) ? prev.cond : null;
        CopyCombatCond(ref recent, cond);
        if (_recentBossAliveCond.Count > 32) _recentBossAliveCond.Clear();
        _recentBossAliveCond[agent] = (now, recent);
    }

    // Updates patrol/enrage tracking and alive combat snapshot for the active boss frame.
    public static void OnBossFrame(ObjectID bossId, Entity bossEntity, in BossFrameIn frame, float effectiveDist)
    {
        EnsureWorldState();
        string agent = AgentKey();
        int2 arenaTile = NormalizeAttemptTile(bossId, AIBody.TileOf(new float3(frame.ArenaX, 0f, frame.ArenaY)));
        AttemptRecord rec = FindAttempt(agent, bossId, arenaTile);
        if (!frame.Spec.HasPatrolToEnrage)
        {
            if (rec != null) RefreshAttemptAliveCond(agent, rec, frame.Now);
            else RefreshRecentBossAliveCond(agent, frame.Now);
            return;
        }
        if (frame.BossEnraged)
        {
            if (rec == null) rec = GetOrCreateAttempt(agent, bossId, arenaTile, bossEntity);
            RefreshAttemptAliveCond(agent, rec, frame.Now);
            rec.PassTracker.NoteEnraged();
            return;
        }
        if (frame.Spec.PassReengageDist > 0f)
        {
            bool isHuntTarget = false;
            try { isHuntTarget = AIBossHunt.IsHuntTarget(bossId, new float3(frame.BossX, 0f, frame.BossY)); } catch { isHuntTarget = false; }
            if (isHuntTarget)
            {
                if (rec == null) rec = GetOrCreateAttempt(agent, bossId, arenaTile, bossEntity);
                RefreshAttemptAliveCond(agent, rec, frame.Now);
                rec.PassTracker.NoteEngage(enraged: false, dist: effectiveDist, reengageDist: frame.Spec.PassReengageDist);
                return;
            }
        }
        if (rec != null) RefreshAttemptAliveCond(agent, rec, frame.Now);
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
            giveUpWhy = $"{bossLabel}이(가) {spec.PatrolPassLimit}번 지나가는 동안 분노 단계(체력 80% 미만)에 진입시키지 못함(화력·준비 부족)";
            rec.GaveUp = true;
            rec.GaveUpAt = now;
            rec.GaveUpCond = CaptureGiveUpCond(AgentKey(), rec, now, preferPreDown: false);
            rec.Why = giveUpWhy;
            rec.WhyKind = AICombatBoss.StepWhyForBossHuntBlock(BossHuntBlockReason.PatrolPassLimit);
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
            try { AIBossHunt.NotifyBossRetreat(bossId, bossPos, giveUpWhy, AICombatBoss.StepWhyForBossHuntBlock(BossHuntBlockReason.PatrolPassLimit)); } catch (Exception e) { AIPlayerSpikeMod.LogError("boss patrol retreat notify failed", e); }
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
            var cur = ResolveAgent(agent);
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

    public static float PeekAllowGraceUntil(Entity boss)
    {
        if (boss == Entity.Null) return -1f;
        EnsureWorldState();
        return _allowGraceUntil.TryGetValue((AgentKey(), boss.Index), out float until) ? until : -1f;
    }

    public static void MarkApproachBlocked(Entity boss, float now)
    {
        if (boss == Entity.Null) return;
        EnsureWorldState();
        if (_approachBlockedUntil.Count > 64) _approachBlockedUntil.Clear();
        _approachBlockedUntil[(AgentKey(), boss.Index, boss.Version)] = now + ApproachBlockedSeconds;
    }

    public static bool IsApproachBlocked(Entity boss, float now)
    {
        if (boss == Entity.Null) return false;
        EnsureWorldState();
        return _approachBlockedUntil.TryGetValue((AgentKey(), boss.Index, boss.Version), out float until) && now < until;
    }

    public static void ClearApproachBlocked(Entity boss)
    {
        if (boss == Entity.Null) return;
        EnsureWorldState();
        _approachBlockedUntil.Remove((AgentKey(), boss.Index, boss.Version));
    }

    public static void ClearHostEngagement(Entity boss)
    {
        if (boss == Entity.Null) return;
        EnsureWorldState();
        var key = (boss.Index, boss.Version);
        _hostEngagedLatch.Remove(key);
        _hostHitAt.Remove(key);
    }

    // Returns true only when this specific boss entity has a game-confirmed recent hit on the current AI.
    public static bool BossHitMeRecently(Entity boss, float now)
    {
        if (boss == Entity.Null) return false;
        var sense = AICombatSense.Cur;
        if (sense == null || !sense.By.TryGetValue(boss, out var f) || f == null) return false;
        return f.ConfirmedHitMeAt > -900f && now - f.ConfirmedHitMeAt <= AIBaseGuard.HurtSeconds;
    }

    // Returns true when any living boss actively in combat is within boss sense range of mePos.
    public static bool HasActiveCombatBossNear(World server, float3 mePos)
    {
        if (server == null || !server.IsCreated || !math.all(math.isfinite(mePos.xz))) return false;
        try
        {
            var em = server.EntityManager;
            var sense = AICombatSense.Cur;
            if (sense != null && sense.Foes != null)
            {
                for (int i = 0; i < sense.Foes.Count; i++)
                {
                    var f = sense.Foes[i];
                    if (f == null || f.Hp <= 0 || f.E == Entity.Null || !em.Exists(f.E)) continue;
                    if (f.Kind == null || !f.Kind.Boss) continue;
                    if (!em.HasComponent<IsInCombatCD>(f.E) || !em.GetComponentData<IsInCombatCD>(f.E).isInCombat) continue;
                    float d = EffectiveBossDist(em, f.E, f.Id, mePos, f.Pos, math.distance(mePos.xz, f.Pos.xz));
                    if (d <= AICombatBoss.BossSenseRange) return true;
                }
            }
            EnsureCombatQueries(server);
            if (_bossQ.IsEmpty) return false;
            using (var ents = _bossQ.ToEntityArray(Allocator.Temp))
            using (var hps = _bossQ.ToComponentDataArray<HealthCD>(Allocator.Temp))
            using (var xfs = _bossQ.ToComponentDataArray<LocalTransform>(Allocator.Temp))
            using (var cbs = _bossQ.ToComponentDataArray<IsInCombatCD>(Allocator.Temp))
            {
                int n = math.min(ents.Length, math.min(hps.Length, math.min(xfs.Length, cbs.Length)));
                for (int i = 0; i < n; i++)
                {
                    if (!cbs[i].isInCombat || hps[i].health <= 0) continue;
                    Entity e = ents[i];
                    if (IsEntityDestroyed(em, e)) continue;
                    float3 bp = xfs[i].Position;
                    if (!math.all(math.isfinite(bp.xz))) continue;
                    ObjectID oid = em.HasComponent<ObjectDataCD>(e) ? em.GetComponentData<ObjectDataCD>(e).objectID : ObjectID.None;
                    float d = EffectiveBossDist(em, e, oid, mePos, bp, math.distance(mePos.xz, bp.xz));
                    if (d <= AICombatBoss.BossSenseRange) return true;
                }
            }
        }
        catch { }
        return false;
    }

    public static bool CanEnterBossProactive(
        World server,
        Entity player,
        Entity boss,
        ObjectID bossId,
        float3 bossPos,
        float dist,
        bool directTargetsMe,
        bool bossConfirmedHitMe)
    {
        if (server == null || !server.IsCreated || player == Entity.Null || boss == Entity.Null) return false;
        if (!AICombatBoss.TryGetSpec((int)bossId, out var spec)) return false;

        try
        {
            var em = server.EntityManager;
            var effSpec = ResolveEffectiveSpec(em, boss, in spec);
            float3 me = AIBody.Pos(server, player);
            float3 arena = ArenaCenter(em, boss, bossPos, null);
            float arenaDist = math.distance(me.xz, arena.xz);
            bool lineBlocked = IsLineBlockedToBoss(server, me.xz, boss, bossPos.xz);
            float now = Time.realtimeSinceStartup;

            if (IsApproachBlocked(boss, now))
            {
                if ((arenaDist <= effSpec.SafeRadius + 1f && !lineBlocked)
                    || (directTargetsMe && !lineBlocked && dist <= effSpec.SafeRadius + 2f))
                {
                    ClearApproachBlocked(boss);
                }
                else if (bossConfirmedHitMe)
                {
                    return true;
                }
                else
                {
                    return false;
                }
            }

            if (directTargetsMe && !lineBlocked && dist <= effSpec.SafeRadius + 2f)
                return true;
            if (bossConfirmedHitMe)
                return true;

            if (arenaDist <= effSpec.SafeRadius + 1f && !lineBlocked)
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
            if (reach.comes && reach.known && reach.steps >= 0 && reach.steps <= MaxProactiveApproachSteps)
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
            if (tr.Ok) return AICombatSense.Blocked(tr, me, bossPos);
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

    // Evaluates component-specific ECS recognition and combat-retention ranges against each component's actual origin.
    private static bool IsHostInBossRecognitionRange(
        EntityManager em, Entity boss, float3 hostPos, float3 bossPos, float3 arena, in BossSpec effSpec, bool bossDamaged)
    {
        bool hasSpawn = em.HasComponent<SpawnPointCD>(boss);
        float3 spawnPos = hasSpawn ? em.GetComponentData<SpawnPointCD>(boss).position : arena;
        if (!math.all(math.isfinite(spawnPos.xz))) spawnPos = arena;

        bool anyComponent = false;

        if (em.HasComponent<IdleInCombatStateCD>(boss))
        {
            var idle = em.GetComponentData<IdleInCombatStateCD>(boss);
            if (math.isfinite(idle.sqrDistanceToLeaveCombat) && idle.sqrDistanceToLeaveCombat > 0f)
            {
                anyComponent = true;
                float3 origin = idle.checkDistanceToPlayerFromSpawnPointInsteadOfSelf ? spawnPos : bossPos;
                if (math.distancesq(hostPos.xz, origin.xz) <= idle.sqrDistanceToLeaveCombat)
                    return true;
            }
        }

        if (em.HasComponent<ForceInCombatIfPlayerNearbySpawnPointCD>(boss))
        {
            var force = em.GetComponentData<ForceInCombatIfPlayerNearbySpawnPointCD>(boss);
            if (math.isfinite(force.distanceToStayInCombatSq) && force.distanceToStayInCombatSq > 0f)
            {
                anyComponent = true;
                if (math.distancesq(hostPos.xz, spawnPos.xz) <= force.distanceToStayInCombatSq)
                    return true;
            }
        }

        if (em.HasComponent<NearbyEntitiesTrackerCD>(boss))
        {
            var tracker = em.GetComponentData<NearbyEntitiesTrackerCD>(boss);
            if (math.isfinite(tracker.radius) && tracker.radius > 0f)
            {
                anyComponent = true;
                if (math.distance(hostPos.xz, bossPos.xz) <= tracker.radius)
                    return true;
            }
        }

        if (em.HasComponent<ChaseStateCD>(boss))
        {
            var chase = em.GetComponentData<ChaseStateCD>(boss);
            if (!chase.isDisabled && math.isfinite(chase.chaseAtDistanceSq) && chase.chaseAtDistanceSq > 0f)
            {
                anyComponent = true;
                if (math.distancesq(hostPos.xz, bossPos.xz) <= chase.chaseAtDistanceSq)
                    return true;
            }
        }

        if (em.HasComponent<SlimeBossJumpStateCD>(boss))
        {
            anyComponent = true;
            float bodyMax = bossDamaged ? 20f : 6f;
            if (math.distance(hostPos.xz, bossPos.xz) <= bodyMax
                && math.distance(hostPos.xz, spawnPos.xz) <= 25f)
                return true;
        }

        if (!anyComponent)
            return math.distance(hostPos.xz, arena.xz) <= effSpec.ResetRadius;

        return false;
    }

    // Evaluates whether the human host is actively engaged with a supported boss.
    public static bool EvaluateHostEngaged(World server, Entity boss, ObjectID bossId)
    {
        if (server == null || !server.IsCreated || boss == Entity.Null) return false;
        if (!AICombatBoss.TryGetSpec((int)bossId, out var spec)) return false;
        try
        {
            var em = server.EntityManager;
            if (!em.Exists(boss)) return false;

            EnsureWorldState();
            var entityKey = (boss.Index, boss.Version);
            bool patrolBoss = spec.HasPatrolToEnrage;
            bool bossEnraged = patrolBoss && IsBossEnraged(em, boss);

            bool bossDamaged = false;
            if (em.HasComponent<HealthCD>(boss))
            {
                var hc = em.GetComponentData<HealthCD>(boss);
                bossDamaged = hc.health > 0 && hc.health < hc.maxHealth;
            }
            bool bossInCombat = em.HasComponent<IsInCombatCD>(boss) && em.GetComponentData<IsInCombatCD>(boss).isInCombat;
            bool hasLastAtt = em.HasComponent<LastAttackerCD>(boss);
            LastAttackerCD lastAtt = hasLastAtt ? em.GetComponentData<LastAttackerCD>(boss) : default;
            Entity rawLast = hasLastAtt ? lastAtt.Value : Entity.Null;
            bool latched = _hostEngagedLatch.ContainsKey(entityKey);

            if (!patrolBoss && !bossDamaged && rawLast == Entity.Null && !latched) return false;

            float now = Time.realtimeSinceStartup;
            Entity host = CachedHostEntity(server, now);
            if (host == Entity.Null || !em.Exists(host)) return false;

            bool hostWasLast = false;
            bool hostLastFresh = false;
            if (rawLast != Entity.Null)
            {
                Entity lastAttacker = AIJumpRead.Resolve(em, rawLast);
                if (lastAttacker == host)
                {
                    hostWasLast = true;
                    hostLastFresh = math.isfinite(lastAtt.timer) && lastAtt.timer >= 8.5f;
                }
            }
            if ((!hostWasLast || !hostLastFresh) && em.HasBuffer<SnakeSegmentsBuffer>(boss))
            {
                var segs = em.GetBuffer<SnakeSegmentsBuffer>(boss, true);
                for (int i = 0; i < segs.Length; i++)
                {
                    Entity seg = segs[i].segment;
                    if (seg == Entity.Null || seg == boss || !em.Exists(seg) || !em.HasComponent<LastAttackerCD>(seg)) continue;
                    var segAtt = em.GetComponentData<LastAttackerCD>(seg);
                    if (segAtt.Value != Entity.Null && AIJumpRead.Resolve(em, segAtt.Value) == host)
                    {
                        hostWasLast = true;
                        if (math.isfinite(segAtt.timer) && segAtt.timer >= 8.5f)
                        {
                            hostLastFresh = true;
                            break;
                        }
                    }
                }
            }
            bool bossIsReseting = em.HasComponent<SlimeBossJumpStateCD>(boss) && em.GetComponentData<SlimeBossJumpStateCD>(boss).isReseting;
            if (hostWasLast && hostLastFresh)
            {
                if (_hostHitAt.Count > 64) _hostHitAt.Clear();
                _hostHitAt[entityKey] = now;
                bool lastEngaged = AICombatBoss.HostEngaged(new BossHostSignal
                {
                    HasHost = true,
                    HostWasLastAttacker = true,
                    BossIsReseting = bossIsReseting,
                    BossEnraged = bossEnraged,
                }, spec.Caps);
                if (lastEngaged)
                {
                    if (_hostEngagedLatch.Count > 64) _hostEngagedLatch.Clear();
                    _hostEngagedLatch[entityKey] = now;
                }
                else
                {
                    _hostEngagedLatch.Remove(entityKey);
                }
                return lastEngaged;
            }

            if (bossIsReseting || (!patrolBoss && !bossInCombat))
            {
                _hostEngagedLatch.Remove(entityKey);
                return false;
            }

            bool hostHitRecently = _hostHitAt.TryGetValue(entityKey, out float hitAt) && now - hitAt <= HostHitMemorySeconds;
            bool bossTargetsHost = BossTargetsEntity(em, boss, host, bossInCombat);

            bool hostInArena = false;
            bool hostInRecognitionRange = false;
            if (em.HasComponent<LocalTransform>(host) && em.HasComponent<LocalTransform>(boss))
            {
                var effSpec = ResolveEffectiveSpec(em, boss, in spec);
                float3 hostPos = em.GetComponentData<LocalTransform>(host).Position;
                float3 bossPos = em.GetComponentData<LocalTransform>(boss).Position;
                if (math.all(math.isfinite(hostPos.xz)) && math.all(math.isfinite(bossPos.xz)))
                {
                    float3 arena = ArenaCenter(em, boss, bossPos, null);
                    hostInArena = math.distance(hostPos.xz, arena.xz) <= effSpec.ResetRadius;
                    hostInRecognitionRange = IsHostInBossRecognitionRange(em, boss, hostPos, bossPos, arena, in effSpec, bossDamaged);
                }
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
                HostInRecognitionRange = hostInRecognitionRange,
                HostEngagedLatched = latched,
            };
            bool engaged = AICombatBoss.HostEngaged(in sig, spec.Caps);
            if (engaged)
            {
                if (_hostEngagedLatch.Count > 64) _hostEngagedLatch.Clear();
                _hostEngagedLatch[entityKey] = now;
            }
            else
            {
                _hostEngagedLatch.Remove(entityKey);
            }
            return engaged;
        }
        catch
        {
            return false;
        }
    }

    // Reads the active hunt status of the AI teammate currently followed by GoalKind.Follow.
    public static bool TryReadFollowedAllyHunt(World server, out AIAgent leader, out BossHuntMemberStatus hunt)
    {
        leader = null;
        hunt = default;
        var g = AIGoals.Goal;
        if (g == null || g.kind != GoalKind.Follow) return false;
        if (AITeammates.IsHostToken(g.where)) return false;
        var agent = AIAgent.Find(g.where);
        if (agent == null || ReferenceEquals(agent, AIAgent.Cur)) return false;
        if (!AIPlayerSpikeMod.IsJoined(agent)) return false;
        if (!AIBossHunt.TryReadMemberHunt(agent, out hunt) || !hunt.Active) return false;
        leader = agent;
        return true;
    }

    // Evaluates whether a followed leader AI or a nearby hunting teammate (while in Follow goal) is actively hunting this boss.
    public static bool EvaluateAllyHunting(World server, ObjectID bossId, float3 bossPos)
    {
        if (!AICombatBoss.IsSupported((int)bossId)) return false;
        if (TryReadFollowedAllyHunt(server, out _, out var hunt))
        {
            if (AICombatBoss.MatchesAllyHuntBoss(
                (int)bossId, bossPos.x, bossPos.z,
                hunt.Active, (int)hunt.BossId,
                hunt.HasTarget, hunt.Target.x, hunt.Target.y,
                AIBossHunt.TargetMatchRadius))
                return true;
        }

        var g = AIGoals.Goal;
        if (g == null || g.kind != GoalKind.Follow || server == null || !server.IsCreated) return false;
        var em = server.EntityManager;
        var cur = AIAgent.Cur;
        var all = AIAgent.All;
        for (int i = 0; i < all.Length; i++)
        {
            var a = all[i];
            if (a == null || ReferenceEquals(a, cur) || !AIPlayerSpikeMod.IsJoined(a)) continue;
            if (!AIBossHunt.TryReadMemberHunt(a, out var peerHunt) || !peerHunt.Active) continue;
            if (!AICombatBoss.MatchesAllyHuntBoss(
                (int)bossId, bossPos.x, bossPos.z,
                peerHunt.Active, (int)peerHunt.BossId,
                peerHunt.HasTarget, peerHunt.Target.x, peerHunt.Target.y,
                AIBossHunt.TargetMatchRadius))
                continue;
            Entity peerPlayer = AIPlayerSpikeMod.ServerPlayerOf(a);
            if (peerPlayer == Entity.Null || !em.Exists(peerPlayer) || !em.HasComponent<LocalTransform>(peerPlayer)) continue;
            float3 peerPos = AIBody.Pos(server, peerPlayer);
            if (!math.all(math.isfinite(peerPos.xz))) continue;
            if (math.distance(peerPos.xz, bossPos.xz) <= AICombatBoss.BossSenseRange)
                return true;
        }
        return false;
    }

    // Single allow gate combining hunt target, host engagement, ally hunt assist, attempt give-up state, and host-only 5s grace window.
    public static bool IsBossAllowed(World server, Entity boss, ObjectID bossId, float3 bossPos)
        => IsBossAllowed(server, boss, bossId, bossPos, out _, out _, out _);

    public static bool IsBossAllowed(World server, Entity boss, ObjectID bossId, float3 bossPos, out bool usesGrace, out float hostGraceUntil, out BossAllowSource source)
    {
        usesGrace = false;
        hostGraceUntil = -1f;
        source = BossAllowSource.None;
        if (!AICombatBoss.IsSupported((int)bossId)) return false;
        EnsureWorldState();
        string agent = AgentKey();
        float now = Time.realtimeSinceStartup;
        int2 arenaTile = ResolveBossArenaTile(server, boss, bossPos);
        if (IsAttemptGaveUpCore(agent, bossId, arenaTile, now, out _, out _, boss))
        {
            if (boss != Entity.Null) _allowGraceUntil.Remove((agent, boss.Index));
            return false;
        }

        bool isHunt = false;
        try { isHunt = AIBossHunt.IsHuntTarget(bossId, bossPos); } catch { isHunt = false; }
        bool hostEngaged = !isHunt && EvaluateHostEngaged(server, boss, bossId);
        bool allyHunting = !isHunt && !hostEngaged && EvaluateAllyHunting(server, bossId, bossPos);
        var allowSource = AICombatBoss.EvaluateBossAllow((int)bossId, hostEngaged, isHunt, allyHunting);

        var key = (agent, boss.Index);
        if (allowSource != BossAllowSource.None)
        {
            source = allowSource;
            if (AICombatBoss.BossAllowUsesGrace(allowSource))
            {
                usesGrace = true;
                hostGraceUntil = now + AllowGraceSeconds;
                if (boss != Entity.Null)
                {
                    if (_allowGraceUntil.Count > 64) _allowGraceUntil.Clear();
                    _allowGraceUntil[key] = hostGraceUntil;
                }
            }
            else
            {
                if (boss != Entity.Null && _allowGraceUntil.TryGetValue(key, out float existingUntil) && now < existingUntil)
                {
                    usesGrace = true;
                    hostGraceUntil = existingUntil;
                }
            }
            return true;
        }

        if (boss != Entity.Null && _allowGraceUntil.TryGetValue(key, out float graceUntil) && now < graceUntil)
        {
            usesGrace = true;
            hostGraceUntil = graceUntil;
            source = BossAllowSource.HostEngaged;
            return true;
        }
        return false;
    }

    // Fills a BossFrameIn snapshot and reusable hazard buffer for the current frame.
    public static void FillBossFrame(
        World server,
        Entity player,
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

        AITileReader frameTr = null;
        try { frameTr = new AITileReader(server); } catch { frameTr = null; }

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
                    FillSegmentData(em, frameTr, sense, boss.E, bossPos, me, meleeOnly, hazards, ref hazardCount, ref frame);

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
        }
        try { AIContinuousHazard.CollectIntoBossHazards(server, me, frameTr, hazards, ref hazardCount, 32); } catch { }
        try { CollectNonBossTells(player, sense, boss.E, hazards, ref hazardCount); } catch { }

        if (!hasPriority)
        {
            try
            {
                float addDist = (effSpec.HasPatrolToEnrage && !frame.BossEnraged && effSpec.PatrolMinionPriorityDist > 0f)
                    ? effSpec.PatrolMinionPriorityDist
                    : AICombatBoss.MinionPriorityDist;
                CollectNearestAdd(sense, boss.E, addDist, ref hasPriority, ref priority, ref priorityEntity);
            }
            catch { }
        }

        frame.HazardCount = hazardCount;
        frame.HasPriority = hasPriority;
        frame.Priority = priority;
    }

    private static void ReadSnakeMotion(
        EntityManager em, Entity bossEntity, float3 headPos,
        out float2 dir, out bool hasDir, out float baseSegRadius, out float meleeSegRadius)
    {
        dir = float2.zero;
        hasDir = false;
        baseSegRadius = AICombatBoss.GhormSegmentHazardRadius;
        meleeSegRadius = AICombatBoss.GhormMeleeSegmentHazardRadius;
        if (!em.HasComponent<SnakeMovementStateCD>(bossEntity)) return;
        var snake = em.GetComponentData<SnakeMovementStateCD>(bossEntity);
        if (math.isfinite(snake.attackRadius) && snake.attackRadius > 0.5f)
        {
            baseSegRadius = math.max(baseSegRadius, snake.attackRadius + 0.9f);
            meleeSegRadius = math.max(meleeSegRadius, snake.attackRadius + 0.05f);
        }
        if (math.all(math.isfinite(headPos.xz)))
        {
            float2 d = snake.facingDirection.xz;
            if (!math.all(math.isfinite(d)) || math.lengthsq(d) <= 1e-4f) d = snake.currentDirection.xz;
            if (math.all(math.isfinite(d)) && math.lengthsq(d) > 1e-4f)
            {
                dir = math.normalize(d);
                hasDir = true;
            }
        }
    }

    private static void CollectSnakeSegmentPositions(
        EntityManager em, Entity bossEntity, List<(Entity seg, float3 pos, bool isHead)> dst)
    {
        dst.Clear();
        if (!em.HasBuffer<SnakeSegmentsBuffer>(bossEntity)) return;
        var segs = em.GetBuffer<SnakeSegmentsBuffer>(bossEntity, true);
        for (int i = 0; i < segs.Length; i++)
        {
            Entity se = segs[i].segment;
            if (se == Entity.Null || !em.Exists(se) || !em.HasComponent<LocalTransform>(se)) continue;
            float3 sp = em.GetComponentData<LocalTransform>(se).Position;
            if (!math.all(math.isfinite(sp.xz))) continue;
            dst.Add((se, sp, i == 0 || se == bossEntity));
        }
    }

    private static void FillSegmentData(
        EntityManager em,
        AITileReader tr,
        AICombatSense.Reads sense,
        Entity bossEntity,
        float3 bossPos,
        float3 me,
        bool meleeOnly,
        BossHazard[] hazards,
        ref int hazardCount,
        ref BossFrameIn frame)
    {
        bool headValid = math.all(math.isfinite(bossPos.xz));
        ReadSnakeMotion(em, bossEntity, bossPos, out float2 moveDir, out bool hasMoveDir, out float baseSegRadius, out float meleeSegRadius);
        if (hasMoveDir)
        {
            frame.BossFaceX = moveDir.x;
            frame.BossFaceY = moveDir.y;
            float lineLen = frame.BossEnraged ? AICombatBoss.GhormCombatLineLen : AICombatBoss.GhormPatrolLineLen;
            AddHazard(hazards, ref hazardCount, BossHazard.Line(bossPos.x, bossPos.z, moveDir.x, moveDir.y, AICombatBoss.GhormLineHalfW, lineLen));
        }

        CombatGround ground = sense != null ? sense.Ground : null;

        bool foundAnySeg = false;
        bool addedHeadSeg = false;
        int bestRank = -1;
        float bestDist = float.MaxValue;
        float3 bestPos = bossPos;
        bool bestOpen = false;

        CollectSnakeSegmentPositions(em, bossEntity, _snakeSegScratch);
        for (int i = 0; i < _snakeSegScratch.Count; i++)
        {
            var item = _snakeSegScratch[i];
            float3 sp = item.pos;
            bool isHead = item.isHead;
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

    private static bool IsHostileProjectileEntity(EntityManager em, Entity e, out bool isHealingProj, out bool isKillableOrb)
    {
        isHealingProj = false;
        isKillableOrb = false;
        if (IsEntityDestroyed(em, e)) return false;
        bool hasHealth = em.HasComponent<HealthCD>(e);
        int hp = hasHealth ? em.GetComponentData<HealthCD>(e).health : 0;
        if (hasHealth && hp <= 0) return false;
        if (AIEnemyFilter.IsPlayerOwnedOrFriendly(em, e)) return false;
        if (em.HasComponent<HealingProjectileCD>(e)
            && em.GetComponentData<HealingProjectileCD>(e).sameFactionHealingPercentage > 0f)
        {
            isHealingProj = true;
            isKillableOrb = hasHealth && hp > 0;
        }
        return true;
    }

    private static bool TryReadHostileProjectileDir(EntityManager em, Entity e, in ProjectileCD proj, out float2 dir)
    {
        dir = proj.GetDirection();
        if ((!math.all(math.isfinite(dir)) || math.lengthsq(dir) < 1e-4f) && em.HasComponent<ProjectileSetupCD>(e))
        {
            float rad = em.GetComponentData<ProjectileSetupCD>(e).directionRadians;
            if (math.isfinite(rad)) dir = new float2(math.cos(rad), math.sin(rad));
        }
        if (!math.all(math.isfinite(dir)) || math.lengthsq(dir) < 1e-4f)
        {
            dir = float2.zero;
            return false;
        }
        dir = math.normalize(dir);
        return true;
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
                if (!IsHostileProjectileEntity(em, e, out bool isHealingProj, out bool isKillableOrb)) continue;
                if (isKillableOrb)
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
                if (isHealingProj) continue;
                if (dist > 16f) continue;

                var pr = projs[i];
                if (!TryReadHostileProjectileDir(em, e, in pr, out float2 dir)) continue;
                float2 toMe = me.xz - p.xz;
                if (math.dot(dir, toMe) <= -0.5f) continue;

                float dmgR = math.isfinite(pr.damageRadius) ? pr.damageRadius : 0f;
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
                    if (!IsHostileProjectileEntity(em, e, out bool isHealingProj, out _) || isHealingProj) continue;

                    var pr = projs[i];
                    if (!TryReadHostileProjectileDir(em, e, in pr, out float2 dir)) continue;

                    float spd = 10f; bool spdRead = false;
                    if (em.HasComponent<MovementSpeedCD>(e))
                    {
                        float rawSpd = em.GetComponentData<MovementSpeedCD>(e).speed;
                        float mod = em.HasComponent<MovementSpeedModifierCD>(e) ? em.GetComponentData<MovementSpeedModifierCD>(e).Value : 1f;
                        if (math.isfinite(rawSpd) && math.isfinite(mod))
                        {
                            float effSpd = rawSpd * mod;
                            if (effSpd > 0.05f) { spd = effSpd; spdRead = true; }
                        }
                    }
                    float dmgR = math.isfinite(pr.damageRadius) && pr.damageRadius > 0.05f ? pr.damageRadius : 0.5f;
                    int ownerId = -1;
                    if (em.HasComponent<OwnerReferenceCD>(e))
                    {
                        Entity ow = em.GetComponentData<OwnerReferenceCD>(e).owner;
                        if (ow != Entity.Null) ownerId = ow.Index;
                    }
                    dst.Add(new LiveProjectile
                    {
                        Id = AICombatSense.EntityKey(e),
                        OwnerId = ownerId,
                        X = p.x,
                        Y = p.z,
                        DirX = dir.x,
                        DirY = dir.y,
                        Speed = spd,
                        SpeedRead = spdRead,
                        Radius = dmgR,
                    });
                }
            }
            return true;
        }
        catch { return false; }
    }

    // Appends non-boss enemy attack tells into remaining hazard slots after boss hazards.
    private static void CollectNonBossTells(Entity player, AICombatSense.Reads sense, Entity bossEntity, BossHazard[] hazards, ref int count)
    {
        if (player == Entity.Null || sense == null || hazards == null || count >= hazards.Length) return;
        AIBrain.ReadTells(player, sense, covering: false, _bossTellScratch);
        for (int i = 0; i < _bossTellScratch.Count && count < hazards.Length; i++)
        {
            var t = _bossTellScratch[i];
            if (t.EntityId == bossEntity.Index) continue;
            bool isBossFoe = false;
            for (int fi = 0; fi < sense.Foes.Count; fi++)
            {
                var sf = sense.Foes[fi];
                if (sf != null && sf.E.Index == t.EntityId)
                {
                    if (sf.Kind != null && sf.Kind.Boss) isBossFoe = true;
                    break;
                }
            }
            if (isBossFoe) continue;
            if (t.IsLane)
                AddHazard(hazards, ref count, BossHazard.Line(t.X, t.Y, t.DirX, t.DirY, t.LaneHalfW, t.LaneLen, isNonBossTell: true));
            else if (t.Radius > 0.1f)
                AddHazard(hazards, ref count, BossHazard.Circle(t.X, t.Y, t.Radius, isNonBossTell: true));
        }
    }

    // Picks the nearest unblocked non-boss enemy targeting this AI or blocking immediate contact within maxDist.
    private static void CollectNearestAdd(
        AICombatSense.Reads sense,
        Entity bossEntity,
        float maxDist,
        ref bool hasPriority,
        ref BossPriorityTarget priority,
        ref Entity priorityEntity)
    {
        if (sense == null || sense.Foes == null) return;
        float bestDist = maxDist + 1e-3f;
        for (int i = 0; i < sense.Foes.Count; i++)
        {
            var f = sense.Foes[i];
            if (f == null || f.E == bossEntity || f.Hp <= 0) continue;
            if (f.Kind != null && f.Kind.Boss) continue;
            if (f.Blocked) continue;
            if (!(f.TargetsMe || f.Dist <= AICombatBoss.AddContactDist)) continue;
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
