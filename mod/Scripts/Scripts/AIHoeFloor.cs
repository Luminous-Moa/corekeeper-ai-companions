// Dynamic natural floor lookup, best working hoe selection, 1-pass region read, unsafe stand check, and HoeFloorSkill.
using System;
using System.Collections.Generic;
using PugTilemap;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;

public sealed class HoeFloorRequest
{
    public List<int2> Targets;
    public ObjectID FilterItem;
    public Func<int2, bool> InArea;
    public bool SafeStandOnly;
    public Func<(int x, int y, int r)[]> AvoidFledZones;
    public bool WaitPull;
    public Func<int> LiveMaxGain;
    public string Key;
    public Action<int2, List<int2>, string> OnPress;
}

public static class AIHoeFloor
{
    public const float HoeReach = 1.5f;
    private static readonly int[] UnsafeStandConditions = { 17, 29, 14, 336 };

    private static World _natCacheWorld;
    private static HashSet<ObjectID> _natCache;

    public sealed class HoeRegion
    {
        public int2 Start;
        public int Side;
        public AIFarmRange.Cell[] Cells;
    }

    public static bool IsNaturalFloorTileType(TileType tt) => tt == TileType.groundSlime || tt == TileType.chrysalis;

    internal static bool MapReady(AIWallData.TileMap map) => map.Data.lookup.IsCreated;

    internal static AIWallData.TileMap ReadTileMap(World server)
    {
        if (server == null || !server.IsCreated) return default;
        try
        {
            var lq = AIReadQuery<TileWithTilesetToObjectDataMapCD>.Of(server);
            if (lq.CalculateEntityCount() == 1) return new AIWallData.TileMap(lq.GetSingleton<TileWithTilesetToObjectDataMapCD>());
        }
        catch { }
        return default;
    }

    public static bool TryNaturalFloorObject(World server, TileType tileType, int tileset, out ObjectID itemId)
        => TryNaturalFloorObject(server, tileType, tileset, out itemId, default);

    internal static bool TryNaturalFloorObject(World server, TileType tileType, int tileset, out ObjectID itemId, AIWallData.TileMap map)
    {
        itemId = ObjectID.None;
        if (!IsNaturalFloorTileType(tileType) || server == null || !server.IsCreated) return false;
        if (!map.Data.lookup.IsCreated) map = ReadTileMap(server);
        if (!map.Data.lookup.IsCreated) return false;
        if (!map.Data.lookup.TryGetValue((tileType, (Tileset)tileset), out ObjectDataCD od)) return false;
        if (od.objectID == ObjectID.None) return false;
        itemId = od.objectID;
        return true;
    }

    public static bool TryNaturalFloorAt(World server, int2 tile, out TileType tileType, out int tileset, out ObjectID itemId, out bool immune)
        => TryNaturalFloorAt(server, new AITileReader(server), default, tile, out tileType, out tileset, out itemId, out immune);

    internal static bool TryNaturalFloorAt(World server, AITileReader tr, AIWallData.TileMap map, int2 tile, out TileType tileType, out int tileset, out ObjectID itemId, out bool immune)
    {
        tileType = TileType.none; tileset = 0; itemId = ObjectID.None; immune = false;
        if (server == null || !server.IsCreated || tr == null || !tr.Ok) return false;
        tr.Read(tile, out var cell);
        var top = tr.Top(tile);
        immune = cell.HasImmune;
        tileType = top.tileType;
        tileset = top.tileset;
        return IsNaturalFloorTileType(top.tileType) && TryNaturalFloorObject(server, top.tileType, top.tileset, out itemId, map);
    }

    public static bool IsNaturalFloorItem(World server, ObjectID itemId)
    {
        if (itemId == ObjectID.None || server == null || !server.IsCreated) return false;
        if (_natCache == null || _natCacheWorld != server)
        {
            var set = new HashSet<ObjectID>();
            var map = ReadTileMap(server);
            if (map.Data.lookup.IsCreated)
            {
                using (var kv = map.Data.lookup.GetKeyValueArrays(Allocator.Temp))
                {
                    for (int i = 0; i < kv.Length; i++)
                    {
                        var key = kv.Keys[i];
                        if (IsNaturalFloorTileType(key.tileType) && kv.Values[i].objectID != ObjectID.None)
                            set.Add(kv.Values[i].objectID);
                    }
                }
            }
            _natCacheWorld = server;
            _natCache = set;
        }
        return _natCache.Contains(itemId);
    }

    public static bool HasWorkingHoe(World server, Entity player) => BestHoe(server, player, out _, out _, out _, out _);

    public static bool BestHoe(World server, Entity player, out ObjectID id, out int slot, out int maxSize, out bool resizable)
    {
        id = ObjectID.None; slot = -1; maxSize = 0; resizable = false;
        if (server == null || !server.IsCreated) return false;
        var em = server.EntityManager;
        if (!em.Exists(player) || !em.HasBuffer<ContainedObjectsBuffer>(player)) return false;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        int start = math.max(0, AIInventory.MainStart(server, player));
        int end = math.min(buf.Length, AIInventory.MainEnd(server, player));
        int bestLevel = int.MinValue;
        bool bestHotbar = false;

        for (int i = start; i < end; i++)
        {
            var item = buf[i];
            if (item.objectID == ObjectID.None) continue;
            var info = PugDatabase.GetObjectInfo(item.objectID, item.variation);
            if (info == null || info.objectType != ObjectType.Hoe) continue;
            if (PlayerController.ItemIsBroken(item.objectData)) continue;

            int sz = math.max(1, info.prefabTileSize.x);
            var prefab = AIGameData.PrimaryPrefab(em, item.objectID, item.variation);
            bool res = prefab != Entity.Null && em.HasComponent<ResizableTileSizeCD>(prefab);
            AIGameData.LevelEntity(em, prefab, item.variation, out int level);
            bool hotbar = i < 10;

            bool better = slot < 0
                || sz > maxSize
                || (sz == maxSize && level > bestLevel)
                || (sz == maxSize && level == bestLevel && hotbar && !bestHotbar)
                || (sz == maxSize && level == bestLevel && hotbar == bestHotbar && i < slot);
            if (better)
            {
                id = item.objectID;
                slot = i;
                maxSize = sz;
                resizable = res;
                bestLevel = level;
                bestHotbar = hotbar;
            }
        }
        return slot >= 0;
    }

    public static int BestHoeDurability(World server, Entity player)
    {
        if (!BestHoe(server, player, out _, out int slot, out _, out _)) return 0;
        var em = server.EntityManager;
        if (!em.HasBuffer<ContainedObjectsBuffer>(player)) return 0;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        if (slot < 0 || slot >= buf.Length) return 0;
        var item = buf[slot];
        int maxDur = AIGearState.MaxDurability(item);
        return maxDur > 0 ? item.amount : -1;
    }

    internal static bool IsUnsafeStandFloor(AITileReader tr, int2 tile, List<TileCD> layers)
    {
        if (tr == null || !tr.Ok) return false;
        layers.Clear();
        tr.Read(tile, out var cell, layers);
        if (cell.HasDamageFloor) return true;
        for (int i = 0; i < layers.Count; i++)
        {
            var layer = layers[i];
            if (!AIGameFacts.StepEffects((int)layer.tileType, layer.tileset, out var effects)) continue;
            for (int j = 0; j < effects.Count; j++)
            {
                int cid = effects[j].conditionId;
                for (int k = 0; k < UnsafeStandConditions.Length; k++)
                    if (cid == UnsafeStandConditions[k]) return true;
            }
        }
        return false;
    }

    public static HoeRegion ReadRegion(World server, Entity player, int2 minTile, int2 maxTile, int pad)
    {
        int p = math.max(0, pad);
        int2 start = minTile - new int2(p, p);
        int side = math.max(maxTile.x - minTile.x, maxTile.y - minTile.y) + 1 + 2 * p;
        var cells = AIFarm.ReadRange(server, player, start, side, removable: false, extras: true);
        HashSet<int2> occ = null;
        try { occ = AIObjects.OccupiedInView(server, player); } catch { }
        var map = ReadTileMap(server);
        var tr = new AITileReader(server);
        var tiles = AIFarmRange.Tiles(start, side);
        for (int i = 0; i < cells.Length && i < tiles.Count; i++)
        {
            if (occ != null && occ.Contains(tiles[i])) cells[i].Object = true;
            if (AIHoeFloorRules.IsNaturalFloor(cells[i]))
            {
                var top = tr.Top(tiles[i]);
                if (TryNaturalFloorObject(server, top.tileType, top.tileset, out var fid, map))
                    cells[i].FloorItemId = (int)fid;
            }
        }
        return new HoeRegion { Start = start, Side = side, Cells = cells };
    }

    public static HoeFloorChoice ChooseAt(HoeRegion region, int2 target, int maxK, bool resizable, HoeFloorPressCtx ctx)
    {
        if (region == null || region.Cells == null)
            return new HoeFloorChoice { Found = false, Size = 1, Start = target, Why = "영역을 읽지 못함", BlockTag = "unknown" };
        AIFarmSizer.Box(target, maxK, out var boxStart, out int boxSide);
        var box = AIFarmRange.Slice(region.Cells, region.Start, region.Side, boxStart, boxSide);
        return AIHoeFloorRules.ChoosePress(box, boxStart, boxSide, target, maxK, resizable, ctx);
    }

    public static int LiveRemainingLimit(ObjectID item)
    {
        if (item == ObjectID.None) return -1;
        string name = item.ToString();
        bool matched = false;
        long minRem = long.MaxValue;
        foreach (var limit in AIExpedition.ActiveLimits())
        {
            if (!string.Equals(limit.Item, name, StringComparison.OrdinalIgnoreCase)) continue;
            matched = true;
            long rem = limit.Maximum - limit.Acquired;
            if (rem < minRem) minRem = rem;
        }
        if (!matched) return -1;
        if (minRem <= 0) return 0;
        return (int)math.min(int.MaxValue, minRem);
    }

    internal static List<StandOption> CollectStands(World server, Entity player, AITileReader tr, float3 me, int2 target, HashSet<int2> blocked, HashSet<int2> shut)
    {
        var list = new List<StandOption>(9);
        var layers = new List<TileCD>(8);
        for (int dx = -1; dx <= 1; dx++)
            for (int dy = -1; dy <= 1; dy++)
            {
                var n = target + new int2(dx, dy);
                if (math.distance((float2)n, (float2)target) > HoeReach) continue;
                if (!AIEdge.StandOk(tr, n, blocked, shut)) continue;
                if (!(AIVision.CanSee(me, (float2)n) || AITravel.Known(n))) continue;
                list.Add(new StandOption
                {
                    Tile = n,
                    IsUnsafeFloor = IsUnsafeStandFloor(tr, n, layers),
                    IsTarget = dx == 0 && dy == 0,
                    DistFromMe = math.distance(me.xz, (float2)n),
                    Diagonal = dx != 0 && dy != 0,
                });
            }
        return AIHoeFloorRules.OrderStands(list);
    }

    internal static bool InFledZone(int2 tile, (int x, int y, int r)[] zones)
    {
        if (zones != null)
            foreach (var z in zones)
                if (math.distancesq((float2)tile, new float2(z.x, z.y)) <= z.r * z.r) return true;
        return false;
    }

    internal static bool HasSafeStand(World server, Entity player, AITileReader tr, float3 me, int2 target, HashSet<int2> blocked, HashSet<int2> shut)
    {
        var stands = CollectStands(server, player, tr, me, target, blocked, shut);
        for (int i = 0; i < stands.Count; i++)
            if (!stands[i].IsUnsafeFloor && !stands[i].IsTarget) return true;
        for (int i = 0; i < stands.Count; i++)
            if (!stands[i].IsUnsafeFloor) return true;
        return false;
    }

    public static HoeFloorRequest GatherRequest(int2 tile, ObjectID item, string key)
    {
        string k = !string.IsNullOrEmpty(key) ? key : $"hoe_tile:{tile.x},{tile.y}";
        return new HoeFloorRequest
        {
            Targets = new List<int2> { tile },
            FilterItem = item,
            InArea = null,
            WaitPull = true,
            LiveMaxGain = item != ObjectID.None ? (Func<int>)(() => LiveRemainingLimit(item)) : null,
            Key = k,
        };
    }
}

public sealed class HoeFloorSkill : AISkill
{
    private enum Phase { SelectTarget, Approach, SizeTurn, AimHold, Press, WaitResult, WaitPull }

    private const float AimHoldSeconds = 0.2f;
    private const float PressHoldSeconds = 0.12f;
    private const float WaitResultSeconds = 0.65f;
    private const float WaitPullSeconds = 0.8f;
    private const float GameStartWaitSeconds = 0.35f;
    private const int MaxPressRetries = 1;
    private const int MaxHoldRetries = 3;

    private readonly HoeFloorRequest _req;
    private readonly AIWalkStep _walk = new AIWalkStep();
    private readonly HashSet<int2> _dugAll = new HashSet<int2>();
    private readonly HashSet<ObjectID> _dugItems = new HashSet<ObjectID>();
    private readonly List<(int2 tile, ObjectID item)> _beforeNatural = new List<(int2, ObjectID)>();

    private List<int2> _remaining;
    private int _nextIndex;
    private Phase _phase = Phase.SelectTarget;
    private int2 _target;
    private HoeFloorChoice _choice;
    private ObjectID _hoeId;
    private int _hoeSlot = -1;
    private int _hotbarSlot = -1;
    private int _hoeMaxSize = 1;
    private bool _hoeResizable;
    private List<StandOption> _stands;
    private int _standIndex;
    private AIToolSize.Turner _turner;
    private int _rotAsked;
    private uint _rotResumeTick;
    private float _rotResumeAt = -1f;
    private bool _rotNeedTickEdge;
    private uint _rotEdgeBase;
    private bool _rotEdgeArmed;
    private float _phaseAt = -1f;
    private float _lastPressAt = -1f;
    private float _startWaitAt = -1f;
    private int _pressTries;
    private int _holdTries;
    private int _totalDug;
    private string _lastSkipWhy = "";
    private bool _hadFatalFail;

    public override bool Searching => _phase == Phase.Approach && _walk.Searching;
    public override bool HoldsDoor => _phase == Phase.Approach && _walk.HoldsDoor;

    public HoeFloorSkill(HoeFloorRequest req)
    {
        _req = req;
        Name = req != null && req.InArea != null ? "자연 바닥 청소" : "자연 바닥 채집";
        string key = req != null && !string.IsNullOrEmpty(req.Key)
            ? req.Key
            : (req != null && req.Targets != null && req.Targets.Count > 0 ? $"hoe_tile:{req.Targets[0].x},{req.Targets[0].y}" : "hoe_tile");
        if (req != null && req.Targets != null && req.Targets.Count > 0)
            SetWorkKey(key, FailureWorkKeyFact.AtTile(key.StartsWith("clear_floor:", StringComparison.Ordinal) ? "clear_floor:#,#" : "hoe_tile:#,#", req.Targets[0].x, req.Targets[0].y));
        else
            SetWorkKey(key, FailureWorkKeyFact.Plain(key));
    }

    public override bool Start(World server, Entity player, float now)
    {
        if (_req == null || _req.Targets == null || _req.Targets.Count == 0)
        {
            Status = SkillStatus.Failed;
            SetFailure(FailureReasonFact.Fixed("대상 자연 바닥 칸이 없음"));
            return false;
        }
        if (!AIHoeFloor.BestHoe(server, player, out _hoeId, out _hoeSlot, out _hoeMaxSize, out _hoeResizable))
        {
            Status = SkillStatus.Failed;
            SetFailure(FailureReasonFact.Fixed("자연 바닥을 캘 수 있는 괭이가 없음"));
            return false;
        }
        if (_req.AvoidFledZones != null)
            _walk.ZonesOverride = () => TunnelSkill.MergeAvoidZones(AIWalkStep.AvoidZonesFor?.Invoke(), _req.AvoidFledZones());
        _remaining = new List<int2>(_req.Targets);
        _nextIndex = 0;
        _phase = Phase.SelectTarget;
        _phaseAt = now;
        return true;
    }

    public override void Cleanup(World server)
    {
        if (_turner != null)
        {
            AIFarmTurn.Drop("자연 바닥 괭이질 종료", Time.realtimeSinceStartup);
            _turner = null;
        }
        _walk.Stop();
    }

    public override string Progress(World server, Entity player)
    {
        int left = _remaining == null ? 0 : math.max(0, _remaining.Count - _nextIndex);
        return $"{_totalDug}칸 처리, 남음 {left}칸";
    }

    private HoeFloorPressCtx CurrentCtx() => new HoeFloorPressCtx
    {
        FilterItemId = (int)_req.FilterItem,
        MaxGain = _req.LiveMaxGain != null ? _req.LiveMaxGain() : -1,
        InArea = _req.InArea,
    };

    private void FinishAll(string fallbackWhy = null)
    {
        if (_turner != null) { AIFarmTurn.Drop("자연 바닥 괭이질 완료", Time.realtimeSinceStartup); _turner = null; }
        _walk.Stop();
        if (_totalDug > 0)
        {
            Status = SkillStatus.Done;
            return;
        }
        Status = SkillStatus.Failed;
        if (string.IsNullOrEmpty(fallbackWhy) && !_hadFatalFail) End = SkillEnd.TargetGone;
        string why = !string.IsNullOrEmpty(fallbackWhy) ? fallbackWhy : (!string.IsNullOrEmpty(_lastSkipWhy) ? _lastSkipWhy : "자연 바닥을 캘 수 없음");
        SetFailure(FailureReasonFact.Fixed(why));
    }

    private void ResetRotPace()
    {
        _rotResumeTick = 0;
        _rotResumeAt = -1f;
        _rotNeedTickEdge = false;
        _rotEdgeArmed = false;
        _rotEdgeBase = 0;
    }

    private void DropTurner(float now, string why)
    {
        if (_turner != null)
        {
            AIFarmTurn.Drop(why, now);
            _turner = null;
        }
        ResetRotPace();
    }

    private void SkipTarget(int2 t, string why, float now, bool permanent = true, bool nonFatal = false)
    {
        DropTurner(now, "대상 건너뜀");
        _walk.Stop();
        _lastSkipWhy = why ?? "";
        if (!nonFatal) _hadFatalFail = true;
        if (permanent) _req.OnPress?.Invoke(t, null, why);
        _phase = Phase.SelectTarget;
    }

    public override BodyInput Tick(World server, Entity player, float now)
    {
        if (Status != SkillStatus.Running) return BodyInput.Idle;

        for (int guard = 0; guard < 24; guard++)
        {
            if (_req.SafeStandOnly && (_phase == Phase.SizeTurn || _phase == Phase.AimHold || _phase == Phase.Press))
            {
                var at = AIBody.TileOf(AIBody.Pos(server, player));
                var reader = new AITileReader(server);
                if (!reader.Ok || AIHoeFloor.IsUnsafeStandFloor(reader, at, new List<TileCD>(8))
                    || AIHoeFloor.InFledZone(at, _req.AvoidFledZones?.Invoke()))
                {
                    SkipTarget(_target, "안전하게 설 수 없음", now);
                    continue;
                }
            }
            switch (_phase)
            {
                case Phase.SelectTarget:
                {
                    if (!SelectNextTarget(server, player, now)) return BodyInput.Idle;
                    break;
                }
                case Phase.Approach:
                {
                    var tr = new AITileReader(server);
                    float3 me = AIBody.Pos(server, player);
                    int2 meTile = AIBody.TileOf(me);
                    bool canStopEarly = math.distance(me.xz, (float2)_target) <= AIHoeFloor.HoeReach
                        && (!AIHoeFloor.IsUnsafeStandFloor(tr, meTile, new List<TileCD>(8)) || (_stands != null && _standIndex < _stands.Count && _stands[_standIndex].IsUnsafeFloor));
                    var st = _walk.Step(server, player, now, out var bi, arriveNow: canStopEarly, holdSlot: -1);
                    if (st == WalkStatus.Moving)
                    {
                        if (!_req.SafeStandOnly && _req.AvoidFledZones == null) return bi;
                        var zones = _req.AvoidFledZones?.Invoke();
                        var layers = new List<TileCD>(8);
                        bool Unsafe(int2 p) => AIHoeFloor.InFledZone(p, zones)
                            || (_req.SafeStandOnly && (!tr.Ok || AIHoeFloor.IsUnsafeStandFloor(tr, p, layers)));
                        if (!Unsafe(meTile) && AIHoeFloorRules.CanApproach(_walk.RemainingPath(), Unsafe)) return bi;
                        // Discard this movement input and try the next stand.
                    }
                    if (st == WalkStatus.Arrived)
                    {
                        _walk.Stop();
                        _phase = Phase.SizeTurn;
                        _phaseAt = now;
                        break;
                    }
                    _walk.Stop();
                    _standIndex++;
                    if (_stands != null && _standIndex < _stands.Count)
                    {
                        _walk.Start(server, player, _stands[_standIndex].Tile, 0.4f, now);
                        return BodyInput.Idle;
                    }
                    SkipTarget(_target, string.IsNullOrEmpty(_walk.FailReason) ? "설 칸으로 가지 못함" : _walk.FailReason, now);
                    break;
                }
                case Phase.SizeTurn:
                    return TickSizeTurn(server, player, now);
                case Phase.AimHold:
                    return TickAimHold(server, player, now);
                case Phase.Press:
                    return TickPress(server, player, now);
                case Phase.WaitResult:
                    return TickWaitResult(server, player, now);
                case Phase.WaitPull:
                    return TickWaitPull(server, player, now);
            }
        }
        return BodyInput.Idle;
    }

    private bool SelectNextTarget(World server, Entity player, float now)
    {
        var tr = new AITileReader(server);
        var map = AIHoeFloor.ReadTileMap(server);
        while (_nextIndex < _remaining.Count)
        {
            int2 t = _remaining[_nextIndex++];
            if (_dugAll.Contains(t)) continue;
            if (!AIHoeFloor.TryNaturalFloorAt(server, tr, map, t, out _, out _, out var oid, out bool immune))
                continue;
            if (_req.FilterItem != ObjectID.None && oid != _req.FilterItem)
                continue;
            if (immune)
            {
                SkipTarget(t, $"면역 칸 ({t.x},{t.y})", now, permanent: true, nonFatal: true);
                continue;
            }
            if (!AIHoeFloor.BestHoe(server, player, out _hoeId, out _hoeSlot, out _hoeMaxSize, out _hoeResizable))
            {
                FinishAll("자연 바닥을 캘 수 있는 괭이가 없음");
                return false;
            }
            var ctx = CurrentCtx();
            if (ctx.MaxGain == 0)
            {
                FinishAll("명시 확보 상한에 도달함");
                return false;
            }
            var region = AIHoeFloor.ReadRegion(server, player, t, t, _hoeMaxSize);
            var choice = AIHoeFloor.ChooseAt(region, t, _hoeMaxSize, _hoeResizable, ctx);
            if (!choice.Found)
            {
                SkipTarget(t, choice.Why, now, permanent: choice.BlockTag != "unknown", nonFatal: true);
                continue;
            }

            _target = t;
            _choice = choice;
            _pressTries = 0;
            _holdTries = 0;
            _startWaitAt = -1f;
            DropTurner(now, "새 칸 선택");

            float3 me = AIBody.Pos(server, player);
            int2 meTile = AIBody.TileOf(me);
            HashSet<int2> blocked;
            try { blocked = AIObjects.BlockedInView(server, player, out _); } catch { blocked = new HashSet<int2>(); }
            var shut = AIEdge.ShutDoorsNear(server, t, 1);
            _stands = AIHoeFloor.CollectStands(server, player, tr, me, t, blocked, shut);
            _standIndex = 0;

            bool inReach = math.distance(me.xz, (float2)t) <= AIHoeFloor.HoeReach;
            bool meUnsafe = AIHoeFloor.IsUnsafeStandFloor(tr, meTile, new List<TileCD>(8));
            if (_req.SafeStandOnly)
            {
                var zones = _req.AvoidFledZones?.Invoke();
                _stands.RemoveAll(st => st.IsUnsafeFloor || AIHoeFloor.InFledZone(st.Tile, zones));
                if (meUnsafe || _stands.Count == 0 || AIHoeFloor.InFledZone(meTile, zones))
                {
                    SkipTarget(t, "안전하게 설 수 없음", now);
                    continue;
                }
            }
            bool hasBetterSafeStand = meUnsafe && _stands.Count > 0 && !_stands[0].IsUnsafeFloor;

            if (inReach && !hasBetterSafeStand)
            {
                _phase = Phase.SizeTurn;
                _phaseAt = now;
                return true;
            }
            if (_stands.Count == 0)
            {
                if (inReach)
                {
                    _phase = Phase.SizeTurn;
                    _phaseAt = now;
                    return true;
                }
                SkipTarget(t, "옆에 설 칸 없음", now);
                continue;
            }
            _walk.Start(server, player, _stands[0].Tile, 0.4f, now);
            _phase = Phase.Approach;
            _phaseAt = now;
            return true;
        }
        FinishAll();
        return false;
    }

    private bool EnsureHotbar(World server, Entity player, out AIFarm.ToolRange trng)
    {
        trng = default;
        if (!AIHoeFloor.BestHoe(server, player, out _hoeId, out _hoeSlot, out _hoeMaxSize, out _hoeResizable))
        {
            FinishAll("자연 바닥을 캘 수 있는 괭이가 없음");
            return false;
        }
        _hotbarSlot = AICraft.HotbarSlotFor(server, player, _hoeId, out string swap, fromSlot: _hoeSlot);
        if (!string.IsNullOrEmpty(swap)) AIPlayerSpikeMod.Log($"SKILL {Name}: {swap}");
        if (_hotbarSlot < 0)
        {
            FinishAll("핫바에 괭이를 들 빈칸이 없음");
            return false;
        }
        var em = server.EntityManager;
        if (!em.HasBuffer<ContainedObjectsBuffer>(player))
        {
            FinishAll("가방 정보를 읽지 못함");
            return false;
        }
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        if (_hotbarSlot >= buf.Length)
        {
            FinishAll("핫바 슬롯 범위 오류");
            return false;
        }
        trng = AIFarm.ReadToolRange(server, player, buf[_hotbarSlot]);
        return true;
    }

    private BodyInput TickSizeTurn(World server, Entity player, float now)
    {
        if (!EnsureHotbar(server, player, out var trng)) return BodyInput.Idle;
        if (!trng.Read)
        {
            FinishAll("괭이 크기를 읽지 못함");
            return BodyInput.Idle;
        }
        if ((_turner == null && trng.K == _choice.Size) || !trng.Resizable || trng.Max <= 1)
        {
            DropTurner(now, "목표 크기 일치");
            _phase = Phase.AimHold;
            _phaseAt = now;
            _startWaitAt = -1f;
            return AimInput(server, player, press: false);
        }
        if (_turner == null || _turner.Target != _choice.Size || _turner.Max != trng.Max)
        {
            _turner = new AIToolSize.Turner(_choice.Size, trng.Max);
            ResetRotPace();
        }

        var obs = AIFarmTurn.Obs(server, _rotAsked, now, _lastPressAt);
        obs.read = trng.Read;
        obs.var = trng.Var;
        obs.resizable = trng.Resizable;

        if (_rotResumeTick != 0 && obs.tickRead && (int)(obs.serverTick - _rotResumeTick) < 0)
            return new BodyInput { slot = _hotbarSlot };
        _rotResumeTick = 0;
        if (_rotResumeAt >= 0f)
        {
            if (now < _rotResumeAt) return new BodyInput { slot = _hotbarSlot };
            _rotResumeAt = -1f;
        }
        if (_rotNeedTickEdge && obs.tickRead)
        {
            if (!_rotEdgeArmed)
            {
                _rotEdgeBase = obs.serverTick;
                _rotEdgeArmed = true;
                return new BodyInput { slot = _hotbarSlot };
            }
            if (obs.serverTick == _rotEdgeBase) return new BodyInput { slot = _hotbarSlot };
            _rotNeedTickEdge = false;
            _rotEdgeArmed = false;
        }

        int prevApplied = _turner.Applied;
        int prevLost = _turner.Lost;
        var st = _turner.Next(obs);
        if (st.Drop) AIFarmTurn.Drop("목표 크기에 이미 도달함", now);
        if (!string.IsNullOrEmpty(st.Log)) AIPlayerSpikeMod.Log(st.Log);
        switch (st.Kind)
        {
            case AIToolSize.Turner.Kind.Ask:
                _rotAsked = st.Id;
                return new BodyInput { slot = _hotbarSlot, rotatePress = st.Id, rotateTool = (int)_hoeId };
            case AIToolSize.Turner.Kind.Reached:
                _turner = null;
                ResetRotPace();
                _phase = Phase.AimHold;
                _phaseAt = now;
                _startWaitAt = -1f;
                return AimInput(server, player, press: false);
            case AIToolSize.Turner.Kind.Failed:
            {
                _turner = null;
                ResetRotPace();
                var ctx = CurrentCtx();
                var region = AIHoeFloor.ReadRegion(server, player, _target, _target, trng.Max);
                var s = AIFarmRange.Start((float2)_target, trng.K);
                var sl = AIFarmRange.Slice(region.Cells, region.Start, region.Side, s, trng.K);
                var v = AIHoeFloorRules.JudgePress(sl, s, trng.K, _target, ctx);
                if (v.Ok)
                {
                    _choice = new HoeFloorChoice { Found = true, Size = trng.K, Start = s, Gain = v.Gain };
                    _phase = Phase.AimHold;
                    _phaseAt = now;
                    _startWaitAt = -1f;
                    return AimInput(server, player, press: false);
                }
                SkipTarget(_target, string.IsNullOrEmpty(st.Why) ? v.Why : st.Why, now);
                return BodyInput.Idle;
            }
            default:
                if (_turner != null && _turner.Applied > prevApplied && obs.tickRead)
                {
                    // Wait strictly past the previous rotate's 2-tick pre-fill so the next rotate starts on frame 0 of a fresh tick.
                    _rotResumeTick = obs.sent ? obs.sentTick + 3u : obs.serverTick + 2u;
                }
                else if (_turner != null && _turner.Lost > prevLost)
                {
                    // Wait past cooldown and align to the next server tick edge to avoid 60 FPS frame-phase lock.
                    _rotResumeAt = now + AIToolSize.CooldownGuard + 0.02f;
                    _rotNeedTickEdge = true;
                    _rotEdgeArmed = false;
                }
                return new BodyInput { slot = _hotbarSlot };
        }
    }

    private BodyInput AimInput(World server, Entity player, bool press)
    {
        float3 me = AIBody.Pos(server, player);
        float2 pt = AIFarmRange.AimFor(_choice.Start, _choice.Size);
        return new BodyInput
        {
            slot = _hotbarSlot,
            aim = true,
            hasPoint = true,
            point = pt,
            face = pt - me.xz,
            secondary = press,
        };
    }

    private BodyInput TickAimHold(World server, Entity player, float now)
    {
        if (!EnsureHotbar(server, player, out var trng)) return BodyInput.Idle;
        if (!trng.Read) { FinishAll("괭이 크기를 읽지 못함"); return BodyInput.Idle; }
        if (trng.K != _choice.Size && trng.Resizable && trng.Max > 1)
        {
            _phase = Phase.SizeTurn;
            return new BodyInput { slot = _hotbarSlot };
        }
        if (now - _phaseAt < AimHoldSeconds) return AimInput(server, player, press: false);

        if (trng.GameStartRead && (!trng.GameStart.Equals(_choice.Start) || !trng.GameCanPlace))
        {
            if (_startWaitAt < 0f) _startWaitAt = now;
            if (now - _startWaitAt < GameStartWaitSeconds) return AimInput(server, player, press: false);
            _startWaitAt = -1f;
            if (++_holdTries >= MaxHoldRetries)
            {
                SkipTarget(_target, $"조준 범위 불일치({trng.GameStart.x},{trng.GameStart.y})", now);
                return BodyInput.Idle;
            }
            float3 me = AIBody.Pos(server, player);
            if (math.distance(me.xz, (float2)_target) > AIHoeFloor.HoeReach && _stands != null && _standIndex < _stands.Count)
            {
                _walk.Start(server, player, _stands[_standIndex].Tile, 0.4f, now);
                _phase = Phase.Approach;
                _phaseAt = now;
                return BodyInput.Idle;
            }
            _phase = Phase.SizeTurn;
            _phaseAt = now;
            return AimInput(server, player, press: false);
        }
        else _startWaitAt = -1f;

        var ctx = CurrentCtx();
        if (ctx.MaxGain == 0) { FinishAll("명시 확보 상한에 도달함"); return BodyInput.Idle; }

        var region = AIHoeFloor.ReadRegion(server, player, _target, _target, _hoeMaxSize);
        var sl = AIFarmRange.Slice(region.Cells, region.Start, region.Side, _choice.Start, _choice.Size);
        var verdict = AIHoeFloorRules.JudgePress(sl, _choice.Start, _choice.Size, _target, ctx);
        if (!verdict.Ok)
        {
            var retry = AIHoeFloor.ChooseAt(region, _target, _hoeMaxSize, _hoeResizable, ctx);
            if (retry.Found && ++_holdTries < MaxHoldRetries)
            {
                _choice = retry;
                _phase = Phase.SizeTurn;
                return new BodyInput { slot = _hotbarSlot };
            }
            string blockTag = retry.Found ? verdict.BlockTag : retry.BlockTag;
            string why = retry.Found ? verdict.Why : retry.Why;
            SkipTarget(_target, why, now, permanent: blockTag != "unknown", nonFatal: true);
            return BodyInput.Idle;
        }

        _beforeNatural.Clear();
        var tiles = AIFarmRange.Tiles(_choice.Start, _choice.Size);
        for (int i = 0; i < sl.Length && i < tiles.Count; i++)
            if (AIHoeFloorRules.IsNaturalFloor(sl[i]))
                _beforeNatural.Add((tiles[i], (ObjectID)sl[i].FloorItemId));

        _phase = Phase.Press;
        _phaseAt = now;
        _lastPressAt = now;
        return AimInput(server, player, press: true);
    }

    private BodyInput TickPress(World server, Entity player, float now)
    {
        if (now - _phaseAt < PressHoldSeconds) return AimInput(server, player, press: true);
        _lastPressAt = now;
        _phase = Phase.WaitResult;
        _phaseAt = now;
        return AimInput(server, player, press: false);
    }

    private BodyInput TickWaitResult(World server, Entity player, float now)
    {
        var tr = new AITileReader(server);
        var map = AIHoeFloor.ReadTileMap(server);
        List<int2> dug = null;
        for (int i = 0; i < _beforeNatural.Count; i++)
        {
            var entry = _beforeNatural[i];
            bool stillSame = AIHoeFloor.TryNaturalFloorAt(server, tr, map, entry.tile, out _, out _, out var afterItem, out _)
                && (entry.item == ObjectID.None || afterItem == entry.item);
            if (!stillSame)
            {
                if (dug == null) dug = new List<int2>();
                dug.Add(entry.tile);
                _dugAll.Add(entry.tile);
                if (entry.item != ObjectID.None) _dugItems.Add(entry.item);
            }
        }
        if (dug != null && dug.Count > 0)
        {
            _totalDug += dug.Count;
            _req.OnPress?.Invoke(_target, dug, null);
            if (_req.WaitPull)
            {
                _phase = Phase.WaitPull;
                _phaseAt = now;
                return new BodyInput { slot = _hotbarSlot };
            }
            _phase = Phase.SelectTarget;
            return BodyInput.Idle;
        }
        if (now - _phaseAt >= WaitResultSeconds)
        {
            if (++_pressTries <= MaxPressRetries)
            {
                _phase = Phase.SizeTurn;
                return new BodyInput { slot = _hotbarSlot };
            }
            SkipTarget(_target, "괭이질 후 바닥 변화 없음", now);
            return BodyInput.Idle;
        }
        return AimInput(server, player, press: false);
    }

    private BodyInput TickWaitPull(World server, Entity player, float now)
    {
        if (now - _phaseAt >= WaitPullSeconds || !HasMatchingPulledDrop(server, player))
        {
            _dugItems.Clear();
            _phase = Phase.SelectTarget;
            return BodyInput.Idle;
        }
        return new BodyInput { slot = _hotbarSlot };
    }

    private bool HasMatchingPulledDrop(World server, Entity player)
    {
        if (_dugItems.Count == 0) return false;
        var em = server.EntityManager;
        using (var query = em.CreateEntityQuery(ComponentType.ReadOnly<PickUpItemCD>(), ComponentType.ReadOnly<ContainedObjectsBuffer>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var entities = query.ToEntityArray(Allocator.Temp))
        {
            for (int i = 0; i < entities.Length; i++)
            {
                var e = entities[i];
                var pull = RootPull.PullOf(em.GetComponentData<PickUpItemCD>(e), player);
                if (pull == AIRootFast.Pull.Other) continue;
                var c = em.GetBuffer<ContainedObjectsBuffer>(e, true);
                if (c.Length > 0 && _dugItems.Contains(c[0].objectID)) return true;
            }
        }
        return false;
    }
}
