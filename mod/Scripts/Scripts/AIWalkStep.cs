// Single walking driver: known-tile A*, door pass step returning BodyInput directly, and hard timeout enforcement.
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

public sealed class AIWalkStep
{
    private static readonly ConditionalWeakTable<DoorPassState, AIWalkStep> _stepOwners = new ConditionalWeakTable<DoorPassState, AIWalkStep>();

    public bool Active { get; private set; }
    public int2 Target { get; private set; }
    public float Tolerance { get; private set; }
    public string Mode => "mod-astar";
    public string FailReason { get; private set; } = "";
    public string FailReasonShape { get; private set; } = "";
    public string FailReasonTarget { get; private set; } = null;
    public NoWayFacts NoWay { get; private set; }
    public NavFail NavFail { get; private set; }
    public SkillEnd FailCode { get; private set; }
    public string FailKey => NoWay != null ? NoWay.KeyWords : FailReason;
    public int StuckCount { get; private set; }
    public int Replans { get; private set; }
    internal IReadOnlyList<int2> PathTiles => _path;
    public bool InDoorStep => _doorStep != null;
    public bool HoldsDoor => AIDoorPass.HoldsDoor(_doorStep);
    public int2? FailedDoorTile { get; private set; }
    public string LeakFacts => $"knownPathAtStart={_knownPathAtStart} tilesWalked={_walkedTiles.Count} unseenAtStartWalked={_unknownSteps}";

    private World _lastServer;
    private Entity _lastPlayer;
    private float _start;
    private float _budget;
    private float _lastProgressT;
    private float3 _lastProgressPos;
    private List<int2> _path;
    private int _pathIdx;
    private readonly HashSet<string> _observations = new HashSet<string>();

    private StallPolicy _stall;
    private bool _shortHopTried;
    private bool _doorsPassable;
    private bool _hostOwed;
    private int2 _doorFrom;
    private DoorPassState _doorStep;
    private int2 _doorTile;
    private float2 _doorDir;
    private int _doorUse;
    private int2? _segGoal;
    private readonly HashSet<int2> _doorsUsed = new HashSet<int2>();
    private readonly HashSet<int2> _doorsDone = new HashSet<int2>();
    private readonly HashSet<int2> _blockedDoors = new HashSet<int2>();
    private Func<int2, bool> _skipCloseForTile;
    private bool _failOnUnopenedDoor;
    private int2? _mustPassDoor;
    private bool _restarting;
    private bool _padHop;
    private int _doorsPassed;
    private bool DoorsCapped => !AIDoorPass.MoreDoors(_doorsPassed);
    private bool _noPathRetry;
    private bool _wayDoorTried;
    private float _walkStart;
    private float _walkBudget;
    private bool _knownOnly;
    private bool _arrivedLogged;
    private bool _holdArriveLogged;

    private int _seenGenAtStart = -1;
    private int _seenSeqAtStart;
    private readonly HashSet<int2> _walkedTiles = new HashSet<int2>();
    private int _unknownSteps;
    private bool _knownPathAtStart;
    private bool _leakLogged;
    private bool _knownPathStale;
    private int2 _startStandTile;
    private HashSet<int2> _objBlockedAtStart = new HashSet<int2>();

    private float _aheadCheckAt;
    private readonly List<float2> _astarPts = new List<float2>();
    private readonly Dictionary<int2, bool> _walkCache = new Dictionary<int2, bool>();
    private float _walkCacheAt = -10f;
    private HashSet<int2> _objBlockedNow = new HashSet<int2>();
    private const float BodyHalf = 0.3f;
    private const int LookAheadNodes = 8;

    private readonly HashSet<int2> _doorsNow = new HashSet<int2>();
    private readonly HashSet<int2> _ownDoorsNow = new HashSet<int2>();

    internal const float DoorNotPassableSeconds = 30f;
    private static readonly Dictionary<(string id, int2 t), float> _doorNotPassableAt = new Dictionary<(string id, int2 t), float>();
    public static Func<(int x, int y, int r)[]> AvoidZonesFor;
    private (int x, int y, int r)[] _avoidZonesNow;
    private long _avoidSig;
    private bool _avoidFallback;
    private int2 _avoidOrigin;

    private static (int x, int y, int r)[] CurrentAvoidZones()
    {
        try { var fn = AvoidZonesFor; return fn != null ? fn() : null; }
        catch { return null; }
    }

    private NoWayReach _noWayReach;
    private int _noWayEst = -1;
    private string _noWayTool = "";   // the tool the estimate is for (AITunnel.PlannedDamage: the item, or "맨손")

    private void ObserveOnce(string key, string reason)
    {
        string fact = $"이동 ({Target.x},{Target.y}): {reason}";
        if (AIBody.Current != null) AIBody.Current.ObserveNavigation(Target + ":" + key, fact);
        else if (_observations.Add(key)) AIBrain.ObserveExecution(fact);
    }

    public void ConfigureDoorOptions(
        Func<int2, bool> skipCloseForTile = null,
        bool failOnUnopenedDoor = false,
        IEnumerable<int2> blockedDoors = null,
        int2? mustPassDoor = null)
    {
        _skipCloseForTile = skipCloseForTile;
        _failOnUnopenedDoor = failOnUnopenedDoor;
        var nextBlocked = new HashSet<int2>();
        if (blockedDoors != null) foreach (var d in blockedDoors) nextBlocked.Add(d);
        bool blockedChanged = nextBlocked.Count != _blockedDoors.Count || !_blockedDoors.SetEquals(nextBlocked);
        _blockedDoors.Clear();
        foreach (var d in nextBlocked) _blockedDoors.Add(d);
        _mustPassDoor = mustPassDoor;
        if (blockedChanged)
        {
            _walkCache.Clear();
            _walkCacheAt = -99f;
            if (_segGoal.HasValue && _blockedDoors.Contains(_segGoal.Value)) _segGoal = null;
            if (_path != null && _blockedDoors.Count > 0)
            {
                for (int i = math.max(0, _pathIdx - 1); i < _path.Count; i++)
                {
                    if (_blockedDoors.Contains(_path[i])) { _path = null; break; }
                }
            }
        }
    }

    public void Start(World server, Entity player, int2 target, float tolerance, float now, StallPolicy stall = default)
    {
        Target = target;
        Tolerance = tolerance;
        _start = now;
        float3 p = AIBody.Pos(server, player);
        _budget = math.distance(p.xz, (float2)target) * 1.5f + 6f;
        if (!_restarting)
        {
            if (_doorStep != null)
            {
                bool hasLast = _lastServer != null && _lastServer.IsCreated;
                EnsureHostDoorOwed(hasLast ? _lastServer : server, hasLast ? _lastPlayer : player);
                AIBody.ClearDoorObs(_doorStep);
                AIBody.ReleaseSuppressOwnDoorTrack();
                _doorStep = null;
            }
            _stall = stall;
            _observations.Clear();
            _doorsUsed.Clear();
            _doorsDone.Clear();
            FailedDoorTile = null;
            _doorsPassed = 0;
            _padHop = false;
            _segGoal = null;
            _doorsPassable = false;
            if (_mustPassDoor.HasValue && !_blockedDoors.Contains(_mustPassDoor.Value))
            {
                _doorsPassable = true;
                _segGoal = _mustPassDoor.Value;
            }
            _doorStep = null;
            _wayDoorTried = false;
            _hostOwed = false;
            _doorUse = 0;
            FailReason = "";
            FailReasonShape = "";
            FailReasonTarget = null;
            FailCode = SkillEnd.None;
            NoWay = null;
            NavFail = NavFail.None;
            _noWayReach = null;
            _noWayEst = -1; _noWayTool = "";
            StuckCount = 0;
            Replans = 0;
            _walkStart = now;
            _walkBudget = _budget + 20f;
            _arrivedLogged = false;
            _holdArriveLogged = false;
        }
        _lastServer = server;
        _lastPlayer = player;
        Active = true;
        _lastProgressT = now;
        _lastProgressPos = p;
        _path = null;
        _avoidZonesNow = null;
        _avoidSig = 0L;
        _avoidFallback = false;
        _shortHopTried = false;
        _noPathRetry = true;
        _knownOnly = false;
        AITravel.ObserveView(server, player, true);
        AITravel.CaptureSeenMark(out _seenGenAtStart, out _seenSeqAtStart);
        _walkedTiles.Clear();
        _unknownSteps = 0;
        _leakLogged = false;
        try { _objBlockedAtStart = AIObjects.BlockedInView(server, player, out _); } catch { _objBlockedAtStart = new HashSet<int2>(); }
        _startStandTile = AIEdge.StandTile(server, p);
        _knownPathStale = true;
        _knownPathAtStart = false;
    }

    // Updates the walk target while keeping walk timers and stuck counters.
    public void Retarget(World server, int2 target, float now)
    {
        if (math.all(target == Target)) return;
        Target = target;
        _arrivedLogged = false;
        _leakLogged = false;
        _holdArriveLogged = false;
        _avoidFallback = false;
        if (_doorStep == null) _path = null;
        if (!AIDoorPass.RetargetKeepsDoors(_doorStep != null, _doorsPassable))
        {
            _doorsUsed.Clear();
            _doorsPassed = 0;
            _wayDoorTried = false;
            _shortHopTried = false;
            _knownOnly = false;
            _knownPathStale = true;
        }
        _budget = math.max(_budget, (now - _start) + 8f);
    }

    // Stops the walk, checks host door close owe, and releases door observation only if this driver owns it.
    public void Stop()
    {
        if (_doorStep != null)
        {
            EnsureHostDoorOwed(_lastServer, _lastPlayer);
            AIBody.ClearDoorObs(_doorStep);
            AIBody.ReleaseSuppressOwnDoorTrack();
            _doorStep = null;
        }
        Active = false;
        _path = null;
        _avoidZonesNow = null;
        _avoidSig = 0L;
        _avoidFallback = false;
        _holdArriveLogged = false;
        _lastServer = null;
        _lastPlayer = Entity.Null;
    }

    // Registers host door close owe if this driver's held door is now open before external stop or bypass.
    public void EnsureHostDoorOwed(World server, Entity player)
    {
        if (_doorStep == null || _doorStep.SkipClose || _hostOwed || server == null || !server.IsCreated) return;
        if (!AIDoorPass.HoldsDoor(_doorStep)) return;
        float3 pos = AIBody.Pos(server, player);
        var d2 = AIEdge.DoorAt(server, _doorTile, pos);
        if (d2 == null) return;
        bool openNow = AIDoorPass.IsOpen(d2.variation);
        if (AIDoorPass.OwesClose(_doorStep, d2.kind, openNow))
        {
            _hostOwed = true;
            AIEdge.OweHostDoor(server, pos, _doorTile, _doorFrom);
        }
    }

    internal static void EnsureHostDoorOwedFor(DoorPassState step, World server, Entity player)
    {
        if (step != null && _stepOwners.TryGetValue(step, out var owner))
            owner.EnsureHostDoorOwed(server, player);
    }

    // Builds WalkFailWords from the last failure without mutating any skill state.
    public WalkFailWords Words(string lead, string tail = "", string leadShape = null, string tailShape = null, string leadTarget = null, string tailTarget = null)
        => WalkFailWords.Of(lead, FailReason, NoWay?.KeyWords, NoWay?.VisibleHead, tail, NavFail, NoWay,
            leadShape, string.IsNullOrEmpty(FailReasonShape) ? FailReason : FailReasonShape, NoWay?.KeyWords, tailShape,
            NoWay != null ? (leadTarget ?? tailTarget) : (leadTarget ?? FailReasonTarget ?? tailTarget));

    private bool KnownAtStart(int2 t) => AITravel.WasKnownAt(_seenGenAtStart, _seenSeqAtStart, t);

    private bool KnownPathExists(int2 start, int2 goal)
        => AITravel.KnownPath(start, goal, n => !_objBlockedAtStart.Contains(n), Tolerance) != null;

    private void LogLeak(WalkStatus st)
    {
        if (_leakLogged) return;
        _leakLogged = true;
        if (_knownPathStale)
        {
            _knownPathStale = false;
            try { _knownPathAtStart = KnownPathExists(_startStandTile, Target); } catch { _knownPathAtStart = false; }
        }
        AIPlayerSpikeMod.Log($"LEAK-CHECK walk to ({Target.x},{Target.y}) {st} mode={Mode}: {LeakFacts}");
    }

    private void LogArrivedOnce()
    {
        if (_arrivedLogged) return;
        _arrivedLogged = true;
        LogLeak(WalkStatus.Arrived);
    }

    private WalkStatus FinishFailed()
    {
        if (_doorStep != null)
        {
            EnsureHostDoorOwed(_lastServer, _lastPlayer);
            AIBody.ClearDoorObs(_doorStep);
            AIBody.ReleaseSuppressOwnDoorTrack();
            _doorStep = null;
        }
        Active = false;
        _path = null;
        return WalkStatus.Failed;
    }

    private WalkStatus FailTimeout(string detail = null)
    {
        FailReason = string.IsNullOrEmpty(detail) ? _stall.TimeoutReason : $"{_stall.TimeoutReason}({detail})";
        FailReasonShape = string.IsNullOrEmpty(detail) ? _stall.TimeoutReasonShape : $"{_stall.TimeoutReasonShape}({detail})";
        FailReasonTarget = null;
        FailCode = SkillEnd.Timeout;
        NoWay = null;
        NavFail = NavFail.None;
        return FinishFailed();
    }

    public WalkStatus Step(World server, Entity player, float now, out BodyInput input,
        bool? arriveNow = null, bool bypassDoorWait = false, int holdSlot = -1,
        Func<bool> directOk = null, float2 directDir = default)
    {
        _lastServer = server;
        _lastPlayer = player;
        input = new BodyInput { slot = holdSlot };
        AITravel.ObserveView(server, player);
        var st = StepInner(server, player, now, out input, arriveNow, bypassDoorWait, holdSlot, directOk, directDir);
        int2 cur = AIBody.TileOf(AIBody.Pos(server, player));
        if (_walkedTiles.Add(cur) && !KnownAtStart(cur)) _unknownSteps++;
        if (st == WalkStatus.Arrived) LogArrivedOnce();
        else if (st == WalkStatus.Failed) LogLeak(WalkStatus.Failed);
        return st;
    }

    private WalkStatus StepInner(World server, Entity player, float now, out BodyInput input,
        bool? arriveNow, bool bypassDoorWait, int holdSlot,
        Func<bool> directOk, float2 directDir)
    {
        input = new BodyInput { slot = holdSlot };
        float3 pos = AIBody.Pos(server, player);
        int2 cur = AIBody.TileOf(pos);
        float dist = math.distance(pos.xz, (float2)Target);
        bool tolReached = dist <= Tolerance && AITravel.CanApproach(cur, Target, Tolerance);
        bool reachedAtEntry = arriveNow.HasValue
            ? (arriveNow.Value || (tolReached && directOk == null))
            : tolReached;
        bool mustDoorPending = _mustPassDoor.HasValue && !_doorsDone.Contains(_mustPassDoor.Value);
        if (mustDoorPending) reachedAtEntry = false;

        // Decide arrival from current reach and pre-press door ownership before advancing any door press.
        if (AIWalkStepRules.CanArrive(reachedAtEntry, HoldsDoor, bypassDoorWait))
        {
            if (HoldsDoor)
            {
                EnsureHostDoorOwed(server, player);
                AIPlayerSpikeMod.Log($"nav: door bypass arrive ({Target.x},{Target.y}) at door ({_doorTile.x},{_doorTile.y}) phase={_doorStep.phase} skill='{AIBody.Current?.Name}'");
            }
            return WalkStatus.Arrived;
        }

        if (now - _start > _budget) ObserveOnce("nav-duration", $"예상 이동 시간 {_budget:F0}초 경과");
        if (_walkBudget > 0f && now - _walkStart > _walkBudget) ObserveOnce("nav-walk-duration", $"문 지나기 포함 전체 걷기 {_walkBudget:F0}초 경과");

        // Advance an active door step before any path replanning so it can never be orphaned.
        if (_doorStep != null)
        {
            _lastProgressPos = pos;
            _lastProgressT = now;
            if (RunDoorStep(server, player, pos, now, reachedAtEntry, bypassDoorWait, holdSlot, out input, out WalkStatus ds))
                return ds;
        }

        // Within path tolerance while waiting on caller work reach: direct step without stuck replanning.
        if (arriveNow == false && tolReached && directOk != null)
        {
            _lastProgressPos = pos;
            _lastProgressT = now;
            if (AIWalkStepRules.HardTimeoutReached(in _stall, now - _walkStart)) return FailTimeout();
            var sm = AIDoorPass.SkillMove(0f, 0f, directOk, directDir.x, directDir.y);
            input = new BodyInput { move = new float2(sm.x, sm.y), slot = holdSlot };
            return WalkStatus.Moving;
        }

        // Stuck detection runs outside door steps and direct-step waits.
        if (math.distance(pos.xz, _lastProgressPos.xz) >= 0.4f)
        {
            _lastProgressPos = pos;
            _lastProgressT = now;
        }
        else if (now - _lastProgressT > 2f)
        {
            StuckCount++;
            _lastProgressT = now;
            AIPlayerSpikeMod.Log($"nav: stuck #{StuckCount} at ({pos.x:F2},{pos.z:F2}) mode={Mode}; replanning");
            if (StuckCount >= 3)
            {
                int2 at = AIEdge.StandTile(server, pos);
                ObserveOnce("nav-no-progress", $"({at.x},{at.y})에서 세 번 이동 진전이 없었음");
            }
            _path = null;
        }

        if (_path != null && _blockedDoors.Count > 0)
        {
            for (int i = math.max(0, _pathIdx - 1); i < _path.Count && i <= _pathIdx + 8; i++)
            {
                if (_blockedDoors.Contains(_path[i]))
                {
                    AIPlayerSpikeMod.Log($"nav: blocked door on planned path at ({_path[i].x},{_path[i].y}); replanning");
                    _path = null;
                    _walkCache.Clear();
                    break;
                }
            }
        }

        if (_path != null && now - _aheadCheckAt >= 0.5f)
        {
            _aheadCheckAt = now;
            HashSet<int2> ob = null;
            try { ob = AIObjects.BlockedInView(server, player, out _); } catch { }
            if (ob != null)
                for (int i = math.max(0, _pathIdx - 1); i < _path.Count && i <= _pathIdx + 8; i++)
                {
                    if (_blockedDoors.Contains(_path[i]))
                    {
                        AIPlayerSpikeMod.Log($"nav: blocked door on planned path at ({_path[i].x},{_path[i].y}); replanning");
                        _path = null;
                        break;
                    }
                    if (AITravel.KnownWalkable(_path[i]) && (math.all(_path[i] == Target) || !ob.Contains(_path[i]))) continue;
                    if (_doorsPassable && AIEdge.PassDoorTile(_path[i])) continue;
                    AIPlayerSpikeMod.Log($"nav: object now in view on the planned path at ({_path[i].x},{_path[i].y}); replanning — {AIObjects.BlockWhat(player, _path[i], ob)}");
                    _path = null;
                    break;
                }
            if (_path != null)
            {
                var az = CurrentAvoidZones();
                long sig = AITravelRules.AvoidZonesHash(az);
                if (sig != _avoidSig)
                {
                    _avoidZonesNow = az;
                    _avoidSig = sig;
                    _avoidFallback = false;
                    _walkCache.Clear();
                    if (az != null && az.Length > 0)
                    {
                        for (int i = math.max(0, _pathIdx); i < _path.Count; i++)
                        {
                            if (AITravelRules.AvoidTileBlocked(az, _path[i].x, _path[i].y, cur.x, cur.y))
                            {
                                AIPlayerSpikeMod.Log($"nav: avoid zone now covers planned path at ({_path[i].x},{_path[i].y}); replanning");
                                _path = null;
                                break;
                            }
                        }
                    }
                }
            }
        }

        if (_path == null)
        {
            if (!_doorsPassable && _mustPassDoor.HasValue && !_doorsDone.Contains(_mustPassDoor.Value) && !_blockedDoors.Contains(_mustPassDoor.Value))
            {
                _doorsPassable = true;
                _segGoal = _mustPassDoor.Value;
            }
            var trA = new AITileReader(server);
            try { _objBlockedNow = AIObjects.BlockedInView(server, player, out _); _walkCache.Clear(); _walkCacheAt = now; } catch { }
            Func<int2, bool> allowed = n => (AITravel.KnownWalkable(n) || _doorsPassable && AIEdge.PassDoorTile(n) && !AIEdge.IsWalkDoorTile(n))
                && (!_knownOnly || KnownAtStart(n))
                && (math.all(n == Target) || (_doorsPassable && AIEdge.PassDoorTile(n)) || !_objBlockedNow.Contains(n));
            if (_blockedDoors.Count > 0)
            {
                var baseAllowed = allowed;
                allowed = n => !_blockedDoors.Contains(n) && baseAllowed(n);
            }
            var shutA = AIEdge.ShutDoorsNear(server, cur, 2);
            var pfrom = AIBaseGuard.PlanFrom(pos.x, pos.z, u => { var v = new int2(u.x, u.y); return !shutA.Contains(v) && trA.Walkable(v); }, u => allowed(new int2(u.x, u.y)), (Target.x, Target.y));
            int2 from = new int2(pfrom.x, pfrom.y);
            if (!math.all(from == cur)) AIPlayerSpikeMod.Log($"nav: own tile {cur} is {(shutA.Contains(cur) ? "a shut door (pressed against it)" : "blocked (pressed against an object / stuck there)")}; planning from {from}");
            if (_doorsPassable) TakeDoorsNow(server, pos);
            _avoidZonesNow = CurrentAvoidZones();
            _avoidSig = AITravelRules.AvoidZonesHash(_avoidZonesNow);
            _avoidOrigin = from;
            _avoidFallback = false;
            if (_avoidZonesNow != null && _avoidZonesNow.Length > 0)
                _path = AITravel.KnownPathAvoiding(from, _segGoal ?? Target, allowed, _segGoal.HasValue ? 0f : Tolerance, _doorsPassable ? (Func<int2, bool>)DoorOpenToo : null, _avoidZonesNow, out _avoidFallback);
            else
                _path = AITravel.KnownPath(from, _segGoal ?? Target, allowed, _segGoal.HasValue ? 0f : Tolerance, _doorsPassable ? (Func<int2, bool>)DoorOpenToo : null);
            if (_knownPathStale && !_doorsPassable && !_knownOnly && !_segGoal.HasValue)
            {
                if (_path != null)
                {
                    _knownPathAtStart = true;
                    _knownPathStale = false;
                }
                else if (ReferenceEquals(_objBlockedNow, _objBlockedAtStart) && math.all(from == _startStandTile) && _blockedDoors.Count == 0)
                {
                    _knownPathAtStart = false;
                    _knownPathStale = false;
                }
            }
            if (_path != null && !math.all(from == cur)) _path.Insert(0, from);
            _pathIdx = 0;
            Replans++;
            if (_path == null && _noPathRetry)
            {
                string what = _doorsPassable ? $"own door ({(_segGoal ?? Target).x},{(_segGoal ?? Target).y})" : _padHop && _segGoal.HasValue ? "off the pad" : "short hop";
                if (_doorsPassable && _segGoal.HasValue) _doorsUsed.Add(_segGoal.Value);
                _doorsPassable = false;
                _segGoal = null;
                _knownOnly = false;
                if (!NoPathRetry(server, player, pos, $"tile A* found no way for the {what} try"))
                    return FinishFailed();
                if (AIWalkStepRules.HardTimeoutReached(in _stall, now - _walkStart)) return FailTimeout();
                return WalkStatus.Moving;
            }
            if (_path == null)
            {
                NoWay = Diagnose(server, player, pos, from, allowed, 1);
                FailReason = NoWay.Reason("목적지로 이어지는 길을 찾지 못함");
                FailReasonShape = NoWay.KeyWords;
                FailReasonTarget = null;
                FailCode = SkillEnd.NoPath;
                NavFail = NavFail.SearchNone;
                return FinishFailed();
            }
            AIPlayerSpikeMod.Log($"nav: mod A* path {cur} -> {Target}: {_path.Count} tiles");
            _astarPts.Clear();
            _astarPts.Add((float2)cur);
            foreach (var t in _path) _astarPts.Add((float2)t);
        }

        if (_doorsPassable && _segGoal.HasValue && _doorStep == null && math.distance(pos.xz, (float2)_segGoal.Value) <= AIDoorPass.DoorBeside
            && AIDoorPass.StaleSegDoor(_doorsPassable, true, false, math.distance(pos.xz, (float2)_segGoal.Value), AIEdge.DoorAt(server, _segGoal.Value, pos) != null))
        {
            int2 gone = _segGoal.Value;
            AIPlayerSpikeMod.Log($"nav: door ({gone.x},{gone.y}) the walk went to is not there now; marked used, next try");
            _doorsUsed.Add(gone);
            _doorsPassable = false;
            _segGoal = null;
            _path = null;
            if (!NoPathRetry(server, player, pos, $"the door ({gone.x},{gone.y}) is not there"))
                return FinishFailed();
            if (AIWalkStepRules.HardTimeoutReached(in _stall, now - _walkStart)) return FailTimeout();
            return WalkStatus.Moving;
        }

        if (_doorsPassable && TryStartDoorStep(server, pos))
        {
            if (RunDoorStep(server, player, pos, now, reachedAtEntry, bypassDoorWait, holdSlot, out input, out WalkStatus ds))
                return ds;
        }

        if (_padHop && _segGoal.HasValue && math.distance(pos.xz, (float2)_segGoal.Value) <= 0.45f)
        {
            int2 target = Target;
            float tol = Tolerance;
            AIPlayerSpikeMod.Log($"nav: off the spawn pad at ({_segGoal.Value.x},{_segGoal.Value.y}); restarting path");
            _restarting = true;
            try { Start(server, player, target, tol, now, _stall); } finally { _restarting = false; }
            _segGoal = null;
            if (AIWalkStepRules.HardTimeoutReached(in _stall, now - _walkStart)) return FailTimeout();
            return WalkStatus.Moving;
        }

        if (AIWalkStepRules.HardTimeoutReached(in _stall, now - _walkStart)) return FailTimeout();

        float2 wp = _astarPts.Count >= 2 ? Steer(server, player, pos, _astarPts, _pathIdx, now, out _pathIdx) : (float2)Target;
        if (AIMoveTrace.On) AIMoveTrace.Nav = $"a|{AIMoveTrace.T(cur)}|{wp.x:F1} {wp.y:F1}|{_pathIdx}/{_astarPts.Count}|";
        float2 mv = AIBody.DirTo(pos, wp);
        if (directOk != null)
        {
            var sm = AIDoorPass.SkillMove(mv.x, mv.y, directOk, directDir.x, directDir.y);
            mv = new float2(sm.x, sm.y);
        }
        input = new BodyInput { move = mv, slot = holdSlot };
        return WalkStatus.Moving;
    }

    private bool TryStartDoorStep(World server, float3 pos)
    {
        if (_doorStep != null || _path == null) return _doorStep != null;
        for (int i = math.max(0, _pathIdx - 1); i < _path.Count && i <= _pathIdx + 2; i++)
        {
            int2 t = _path[i];
            if (!AIEdge.PassDoorTile(t) || math.distance(pos.xz, (float2)t) > 1.6f) continue;
            if (_blockedDoors.Contains(t)) continue;
            var dv = AIEdge.DoorAt(server, t, pos);
            if (dv == null) continue;
            int2 before = i > 0 ? _path[i - 1] : AIEdge.StandTile(server, pos);
            float2 dir = math.normalizesafe((float2)(t - before));
            if (math.lengthsq(dir) < 1e-4f) dir = math.normalizesafe((float2)t - pos.xz);
            _doorStep = new DoorPassState();
            _doorTile = t;
            _doorDir = dir;
            _doorUse = 0;
            if (!AIEdge.IsWalkDoorTile(t)) _doorStep.KeepOpen = true;
            if (_skipCloseForTile != null && _skipCloseForTile(t)) _doorStep.SkipClose = true;
            _doorStep.FailOnUnopened = _failOnUnopenedDoor;
            _hostOwed = false;
            _doorFrom = before;
            _holdArriveLogged = false;
            _stepOwners.Add(_doorStep, this);
            AIPlayerSpikeMod.Log($"nav: own door {dv.id} ({t.x},{t.y}) variation={dv.variation} on the path: open -> through -> close");
            return true;
        }
        return false;
    }

    private bool RunDoorStep(World server, Entity player, float3 pos, float now,
        bool reachedAtEntry, bool bypassDoorWait, int holdSlot,
        out BodyInput input, out WalkStatus status)
    {
        input = new BodyInput { slot = holdSlot };
        status = WalkStatus.Moving;
        if (_blockedDoors.Contains(_doorTile))
        {
            AIBody.CancelDoorUsePress($"차단된 문 ({_doorTile.x},{_doorTile.y})", now);
            FailedDoorTile = _doorTile;
            FailReason = $"문 ({_doorTile.x},{_doorTile.y}) 지나가기 중단: 차단된 문";
            FailReasonShape = "문 (#,#) 지나가기 중단: 차단된 문";
            FailReasonTarget = $"({_doorTile.x},{_doorTile.y})";
            FailCode = SkillEnd.NoPath;
            NoWay = null;
            NavFail = NavFail.DoorStep;
            status = FinishFailed();
            return true;
        }
        var d2 = AIEdge.DoorAt(server, _doorTile, pos);
        if (d2 == null)
        {
            AIBody.ClearDoorObs(_doorStep);
            AIBody.ReleaseSuppressOwnDoorTrack();
            _doorStep = null;
            return false;
        }
        if (_doorStep.SkipClose) AIBody.SetSuppressOwnDoorTrack(_doorTile);
        bool pressDone = _doorUse == 0 || AIBody.UseDone >= _doorUse;
        int pressesBefore = _doorStep.presses;
        AIDoorPass.PressDropped(_doorStep, AIBody.UseDroppedWhy(_doorUse), now, AIBody.UseDroppedWhyShape(_doorUse));
        // Re-check arrival right after dropping an unsent first press so an already-reached caller does not re-open the door.
        if (pressesBefore > 0 && _doorStep.presses == 0 && AIWalkStepRules.CanArrive(reachedAtEntry, HoldsDoor, bypassDoorWait))
        {
            if (HoldsDoor) EnsureHostDoorOwed(server, player);
            status = WalkStatus.Arrived;
            return true;
        }
        bool openNow = AIDoorPass.IsOpen(d2.variation);
        var o = AIDoorPass.Step(_doorStep, d2.kind, _doorTile.x, _doorTile.y, _doorDir.x, _doorDir.y, pos.x, pos.z, openNow, pressDone, now);
        if (!_hostOwed && AIDoorPass.OwesClose(_doorStep, d2.kind, openNow))
        {
            _hostOwed = true;
            AIEdge.OweHostDoor(server, pos, _doorTile, _doorFrom);
        }
        if (!string.IsNullOrEmpty(o.observation))
            ObserveOnce("door-" + _doorTile + "-" + _doorStep.phase, o.observation);
        if (o.press) _doorUse = AIBody.NextUseId;

        bool running = _doorStep.phase != DoorPhase.Done && _doorStep.phase != DoorPhase.Failed;
        if (!running && (_doorStep.phase == DoorPhase.Failed || now - _doorStep.startAt > 2.5f))
            AIPlayerSpikeMod.Log($"nav: door step trace ({_doorTile.x},{_doorTile.y}) {now - _doorStep.startAt:F1}s {_doorStep.phase} skill='{AIBody.Current?.Name}' target=({Target.x},{Target.y}) {AIBody.HandNote(server, player)}: {_doorStep.trace}");

        if (_doorStep.phase == DoorPhase.Failed)
        {
            AIBody.CancelDoorUsePress($"문 ({_doorTile.x},{_doorTile.y}) 실패", now);
            FailedDoorTile = _doorTile;
            FailReason = $"문 ({_doorTile.x},{_doorTile.y}) 지나가기 실패: {_doorStep.fail}";
            FailReasonShape = $"문 (#,#) 지나가기 실패: {(string.IsNullOrEmpty(_doorStep.failShape) ? _doorStep.fail : _doorStep.failShape)}";
            FailReasonTarget = $"({_doorTile.x},{_doorTile.y})";
            FailCode = SkillEnd.NoPath;
            NoWay = null;
            NavFail = NavFail.DoorStep;
            status = FinishFailed();
            return true;
        }

        if (_doorStep.phase == DoorPhase.Done)
        {
            AIPlayerSpikeMod.Log($"nav: through own door ({_doorTile.x},{_doorTile.y}): {_doorStep.facts}; restarting path");
            AIBody.ClearDoorObs(_doorStep);
            AIBody.ReleaseSuppressOwnDoorTrack();
            _doorStep = null;
            int2 target = Target;
            float tol = Tolerance;
            _doorsUsed.Add(_doorTile);
            _doorsDone.Add(_doorTile);
            _doorsPassed++;
            _wayDoorTried = false;
            _walkBudget += AIDoorPass.DoorStepBudget;
            _restarting = true;
            try { Start(server, player, target, tol, now, _stall); } finally { _restarting = false; }
            _doorsPassable = false;
            _segGoal = null;
            if (AIWalkStepRules.HardTimeoutReached(in _stall, now - _walkStart))
            {
                status = FailTimeout();
                return true;
            }
            input = new BodyInput { slot = holdSlot };
            status = WalkStatus.Moving;
            return true;
        }

        if (AIWalkStepRules.HardTimeoutReached(in _stall, now - _walkStart))
        {
            status = FailTimeout(HoldsDoor ? "문 통과 보류 중" : null);
            return true;
        }

        if (AIWalkStepRules.CanArrive(reachedAtEntry, HoldsDoor, bypassDoorWait))
        {
            if (HoldsDoor)
                AIPlayerSpikeMod.Log($"nav: door bypass arrive ({Target.x},{Target.y}) at door ({_doorTile.x},{_doorTile.y}) phase={_doorStep.phase} skill='{AIBody.Current?.Name}'");
            status = WalkStatus.Arrived;
            return true;
        }

        if (HoldsDoor && reachedAtEntry && !_holdArriveLogged)
        {
            _holdArriveLogged = true;
            AIPlayerSpikeMod.Log($"nav: door hold arrive ({Target.x},{Target.y}) at door ({_doorTile.x},{_doorTile.y}) phase={_doorStep.phase} skill='{AIBody.Current?.Name}'");
        }

        int usePress = (_doorUse != 0 && AIBody.UseDone < _doorUse) ? _doorUse : 0;
        input = new BodyInput
        {
            move = new float2(o.mx, o.my),
            face = new float2(o.fx, o.fy),
            usePress = usePress,
            nudge = o.nudge,
            slot = holdSlot,
        };
        AIBody.NoteDoorStep(_doorStep, _doorTile, openNow);
        status = WalkStatus.Moving;
        return true;
    }

    private float2 Steer(World server, Entity player, float3 pos, List<float2> pts, int fromSeg, float now, out int passedSeg)
    {
        float2 p = pos.xz;
        int n = pts.Count;
        fromSeg = math.clamp(fromSeg, 0, math.max(0, n - 2));
        int k = fromSeg;
        float best = float.MaxValue;
        for (int i = fromSeg; i < n - 1 && i <= fromSeg + LookAheadNodes; i++)
        {
            float d = DistToSegment(p, pts[i], pts[i + 1]);
            if (d <= best + 1e-3f) { best = d; k = i; }
        }
        passedSeg = k;
        if (now - _walkCacheAt > 1f)
        {
            _walkCache.Clear();
            _walkCacheAt = now;
            try { _objBlockedNow = AIObjects.BlockedInView(server, player, out _); } catch { _objBlockedNow = _objBlockedAtStart; }
        }
        for (int j = math.min(n - 1, k + LookAheadNodes); j > k + 1; j--)
        {
            if (Clear(p, pts[j])) return pts[j];
        }
        return pts[math.min(n - 1, k + 1)];
    }

    private static float DistToSegment(float2 p, float2 a, float2 b)
    {
        float2 ab = b - a;
        float l2 = math.lengthsq(ab);
        float t = l2 > 1e-6f ? math.saturate(math.dot(p - a, ab) / l2) : 0f;
        return math.distance(p, a + t * ab);
    }

    private bool Clear(float2 a, float2 b)
    {
        float len = math.distance(a, b);
        int steps = math.max(1, (int)math.ceil(len / 0.2f));
        for (int s = 0; s <= steps; s++)
        {
            float2 q = math.lerp(a, b, s / (float)steps);
            for (int c = 0; c < 4; c++)
            {
                float2 corner = q + new float2((c & 1) == 0 ? -BodyHalf : BodyHalf, (c & 2) == 0 ? -BodyHalf : BodyHalf);
                int2 t = new int2((int)math.round(corner.x), (int)math.round(corner.y));
                if (!_walkCache.TryGetValue(t, out bool w))
                {
                    w = !_blockedDoors.Contains(t) && AITravel.KnownWalkable(t) && !_objBlockedNow.Contains(t);
                    if (w && !_avoidFallback && AITravelRules.AvoidTileBlocked(_avoidZonesNow, t.x, t.y, _avoidOrigin.x, _avoidOrigin.y)) w = false;
                    _walkCache[t] = w;
                }
                if (!w) return false;
            }
        }
        return true;
    }

    private static bool PadExit(float3 pos, int2 target, out int2 exit)
    {
        exit = default;
        float best = float.MaxValue;
        int r = AIPlaceGrid.SpawnPadHalf + 1;
        for (int x = -r; x <= r; x++)
            for (int y = -r; y <= r; y++)
            {
                if (math.max(math.abs(x), math.abs(y)) != r) continue;
                int2 t = new int2(x, y);
                if (!AITravel.KnownWalkable(t)) continue;
                float c = math.distance(pos.xz, (float2)t) + math.distance((float2)t, (float2)target);
                if (c < best) { best = c; exit = t; }
            }
        return best < float.MaxValue;
    }

    private bool OwnDoorToward(int2 at, int2 target, out int2 door)
    {
        door = default;
        float best = float.MaxValue;
        float2 a = (float2)at, b = (float2)target;
        if (AIEdge.AnyPlanActive && AIEdge.SharedCrossDoorToward(at, target, d => _doorsUsed.Contains(d) || _blockedDoors.Contains(d), 30f, out var crossDoor))
        {
            door = crossDoor;
            best = 0f;
        }
        if (best == float.MaxValue)
        {
            HashSet<(int x, int y)> excludedEdge = null;
            var edgeD = AIEdge.AnyPlanActive ? AIEdge.SharedJoiningEdgeDoors(at, target, d => _doorsUsed.Contains(d), out excludedEdge) : new List<(int x, int y)>();
            if (_blockedDoors.Count > 0) edgeD.RemoveAll(d => _blockedDoors.Contains(new int2(d.x, d.y)));
            var myD = new List<(int x, int y)>();
            foreach (var d in AIEdge.MyDoorTiles) if (!_doorsUsed.Contains(d) && !_blockedDoors.Contains(d)) myD.Add((d.x, d.y));
            if (AIEdge.ExtraWalkDoorTiles != null)
                foreach (var d in AIEdge.ExtraWalkDoorTiles())
                    if (!_doorsUsed.Contains(d) && !_blockedDoors.Contains(d) && !AIEdge.IsWalkDoorTile(d)) myD.Add((d.x, d.y));
            foreach (var d in AIEdge.TeamDoorTiles()) if (!_doorsUsed.Contains(d) && !_blockedDoors.Contains(d) && !myD.Contains((d.x, d.y))) myD.Add((d.x, d.y));
            if (excludedEdge != null && excludedEdge.Count > 0) myD.RemoveAll(d => excludedEdge.Contains(d));
            if (AIPlaces.NearDoor((a.x, a.y), (b.x, b.y), edgeD, myD, out var nd)) { door = new int2(nd.x, nd.y); best = 0f; }
        }
        return best < float.MaxValue;
    }

    private bool DoorOpenToo(int2 n) => AIDoorPass.DoorOpenToo(true, _doorsNow.Contains(n), _ownDoorsNow.Contains(n));

    private void TakeDoorsNow(World server, float3 pos)
    {
        _doorsNow.Clear();
        _ownDoorsNow.Clear();
        Dictionary<int2, (Entity e, ObjectID id, int variation)> win = null;
        try { win = AIDoorFacts.InWindowLastByTile(server, AIBody.TileOf(pos), AIDoorPass.WayDoorRange); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("nav: the doors near could not be read (none passable)", e); }
        if (win == null) return;
        var present = new List<(int x, int y)>(win.Count);
        foreach (var t in win.Keys) present.Add((t.x, t.y));
        foreach (var t in AIDoorPass.DoorsNow(present, p => AIEdge.PassDoorTile(new int2(p.x, p.y))))
        {
            var v = new int2(t.x, t.y);
            if (_blockedDoors.Contains(v)) continue;
            _doorsNow.Add(v);
            if (AIEdge.IsWalkDoorTile(v)) _ownDoorsNow.Add(v);
        }
        foreach (var kv in win)
        {
            if (_doorsNow.Contains(kv.Key) || AIDoorPass.IsOpen(kv.Value.variation)) continue;
            bool seen = AIVision.CanSee(pos, (float2)kv.Key);
            if (!seen && !AIDoorPass.DoorOnTheWay(math.distance(pos.xz, (float2)kv.Key), math.distance((float2)kv.Key, (float2)Target), math.distance(pos.xz, (float2)Target))) continue;
            DoorNotPassableLine(kv.Key, kv.Value.id, AIEdge.ExtraWalkDoor == null ? "the host door hook is off" : seen ? "in view but not in this character's host door book" : "not seen in view yet (not in this character's host door book)");
        }
    }

    private static void DoorNotPassableLine(int2 t, ObjectID id, string why)
    {
        float now = Time.realtimeSinceStartup;
        var k = (AIAgent.Cur?.Id ?? "", t);
        if (_doorNotPassableAt.TryGetValue(k, out float at) && now - at < DoorNotPassableSeconds && now >= at) return;
        if (_doorNotPassableAt.Count > 256) _doorNotPassableAt.Clear();
        _doorNotPassableAt[k] = now;
        AIPlayerSpikeMod.Log($"nav: door ({t.x},{t.y}) {id} not passable: {why}");
    }

    private bool WayDoorToward(World server, float3 pos, int2 at, out int2 door)
    {
        door = default;
        TakeDoorsNow(server, pos);
        var used = new HashSet<(int x, int y)>();
        foreach (var d in _doorsUsed) used.Add((d.x, d.y));
        var now = new List<(int x, int y)>(_doorsNow.Count);
        foreach (var d in _doorsNow) now.Add((d.x, d.y));
        Func<(int x, int y), bool> blocked = t => { var v = new int2(t.x, t.y); return !AITravel.KnownWalkable(v) || _objBlockedNow.Contains(v); };
        if (!AIDoorPass.WaySearchWanted(now, blocked, used))
        {
            AIPlayerSpikeMod.Log($"nav: way door to ({Target.x},{Target.y}) not searched: no closed door the walk may pass within {AIDoorPass.WayDoorRange} tiles ({_doorsNow.Count} passable doors there)");
            return false;
        }
        Func<int2, bool> allowedDoors = n => AIDoorPass.WalkTile(AITravel.KnownWalkable(n), _doorsNow.Contains(n), _ownDoorsNow.Contains(n), true, true, math.all(n == Target), _objBlockedNow.Contains(n));
        if (_blockedDoors.Count > 0)
        {
            var baseDoors = allowedDoors;
            allowedDoors = n => !_blockedDoors.Contains(n) && baseDoors(n);
        }
        var way = AITravel.KnownPathToward(at, Target, allowedDoors, Tolerance, DoorOpenToo, AIDoorPass.WayDoorMaxCells, out bool capped, out int cells);
        AIPlayerSpikeMod.Log($"nav: way door search to ({Target.x},{Target.y}): {(way != null ? $"a way of {way.Count} tiles" : capped ? "stopped at the cell cap" : "no way")}, {cells} cells, {_doorsNow.Count} passable doors near");
        if (way == null) return false;
        var ts = new List<(int x, int y)>(way.Count);
        foreach (var t in way) ts.Add((t.x, t.y));
        if (!AIDoorPass.WayDoor(ts, t => _doorsNow.Contains(new int2(t.x, t.y)), blocked, used, out var wd)) return false;
        door = new int2(wd.x, wd.y);
        return true;
    }

    private void InvalidatePath(string why)
    {
        AIPlayerSpikeMod.Log($"nav: {why}; replanning");
        _path = null;
    }

    private bool NoPathRetry(World server, Entity player, float3 pos, string why, bool stuck = false)
    {
        AIBrain.HostDoorLookNow(server, player);
        if (_knownPathStale)
        {
            _knownPathStale = false;
            try { _knownPathAtStart = KnownPathExists(AIEdge.StandTile(server, pos), Target); } catch { _knownPathAtStart = false; }
        }
        int2 at = AIEdge.StandTile(server, pos), viaDoor = default, exit = default;
        bool doorNear = !_doorsPassable && !DoorsCapped && OwnDoorToward(at, Target, out viaDoor);
        bool shortNear = math.distance(pos.xz, (float2)Target) <= 3f;
        bool padExit = !_padHop && AIPlaceGrid.SpawnPad(at.x, at.y) && PadExit(pos, Target, out exit);
        bool doorAhead = stuck && doorNear && math.distance(pos.xz, (float2)viaDoor) <= 1.6f;
        var next = AIDoorPass.NoPathNext(doorNear, _doorsPassable, DoorsCapped, _shortHopTried, shortNear, _knownPathAtStart, _padHop, padExit, doorAhead);
        if (AIDoorPass.WayDoorWanted(next, _doorsPassable, DoorsCapped, _wayDoorTried))
        {
            _wayDoorTried = true;
            if (WayDoorToward(server, pos, at, out var wd))
            {
                _doorsPassable = true;
                _segGoal = wd;
                _noPathRetry = true;
                InvalidatePath($"{why}; door ({wd.x},{wd.y}) {math.distance(pos.xz, (float2)wd):F0} tiles off is on the tile way to ({Target.x},{Target.y}) with passable doors (way door)");
                return true;
            }
            AIPlayerSpikeMod.Log($"nav: no way door to ({Target.x},{Target.y}) ({why}): the tile way with passable doors found none");
        }
        switch (next)
        {
            case AIDoorPass.NoPathStep.OwnDoor:
                _doorsPassable = true;
                _segGoal = viaDoor;
                _noPathRetry = true;
                InvalidatePath($"{why}; own door ({viaDoor.x},{viaDoor.y}) is near");
                return true;
            case AIDoorPass.NoPathStep.ShortHop:
                _shortHopTried = true;
                _noPathRetry = true;
                _knownOnly = _knownPathAtStart;
                InvalidatePath($"{why}; retrying with tile A*{(_knownOnly ? " on known tiles only (a known open way)" : " (short hop <= 3 tiles)")}");
                return true;
            case AIDoorPass.NoPathStep.PadHop:
                _padHop = true;
                _segGoal = exit;
                _noPathRetry = true;
                InvalidatePath($"{why} from the spawn pad: tile A* off the pad to ({exit.x},{exit.y})");
                return true;
            case AIDoorPass.NoPathStep.FailAfterDoor:
                NoWay = Diagnose(server, player, pos, at, null, 0);
                FailReason = NoWay.Reason("길 없음", "내 문을 지난 뒤에도 ");
                FailReasonShape = NoWay.KeyWords;
                FailReasonTarget = null;
                FailCode = SkillEnd.NoPath;
                NavFail = NavFail.NoWay;
                return false;
        }
        NoWay = Diagnose(server, player, pos, at, null, 0);
        FailReason = NoWay.Reason("길 없음", _doorsPassed > 0 ? $"문 {_doorsPassed}개를 지난 뒤에도 " : "");
        FailReasonShape = NoWay.KeyWords;
        FailReasonTarget = null;
        FailCode = SkillEnd.NoPath;
        NavFail = NavFail.NoWay;
        return false;
    }

    private NoWayFacts Diagnose(World server, Entity player, float3 pos, int2 from, Func<int2, bool> allowed, int rule)
    {
        using (AIFrameProf.S("nav.noway"))
        {
            try
            {
                try { _objBlockedNow = AIObjects.BlockedInView(server, player, out _); } catch { }
                if (allowed == null) allowed = n => AITravel.KnownWalkable(n) && (math.all(n == Target) || !_objBlockedNow.Contains(n));
                var tr = new AITileReader(server);
                Func<(int x, int y), bool> open = t => allowed(new int2(t.x, t.y));
                float now = Time.realtimeSinceStartup;
                bool reused = AINoWay.Reusable(_noWayReach, (from.x, from.y), (Target.x, Target.y), rule, now);
                if (!reused)
                {
                    _noWayReach = AINoWay.Explore((from.x, from.y), (Target.x, Target.y), rule, open, now);
                    _noWayEst = -1; _noWayTool = "";
                    try { _noWayEst = AITunnel.PlannedDamage(server, player, out _, out _, out _noWayTool); } catch { }
                }
                Func<int2, ObjectID, bool> placed = null;
                try { placed = AIWayLayer.PlacedWallCloser(server, player); } catch { }
                int est = _noWayEst;
                var f = AINoWay.Facts(_noWayReach, (Target.x, Target.y), Tolerance, open, t => NoWayWhat(server, player, pos, tr, new int2(t.x, t.y), est, placed));
                AIPlayerSpikeMod.Log($"nav: no way to ({Target.x},{Target.y}) from ({from.x},{from.y}){(reused ? " (the same reach as the last failure)" : "")}: reached {f.Reached}{(f.Capped ? " (capped)" : "")}, closest ({f.Closest.x},{f.Closest.y}) {f.CloseDist:F1}, map connects {f.MapConnects}, key {f.KeyKind} [{f.KindWords}], view half {AIVision.HalfExtents().x:F1}x{AIVision.HalfExtents().y:F1} from ({pos.x:F1},{pos.z:F1}): {f.Text()}");
                return f;
            }
            catch (Exception e)
            {
                AIPlayerSpikeMod.LogError("nav: the no-way facts could not be read", e);
                _noWayReach = null;
                return AINoWay.Unread((from.x, from.y), (Target.x, Target.y));
            }
        }
    }

    private (NoWayBlock kind, string name, string note) NoWayWhat(World server, Entity player, float3 pos, AITileReader tr, int2 n, int est, Func<int2, ObjectID, bool> placed)
    {
        bool seen = AIVision.CanSee(pos, (float2)n);
        if (_objBlockedNow.Contains(n))
        {
            AIObjects.ObjectAt(player, n, out ObjectID id);
            string name = id == ObjectID.None ? "" : id.ToString();
            if (AIEdge.DoorAt(server, n, pos) != null) return (NoWayBlock.Door, name, "보이는 문, 이 걸음이 여닫는 문이 아님");
            return (AIObjects.CritterOnly(player, n) ? NoWayBlock.Critter : NoWayBlock.Object, name, "보이는 것");
        }
        byte state = AITravel.MapState(n);
        if (state == AITravel.MapUnknown) return (NoWayBlock.Unseen, "", "");
        bool baseWall = false;
        if (seen)
        {
            tr.Read(n, out var c);
            if (c.HasWall)
            {
                bool hasMeta = AIWallData.TryGet(server, c.Wall.tileset, out int hp, out int red, out ObjectID obj);
                try { baseWall = placed != null && placed(n, hasMeta ? obj : ObjectID.None); } catch { }
                if (c.HasImmune) return (baseWall ? NoWayBlock.BaseWall : NoWayBlock.Wall, hasMeta ? obj.ToString() : "", "보이는 피해 면역(보호) 벽, 채굴 불가");
                if (!hasMeta) return (baseWall ? NoWayBlock.BaseWall : NoWayBlock.Wall, "", "보이는 벽, 체력 모름");
                string withTool = _noWayTool == "맨손" ? "맨손으로" : $"{(string.IsNullOrEmpty(_noWayTool) ? "쥘 도구" : _noWayTool)}(으)로";
                string hits = est < 0 ? $"지금 {withTool} 몇 번 쳐야 하는지 모름"
                    : est > red ? $"지금 {withTool} 약 {(int)math.ceil(hp / (float)(est - red))}번 쳐야 부서짐: 한 번에 약 {est} 피해 중 벽이 {red}를 막음"
                    : $"지금 {withTool}는 쳐도 줄지 않음: 한 번에 약 {est} 피해를 벽이 {red}만큼 막음";
                return (baseWall ? NoWayBlock.BaseWall : NoWayBlock.Wall, obj.ToString(), $"보이는 벽, 체력 {hp}, {hits}");
            }
            if (c.HasRoot) return (NoWayBlock.Root, "", "보이는 것");
            if (c.HasWater && !c.HasBridge) return (c.Top.tileset == AIMapWhy.LavaTileset ? NoWayBlock.Lava : NoWayBlock.Water, "", "보이는 것");
            if (c.Top.tileType == PugTilemap.TileType.pit) return (NoWayBlock.Pit, "", "보이는 것");
        }
        if (state == AITravel.MapWalk) return (NoWayBlock.Other, "", "걸을 수 있는 칸이지만 이번 걸음은 지나지 않음");
        switch (AITravel.MapWhy(n))
        {
            case AIMapWhy.Wall:
                try { baseWall = placed != null && placed(n, ObjectID.None); } catch { }
                return (baseWall ? NoWayBlock.BaseWall : NoWayBlock.Wall, "", "기억, 종류 모름");
            case AIMapWhy.ImmuneWall:
                try { baseWall = placed != null && placed(n, ObjectID.None); } catch { }
                return (baseWall ? NoWayBlock.BaseWall : NoWayBlock.Wall, "", "기억, 피해 면역(보호) 벽");
            case AIMapWhy.Root: return (NoWayBlock.Root, "", "기억");
            case AIMapWhy.Water: return (NoWayBlock.Water, "", "기억");
            case AIMapWhy.Lava: return (NoWayBlock.Lava, "", "기억");
            case AIMapWhy.Pit: return (NoWayBlock.Pit, "", "기억");
            case AIMapWhy.Object: return (NoWayBlock.Object, "", "기억, 종류 모름");
            case AIMapWhy.Critter: return (NoWayBlock.Critter, "", "기억");
            case AIMapWhy.Other: return (NoWayBlock.Other, "", "기억");
            default: return (NoWayBlock.Other, "", "막힌 칸으로 기억, 까닭 모름");
        }
    }
}
