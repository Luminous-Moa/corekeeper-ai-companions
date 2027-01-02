// Single walking driver: known-tile A*, door pass step returning BodyInput directly, and hard timeout enforcement.
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Physics;
using Unity.Transforms;
using UnityEngine;

public sealed class AIWalkStep
{
    private static readonly ConditionalWeakTable<DoorPassState, AIWalkStep> _stepOwners = new ConditionalWeakTable<DoorPassState, AIWalkStep>();
    private static readonly int2[] CardinalDirs = { new int2(1, 0), new int2(-1, 0), new int2(0, 1), new int2(0, -1) };
    private const uint DefaultPlayerCollidesWith = 131329u;
    private const float PhysicsProbeRadius = 0.18f;
    private const float PhysicsProbeDist = 1.0f;

    static AIWalkStep()
    {
        AIBed.FindStepOffTile = FindStepOffTileFor;
    }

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
    /// <summary>The body stands because the way is still being searched (this tick): no time of the walk, nor of its owner's limits.</summary>
    public bool Searching { get; private set; }
    /// <summary>The searches go in the combat lane whatever the member's state (a flight).</summary>
    public bool CombatLane;
    public string LeakFacts => $"knownPathAtStart={(_knownPathStale ? "unknown" : _knownPathAtStart.ToString())} tilesWalked={_walkedTiles.Count} unseenAtStartWalked={_unknownSteps}";

    private World _lastServer;
    private Entity _lastPlayer;
    private float _start;
    private float _budget;
    private float _lastProgressT;
    private float3 _lastProgressPos;
    private List<int2> _path;
    private int _pathIdx;
    // The tile search in hand (Core/AIWalkSearch.cs, run by AIBodyPlans: this frame what fits, the rest over the next ones). _then: what its
    // answer decides (false: the walk fails); null: the walk's next path (_plan, then _join as often as the body moved meanwhile).
    private AIBodyPlans.Ticket _search;
    private Func<bool> _then;
    private WalkPlanSearch _plan;
    private PathJoinSearch _join;
    private WalkTry _found;                       // the path found so far: from its Start (the body's tile _planCur once joined)
    private List<AITravelRules.Cell> _foundPath;
    private bool _joined;
    private WalkPlanSearch _reach;   // what the last search without a way reached, while the walk's other tries are asked (null: it has a way)
    private int2 _reachTarget;       // the target it had then
    private int2 _planGoal, _planCur, _planFrom;
    private (int x, int y, int r)[] _planZones;
    private HashSet<int2> _planBlocked;
    private bool _wantPath;   // the target changed: the walk goes on along its path until the new one is found
    private float _stepAt;
    private float _prevStepAt;
    private string _stepAgentId;
    private readonly HashSet<string> _observations = new HashSet<string>();

    private StallPolicy _stall;
    private bool _shortHopTried;
    private bool _doorsPassable;
    private bool _hostOwed;
    private int2 _doorFrom;
    private bool _boatMode;
    private DoorPassState _doorStep;
    private int2 _doorTile;
    private float2 _doorDir;
    private int _doorUse;
    private bool _doorHasAutoTrigger;
    private int2 _doorTriggerTile;
    private float _doorTriggerRadius;
    private string _doorCircuitNote = "";
    private int2? _segGoal;
    private readonly HashSet<int2> _doorsUsed = new HashSet<int2>();
    private readonly HashSet<int2> _doorsDone = new HashSet<int2>();
    private readonly HashSet<int2> _blockedDoors = new HashSet<int2>();
    private readonly HashSet<int2> _snapBlocked = new HashSet<int2>();
    private Func<int2, bool> _skipCloseForTile;
    private int2? _mustPassDoor;
    private bool IsDoorBlocked(int2 t) => _blockedDoors.Contains(t) || _snapBlocked.Contains(t);
    private bool HasBlockedDoors => _blockedDoors.Count > 0 || _snapBlocked.Count > 0;
    private bool _restarting;
    private bool _padHop;
    private int _doorsPassed;
    private int _doorDetourAttempts;
    private int2? _lastFailedDoorTile;
    private string _lastFailedDoorNote = "";
    private bool DoorsCapped => !AIDoorPass.MoreDoors(_doorsPassed);
    private bool _noPathRetry;
    private bool _wayDoorTried;
    private float _walkStart;
    private float _walkBudget;
    private float _lastWalkMoveAt;
    private float3 _lastWalkMovePos;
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
    private HashSet<int2> _objBlockedStatic = new HashSet<int2>();
    private readonly WalkStuckMemory _stuckMem = new WalkStuckMemory();
    private int _consecutiveStucks;
    private int _bodyStucks;
    private bool _hasStuckAnchor;
    private float2 _stuckAnchorPos;
    private int2 _stuckGoalTile;
    private float _stuckBestTargetDist;
    private float2? _escapeWp;
    private int2 _escapeTile;
    private float _escapeUntil;
    private bool _overlapProbedAtTile;
    private int2 _overlapProbedTile;
    private const float BodyHalf = 0.3f;
    private const int LookAheadNodes = 8;

    private readonly HashSet<int2> _doorsNow = new HashSet<int2>();
    private readonly HashSet<int2> _ownDoorsNow = new HashSet<int2>();

    internal const float DoorNotPassableSeconds = 30f;
    private const float FailedDoorCacheTtl = 30f;
    private const float DynamicStallBackstopSeconds = 9f;
    private struct BlockedDoorSnapshot
    {
        public int2 Tile;
        public int EntityIndex;
        public int EntityVersion;
        public DoorFailKind FailKind;
        public bool WasOpen;
        public bool WasPowered;
        public int Variation;
        public float Until;
        public string Note;
    }
    private static readonly Dictionary<(string id, int2 t), float> _doorNotPassableAt = new Dictionary<(string id, int2 t), float>();
    private static readonly Dictionary<(string id, int2 t), BlockedDoorSnapshot> _failedDoorCache = new Dictionary<(string id, int2 t), BlockedDoorSnapshot>();
    private static readonly RecentStuckEdgeMemory _recentStuckEdges = new RecentStuckEdgeMemory();
    private static readonly Dictionary<string, (AIWalkStep Step, int Frame, float Dt)> _lastMoves
        = new Dictionary<string, (AIWalkStep, int, float)>();

    internal static void NotifyMoveHeld(string agentId)
    {
        if (agentId == null || !_lastMoves.TryGetValue(agentId, out var move)
            || move.Frame != Time.frameCount || !move.Step.Active || move.Dt <= 0f) return;
        _lastMoves.Remove(agentId);
        move.Step.Waited(move.Dt);
    }

    private void ForgetLastMove()
    {
        if (_stepAgentId != null && _lastMoves.TryGetValue(_stepAgentId, out var move) && move.Step == this)
            _lastMoves.Remove(_stepAgentId);
    }

    // Clears cached failed-door snapshots across all agents (called on world switch).
    public static void ClearFailedDoorCache()
    {
        _lastMoves.Clear();
        _failedDoorCache.Clear();
        _doorNotPassableAt.Clear();
    }

    // Clears cached failed-door snapshots and short-lived stuck edges for a single agent (called on agent reset).
    public static void ClearFailedDoorCacheFor(string agentId)
    {
        string id = agentId ?? "";
        _lastMoves.Remove(id);
        RemoveForAgent(_failedDoorCache, id);
        RemoveForAgent(_doorNotPassableAt, id);
        _recentStuckEdges.ClearAgent(id);
    }

    // Clears all agents' short-lived stuck edges when the world changes, or only the joining member's edges within the same world.
    public static void ResetRecentStuckEdgesForMember(string worldId, string memberId)
        => _recentStuckEdges.ResetForMember(worldId, memberId);

    // Clears short-lived recently stuck directional edges across all agents.
    public static void ClearRecentStuckEdges() => _recentStuckEdges.ClearAll();

    private static void RemoveForAgent<T>(Dictionary<(string id, int2 t), T> map, string id)
    {
        if (map.Count == 0) return;
        List<(string id, int2 t)> drop = null;
        foreach (var k in map.Keys)
        {
            if (k.id != id) continue;
            if (drop == null) drop = new List<(string, int2)>();
            drop.Add(k);
        }
        if (drop != null)
            for (int i = 0; i < drop.Count; i++) map.Remove(drop[i]);
    }
    public static Func<(int x, int y, int r)[]> AvoidZonesFor;
    private static readonly Func<AITravelRules.Cell, int> SoftDamageFloorCost = c => AITravel.KnownDamageFloor(c) ? AIWayRules.DamageFloorStepCost : 1;
    private (int x, int y, int r)[] _avoidZonesNow;
    private long _avoidSig;
    private bool _avoidFallback;
    private bool _softAvoidDamageFloor = true;
    private int2 _avoidOrigin;

    /// <summary>The danger zones of this walk alone (null: every walk's, AvoidZonesFor).</summary>
    public Func<(int x, int y, int r)[]> ZonesOverride;
    /// <summary>The way in hand leads through the zones: none round them was found.</summary>
    internal bool ThroughZones => _avoidFallback && _path != null;

    internal List<int2> RemainingPath()
    {
        if (_path == null || _pathIdx >= _path.Count) return null;
        int start = math.max(0, _pathIdx);
        return _path.GetRange(start, _path.Count - start);
    }

    private static (int x, int y, int r)[] CurrentAvoidZones()
    {
        try { var fn = AvoidZonesFor; return fn != null ? fn() : null; }
        catch { return null; }
    }
    private (int x, int y, int r)[] ZonesNow()
    {
        if (ZonesOverride == null) return CurrentAvoidZones();
        try { return ZonesOverride(); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("nav: the walk's own danger zones failed", e); return CurrentAvoidZones(); }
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
            DropSearch();
            if (_segGoal.HasValue && _blockedDoors.Contains(_segGoal.Value)) _segGoal = null;
            if (_path != null && _blockedDoors.Count > 0)
            {
                for (int i = math.max(0, _pathIdx - 1); i < _path.Count; i++)
                {
                    if (_blockedDoors.Contains(_path[i])) { ClearPath(); break; }
                }
            }
        }
    }

    public void Start(World server, Entity player, int2 target, float tolerance, float now, StallPolicy stall = default, bool boatMode = false)
    {
        ForgetLastMove();
        _stepAgentId = AIAgent.Cur?.Id;
        _prevStepAt = now;
        _boatMode = boatMode || AIFastWalkRunner.RidingBoat(server, player);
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
            _snapBlocked.Clear();
            FailedDoorTile = null;
            _lastFailedDoorTile = null;
            _lastFailedDoorNote = "";
            _doorsPassed = 0;
            _doorDetourAttempts = 0;
            _padHop = false;
            _segGoal = null;
            _doorsPassable = false;
            RefreshSnapBlocked(server, p, now);
            if (_mustPassDoor.HasValue && !IsDoorBlocked(_mustPassDoor.Value))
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
            _consecutiveStucks = 0;
            _bodyStucks = 0;
            _hasStuckAnchor = false;
            _stuckAnchorPos = default;
            _stuckGoalTile = default;
            _stuckBestTargetDist = 0f;
            _stuckMem.ClearAll();
            int2 startCur = AIBody.TileOf(p);
            int inherited = _recentStuckEdges.CopyTo(
                AIAgent.Cur?.Id,
                startCur.x,
                startCur.y,
                now,
                _stuckMem,
                stillBlocked: (fx, fy, tx, ty) => IsRecentStuckEdgeStillBlocked(server, player, p, startCur, new int2(fx, fy), new int2(tx, ty)));
            if (inherited > 0)
                AIPlayerSpikeMod.Log($"nav: inherited {inherited} recently stuck edge(s) near ({startCur.x},{startCur.y})");
            Replans = 0;
            _walkStart = now;
            _walkBudget = _budget + 20f;
            _lastWalkMoveAt = now;
            _lastWalkMovePos = p;
            _arrivedLogged = false;
            _holdArriveLogged = false;
        }
        _lastServer = server;
        _lastPlayer = player;
        _stepAt = now;
        Searching = false;
        ForgetReach();
        Active = true;
        _lastProgressT = now;
        _lastProgressPos = p;
        ClearPath();
        _escapeWp = null;
        _overlapProbedAtTile = false;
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
        try { _objBlockedAtStart = AIObjects.BlockedInView(server, player, out _); _objBlockedStatic = AIObjects.BlockedStaticInView(server, player); } catch { _objBlockedAtStart = new HashSet<int2>(); _objBlockedStatic = new HashSet<int2>(); }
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
        if (_doorStep == null) _wantPath = true;
        if (_reach == null && !AIDoorPass.RetargetKeepsDoors(_doorStep != null, _doorsPassable))
        {
            _doorsUsed.Clear();
            _doorsPassed = 0;
            _wayDoorTried = false;
            _shortHopTried = false;
            _knownOnly = false;
            _knownPathStale = true;
        }
        _budget = math.max(_budget, (now - _start) + 8f);
        if (ZonesOverride != null) _walkBudget = math.max(_walkBudget, (now - _walkStart) + 28f);   // the walk along a route goes on leg by leg: each has its own time
    }

    // `dt` seconds of the walk went to something else (a dodge): its clocks do not count them. A door not pressed yet that this took me away from is
    // walked to anew from where I am.
    public void Waited(float dt)
    {
        ShiftClocks(dt);
        _stepAt += dt;   // a search's wait counts on from here
        if (_doorStep == null || HoldsDoor) return;
        if (math.distance(AIBody.Pos(_lastServer, _lastPlayer).xz, (float2)_doorTile) <= AIDoorPass.DoorBeside) { AIDoorPass.Waited(_doorStep, dt); return; }
        AIBody.ClearDoorObs(_doorStep);
        AIBody.ReleaseSuppressOwnDoorTrack();
        _doorStep = null;
        ClearPath();
    }

    private void ShiftClocks(float dt) { _start += dt; _walkStart += dt; _lastWalkMoveAt += dt; _lastProgressT += dt; }

    // Stops the walk, checks host door close owe, and releases door observation only if this driver owns it.
    public void Stop()
    {
        ForgetLastMove();
        if (_doorStep != null)
        {
            EnsureHostDoorOwed(_lastServer, _lastPlayer);
            AIBody.ClearDoorObs(_doorStep);
            AIBody.ReleaseSuppressOwnDoorTrack();
            _doorStep = null;
        }
        Active = false;
        Searching = false;
        ClearPath();
        ForgetReach();
        _escapeWp = null;
        _overlapProbedAtTile = false;
        _hasStuckAnchor = false;
        _stuckMem.ClearAll();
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
        var dfOpt = AIDoorFacts.FirstAt(server, _doorTile);
        if (!dfOpt.HasValue) return;
        var df = dfOpt.Value;
        bool openNow = AIDoorPass.IsOpen(df.Kind, df.Variation, df.IsOpen);
        if (AIDoorPass.OwesClose(_doorStep, df.Kind, openNow))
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

    private void LogLeak(WalkStatus st)
    {
        if (_leakLogged) return;
        _leakLogged = true;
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
        ClearPath();
        ForgetReach();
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
        // Waited shifts the search clock, so measure frame intervals independently.
        float dt = AIWalkStepRules.ClampHoldDelta(now - _prevStepAt);
        _prevStepAt = now;
        if (Searching) ShiftClocks(now - _stepAt);
        Searching = false;
        _stepAt = now;
        bool nowSoft = !CombatLane && !AIMoveTacticClient.IsBreachFloorActiveForCurrent(now);
        if (nowSoft != _softAvoidDamageFloor)
        {
            _softAvoidDamageFloor = nowSoft;
            ClearPath();
            _walkCache.Clear();
        }
        input = new BodyInput { slot = holdSlot };
        AITravel.ObserveView(server, player);
        if (_boatMode) { _doorsPassable = false; _mustPassDoor = null; }
        var st = StepInner(server, player, now, out input, arriveNow, bypassDoorWait, holdSlot, directOk, directDir);
        var bodyPos = AIBody.Pos(server, player);
        if (_boatMode && st == WalkStatus.Moving)
        {
            input.usePress = 0;
            input.move = AITravel.Steer?.Invoke(server, player, input.move, math.distance(bodyPos.xz, (float2)Target)) ?? input.move;
        }
        int2 cur = AIBody.TileOf(bodyPos);
        if (_walkedTiles.Add(cur) && !KnownAtStart(cur)) _unknownSteps++;
        if (st == WalkStatus.Arrived) LogArrivedOnce();
        else if (st == WalkStatus.Failed) LogLeak(WalkStatus.Failed);
        else if (_stepAgentId != null && math.lengthsq(input.move) > 0f)
            _lastMoves[_stepAgentId] = (this, Time.frameCount, dt);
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
        bool tolReached = dist <= Tolerance && AITravel.CanApproach(cur, Target, Tolerance, _boatMode);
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

        if (math.distance(pos.xz, _lastWalkMovePos.xz) >= 0.4f)
        {
            _lastWalkMovePos = pos;
            _lastWalkMoveAt = now;
        }
        if (!_stall.HasHardTimeout && _walkBudget > 0f && _doorStep == null
            && now - _walkStart > _walkBudget && now - _lastWalkMoveAt >= DynamicStallBackstopSeconds)
        {
            AIPlayerSpikeMod.Log($"nav: dynamic walk backstop ({Target.x},{Target.y}) elapsed={now - _walkStart:F1}s > budget={_walkBudget:F1}s stalled={now - _lastWalkMoveAt:F1}s");
            return FailTimeout("예산 초과 후 이동 정체");
        }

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
        if (AIWalkStepRules.HardTimeoutReached(in _stall, now - _walkStart)) return FailTimeout();
        if (_hasStuckAnchor)
        {
            int2 goalTile = _segGoal ?? Target;
            float goalDist = math.distance(pos.xz, (float2)goalTile);
            if (!math.all(goalTile == _stuckGoalTile))
            {
                _stuckGoalTile = goalTile;
                _stuckBestTargetDist = goalDist;
            }
            float anchorDist = math.distance(pos.xz, _stuckAnchorPos);
            float targetGain = _stuckBestTargetDist - goalDist;
            if (AIWalkStepRules.ResetStucksOnRealProgress(anchorDist, targetGain, ref _consecutiveStucks, ref _bodyStucks))
                _hasStuckAnchor = false;
        }
        float movedSinceProgress = math.distance(pos.xz, _lastProgressPos.xz);
        if (movedSinceProgress >= AIWalkStepRules.StuckProgressDistance)
        {
            _lastProgressPos = pos;
            _lastProgressT = now;
            _stuckMem.ClearFarFrom(cur.x, cur.y);
        }
        else if ((_path != null || _escapeWp.HasValue) && now - _lastProgressT > 2f)
        {
            StuckCount++;
            _lastProgressT = now;
            CaptureStuckAnchor(pos);
            int2 intendedDir = IntendedCardinalDir(pos, cur);
            int2 intendedNext = cur + intendedDir;
            bool bodyNear = false;
            try { bodyNear = AIObjects.BodyNear(server, player, intendedNext); } catch { }
            if (bodyNear)
            {
                try { _objBlockedNow = AIObjects.BlockedInView(server, player, out _); _objBlockedStatic = AIObjects.BlockedStaticInView(server, player); }
                catch (Exception ex) { AIPlayerSpikeMod.LogError("nav: body stuck blocked-in-view read failed", ex); }
                _avoidZonesNow = ZonesNow();
                _avoidSig = AITravelRules.AvoidZonesHash(_avoidZonesNow);
                _avoidOrigin = cur;
                var sides = new List<int2>();
                ProbeAndLearnEdges(server, player, pos, cur, intendedDir, now, out _, out _, out bool intendedPassableDoor,
                    lateralOnly: true, candidateFilter: cand => { sides.Add(cand); return false; });
                var tries = BodyBypassTries(sides, cur, intendedNext);
                ClearPath();
                _escapeWp = null;
                if (!AskBodyBypass(server, player, sides, tries, cur, intendedNext, intendedPassableDoor)) return FinishFailed();
                input = new BodyInput { slot = holdSlot };
                return WalkStatus.Moving;
            }
            else
            {
                bool failStuck = AIWalkStepRules.ShouldFailStuck(ref _consecutiveStucks, out SkillEnd stuckCode);
                Entity hitEntity = Entity.Null;
                float3 hitPos = default;
                int2? openEscape = ProbeAndLearnEdges(server, player, pos, cur, intendedDir, now, out hitEntity, out hitPos, out bool intendedPassableDoor);
                if (!intendedPassableDoor)
                    _stuckMem.BlockEdge(cur.x, cur.y, intendedNext.x, intendedNext.y, now);
                AIPlayerSpikeMod.Log($"nav: stuck #{StuckCount} (obstacle {_consecutiveStucks}/{AIWalkStepRules.DefaultMaxStucks}) at ({pos.x:F2},{pos.z:F2}) dir=({intendedDir.x},{intendedDir.y}) mode={Mode}; replanning");
                if (StuckCount >= 3)
                {
                    int2 at = AIEdge.StandTile(server, pos);
                    ObserveOnce("nav-no-progress", $"({at.x},{at.y})에서 세 번 이동 진전이 없었음");
                }
                if (failStuck)
                {
                    if (!intendedPassableDoor)
                        _recentStuckEdges.Record(AIAgent.Cur?.Id, cur.x, cur.y, intendedNext.x, intendedNext.y, now);
                    string blocker = DescribeBlocker(server, player, cur, intendedNext, hitEntity, hitPos);
                    FailReason = $"({cur.x},{cur.y})에서 이동 막힘({_consecutiveStucks}회 탈출 실패: {blocker})";
                    FailReasonShape = "(#,#)에서 이동 막힘(#회 탈출 실패: #)";
                    FailReasonTarget = $"({cur.x},{cur.y})";
                    FailCode = stuckCode;
                    NoWay = null;
                    NavFail = NavFail.None;
                    AIPlayerSpikeMod.Log($"nav: stuck cap reached at ({cur.x},{cur.y}) -> {FailReason}");
                    return FinishFailed();
                }
                if (openEscape.HasValue)
                {
                    SetEscapeWaypoint(pos, cur, openEscape.Value, now);
                    AIPlayerSpikeMod.Log($"nav: physics escape waypoint from ({cur.x},{cur.y}) -> ({openEscape.Value.x},{openEscape.Value.y})");
                }
                else
                {
                    _escapeWp = null;
                }
                ClearPath();
            }
        }

        if (_escapeWp.HasValue)
        {
            if (math.all(cur == _escapeTile) || math.distance(pos.xz, _escapeWp.Value) <= 0.35f || now >= _escapeUntil)
            {
                _escapeWp = null;
                ClearPath();
            }
            else
            {
                if (AIWalkStepRules.HardTimeoutReached(in _stall, now - _walkStart)) return FailTimeout();
                float2 escMv = AIBody.DirTo(pos, _escapeWp.Value);
                if (directOk != null)
                {
                    var smEsc = AIDoorPass.SkillMove(escMv.x, escMv.y, directOk, directDir.x, directDir.y);
                    escMv = new float2(smEsc.x, smEsc.y);
                }
                input = new BodyInput { move = escMv, slot = holdSlot };
                return WalkStatus.Moving;
            }
        }

        if (_path != null && HasBlockedDoors)
        {
            for (int i = math.max(0, _pathIdx - 1); i < _path.Count && i <= _pathIdx + 8; i++)
            {
                if (IsDoorBlocked(_path[i]))
                {
                    AIPlayerSpikeMod.Log($"nav: blocked door on planned path at ({_path[i].x},{_path[i].y}); replanning");
                    ClearPath();
                    _walkCache.Clear();
                    break;
                }
            }
        }

        if (_path != null && now - _aheadCheckAt >= 0.5f)
        {
            _aheadCheckAt = now;
            RefreshSnapBlocked(server, pos, now);
            HashSet<int2> ob = null;
            try { ob = AIObjects.BlockedInView(server, player, out _); } catch { }
            if (ob != null)
                for (int i = math.max(0, _pathIdx - 1); i < _path.Count && i <= _pathIdx + 8; i++)
                {
                    if (IsDoorBlocked(_path[i]))
                    {
                        AIPlayerSpikeMod.Log($"nav: blocked door on planned path at ({_path[i].x},{_path[i].y}); replanning");
                        ClearPath();
                        break;
                    }
                    if (_boatMode)
                    {
                        if (AITravel.KnownWater(_path[i]) && !ob.Contains(_path[i])) continue;
                    }
                    else if (AITravel.KnownWalkable(_path[i]) && (math.all(_path[i] == Target) || !ob.Contains(_path[i]))) continue;
                    if (_doorsPassable && AIEdge.PassDoorTile(_path[i])) continue;
                    AIPlayerSpikeMod.Log($"nav: object now in view on the planned path at ({_path[i].x},{_path[i].y}); replanning — {AIObjects.BlockWhat(player, _path[i], ob)}");
                    ClearPath();
                    break;
                }
            if (_path != null)
            {
                var az = ZonesNow();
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
                                ClearPath();
                                break;
                            }
                        }
                    }
                }
            }
        }

        if (_path == null || _wantPath || _search != null)
        {
            var ended = TakeSearch(server, player, pos, cur, now);
            if (ended.HasValue) return ended.Value;
        }

        if (_doorsPassable && _segGoal.HasValue && _doorStep == null && math.distance(pos.xz, (float2)_segGoal.Value) <= AIDoorPass.DoorBeside
            && AIDoorPass.StaleSegDoor(_doorsPassable, true, false, math.distance(pos.xz, (float2)_segGoal.Value), AIEdge.DoorAt(server, _segGoal.Value, pos) != null))
        {
            int2 gone = _segGoal.Value;
            AIPlayerSpikeMod.Log($"nav: door ({gone.x},{gone.y}) the walk went to is not there now; marked used, next try");
            _doorsUsed.Add(gone);
            _doorsPassable = false;
            _segGoal = null;
            ClearPath();
            if (!NoPathRetry(server, player, pos, $"the door ({gone.x},{gone.y}) is not there"))
                return FinishFailed();
            if (AIWalkStepRules.HardTimeoutReached(in _stall, now - _walkStart)) return FailTimeout();
            return WalkStatus.Moving;
        }

        if (_doorsPassable && TryStartDoorStep(server, player, pos))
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

    // Begins the search for the walk's next path from here: from the tile the body can leave from, else from the one it stands on.
    private void BeginPath(World server, Entity player, float3 pos, int2 cur, float now)
    {
        if (!_doorsPassable && _mustPassDoor.HasValue && !_doorsDone.Contains(_mustPassDoor.Value) && !IsDoorBlocked(_mustPassDoor.Value))
        {
            _doorsPassable = true;
            _segGoal = _mustPassDoor.Value;
        }
        var trA = new AITileReader(server);
        try { _objBlockedNow = AIObjects.BlockedInView(server, player, out _); _objBlockedStatic = AIObjects.BlockedStaticInView(server, player); _walkCache.Clear(); _walkCacheAt = now; } catch { }
        _stuckMem.PruneExpired(now);
        _stuckMem.ClearFarFrom(cur.x, cur.y);
        if (_objBlockedStatic.Contains(cur) && (!_overlapProbedAtTile || !math.all(_overlapProbedTile == cur)))
        {
            _overlapProbedAtTile = true;
            _overlapProbedTile = cur;
            PreProbeOverlappedTile(server, player, pos, cur, now);
        }
        Func<int2, bool> allowed = BuildWalkAllowed();
        Func<int2, int2, bool> edgeAllowed = _stuckMem.HasAnyActive(now)
            ? (Func<int2, int2, bool>)((a, b) => !_stuckMem.IsEdgeBlocked(a.x, a.y, b.x, b.y, now))
            : null;
        Func<(int x, int y), (int x, int y), bool> edgeAllowedTuple = edgeAllowed == null
            ? (Func<(int x, int y), (int x, int y), bool>)null
            : (a, b) => edgeAllowed(new int2(a.x, a.y), new int2(b.x, b.y));
        var shutA = AIEdge.ShutDoorsNear(server, cur, 2);
        Func<(int x, int y), bool> canStandA = u => { var v = new int2(u.x, u.y); return _boatMode ? AITravel.Navigable(trA, v) : !shutA.Contains(v) && trA.Walkable(v); };
        var stTuple = AIBaseGuard.StandTile(pos.x, pos.z, canStandA);
        int2 standT = new int2(stTuple.x, stTuple.y);
        var pfrom = AIBaseGuard.PlanFrom(pos.x, pos.z, canStandA, u => allowed(new int2(u.x, u.y)), (Target.x, Target.y), edgeAllowedTuple);
        int2 from = new int2(pfrom.x, pfrom.y);
        if (!math.all(from == cur)) AIPlayerSpikeMod.Log($"nav: own tile {cur} is {(shutA.Contains(cur) ? "a shut door (pressed against it)" : "blocked (pressed against an object / stuck there)")}; planning from {from}");
        if (_doorsPassable) TakeDoorsNow(server, player, pos);
        _planGoal = _segGoal ?? Target;
        _planCur = cur;
        _planFrom = from;
        _planZones = ZonesNow();
        _planBlocked = _objBlockedNow;
        float tol = _segGoal.HasValue ? 0f : Tolerance;
        var openToo = _doorsPassable ? (Func<int2, bool>)DoorOpenToo : null;
        var tries = new List<WalkTry>(2);
        var try0 = _boatMode
            ? AITravel.WalkTryOf(from, _planGoal, allowed, tol, null, _planZones, edgeAllowed, boatMode: true)
            : AITravel.WalkTryOf(from, _planGoal, allowed, tol, openToo, _planZones, edgeAllowed);
        try0.StepCost = _softAvoidDamageFloor ? SoftDamageFloorCost : null;
        tries.Add(try0);
        if (!math.all(from == standT) && canStandA(stTuple))
        {
            var try1 = AITravel.WalkTryOf(standT, _planGoal, allowed, tol, openToo, _planZones, edgeAllowed, _boatMode);
            try1.StepCost = _softAvoidDamageFloor ? SoftDamageFloorCost : null;
            tries.Add(try1);
        }
        _plan = new WalkPlanSearch(tries);
        _join = null;
        _then = null;
        _search = AIBodyPlans.Begin("walk", _plan, from, _planGoal, CombatLane);
    }

    // The search in hand carried on: null when the walk has a path to go on along (the new one, or the one before while the search runs).
    private WalkStatus? TakeSearch(World server, Entity player, float3 pos, int2 cur, float now)
    {
        if (_search == null) BeginPath(server, player, pos, cur, now);
        while (true)
        {
            if (!_search.Done)
            {
                if (_path != null && !AtPathEnd(pos)) return null;
                Searching = true;
                return WalkStatus.Moving;
            }
            if (_then != null)
            {
                var then = _then;
                _search = null; _then = null;
                if (_reach != null && !math.all(Target == _reachTarget) && _reach.ReachedFor(AITravel.Cell(Target))) { BeginPath(server, player, pos, cur, now); continue; }   // the target moved to where the walk gets
                if (!then()) return FinishFailed();
                if (AIWalkStepRules.HardTimeoutReached(in _stall, now - _walkStart)) return FailTimeout();
                return WalkStatus.Moving;
            }
            if (_search.Cancelled) { ClearPath(); BeginPath(server, player, pos, cur, now); continue; }   // the member's jobs were dropped (AIBodyPlans.Reset)
            if (_search.Failed)
            {
                FailReason = FailReasonShape = _search.Error;
                FailReasonTarget = null;
                FailCode = SkillEnd.NoPath;
                NoWay = null;
                NavFail = NavFail.None;
                return FinishFailed();
            }
            int2 goal = _segGoal ?? Target;
            bool otherGoal = !math.all(goal == _planGoal);
            if (_join != null)
            {
                if (_join.Path == null) { DropSearch(); BeginPath(server, player, pos, cur, now); continue; }   // the body is shut away from the path: from here anew
                _found.Start = AITravel.Cell(_planCur); _foundPath = _join.Path; _joined = true; _join = null;
            }
            else if (_plan.Path != null) { _found = _plan.FoundTry; _foundPath = _plan.Path; }
            else if (otherGoal && _plan.ReachedFor(AITravel.Cell(goal))) { DropSearch(); BeginPath(server, player, pos, cur, now); continue; }
            if (_foundPath != null && !math.all(cur == _planCur))
            {
                _planCur = cur;
                _join = new PathJoinSearch(AITravel.Cell(cur), _found, _foundPath);
                _search = AIBodyPlans.Begin("walk.join", _join, cur, _planGoal, CombatLane);
                continue;
            }
            return TakePath(server, player, pos, cur, now, otherGoal);
        }
    }

    private WalkStatus? TakePath(World server, Entity player, float3 pos, int2 cur, float now, bool otherGoal)
    {
        bool joined = _joined;
        int2 from = _foundPath != null ? AITravel.Tile(_found.Start) : _planFrom;
        _path = _foundPath?.ConvertAll(AITravel.Tile);
        _avoidZonesNow = _planZones;
        _avoidSig = AITravelRules.AvoidZonesHash(_planZones);
        _avoidOrigin = _plan.Path != null ? AITravel.Tile(_plan.FoundTry.Start) : _planFrom;
        _avoidFallback = _plan.UsedFallback;
        int2 goal = _planGoal;
        ForgetReach();
        if (_path == null) { _reach = _plan; _reachTarget = Target; _plan = null; }
        DropSearch();
        _wantPath = otherGoal && _path != null;
        if (_knownPathStale && !_doorsPassable && !_knownOnly && !_segGoal.HasValue)
        {
            if (_path != null)
            {
                if (!otherGoal) { _knownPathAtStart = true; _knownPathStale = false; }
            }
            else if (ReferenceEquals(_planBlocked, _objBlockedAtStart) && math.all(_planFrom == _startStandTile) && !HasBlockedDoors)
            {
                _knownPathAtStart = false;
                _knownPathStale = false;
            }
        }
        if (_path != null && !joined && !math.all(from == cur)) _path.Insert(0, from);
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
            NoWay = Diagnose(server, player, pos, from, BuildWalkAllowed(), 1);
            FailReason = NoWay.Reason("목적지로 이어지는 길을 찾지 못함");
            FailReasonShape = NoWay.KeyWords;
            FailReasonTarget = null;
            FailCode = SkillEnd.NoPath;
            NavFail = NavFail.SearchNone;
            return FinishFailed();
        }
        AIPlayerSpikeMod.Log($"nav: mod A* path {cur} -> {goal}: {_path.Count} tiles");
        _astarPts.Clear();
        _astarPts.Add((float2)cur);
        foreach (var t in _path) _astarPts.Add((float2)t);
        return null;
    }

    // Asks a search a question of the walk; `then` takes the answer, now or when the search has it. False: the walk fails.
    private bool Ask(string site, IWalkSearch search, int2 start, int2 goal, Func<bool> then)
    {
        var t = AIBodyPlans.Begin(site, search, start, goal, CombatLane);
        if (t.Done) return then();
        _search = t;
        _then = then;
        Searching = true;
        return true;
    }

    private void DropSearch()
    {
        if (_search != null) AIBodyPlans.Cancel(_search);
        _plan?.Abandon();
        _search = null; _then = null; _plan = null; _join = null; _foundPath = null; _joined = false;
    }

    private void ForgetReach() { _reach?.Abandon(); _reach = null; }

    private bool AtPathEnd(float3 pos)
        => _path.Count == 0 || _pathIdx >= _path.Count - 1 && math.distance(pos.xz, (float2)_path[_path.Count - 1]) <= 0.45f;

    private void ClearPath()
    {
        _path = null;
        _wantPath = false;
        DropSearch();
    }

    private void RefreshSnapBlocked(World server, float3 pos, float now)
    {
        bool hadSnap = _snapBlocked.Count > 0;
        _snapBlocked.Clear();
        if (_failedDoorCache.Count == 0 || server == null || !server.IsCreated)
        {
            if (hadSnap) { _walkCache.Clear(); _walkCacheAt = -99f; }
            return;
        }
        string id = AIAgent.Cur?.Id ?? "";
        List<(string id, int2 t)> drop = null;
        foreach (var kv in _failedDoorCache)
        {
            if (kv.Key.id != id) continue;
            var snap = kv.Value;
            if (now >= snap.Until || now < snap.Until - FailedDoorCacheTtl - 1f)
            {
                if (drop == null) drop = new List<(string, int2)>();
                drop.Add(kv.Key);
                continue;
            }
            if (AIVision.CanSee(pos, (float2)snap.Tile))
            {
                var dfOpt = AIDoorFacts.FirstAt(server, snap.Tile);
                if (!dfOpt.HasValue
                    || dfOpt.Value.IsOpen != snap.WasOpen
                    || dfOpt.Value.Entity.Index != snap.EntityIndex
                    || dfOpt.Value.Entity.Version != snap.EntityVersion
                    || dfOpt.Value.IsPowered != snap.WasPowered
                    || dfOpt.Value.Variation != snap.Variation)
                {
                    if (drop == null) drop = new List<(string, int2)>();
                    drop.Add(kv.Key);
                    continue;
                }
            }
            _snapBlocked.Add(snap.Tile);
        }
        if (drop != null)
        {
            foreach (var k in drop) _failedDoorCache.Remove(k);
            _walkCache.Clear();
            _walkCacheAt = -99f;
        }
    }

    private static void RecordFailedDoorSnapshot(int2 tile, in DoorFact df, DoorFailKind kind, string note, float now)
    {
        string id = AIAgent.Cur?.Id ?? "";
        if (_failedDoorCache.Count > 128) _failedDoorCache.Clear();
        _failedDoorCache[(id, tile)] = new BlockedDoorSnapshot
        {
            Tile = tile,
            EntityIndex = df.Entity.Index,
            EntityVersion = df.Entity.Version,
            FailKind = kind,
            WasOpen = df.IsOpen,
            WasPowered = df.IsPowered,
            Variation = df.Variation,
            Until = now + FailedDoorCacheTtl,
            Note = note ?? "",
        };
    }

    private bool TryStartDoorStep(World server, Entity player, float3 pos)
    {
        if (_doorStep != null || _path == null) return _doorStep != null;
        int2 stand = AIEdge.StandTile(server, pos);
        for (int i = math.max(0, _pathIdx - 1); i < _path.Count && i <= _pathIdx + 2; i++)
        {
            int2 t = _path[i];
            if (!AIEdge.PassDoorTile(t) || math.distance(pos.xz, (float2)t) > 1.6f) continue;
            if (IsDoorBlocked(t)) continue;
            var dfOpt = AIDoorFacts.FirstAt(server, t, withCircuit: true, reachFrom: stand, viewerPos: pos, player: player);
            if (!dfOpt.HasValue) continue;
            var df = dfOpt.Value;
            int2 before = i > 0 ? _path[i - 1] : stand;
            float2 dir = math.normalizesafe((float2)(t - before));
            if (math.lengthsq(dir) < 1e-4f) dir = math.normalizesafe((float2)t - pos.xz);
            _doorStep = new DoorPassState
            {
                SafetyNet = true,
                FailOnUnopened = true,
            };
            _doorHasAutoTrigger = df.HasAutoTrigger;
            _doorTriggerTile = df.TriggerTile;
            _doorTriggerRadius = df.TriggerRadius;
            _doorCircuitNote = df.CircuitNote ?? "";
            AIDoorFacts.ApplyAutoState(_doorStep, in df);
            _doorTile = t;
            _doorDir = dir;
            _doorUse = 0;
            if (!AIEdge.IsWalkDoorTile(t)) _doorStep.KeepOpen = true;
            if (_skipCloseForTile != null && _skipCloseForTile(t)) _doorStep.SkipClose = true;
            _hostOwed = false;
            _doorFrom = before;
            _holdArriveLogged = false;
            _stepOwners.Add(_doorStep, this);
            AIPlayerSpikeMod.Log($"nav: door {df.Id} ({t.x},{t.y}) kind={df.Kind} variation={df.Variation} open={df.IsOpen} on the path");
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
        if (IsDoorBlocked(_doorTile))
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
        var dfOpt = AIDoorFacts.FirstAt(server, _doorTile, withCircuit: false);
        if (!dfOpt.HasValue)
        {
            AIBody.ClearDoorObs(_doorStep);
            AIBody.ReleaseSuppressOwnDoorTrack();
            _doorStep = null;
            return false;
        }
        var df = dfOpt.Value;
        df.HasAutoTrigger = _doorHasAutoTrigger;
        df.TriggerTile = _doorTriggerTile;
        df.TriggerRadius = _doorTriggerRadius;
        df.CircuitNote = _doorCircuitNote;
        AIDoorFacts.ApplyAutoState(_doorStep, in df);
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
        bool openNow = AIDoorPass.IsOpen(df.Kind, df.Variation, df.IsOpen);
        var o = AIDoorPass.Step(_doorStep, df.Kind, _doorTile.x, _doorTile.y, _doorDir.x, _doorDir.y, pos.x, pos.z, openNow, pressDone, now);
        if (!_hostOwed && AIDoorPass.OwesClose(_doorStep, df.Kind, openNow))
        {
            _hostOwed = true;
            AIEdge.OweHostDoor(server, pos, _doorTile, _doorFrom);
        }
        if (!string.IsNullOrEmpty(o.observation))
            ObserveOnce("door-" + _doorTile + "-" + _doorStep.phase, o.observation);
        if (o.press) _doorUse = AIBody.NextUseId;

        bool running = _doorStep.phase != DoorPhase.Done && _doorStep.phase != DoorPhase.Failed;
        if (!running && (_doorStep.phase == DoorPhase.Failed || now - _doorStep.startAt > 2.5f))
            AIPlayerSpikeMod.Log($"nav: door step trace ({_doorTile.x},{_doorTile.y}) {now - _doorStep.startAt:F1}s {_doorStep.phase} failKind={_doorStep.failKind} skill='{AIBody.Current?.Name}' target=({Target.x},{Target.y}) {AIBody.HandNote(server, player)}: {_doorStep.trace}");

        if (_doorStep.phase == DoorPhase.Failed)
        {
            AIBody.CancelDoorUsePress($"문 ({_doorTile.x},{_doorTile.y}) 실패", now);
            EnsureHostDoorOwed(server, player);
            AIBody.ClearDoorObs(_doorStep);
            AIBody.ReleaseSuppressOwnDoorTrack();
            string failMsg = _doorStep.fail;
            string failShapeMsg = string.IsNullOrEmpty(_doorStep.failShape) ? _doorStep.fail : _doorStep.failShape;
            string note = string.IsNullOrEmpty(df.CircuitNote) ? failMsg : $"{failMsg}({df.CircuitNote})";
            RecordFailedDoorSnapshot(_doorTile, in df, _doorStep.failKind, note, now);
            _snapBlocked.Add(_doorTile);
            _doorsUsed.Add(_doorTile);
            _walkCache.Clear();
            _walkCacheAt = -99f;
            _lastFailedDoorTile = _doorTile;
            _lastFailedDoorNote = note;

            bool mustThisDoor = _mustPassDoor.HasValue && math.all(_mustPassDoor.Value == _doorTile);
            if (!mustThisDoor && _doorDetourAttempts < AIDoorPass.MaxDoorsPerWalk)
            {
                _doorDetourAttempts++;
                AIPlayerSpikeMod.Log($"nav: door ({_doorTile.x},{_doorTile.y}) failed ({_doorStep.failKind}: {note}); blocked and retrying detour in same walk ({_doorDetourAttempts}/{AIDoorPass.MaxDoorsPerWalk})");
                _doorStep = null;
                ClearPath();
                _segGoal = null;
                _doorsPassable = false;
                _wayDoorTried = false;
                _shortHopTried = false;
                _knownOnly = false;
                _lastWalkMoveAt = now;
                _lastWalkMovePos = pos;
                input = new BodyInput { slot = holdSlot };
                status = WalkStatus.Moving;
                return true;
            }

            _doorStep = null;
            FailedDoorTile = _doorTile;
            FailReason = $"문 ({_doorTile.x},{_doorTile.y}) 지나가기 실패: {note}";
            FailReasonShape = $"문 (#,#) 지나가기 실패: {failShapeMsg}";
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
            _lastWalkMoveAt = now;
            _lastWalkMovePos = pos;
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
            try { _objBlockedNow = AIObjects.BlockedInView(server, player, out _); _objBlockedStatic = AIObjects.BlockedStaticInView(server, player); } catch { _objBlockedNow = _objBlockedAtStart; }
        }
        int2 curTile = AIBody.TileOf(pos);
        bool onStaticObj = _objBlockedStatic.Contains(curTile);
        bool keepExactNext = onStaticObj || _stuckMem.HasActiveFrom(curTile.x, curTile.y, now);
        if (!keepExactNext)
        {
            for (int j = math.min(n - 1, k + LookAheadNodes); j > k + 1; j--)
            {
                if (Clear(p, pts[j], now)) return pts[j];
            }
        }
        float2 nextPt = pts[math.min(n - 1, k + 1)];
        if (onStaticObj)
        {
            int2 nextTile = new int2((int)math.round(nextPt.x), (int)math.round(nextPt.y));
            int2 stepD = nextTile - curTile;
            if (stepD.x != 0 && stepD.y == 0) return new float2(nextTile.x, pos.z);
            if (stepD.y != 0 && stepD.x == 0) return new float2(pos.x, nextTile.y);
        }
        return nextPt;
    }

    private static float DistToSegment(float2 p, float2 a, float2 b)
    {
        float2 ab = b - a;
        float l2 = math.lengthsq(ab);
        float t = l2 > 1e-6f ? math.saturate(math.dot(p - a, ab) / l2) : 0f;
        return math.distance(p, a + t * ab);
    }

    private bool Clear(float2 a, float2 b, float now)
    {
        bool checkEdges = _stuckMem.HasAnyActive(now);
        float len = math.distance(a, b);
        int steps = math.max(1, (int)math.ceil(len / 0.2f));
        int2 prevT = new int2((int)math.round(a.x), (int)math.round(a.y));
        for (int s = 0; s <= steps; s++)
        {
            float2 q = math.lerp(a, b, s / (float)steps);
            if (checkEdges && s > 0)
            {
                int2 qt = new int2((int)math.round(q.x), (int)math.round(q.y));
                if (!math.all(qt == prevT))
                {
                    if (IsSegmentEdgeBlocked(prevT, qt, now)) return false;
                    prevT = qt;
                }
            }
            for (int c = 0; c < 4; c++)
            {
                float2 corner = q + new float2((c & 1) == 0 ? -BodyHalf : BodyHalf, (c & 2) == 0 ? -BodyHalf : BodyHalf);
                int2 t = new int2((int)math.round(corner.x), (int)math.round(corner.y));
                if (!_walkCache.TryGetValue(t, out bool w))
                {
                    if (_boatMode) w = AITravel.KnownWater(t) && !_objBlockedNow.Contains(t);
                    else w = !IsDoorBlocked(t) && AITravel.KnownWalkable(t) && !_objBlockedNow.Contains(t);
                    if (w && _softAvoidDamageFloor && AITravel.KnownDamageFloor(t)) w = false;
                    if (w && !_avoidFallback && AITravelRules.AvoidTileBlocked(_avoidZonesNow, t.x, t.y, _avoidOrigin.x, _avoidOrigin.y)) w = false;
                    _walkCache[t] = w;
                }
                if (!w) return false;
            }
        }
        return true;
    }

    private bool IsSegmentEdgeBlocked(int2 from, int2 to, float now)
    {
        int dx = to.x - from.x, dy = to.y - from.y;
        if (math.abs(dx) + math.abs(dy) == 1)
            return _stuckMem.IsEdgeBlocked(from.x, from.y, to.x, to.y, now);
        int sx = dx > 0 ? 1 : dx < 0 ? -1 : 0;
        int sy = dy > 0 ? 1 : dy < 0 ? -1 : 0;
        if (sx != 0 && _stuckMem.IsEdgeBlocked(from.x, from.y, from.x + sx, from.y, now)) return true;
        if (sy != 0 && _stuckMem.IsEdgeBlocked(from.x, from.y, from.x, from.y + sy, now)) return true;
        if (sx != 0 && sy != 0)
        {
            if (_stuckMem.IsEdgeBlocked(from.x + sx, from.y, from.x + sx, from.y + sy, now)) return true;
            if (_stuckMem.IsEdgeBlocked(from.x, from.y + sy, from.x + sx, from.y + sy, now)) return true;
        }
        return false;
    }

    private int2 IntendedCardinalDir(float3 pos, int2 cur)
    {
        float2 goalPt;
        if (_escapeWp.HasValue) goalPt = _escapeWp.Value;
        else if (_path != null && _pathIdx >= 0 && _pathIdx < _path.Count)
        {
            int idx = _pathIdx;
            if (math.all(_path[idx] == cur) && idx + 1 < _path.Count) idx++;
            goalPt = (float2)_path[idx];
        }
        else goalPt = (float2)(_segGoal ?? Target);
        float2 want = goalPt - pos.xz;
        if (math.lengthsq(want) < 1e-4f) want = (float2)(_segGoal ?? Target) - (float2)cur;
        if (math.abs(want.x) >= math.abs(want.y))
            return new int2(want.x >= 0f ? 1 : -1, 0);
        return new int2(0, want.y >= 0f ? 1 : -1);
    }

    private bool IsPassableDoorHit(World server, Entity player, float3 pos, Entity hitEntity, int2 candTile)
    {
        if (hitEntity == Entity.Null || server == null || !server.IsCreated) return false;
        var em = server.EntityManager;
        if (!em.Exists(hitEntity) || !AIDoorFacts.IsDoorLike(em, hitEntity) || !em.HasComponent<ObjectDataCD>(hitEntity))
            return false;
        int2 doorTile = em.HasComponent<LocalTransform>(hitEntity)
            ? AIBody.TileOf(em.GetComponentData<LocalTransform>(hitEntity).Position)
            : candTile;
        if (!AIVision.CanSee(pos, (float2)doorTile)) return false;
        if (IsDoorBlocked(doorTile) || IsDoorBlocked(candTile)) return false;
        var od = em.GetComponentData<ObjectDataCD>(hitEntity);
        var df = AIDoorFacts.ReadFact(em, hitEntity, doorTile, od);
        if (df.Kind == DoorKind.Auto && !df.IsOpen && !df.IsActivating && !df.IsPowered)
            AIDoorFacts.InspectCircuit(server, ref df, AIEdge.StandTile(server, pos), pos, player);
        return AIDoorFacts.IsPassableDoor(in df);
    }

    private void PreProbeOverlappedTile(World server, Entity player, float3 pos, int2 cur, float now)
    {
        int blockedCount = 0;
        for (int i = 0; i < CardinalDirs.Length; i++)
        {
            int2 d = CardinalDirs[i];
            int2 cand = cur + d;
            if (ProbeDirectionBlocked(server, player, pos, d, out Entity he, out _) == ProbeResult.Blocked)
            {
                if (IsPassableDoorHit(server, player, pos, he, cand)) continue;
                _stuckMem.BlockEdge(cur.x, cur.y, cand.x, cand.y, now);
                blockedCount++;
            }
        }
        if (blockedCount > 0)
            AIPlayerSpikeMod.Log($"nav: overlap pre-probe at ({cur.x},{cur.y}): {blockedCount}/4 directions physically blocked");
    }

    private void CaptureStuckAnchor(float3 pos)
    {
        if (_hasStuckAnchor) return;
        int2 goal = _segGoal ?? Target;
        _hasStuckAnchor = true;
        _stuckAnchorPos = pos.xz;
        _stuckGoalTile = goal;
        _stuckBestTargetDist = math.distance(pos.xz, (float2)goal);
    }

    private void SetEscapeWaypoint(float3 pos, int2 cur, int2 escTile, float now)
    {
        int2 ed = escTile - cur;
        _escapeTile = escTile;
        _escapeWp = ed.x != 0 && ed.y == 0 ? new float2(escTile.x, pos.z)
            : ed.y != 0 && ed.x == 0 ? new float2(pos.x, escTile.y)
            : (float2)escTile;
        _escapeUntil = now + 2f;
    }

    private bool IsRecentStuckEdgeStillBlocked(World server, Entity player, float3 pos, int2 cur, int2 from, int2 to)
    {
        bool bodyAt = false;
        try { bodyAt = AIObjects.BodyAtTile(server, player, to); }
        catch (Exception ex) { AIPlayerSpikeMod.LogError("nav: stuck edge body recheck failed", ex); }
        if (bodyAt) return true;
        float3 probePos = math.all(from == cur) ? pos : new float3(from.x, pos.y, from.y);
        return ProbeDirectionBlocked(server, player, probePos, to - from, out Entity he, out _) == ProbeResult.Blocked
            && !IsPassableDoorHit(server, player, pos, he, to);
    }

    private Func<int2, bool> BuildWalkAllowed()
    {
        if (_boatMode)
            return n => AITravel.KnownWater(n) && (!_knownOnly || KnownAtStart(n))
                && (math.all(n == Target) || !_objBlockedNow.Contains(n));
        Func<int2, bool> allowed = n => (AITravel.KnownWalkable(n) || _doorsPassable && AIEdge.PassDoorTile(n) && !AIEdge.IsWalkDoorTile(n))
            && (!_knownOnly || KnownAtStart(n))
            && (math.all(n == Target) || (_doorsPassable && AIEdge.PassDoorTile(n)) || !_objBlockedNow.Contains(n));
        if (HasBlockedDoors)
        {
            var baseAllowed = allowed;
            allowed = n => !IsDoorBlocked(n) && baseAllowed(n);
        }
        return allowed;
    }

    // One try for each side tile, the nearest to the goal first: a way on from it that passes neither the tile a body stands on
    // (intendedNext) nor back over my own.
    private List<WalkTry> BodyBypassTries(List<int2> sides, int2 cur, int2 intendedNext)
    {
        int2 goal = _segGoal ?? Target;
        float tol = _segGoal.HasValue ? 0f : Tolerance;
        var openToo = _doorsPassable ? (Func<int2, bool>)DoorOpenToo : null;
        var baseAllowed = BuildWalkAllowed();
        Func<int2, bool> allowed = n => !math.all(n == intendedNext) && baseAllowed(n);
        if (sides.Count == 2 && math.distancesq((float2)sides[1], (float2)goal) < math.distancesq((float2)sides[0], (float2)goal)) sides.Reverse();
        var tries = new List<WalkTry>(sides.Count);
        foreach (var side in sides)
        {
            var bt = AITravel.WalkTryOf(side, goal, allowed, tol, openToo, _avoidZonesNow, (a, b) =>
                !(math.all(a == cur) && math.all(b == intendedNext))
                && !(math.all(a == side) && math.all(b == cur))
                && !_stuckMem.IsEdgeBlocked(a.x, a.y, b.x, b.y, _stepAt), _boatMode);
            bt.StepCost = _softAvoidDamageFloor ? SoftDamageFloorCost : null;
            tries.Add(bt);
        }
        return tries;
    }

    // A body stands in the way: whether a side tile leads on round it decides the sidestep, the wait or the failure (false).
    private bool AskBodyBypass(World server, Entity player, List<int2> sides, List<WalkTry> tries, int2 cur, int2 intendedNext, bool intendedPassableDoor)
    {
        if (sides.Count == 0) return BodyStuckNext(server, player, false, null, cur, intendedNext, intendedPassableDoor);
        var bypass = new WalkPlanSearch(tries);
        int2 asked = Target;
        return Ask("walk.bypass", bypass, cur, _segGoal ?? Target, () =>
        {
            int2? side = bypass.Found >= 0 ? sides[bypass.Found] : (int2?)null;
            bypass.Abandon();
            if (!math.all(Target == asked) || !math.all(AIBody.TileOf(AIBody.Pos(server, player)) == cur)) return true;   // another target, or moved off that tile meanwhile: planned anew from here
            return BodyStuckNext(server, player, true, side, cur, intendedNext, intendedPassableDoor);
        });
    }

    private bool BodyStuckNext(World server, Entity player, bool hasAnyLateral, int2? side, int2 cur, int2 intendedNext, bool intendedPassableDoor)
    {
        float now = _stepAt;
        float3 pos = AIBody.Pos(server, player);
        var bodyAction = AIWalkStepRules.DecideBodyStuck(hasAnyLateral, side.HasValue, ref _bodyStucks, out SkillEnd bodyFailCode);
        string head = $"nav: stuck #{StuckCount} at ({pos.x:F2},{pos.z:F2}) blocked by nearby body ({_bodyStucks}/{AIWalkStepRules.DefaultMaxBodyStucks})";
        if (bodyAction == BodyStuckAction.Fail)
        {
            if (!intendedPassableDoor)
                _recentStuckEdges.Record(AIAgent.Cur?.Id, cur.x, cur.y, intendedNext.x, intendedNext.y, now);
            AIPlayerSpikeMod.Log($"{head}; failing");
            FailReason = $"({cur.x},{cur.y})에서 다른 캐릭터·적에 막혀 이동하지 못함";
            FailReasonShape = "(#,#)에서 다른 캐릭터·적에 막혀 이동하지 못함";
            FailReasonTarget = $"({cur.x},{cur.y})";
            FailCode = bodyFailCode;
            NoWay = null;
            NavFail = NavFail.None;
            return false;
        }
        if (bodyAction == BodyStuckAction.Detour && side.HasValue)
        {
            if (!intendedPassableDoor)
            {
                for (int i = 0; i < CardinalDirs.Length; i++)
                {
                    int2 entry = intendedNext + CardinalDirs[i];
                    _stuckMem.BlockEdge(entry.x, entry.y, intendedNext.x, intendedNext.y, now, AIWalkStepRules.BodyBypassEdgeTtlSeconds);
                }
            }
            SetEscapeWaypoint(pos, cur, side.Value, now);
            AIPlayerSpikeMod.Log($"{head}; sidestepping to ({side.Value.x},{side.Value.y})");
            return true;
        }
        AIPlayerSpikeMod.Log($"{head}; waiting");
        return true;
    }

    private int2? ProbeAndLearnEdges(World server, Entity player, float3 pos, int2 cur, int2 intendedDir, float now,
        out Entity intendedHit, out float3 intendedHitPos, out bool intendedPassableDoor,
        bool lateralOnly = false, Func<int2, bool> candidateFilter = null)
    {
        intendedHit = Entity.Null;
        intendedHitPos = default;
        intendedPassableDoor = false;
        var tr = new AITileReader(server);
        var avoidZones = ZonesNow();
        int2 goal = _segGoal ?? Target;
        int2 bestTile = default;
        float bestDist = float.MaxValue;
        for (int i = 0; i < CardinalDirs.Length; i++)
        {
            int2 d = CardinalDirs[i];
            int2 cand = cur + d;
            var probe = ProbeDirectionBlocked(server, player, pos, d, out Entity he, out float3 hp);
            if (probe == ProbeResult.Blocked)
            {
                bool passableDoor = IsPassableDoorHit(server, player, pos, he, cand);
                if (math.all(d == intendedDir))
                {
                    intendedHit = he;
                    intendedHitPos = hp;
                    intendedPassableDoor = passableDoor;
                }
                if (!passableDoor)
                    _stuckMem.BlockEdge(cur.x, cur.y, cand.x, cand.y, now);
                continue;
            }
            if (probe != ProbeResult.Clear) continue;
            if (math.all(d == intendedDir)) continue;
            if (lateralOnly && d.x * intendedDir.x + d.y * intendedDir.y != 0) continue;
            if (_stuckMem.IsEdgeBlocked(cur.x, cur.y, cand.x, cand.y, now)) continue;
            if (!(_boatMode ? AITravel.Navigable(tr, cand) : tr.Walkable(cand)) || AITravel.OverGroundAt(tr, cand) || _objBlockedStatic.Contains(cand) || IsDoorBlocked(cand)) continue;
            if (AITravelRules.AvoidTileBlocked(avoidZones, cand.x, cand.y, cur.x, cur.y)) continue;
            if (candidateFilter != null && !candidateFilter(cand)) continue;
            float dist = math.distancesq((float2)cand, (float2)goal);
            if (dist < bestDist)
            {
                bestDist = dist;
                bestTile = cand;
            }
        }
        return bestDist < float.MaxValue ? (int2?)bestTile : null;
    }

    private string DescribeBlocker(World server, Entity player, int2 cur, int2 intendedNext, Entity hitEntity, float3 hitPos)
    {
        try
        {
            var em = server.EntityManager;
            if (hitEntity != Entity.Null && em.Exists(hitEntity) && em.HasComponent<ObjectDataCD>(hitEntity))
            {
                var od = em.GetComponentData<ObjectDataCD>(hitEntity);
                int2 ht = em.HasComponent<LocalTransform>(hitEntity)
                    ? AIBody.TileOf(em.GetComponentData<LocalTransform>(hitEntity).Position)
                    : AIBody.TileOf(hitPos);
                if (od.objectID != ObjectID.None) return $"{od.objectID} ({ht.x},{ht.y})";
            }
            if (_objBlockedStatic.Contains(cur) && AIObjects.ObjectAt(player, cur, out ObjectID curObj) && curObj != ObjectID.None)
                return $"{curObj} ({cur.x},{cur.y})";
            if (_objBlockedStatic.Contains(intendedNext) && AIObjects.ObjectAt(player, intendedNext, out ObjectID nextObj) && nextObj != ObjectID.None)
                return $"{nextObj} ({intendedNext.x},{intendedNext.y})";
        }
        catch { }
        return AIObjects.BlockWhat(player, intendedNext, _objBlockedNow);
    }

    internal static bool TryGetCollisionWorld(World server, out CollisionWorld cw)
    {
        cw = default;
        if (server == null || !server.IsCreated) return false;
        try
        {
            var em = server.EntityManager;
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<PhysicsWorldSingleton>()))
            {
                if (q.CalculateEntityCount() != 1) return false;
                cw = q.GetSingleton<PhysicsWorldSingleton>().CollisionWorld;
                return true;
            }
        }
        catch { return false; }
    }

    internal static CollisionFilter PlayerMoveFilter(EntityManager em, Entity player)
    {
        try
        {
            var leaves = AIObjects.PlayerLeaves(em, player);
            if (leaves != null)
            {
                for (int i = 0; i < leaves.Count; i++)
                {
                    if (!leaves[i].Solid) continue;
                    return new CollisionFilter
                    {
                        BelongsTo = leaves[i].BelongsTo,
                        CollidesWith = leaves[i].CollidesWith,
                        GroupIndex = leaves[i].Group
                    };
                }
            }
        }
        catch { }
        return new CollisionFilter
        {
            BelongsTo = uint.MaxValue,
            CollidesWith = DefaultPlayerCollidesWith,
            GroupIndex = 0
        };
    }

    internal enum ProbeResult { Clear, Blocked, Unavailable }

    // Casts a player-sized sphere along a cardinal direction to test for solid static obstacles.
    internal static ProbeResult ProbeDirectionBlocked(
        World server, Entity player, float3 pos, int2 dir,
        out Entity hitEntity, out float3 hitPos)
    {
        hitEntity = Entity.Null;
        hitPos = default;
        if (dir.x == 0 && dir.y == 0) return ProbeResult.Unavailable;
        if (!TryGetCollisionWorld(server, out CollisionWorld cw)) return ProbeResult.Unavailable;
        var em = server.EntityManager;
        var filter = PlayerMoveFilter(em, player);
        float3 origin = new float3(pos.x, pos.y + 0.5f, pos.z);
        float3 dir3 = math.normalizesafe(new float3(dir.x, 0f, dir.y));
        if (math.lengthsq(dir3) < 1e-4f) return ProbeResult.Unavailable;
        var hits = new NativeList<ColliderCastHit>(Allocator.Temp);
        try
        {
            if (!cw.SphereCastAll(origin, PhysicsProbeRadius, dir3, PhysicsProbeDist, ref hits, filter, QueryInteraction.IgnoreTriggers))
                return ProbeResult.Clear;
            bool blocked = false;
            float bestFrac = float.MaxValue;
            for (int i = 0; i < hits.Length; i++)
            {
                var h = hits[i];
                var e = h.Entity;
                if (e == player) continue;
                if (e != Entity.Null && em.Exists(e))
                {
                    if (em.HasComponent<PlayerGhost>(e) || em.HasComponent<EnemyCD>(e) || em.HasComponent<PickUpItemCD>(e)) continue;
                    if (em.HasComponent<EntityDestroyedCD>(e) && em.IsComponentEnabled<EntityDestroyedCD>(e)) continue;
                    if (em.HasComponent<PhysicsCollider>(e))
                    {
                        var pc = em.GetComponentData<PhysicsCollider>(e);
                        if (pc.IsValid)
                        {
                            try
                            {
                                var resp = pc.Value.Value.GetCollisionResponse(h.ColliderKey);
                                if (resp != CollisionResponsePolicy.Collide && resp != CollisionResponsePolicy.CollideRaiseCollisionEvents)
                                    continue;
                            }
                            catch { }
                        }
                    }
                }
                if (h.Fraction <= 1e-4f && math.dot(h.SurfaceNormal, dir3) >= -0.05f) continue;
                if (h.Fraction < bestFrac)
                {
                    bestFrac = h.Fraction;
                    blocked = true;
                    hitEntity = e;
                    hitPos = h.Position;
                }
            }
            return blocked ? ProbeResult.Blocked : ProbeResult.Clear;
        }
        catch { return ProbeResult.Unavailable; }
        finally { hits.Dispose(); }
    }

    internal static int2? FindStepOffTileFor(World server, Entity player, float3 pos)
    {
        if (server == null || !server.IsCreated) return null;
        HashSet<int2> objStatic;
        try { objStatic = AIObjects.BlockedStaticInView(server, player); } catch { return null; }
        int2 cur = AIBody.TileOf(pos);
        if (!objStatic.Contains(cur)) return null;
        var tr = new AITileReader(server);
        var avoidZones = CurrentAvoidZones();
        int2 best = default;
        float bestDist = float.MaxValue;
        for (int i = 0; i < CardinalDirs.Length; i++)
        {
            int2 d = CardinalDirs[i];
            int2 cand = cur + d;
            if (!tr.Walkable(cand) || AITravel.OverGroundAt(tr, cand) || objStatic.Contains(cand)) continue;
            if (AITravelRules.AvoidTileBlocked(avoidZones, cand.x, cand.y, cur.x, cur.y)) continue;
            var df = AIDoorFacts.FirstAt(server, cand);
            if (df.HasValue && !df.Value.IsOpen) continue;
            if (ProbeDirectionBlocked(server, player, pos, d, out _, out _) != ProbeResult.Clear) continue;
            float dist = math.distancesq(pos.xz, (float2)cand);
            if (dist < bestDist)
            {
                bestDist = dist;
                best = cand;
            }
        }
        return bestDist < float.MaxValue ? (int2?)best : null;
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
        if (AIEdge.AnyPlanActive && AIEdge.SharedCrossDoorToward(at, target, d => _doorsUsed.Contains(d) || IsDoorBlocked(d), 30f, out var crossDoor))
        {
            door = crossDoor;
            best = 0f;
        }
        if (best == float.MaxValue)
        {
            HashSet<(int x, int y)> excludedEdge = null;
            var edgeD = AIEdge.AnyPlanActive ? AIEdge.SharedJoiningEdgeDoors(at, target, d => _doorsUsed.Contains(d), out excludedEdge) : new List<(int x, int y)>();
            if (HasBlockedDoors) edgeD.RemoveAll(d => IsDoorBlocked(new int2(d.x, d.y)));
            var myD = new List<(int x, int y)>();
            foreach (var d in AIEdge.MyDoorTiles) if (!_doorsUsed.Contains(d) && !IsDoorBlocked(d)) myD.Add((d.x, d.y));
            if (AIEdge.ExtraWalkDoorTiles != null)
                foreach (var d in AIEdge.ExtraWalkDoorTiles())
                    if (!_doorsUsed.Contains(d) && !IsDoorBlocked(d) && !AIEdge.IsWalkDoorTile(d)) myD.Add((d.x, d.y));
            foreach (var d in AIEdge.TeamDoorTiles()) if (!_doorsUsed.Contains(d) && !IsDoorBlocked(d) && !myD.Contains((d.x, d.y))) myD.Add((d.x, d.y));
            if (excludedEdge != null && excludedEdge.Count > 0) myD.RemoveAll(d => excludedEdge.Contains(d));
            if (AIPlaces.NearDoor((a.x, a.y), (b.x, b.y), edgeD, myD, out var nd)) { door = new int2(nd.x, nd.y); best = 0f; }
        }
        return best < float.MaxValue;
    }

    private bool DoorOpenToo(int2 n) => AIDoorPass.DoorOpenToo(true, _doorsNow.Contains(n), _ownDoorsNow.Contains(n));

    private void TakeDoorsNow(World server, Entity player, float3 pos)
    {
        _doorsNow.Clear();
        _ownDoorsNow.Clear();
        RefreshSnapBlocked(server, pos, Time.realtimeSinceStartup);
        Dictionary<int2, (Entity e, ObjectID id, int variation)> win = null;
        try { win = AIDoorFacts.InWindowLastByTile(server, AIBody.TileOf(pos), AIDoorPass.WayDoorRange); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("nav: the doors near could not be read (none passable)", e); }
        if (win == null) return;
        var em = server.EntityManager;
        int2 stand = AIEdge.StandTile(server, pos);
        var present = new List<(int x, int y)>(win.Count);
        foreach (var t in win.Keys) present.Add((t.x, t.y));
        foreach (var t in AIDoorPass.DoorsNow(present, p => AIEdge.PassDoorTile(new int2(p.x, p.y))))
        {
            var v = new int2(t.x, t.y);
            if (IsDoorBlocked(v)) continue;
            if (AIVision.CanSee(pos, (float2)v))
            {
                var raw = win[v];
                var df = AIDoorFacts.ReadFact(em, raw.e, v, new ObjectDataCD { objectID = raw.id, variation = raw.variation });
                if (df.Kind == DoorKind.Auto && !df.IsOpen && !df.IsActivating && !df.IsPowered)
                    AIDoorFacts.InspectCircuit(server, ref df, stand, pos, player);
                if (!AIDoorFacts.IsPassableDoor(in df)) continue;
            }
            _doorsNow.Add(v);
            if (AIEdge.IsWalkDoorTile(v)) _ownDoorsNow.Add(v);
        }
        foreach (var kv in win)
        {
            bool seen = AIVision.CanSee(pos, (float2)kv.Key);
            if (_doorsNow.Contains(kv.Key) || (seen && AIDoorFacts.IsDoorOpen(em, kv.Value.e))) continue;
            if (!seen && !AIDoorPass.DoorOnTheWay(math.distance(pos.xz, (float2)kv.Key), math.distance((float2)kv.Key, (float2)Target), math.distance(pos.xz, (float2)Target))) continue;
            DoorNotPassableLine(kv.Key, kv.Value.id, AIEdge.ExtraWalkDoor == null ? "the host door hook is off" : seen ? "in view but not passable (locked/unpowered/blocked or not in host door book)" : "not seen in view yet (not in this character's host door book)");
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

    // The search for a way through the doors the walk may pass (null: no such door to look for); toDoor reads its first door off the way.
    private WalkPlanSearch WayDoorSearch(World server, Entity player, float3 pos, int2 at, out Func<List<int2>, int2?> toDoor)
    {
        toDoor = null;
        TakeDoorsNow(server, player, pos);
        var used = new HashSet<(int x, int y)>();
        foreach (var d in _doorsUsed) used.Add((d.x, d.y));
        var now = new List<(int x, int y)>(_doorsNow.Count);
        foreach (var d in _doorsNow) now.Add((d.x, d.y));
        Func<(int x, int y), bool> blocked = t => { var v = new int2(t.x, t.y); return !AITravel.KnownWalkable(v) || _objBlockedNow.Contains(v); };
        if (!AIDoorPass.WaySearchWanted(now, blocked, used))
        {
            AIPlayerSpikeMod.Log($"nav: way door to ({Target.x},{Target.y}) not searched: no closed door the walk may pass within {AIDoorPass.WayDoorRange} tiles ({_doorsNow.Count} passable doors there)");
            return null;
        }
        Func<int2, bool> allowedDoors = n => AIDoorPass.WalkTile(AITravel.KnownWalkable(n), _doorsNow.Contains(n), _ownDoorsNow.Contains(n), true, true, math.all(n == Target), _objBlockedNow.Contains(n));
        if (HasBlockedDoors)
        {
            var baseDoors = allowedDoors;
            allowedDoors = n => !IsDoorBlocked(n) && baseDoors(n);
        }
        toDoor = way =>
        {
            var ts = new List<(int x, int y)>(way.Count);
            foreach (var t in way) ts.Add((t.x, t.y));
            return AIDoorPass.WayDoor(ts, t => _doorsNow.Contains(new int2(t.x, t.y)), blocked, used, out var wd) ? new int2(wd.x, wd.y) : (int2?)null;
        };
        return new WalkPlanSearch(AITravel.WalkTryOf(at, Target, allowedDoors, Tolerance, DoorOpenToo));
    }

    private void InvalidatePath(string why)
    {
        AIPlayerSpikeMod.Log($"nav: {why}; replanning");
        ClearPath();
    }

    private bool NoPathRetry(World server, Entity player, float3 pos, string why, bool stuck = false)
    {
        if (_boatMode) return false;
        AIBrain.HostDoorLookNow(server, player);
        if (!_knownPathStale) return NoPathTry(server, player, why, stuck);
        int2 from = AIEdge.StandTile(server, pos);
        var known = new WalkPlanSearch(AITravel.WalkTryOf(from, Target, n => !_objBlockedAtStart.Contains(n), Tolerance));
        return Ask("walk.known", known, from, Target, () =>
        {
            _knownPathStale = false;
            _knownPathAtStart = known.Path != null;
            known.Abandon();
            return NoPathTry(server, player, why, stuck);
        });
    }

    private bool NoPathTry(World server, Entity player, string why, bool stuck)
    {
        float3 pos = AIBody.Pos(server, player);
        int2 at = AIEdge.StandTile(server, pos), viaDoor = default, exit = default;
        bool doorNear = !_doorsPassable && !DoorsCapped && OwnDoorToward(at, Target, out viaDoor);
        bool shortNear = math.distance(pos.xz, (float2)Target) <= 3f;
        bool padExit = !_padHop && AIPlaceGrid.SpawnPad(at.x, at.y) && PadExit(pos, Target, out exit);
        bool doorAhead = stuck && doorNear && math.distance(pos.xz, (float2)viaDoor) <= 1.6f;
        var next = AIDoorPass.NoPathNext(doorNear, _doorsPassable, DoorsCapped, _shortHopTried, shortNear, _knownPathAtStart, _padHop, padExit, doorAhead);
        if (AIDoorPass.WayDoorWanted(next, _doorsPassable, DoorsCapped, _wayDoorTried))
        {
            _wayDoorTried = true;
            var doors = WayDoorSearch(server, player, pos, at, out var toDoor);
            if (doors != null) return Ask("walk.door", doors, at, Target, () =>
            {
                AIPlayerSpikeMod.Log($"nav: way door search to ({Target.x},{Target.y}): {(doors.Path != null ? $"a way of {doors.Path.Count} tiles" : "no way")}, {doors.Dequeued} cells, {_doorsNow.Count} passable doors near");
                int2? door = doors.Path != null ? toDoor(doors.Path.ConvertAll(AITravel.Tile)) : null;
                bool elsewhere = doors.Path == null && doors.ReachedFor(AITravel.Cell(Target));   // the target moved to where the doors lead
                doors.Abandon();
                if (elsewhere) { _wayDoorTried = false; return NoPathTry(server, player, why, stuck); }
                if (!door.HasValue) return NoWayDoor();
                int2 wd = door.Value;
                _doorsPassable = true;
                _segGoal = wd;
                _noPathRetry = true;
                InvalidatePath($"{why}; door ({wd.x},{wd.y}) {math.distance(pos.xz, (float2)wd):F0} tiles off is on the tile way to ({Target.x},{Target.y}) with passable doors (way door)");
                return true;
            });
            return NoWayDoor();
        }
        return NoPathGo(server, player, pos, at, next, why, viaDoor, exit);

        bool NoWayDoor()
        {
            AIPlayerSpikeMod.Log($"nav: no way door to ({Target.x},{Target.y}) ({why}): the tile way with passable doors found none");
            return NoPathGo(server, player, pos, at, next, why, viaDoor, exit);
        }
    }

    private bool NoPathGo(World server, Entity player, float3 pos, int2 at, AIDoorPass.NoPathStep next, string why, int2 viaDoor, int2 exit)
    {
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
                if (_lastFailedDoorTile.HasValue) FailedDoorTile = _lastFailedDoorTile;
                NoWay = Diagnose(server, player, pos, at, null, 0);
                FailReason = NoWay.Reason("길 없음", "내 문을 지난 뒤에도 ");
                FailReasonShape = NoWay.KeyWords;
                FailReasonTarget = null;
                FailCode = SkillEnd.NoPath;
                NavFail = NavFail.NoWay;
                return false;
        }
        if (_lastFailedDoorTile.HasValue && _doorsPassed == 0 && !string.IsNullOrEmpty(_lastFailedDoorNote))
        {
            var dt = _lastFailedDoorTile.Value;
            FailedDoorTile = dt;
            FailReason = $"문 ({dt.x},{dt.y}) 지나가기 실패: {_lastFailedDoorNote}";
            FailReasonShape = "문 (#,#) 지나가기 실패: #";
            FailReasonTarget = $"({dt.x},{dt.y})";
            FailCode = SkillEnd.NoPath;
            NoWay = null;
            NavFail = NavFail.DoorStep;
            return false;
        }
        if (_lastFailedDoorTile.HasValue) FailedDoorTile = _lastFailedDoorTile;
        NoWay = Diagnose(server, player, pos, at, null, 0);
        string doorLead = _doorsPassed > 0 ? $"문 {_doorsPassed}개를 지난 뒤에도 "
            : (_lastFailedDoorTile.HasValue && !string.IsNullOrEmpty(_lastFailedDoorNote)
                ? $"문 ({_lastFailedDoorTile.Value.x},{_lastFailedDoorTile.Value.y}) 통과 실패({_lastFailedDoorNote}) 후 우회 "
                : "");
        FailReason = NoWay.Reason("길 없음", doorLead);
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

    private string FormatNoWayDoorNote(World server, float3 pos, int2 n, in DoorFact df)
    {
        if (df.Kind == DoorKind.Auto && !df.IsOpen)
            return string.IsNullOrEmpty(df.CircuitNote) ? "닫힌 전기 문(전원 꺼짐)" : $"닫힌 전기 문({df.CircuitNote})";
        if (df.Kind == DoorKind.KeyLocked && !df.IsOpen)
            return string.IsNullOrEmpty(df.CircuitNote) ? "잠긴 문(열쇠·장치 필요)" : $"잠긴 문({df.CircuitNote})";
        if (_failedDoorCache.TryGetValue((AIAgent.Cur?.Id ?? "", n), out var snap) && !string.IsNullOrEmpty(snap.Note))
            return $"통과 실패로 차단된 문({snap.Note})";
        return "보이는 문, 이 걸음이 여닫는 문이 아님";
    }

    private (NoWayBlock kind, string name, string note) NoWayWhat(World server, Entity player, float3 pos, AITileReader tr, int2 n, int est, Func<int2, ObjectID, bool> placed)
    {
        bool seen = AIVision.CanSee(pos, (float2)n);
        if (_objBlockedNow.Contains(n))
        {
            AIObjects.ObjectAt(player, n, out ObjectID id);
            string name = id == ObjectID.None ? "" : id.ToString();
            var dfOpt = AIDoorFacts.FirstAt(server, n, withCircuit: true, reachFrom: AIEdge.StandTile(server, pos), viewerPos: pos, player: player);
            if (dfOpt.HasValue)
            {
                var df = dfOpt.Value;
                string dName = df.Id == ObjectID.None ? name : df.Id.ToString();
                return (NoWayBlock.Door, dName, FormatNoWayDoorNote(server, pos, n, in df));
            }
            return (AIObjects.CritterOnly(player, n) ? NoWayBlock.Critter : NoWayBlock.Object, name, "보이는 것");
        }
        if (seen)
        {
            var dfOpt = AIDoorFacts.FirstAt(server, n, withCircuit: true, reachFrom: AIEdge.StandTile(server, pos), viewerPos: pos, player: player);
            if (dfOpt.HasValue && !dfOpt.Value.IsOpen)
            {
                var df = dfOpt.Value;
                return (NoWayBlock.Door, df.Id == ObjectID.None ? "" : df.Id.ToString(), FormatNoWayDoorNote(server, pos, n, in df));
            }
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
            case AIMapWhy.SeaWater: return (NoWayBlock.Water, "", "기억(잠긴 바다)");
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
