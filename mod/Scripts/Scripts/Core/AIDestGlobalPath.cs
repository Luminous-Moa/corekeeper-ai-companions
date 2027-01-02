// Pure rules and incremental global walk-only search toward a destination over remembered ground.
// Unity-free (core-tests DGP). The game-side state and worker hooks live in AIDestGlobalPath.cs.
using System;
using System.Collections.Generic;
using Unity.Mathematics;

public enum DestGlobalKind
{
    None = 0,
    Searching = 1,
    Direct = 2,
    Frontier = 3,
    ZoneShut = 4,
    NoWay = 5,
    Error = 6,
}

public sealed class DestGlobalFacts
{
    public int ZoneShutSpotId = -1;
    public DestGlobalKind Kind;
    public bool IsFrontier;
    public int EndX, EndY, Steps;
    public float FrontierDist = float.MaxValue;
    public float StartDist;
    public float SearchElapsed;
}

public static class DestGlobalRules
{
    public const int SameTargetTol = 2;
    public const int MovingTargetTol = (int)MoveRunState.HuntDestSwitchTiles;
    public const int MoveTiles = FarExploreRules.LeaveTiles;
    public const int NewSeenTiles = FarExploreRules.SeenGain;
    public const int RejoinTiles = FarExploreRules.RejoinTiles;
    public const float FrontierMinGainTiles = 4.0f;
    public const float FrontierNoWindowMinGainTiles = 1.0f;
    public const int FrontierNoWindowMinSteps = 6;
    public const float FrontierWinWindowMarginTiles = 4.0f;
    public const float FrontierFailCooldownSeconds = 30f;
    public const float DirectFailCooldownSeconds = 30f;
    public const float MaxWaitSeconds = 3.0f;
    public const float SearchErrorSeconds = 10f;

    public const float NoWayRecheckMinSeconds = 3.0f;
    public static int BoxPadFor(float dist) => Math.Min(256, Math.Max(64, 64 + (int)Math.Ceiling(dist * 0.75f)));
    public static int MaxTilesFor(float dist) => Math.Min(49152, Math.Max(8192, 8192 + (int)Math.Ceiling(dist * 120f)));

    public static bool AlreadyAtStand(int2 me, IReadOnlyList<(int x, int y)> stands)
    {
        if (stands != null)
            for (int i = 0; i < stands.Count; i++)
                if (stands[i].x == me.x && stands[i].y == me.y) return true;
        return false;
    }

    public static string KeyOf(int x, int y) => MoveRunState.DestFarKeyHead + x + "," + y;

    public static float Dist(float ax, float ay, float bx, float by)
        => (float)Math.Sqrt((ax - bx) * (ax - bx) + (ay - by) * (ay - by));

    public static bool TargetMoved(int ax, int ay, int bx, int by, bool movingTarget)
        => movingTarget
            ? Dist(ax, ay, bx, by) >= MovingTargetTol
            : Math.Max(Math.Abs(ax - bx), Math.Abs(ay - by)) > SameTargetTol;

    public static bool IsErrorCooling(float errorAt, float now)
        => errorAt >= 0f && now - errorAt < SearchErrorSeconds;

    public static float AdvanceWaitStart(ref float waitStartAt, ref int waitGoalRev, int goalRev, float now)
    {
        if (waitStartAt < 0f || waitGoalRev != goalRev)
        {
            waitStartAt = now;
            waitGoalRev = goalRev;
        }
        return Math.Max(0f, now - waitStartAt);
    }

    public static float EarliestExpiry(float now, params Dictionary<long, float>[] maps)
    {
        float best = float.MaxValue;
        if (maps == null) return best;
        for (int i = 0; i < maps.Length; i++)
        {
            var m = maps[i];
            if (m == null || m.Count == 0) continue;
            foreach (var kv in m)
                if (kv.Value > now && kv.Value < best) best = kv.Value;
        }
        return best;
    }

    public static bool ShouldCancelSearch(
        int searchGoalRev, int goalRev,
        int searchTargetX, int searchTargetY, int targetX, int targetY, bool movingTarget,
        long searchZonesHash, long zonesHash,
        bool searchExemptAvoid, bool exemptAvoid,
        bool searchAvoidFled, bool avoidFled, bool searchExemptNearDest, bool exemptNearDest,
        int startX, int startY, int meX, int meY,
        bool checkMoveDistance = true, bool searchHasBoat = false, bool hasBoat = false,
        bool searchRidingBoat = false, bool ridingBoat = false)
    {
        if (searchHasBoat != hasBoat || searchRidingBoat != ridingBoat) return true;
        if (searchGoalRev != goalRev) return true;
        if (TargetMoved(searchTargetX, searchTargetY, targetX, targetY, movingTarget)) return true;
        if (searchZonesHash != zonesHash) return true;
        if (searchExemptAvoid != exemptAvoid || searchAvoidFled != avoidFled || searchExemptNearDest != exemptNearDest) return true;
        if (checkMoveDistance && Math.Max(Math.Abs(meX - startX), Math.Abs(meY - startY)) > MoveTiles) return true;
        return false;
    }

    public static bool ShouldInvalidateCache(
        int cacheGoalRev, int goalRev,
        int cacheTargetX, int cacheTargetY, int targetX, int targetY, bool movingTarget,
        long cacheZonesHash, long zonesHash,
        bool cacheExemptAvoid, bool exemptAvoid,
        bool cacheAvoidFled, bool avoidFled, bool cacheExemptNearDest, bool exemptNearDest,
        int startX, int startY, int meX, int meY,
        int seenAt, int observedNow,
        DestGlobalKind readyKind, float readyAt, float now,
        int walkOpenRevAt, int walkOpenRevNow, int walkChangedRevAt, int walkChangedRevNow,
        bool checkMoveDistance = true, bool searchHasBoat = false, bool hasBoat = false,
        bool searchRidingBoat = false, bool ridingBoat = false)
    {
        if (ShouldCancelSearch(
            cacheGoalRev, goalRev,
            cacheTargetX, cacheTargetY, targetX, targetY, movingTarget,
            cacheZonesHash, zonesHash,
            cacheExemptAvoid, exemptAvoid,
            cacheAvoidFled, avoidFled, cacheExemptNearDest, exemptNearDest,
            startX, startY, meX, meY,
            checkMoveDistance, searchHasBoat, hasBoat, searchRidingBoat, ridingBoat))
            return true;
        int seenDelta = observedNow - seenAt;
        if (seenDelta < 0) return true;
        if (readyKind == DestGlobalKind.NoWay || readyKind == DestGlobalKind.ZoneShut)
            return now - readyAt >= NoWayRecheckMinSeconds && (walkOpenRevNow != walkOpenRevAt || seenDelta > NewSeenTiles);
        return walkChangedRevNow != walkChangedRevAt || seenDelta > NewSeenTiles;
    }

    public static bool AcceptFrontier(float startDist, float frontierDist, int frontierSteps, bool noInWindowRoute)
        => frontierDist < startDist - FrontierMinGainTiles
            || (noInWindowRoute && frontierDist < startDist - FrontierNoWindowMinGainTiles && frontierSteps >= FrontierNoWindowMinSteps);

    public static bool PreferFrontierOverWindowLeg(float frontierDist, float windowLegDist)
        => frontierDist + FrontierWinWindowMarginTiles < windowLegDist;

    public static List<int2> RouteFrom(IReadOnlyList<int2> route, int2 me, int within = RejoinTiles)
        => FarExploreRules.RouteFrom(route, me, within);
}

public sealed class DestGlobalLook
{
    private static readonly int[] Dx = { 1, -1, 0, 0 };
    private static readonly int[] Dy = { 0, 0, 1, -1 };

    private readonly Func<int, int, bool> _seen, _door, _isFrontierCooling, _isDirectCooling;
    private readonly Func<int, int, int> _cost;
    private readonly (int x, int y, int r)[] _zones;
    private readonly Func<int, int, int> _blockingFledSpot;
    private readonly bool _noInWindowRoute;
    private readonly AIHomeMap _map;
    private readonly AIBoatSearch.BoatGlobalMap _boat;
    private readonly Func<int, int, bool> _water;
    public List<bool> RouteOnBoat { get; private set; }
    private int Distance(int x, int y) => _boat?.DistAt(x, y) ?? _map.DistAt(x, y);
    private readonly List<(int x, int y)> _targets = new List<(int x, int y)>();
    private readonly List<(int x, int y)> _unseen = new List<(int x, int y)>();
    private readonly HashSet<long> _endKeys = new HashSet<long>();
    private bool _mapDone;
    private int _at;
    private bool _hasFrontier;
    private (int x, int y) _bestFrontier;
    private float _bestFrontierDist = float.MaxValue;
    private int _bestFrontierSteps = int.MaxValue;

    public (int x, int y) Start { get; }
    public (int x, int y) Target { get; }
    public float StartDist { get; }
    public bool Done { get; private set; }
    public DestGlobalKind Kind { get; private set; } = DestGlobalKind.Searching;
    public (int x, int y) EndTile { get; private set; }
    public int Steps { get; private set; } = -1;
    public float FrontierDist { get; private set; } = float.MaxValue;
    public bool ZoneShut { get; private set; }
    public int ZoneShutSpotId { get; private set; } = -1;
    public int Tiles => _boat?.Tiles ?? _map.Tiles;
    public bool Capped => _boat?.Capped ?? _map.Capped;
    private readonly int _minX, _maxX, _minY, _maxY, _maxTargetH;

    public DestGlobalLook(
        (int x, int y) start,
        (int x, int y) target,
        IReadOnlyList<(int x, int y)> stands,
        Func<int, int, bool> seen,
        Func<int, int, int> cost,
        Func<int, int, bool> door,
        (int x, int y, int r)[] zones,
        bool noInWindowRoute = false,
        Func<int, int, bool> isFrontierCooling = null,
        Func<int, int, bool> isDirectCooling = null,
        AIHomeMap.BlockPool pool = null, Func<int, int, int> blockingFledSpot = null, AIBoatSearch.Options boat = null)
    {
        Start = start;
        Target = target;
        StartDist = DestGlobalRules.Dist(start.x, start.y, target.x, target.y);
        _seen = seen;
        _cost = cost;
        _door = door;
        _zones = zones;
        _blockingFledSpot = blockingFledSpot;
        _noInWindowRoute = noInWindowRoute;
        _isFrontierCooling = isFrontierCooling;
        _isDirectCooling = isDirectCooling;

        var seenTargets = new HashSet<long>();
        if (seenTargets.Add(Key(target.x, target.y)))
            _targets.Add(target);
        if (stands != null)
        {
            for (int i = 0; i < stands.Count; i++)
            {
                var s = stands[i];
                if (seenTargets.Add(Key(s.x, s.y)))
                    _targets.Add(s);
            }
        }

        int pad = DestGlobalRules.BoxPadFor(StartDist);
        _minX = start.x - pad; _maxX = start.x + pad;
        _minY = start.y - pad; _maxY = start.y + pad;
        foreach (var s in _targets)
        {
            _maxTargetH = Math.Max(_maxTargetH, Math.Abs(s.x - target.x) + Math.Abs(s.y - target.y));
            _minX = Math.Min(_minX, s.x - pad); _maxX = Math.Max(_maxX, s.x + pad);
            _minY = Math.Min(_minY, s.y - pad); _maxY = Math.Max(_maxY, s.y + pad);
        }
        if (boat != null)
        {
            _water = boat.Water;
            _boat = new AIBoatSearch.BoatGlobalMap(start, CostOf, boat, DestGlobalRules.MaxTilesFor(StartDist), (x, y) => CostOf(x, y) >= 0);
        }
        else
        {
            _map = new AIHomeMap(CostOf, DestGlobalRules.MaxTilesFor(StartDist), pool);
            _map.Begin(start, target);
        }
    }

    private int CostOf(int x, int y)
    {
        if (x != Start.x || y != Start.y)
        {
            if (x < _minX || x > _maxX || y < _minY || y > _maxY) return -1;
            if (!_seen(x, y)) { _unseen.Add((x, y)); return -1; }
            int c = _cost(x, y);
            if (c < 0 && _water?.Invoke(x, y) == true) c = 1;
            if (c < 0) return -1;
            if (AITravelRules.AvoidTileBlocked(_zones, x, y, Start.x, Start.y))
            {
                ZoneShut = true;
                if (ZoneShutSpotId < 0 && _blockingFledSpot != null)
                    ZoneShutSpotId = _blockingFledSpot(x, y);
                return -1;
            }
            return c;
        }
        return 1;
    }

    private static long Key(int x, int y) => ((long)x << 32) ^ (uint)y;

    public bool Step(int units)
    {
        if (Done) return true;
        if (!_mapDone)
        {
            _mapDone = _boat?.Step(units) ?? _map.Step(units);
            if (Capped)
            {
                ZoneShut = false;
                ZoneShutSpotId = -1;
            }
            int bestD = AIHomeMap.None;
            (int x, int y) bestStand = default;
            for (int i = 0; i < _targets.Count; i++)
            {
                var s = _targets[i];
                if (_isDirectCooling != null && _isDirectCooling(s.x, s.y)) continue;
                int d = Distance(s.x, s.y);
                if (d > 0 && d < bestD)
                {
                    bestD = d;
                    bestStand = s;
                }
            }
            int front = _boat?.Frontier ?? _map.Frontier;
            // Every unsettled stand costs at least frontier - max H.
            if (bestD != AIHomeMap.None && (_mapDone || (long)bestD + _maxTargetH <= front))
            {
                Kind = DestGlobalKind.Direct;
                EndTile = bestStand;
                Steps = bestD;
                FrontierDist = 0f;
                _unseen.Clear();
                _unseen.TrimExcess();
                _endKeys.Clear();
                Done = true;
                return true;
            }
            return false;
        }

        for (; units > 0 && _at < _unseen.Count; units--)
            FrontierBeside(_unseen[_at++]);
        if (_at < _unseen.Count) return false;

        if (_hasFrontier && DestGlobalRules.AcceptFrontier(StartDist, _bestFrontierDist, _bestFrontierSteps, _noInWindowRoute))
        {
            Kind = DestGlobalKind.Frontier;
            EndTile = _bestFrontier;
            Steps = _bestFrontierSteps;
            FrontierDist = _bestFrontierDist;
        }
        else
        {
            Kind = ZoneShut ? DestGlobalKind.ZoneShut : DestGlobalKind.NoWay;
            EndTile = default;
            Steps = -1;
            FrontierDist = float.MaxValue;
        }
        _unseen.Clear();
        _unseen.TrimExcess();
        _endKeys.Clear();
        Done = true;
        return true;
    }

    private void FrontierBeside((int x, int y) u)
    {
        if (_seen(u.x, u.y)) return;
        for (int dir = 0; dir < 4; dir++)
        {
            int x = u.x + Dx[dir], y = u.y + Dy[dir];
            int d = Distance(x, y);
            if (d == AIHomeMap.None || d <= 0 || (_door != null && _door(x, y))) continue;
            if (!_endKeys.Add(Key(x, y))) continue;
            if (_isFrontierCooling != null && _isFrontierCooling(x, y)) continue;
            float h = DestGlobalRules.Dist(x, y, Target.x, Target.y);
            bool better;
            if (!_hasFrontier) better = true;
            else if (Math.Abs(h - _bestFrontierDist) > 1e-4f) better = h < _bestFrontierDist;
            else if (d != _bestFrontierSteps) better = d < _bestFrontierSteps;
            else if (x != _bestFrontier.x) better = x < _bestFrontier.x;
            else better = y < _bestFrontier.y;
            if (better)
            {
                _hasFrontier = true;
                _bestFrontier = (x, y);
                _bestFrontierDist = h;
                _bestFrontierSteps = d;
            }
        }
    }

    public int StepsTo(int x, int y)
    {
        int d = Distance(x, y);
        return d == AIHomeMap.None ? -1 : d;
    }

    public List<int2> Route(int x, int y)
    {
        if (_boat != null)
        {
            var result = _boat.Route(x, y);
            RouteOnBoat = result?.pathOnBoat;
            return result?.path.ConvertAll(t => new int2(t.x, t.y));
        }
        if (!_map.HasSource || StepsTo(x, y) <= 0) return null;
        var way = new List<(int x, int y)>();
        if (_map.Leg((x, y), int.MaxValue, way, out _, out bool reached) != AIHomeMap.Answer.Ready || !reached) return null;
        var route = new List<int2>(way.Count);
        for (int i = way.Count - 2; i >= 0; i--)
            route.Add(new int2(way[i].x, way[i].y));
        route.Add(new int2(x, y));
        return route;
    }

    public void Release() { _boat?.Release(); _map?.Release(); }
}
