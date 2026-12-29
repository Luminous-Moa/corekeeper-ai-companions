// Shared per-frame reader for active hostile AttackContinuouslyCD hazards with wall-occlusion filtering.
using System;
using System.Collections.Generic;
using Pug.Properties;
using PugTilemap;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;

public static class AIContinuousHazard
{
    public struct ActiveContinuousHazard
    {
        public float X;
        public float Y;
        public float Radius;
        public float NonCombatRadius;
    }

    private const int PropContinuousHitRadius = 2123037233;
    private const float NonCombatMinRadius = 0.75f;
    private const float NonCombatRadiusPad = 0.35f;
    private const float BossCollectMaxDistSq = 18f * 18f;

    private static World _cachedWorld;
    private static EntityQuery _query;
    private static bool _hasQuery;
    private static int _cachedFrame = -1;
    private static readonly List<ActiveContinuousHazard> _snapshot = new List<ActiveContinuousHazard>(32);
    private static readonly (float distSq, BossHazard hazard)[] _bossSortBuf = new (float, BossHazard)[32];
    private static readonly List<TileCD> _tileLayersScratch = new List<TileCD>(8);
    private static readonly List<int2> _avoidTilesScratch = new List<int2>(64);
    private static readonly HashSet<int2> _avoidTilesSeen = new HashSet<int2>();
    private static readonly Comparison<int2> _compareInt2 = (a, b) => a.x != b.x ? a.x.CompareTo(b.x) : a.y.CompareTo(b.y);

    private static void SafeDisposeQuery(ref EntityQuery q)
    {
        try { q.Dispose(); } catch { }
        q = default;
    }

    private static bool EnsureQuery(World server)
    {
        if (server == null || !server.IsCreated) return false;
        if (_hasQuery && _cachedWorld == server) return true;
        if (_hasQuery)
        {
            if (_cachedWorld != null && _cachedWorld.IsCreated)
                SafeDisposeQuery(ref _query);
            else
                _query = default;
            _hasQuery = false;
            _cachedWorld = null;
        }
        _snapshot.Clear();
        _cachedFrame = -1;
        var em = server.EntityManager;
        _query = em.CreateEntityQuery(ComponentType.ReadOnly<AttackContinuouslyCD>(), ComponentType.ReadOnly<LocalTransform>());
        _cachedWorld = server;
        _hasQuery = true;
        return true;
    }

    // Returns the cached list of active hostile continuous hazards for this frame (1 ECS query per frame shared across all AI).
    public static bool TryGetFrameSnapshot(World server, out List<ActiveContinuousHazard> snapshot)
    {
        snapshot = null;
        if (server == null || !server.IsCreated) return false;
        try
        {
            if (!EnsureQuery(server)) return false;
            int frame = Time.frameCount;
            if (_cachedFrame == frame)
            {
                snapshot = _snapshot;
                return true;
            }

            _snapshot.Clear();
            var em = server.EntityManager;
            if (!_query.IsEmpty)
            {
                using (var ents = _query.ToEntityArray(Allocator.Temp))
                using (var attacks = _query.ToComponentDataArray<AttackContinuouslyCD>(Allocator.Temp))
                using (var xfs = _query.ToComponentDataArray<LocalTransform>(Allocator.Temp))
                {
                    int n = math.min(ents.Length, math.min(attacks.Length, xfs.Length));
                    for (int i = 0; i < n; i++)
                    {
                        float3 p = xfs[i].Position;
                        if (!math.all(math.isfinite(p.xz))) continue;

                        Entity e = ents[i];
                        if (em.HasComponent<EntityDestroyedCD>(e) && em.IsComponentEnabled<EntityDestroyedCD>(e)) continue;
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

                        float rawR = 0.6f;
                        if (em.HasComponent<ObjectPropertiesCD>(e))
                        {
                            var pr = em.GetComponentData<ObjectPropertiesCD>(e);
                            if (pr.TryGet<float>(PropContinuousHitRadius, out float rProp) && math.isfinite(rProp) && rProp > 0.1f)
                                rawR = rProp;
                        }
                        float bossR = math.max(AICombatBoss.MinContinuousHazardRadius, rawR + AICombatBoss.ContinuousHazardPad);
                        float nonCombatR = math.max(NonCombatMinRadius, rawR + NonCombatRadiusPad);

                        _snapshot.Add(new ActiveContinuousHazard
                        {
                            X = p.x,
                            Y = p.z,
                            Radius = bossR,
                            NonCombatRadius = nonCombatR,
                        });
                    }
                }
            }
            _cachedFrame = frame;
            snapshot = _snapshot;
            return true;
        }
        catch
        {
            _snapshot.Clear();
            _cachedFrame = -1;
            snapshot = null;
            return false;
        }
    }

    private static bool IsOccludedByWall(World server, ref AITileReader tr, float2 from, float2 to)
    {
        if (AICombatFire.CellOf(from.x) == AICombatFire.CellOf(to.x)
            && AICombatFire.CellOf(from.y) == AICombatFire.CellOf(to.y))
            return false;
        if (tr == null || !tr.Ok)
        {
            try { tr = new AITileReader(server); } catch { tr = null; }
        }
        if (tr == null || !tr.Ok) return false;
        return AICombatSense.Blocked(tr, from, to);
    }

    public static bool IsPointInHazard(World server, float2 pos, AITileReader tr, bool useNonCombatRadius = true, bool checkWallOcclusion = true)
    {
        if (!math.all(math.isfinite(pos))) return false;
        if (!TryGetFrameSnapshot(server, out var snap) || snap == null || snap.Count == 0) return false;
        AITileReader reader = tr;
        for (int i = 0; i < snap.Count; i++)
        {
            var h = snap[i];
            float r = useNonCombatRadius ? h.NonCombatRadius : h.Radius;
            float dx = pos.x - h.X, dy = pos.y - h.Y;
            if (dx * dx + dy * dy > r * r) continue;
            if (checkWallOcclusion && IsOccludedByWall(server, ref reader, pos, new float2(h.X, h.Y))) continue;
            return true;
        }
        return false;
    }

    public static bool IsTileInHazard(World server, int tx, int ty, AITileReader tr, bool useNonCombatRadius = true, bool checkWallOcclusion = true)
        => IsPointInHazard(server, new float2(tx, ty), tr, useNonCombatRadius, checkWallOcclusion);

    // Checks static damage-floor tile layers at tile (tx, ty).
    public static bool IsTileDamageFloor(AITileReader tr, int tx, int ty)
    {
        if (tr == null || !tr.Ok) return false;
        _tileLayersScratch.Clear();
        tr.Read(new int2(tx, ty), out _, _tileLayersScratch);
        for (int k = 0; k < _tileLayersScratch.Count; k++)
            if (AIHazardStep.IsDamageFloor((int)_tileLayersScratch[k].tileType, _tileLayersScratch[k].tileset))
                return true;
        return false;
    }

    // Reads the static damage-floor kind and tick damage at tile (tx, ty) from AIGameFacts.StepEffects.
    public static bool TryReadTileDamageFloorKind(AITileReader tr, int tx, int ty, out string kind, out int tickDmg)
    {
        kind = "";
        tickDmg = 0;
        if (tr == null || !tr.Ok) return false;
        _tileLayersScratch.Clear();
        tr.Read(new int2(tx, ty), out _, _tileLayersScratch);
        for (int k = 0; k < _tileLayersScratch.Count; k++)
        {
            var layer = _tileLayersScratch[k];
            if (!AIGameFacts.StepEffects((int)layer.tileType, layer.tileset, out var eff) || eff == null) continue;
            for (int i = 0; i < eff.Count; i++)
            {
                int cid = eff[i].conditionId;
                if (cid == AIHazardStep.BurningConditionId) { kind = "lava"; tickDmg = 18; return true; }
                if (cid == AIHazardStep.AcidDamageConditionId) { kind = "acid"; tickDmg = 12; return true; }
            }
        }
        return false;
    }

    // Checks both static damage-floor tile layers and active continuous hazards at tile (tx, ty).
    public static bool IsTileHazardous(World server, AITileReader tr, int tx, int ty)
        => IsTileDamageFloor(tr, tx, ty) || IsTileInHazard(server, tx, ty, tr, useNonCombatRadius: true, checkWallOcclusion: true);

    // Appends up to maxAdd nearest unoccluded active continuous hazards into the boss hazard buffer.
    public static void CollectIntoBossHazards(World server, float3 me, AITileReader tr, BossHazard[] hazards, ref int count, int maxAdd)
    {
        if (hazards == null || maxAdd <= 0 || !math.all(math.isfinite(me.xz))) return;
        int cap = math.min(maxAdd, math.min(hazards.Length - count, _bossSortBuf.Length));
        if (cap <= 0) return;
        if (!TryGetFrameSnapshot(server, out var snap) || snap == null || snap.Count == 0) return;

        int kept = 0;
        AITileReader reader = tr;
        for (int i = 0; i < snap.Count; i++)
        {
            var h = snap[i];
            float dx = h.X - me.x, dy = h.Y - me.z;
            float distSq = dx * dx + dy * dy;
            if (distSq > BossCollectMaxDistSq) continue;
            if (kept == cap && distSq >= _bossSortBuf[cap - 1].distSq) continue;
            if (IsOccludedByWall(server, ref reader, me.xz, new float2(h.X, h.Y))) continue;

            var bh = BossHazard.Circle(h.X, h.Y, h.Radius);
            int pos = kept < cap ? kept++ : cap - 1;
            while (pos > 0 && distSq < _bossSortBuf[pos - 1].distSq)
            {
                _bossSortBuf[pos] = _bossSortBuf[pos - 1];
                pos--;
            }
            _bossSortBuf[pos] = (distSq, bh);
        }

        for (int i = 0; i < kept && count < hazards.Length; i++)
            hazards[count++] = _bossSortBuf[i].hazard;
    }

    // Merges active unoccluded continuous hazard tiles (r = 0, sorted by (x, y)) after baseZones; returns baseZones unchanged when none apply.
    public static (int x, int y, int r)[] MergeAvoidZones(World server, float3 me, (int x, int y, int r)[] baseZones, float maxDist = 28f)
    {
        if (!math.all(math.isfinite(me.xz))) return baseZones;
        if (!TryGetFrameSnapshot(server, out var snap) || snap == null || snap.Count == 0) return baseZones;

        _avoidTilesScratch.Clear();
        _avoidTilesSeen.Clear();
        AITileReader reader = null;
        float distCap = math.max(0f, maxDist);
        for (int i = 0; i < snap.Count; i++)
        {
            var h = snap[i];
            float r = h.NonCombatRadius;
            float limit = distCap + r;
            float mdx = h.X - me.x, mdy = h.Y - me.z;
            if (mdx * mdx + mdy * mdy > limit * limit) continue;

            int minX = (int)math.floor(h.X - r);
            int maxX = (int)math.ceil(h.X + r);
            int minY = (int)math.floor(h.Y - r);
            int maxY = (int)math.ceil(h.Y + r);
            float rSq = r * r;
            var hPos = new float2(h.X, h.Y);
            for (int ty = minY; ty <= maxY; ty++)
            {
                float dy = ty - h.Y;
                float dySq = dy * dy;
                if (dySq > rSq) continue;
                for (int tx = minX; tx <= maxX; tx++)
                {
                    float dx = tx - h.X;
                    if (dx * dx + dySq > rSq) continue;
                    var tile = new int2(tx, ty);
                    if (_avoidTilesSeen.Contains(tile)) continue;
                    if (IsOccludedByWall(server, ref reader, new float2(tx, ty), hPos)) continue;
                    _avoidTilesSeen.Add(tile);
                    _avoidTilesScratch.Add(tile);
                }
            }
        }

        if (_avoidTilesScratch.Count == 0) return baseZones;
        _avoidTilesScratch.Sort(_compareInt2);
        int baseLen = baseZones != null ? baseZones.Length : 0;
        var merged = new (int x, int y, int r)[baseLen + _avoidTilesScratch.Count];
        if (baseLen > 0) Array.Copy(baseZones, merged, baseLen);
        for (int i = 0; i < _avoidTilesScratch.Count; i++)
        {
            var t = _avoidTilesScratch[i];
            merged[baseLen + i] = (t.x, t.y, 0);
        }
        return merged;
    }
}
