using System;
using System.Collections.Generic;
using PugTilemap;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

// --------------------------------------------------------------------------------------------- tunnel skill

// Digs toward a target: mines the next wall on the planned route, walks when the route is open, replans after every
// step. Finish when the target wall is gone, the destination is reached or the route is open if that is sufficient.
public class TunnelSkill : AISkill
{
    private int2 _target;   // (crossfill2 검수 I4: may move beside an object once — RetargetBeside)
    private readonly bool _targetIsWall;
    private readonly bool _openIsEnough;
    private readonly string _what;
    private AISkill _child;
    private int _wallsMined, _steps;
    private int2 _childTarget;
    private bool _minedTarget, _goneOnArrival;
    private HashSet<int2> _immuneReplanned;
    private const int MaxTargetGonePerTile = 2;
    private const int MaxTargetGoneTotal = 6;
    private const int MaxWalkMismatchReplan = 1;
    private Dictionary<int2, int> _targetGoneCount;
    private int _targetGoneTotal;
    private int _walkMismatchReplans;
    private const int MaxWalkSegment = 30;
    private Dictionary<ObjectID, int> _invBefore;
    private float _lastProgress;
    private float _bestDist = float.MaxValue;
    private int _firstWalls = -1;
    // progressfix (2026-11-13): the plan this skill follows now (NextStep's, after its checks; every step replans).
    // Progress() reads the walls left and the hazard from it instead of searching the route again (~190 ms in a prep read).
    private TunnelPlan _plan;
    // 이동탐험 커밋 5 검수 1 K1: read only — the move rules see a destination walk's progress while it runs (the plan it follows now, walls broken so far)
    internal TunnelPlan PlanNow => _plan;
    internal int WallsMined => _wallsMined;
    internal int CrossFilled => _crossFilled;
    private bool _lastPlanUnseen;
    private bool _tripStopUnseen;
    public override bool FailedUnseen => Status == SkillStatus.Failed
        && (_lastPlanUnseen || _tripStopUnseen || (_trip != null && _trip.Stop != null && _lastFacts.Unknown > 0));

    // 제작대-놓기 실게임 D1 (코어-안전지대와 맞춘 조건): a goto / place / home walk (its option set this; null = no check). A route
    // replanned while running onto edge walls the option did not state stops here with the edge sentence (the decision
    // gets it back); the same edge walls the option stated go on.
    public List<int2> EdgeOk;
    private bool _allowEdge;
    // 반복오류 C: how near the (non-wall) target counts as arrived; 0 = AIPlaces.TunnelArrive (1.2). A walk to a stand tile
    // sets the distance its option was offered by (AIPlaces.StandWalkArrive), so "offered" and "arrived" never disagree.
    public float Arrive;
    private float ArriveTiles => AIPlaces.WalkArrive(Arrive);
    internal float EffectiveArriveTiles => ArriveTiles;
    // 탐험 지도 판정 검수 1 고칠 것 3: the dig choices of the map verdict carry no route hazard fact (the build makes no route
    // plan for them; the verdict's own way crosses no explosive wall). When the route planned here does cross one — the
    // planner takes the cheapest way, not the verdict's — the walk does not start (or stops at the replan) and fails with
    // the fact, like a route onto base edge walls the choice did not state.
    public bool NoExplosive;
    // 폭발 벽 2차 C4 (detonate2-design 3절): the dig option was offered on a way round the explosive walls (its plain way
    // crossed one): every plan of this walk keeps them closed (AITunnel.Plan noExplosive), so it walks the way it offered
    public bool AvoidExplosive;
    // 기지 설계 review-b9-fix 꼭 2: the walk to a base design slot was offered on a walk-only way (6.1 '기지 안은 벽 뚫기 0'): every plan of
    // this walk is walk-only too (AITunnel.Plan walkOnly) — no wall is broken; no such way any more: it fails (the hook leaves the slot out)
    public bool WalkOnly;
    public bool AvoidFled;
    public int MaxFills = -1;

    internal override bool TryFledDetourTarget(out int2 target, out bool walkOnly, out bool avoidExplosive)
    {
        if (_fastWalk || _farRoute != null) { target = default; walkOnly = false; avoidExplosive = false; return false; }
        target = _target;
        walkOnly = WalkOnly;
        avoidExplosive = AvoidExplosive;
        return true;
    }

    private static GoalKind FledStep(bool graveApproach)
        => graveApproach && AIBrain.Goal.kind == GoalKind.Hunt ? GoalKind.Grave : AIBrain.Goal.kind;

    internal static (int x, int y, int r)[] ExtraAvoidZonesNowFor(World server, Entity player, int2? target, bool graveApproach = false)
    {
        if (!AIWayLayer.Memory.HasFledSpots) return null;
        var policy = AIWayLayer.Memory.ResolveGoalFledPolicy(server, player, FledStep(graveApproach), AIBrain.DestApproachOn);
        return !policy.avoidFled ? null : ExtraAvoidZonesForPolicy(server, player, target, policy.exemptNearDest, policy.allyX, policy.allyY);
    }

    internal static (int x, int y, int r)[] ExtraAvoidZonesForPolicy(World server, Entity player, int2? target,
        bool exemptNearDest, float allyX, float allyY)
    {
        if (!AIWayLayer.Memory.HasFledSpots) return null;
        float now = Time.realtimeSinceStartup;
        float3 pos = AIBody.Pos(server, player);
        bool gate = AIWayLayer.Memory.LiveFledGate(server, player);
        var zones = AIWayLayer.Memory.ActiveFledAvoidZones(AIAgent.Cur?.Id, pos.x, pos.z, gate, now,
            exemptNearDest || target.HasValue, exemptNearDest ? allyX : target?.x ?? 0,
            exemptNearDest ? allyY : target?.y ?? 0, AIMoveTacticClient.ActiveFledPushSpotIdForCurrent(now), exemptNearDest);
        return zones != null && zones.Length > 0 ? zones : null;
    }

    internal static (int x, int y, int r)[] MergeAvoidZones((int x, int y, int r)[] a, (int x, int y, int r)[] b)
    {
        if (b == null || b.Length == 0) return a;
        if (a == null || a.Length == 0) return b;
        var res = new (int x, int y, int r)[a.Length + b.Length];
        Array.Copy(a, 0, res, 0, a.Length);
        Array.Copy(b, 0, res, a.Length, b.Length);
        return res;
    }

    internal static bool WalkPathCrossesActiveFled(World server, Entity player, int2 target, AIWalkStep walk, float now, bool graveApproach = false)
        => WalkPathCrossesActiveFled(server, player, target, walk, now, out _, graveApproach);

    private static bool WalkPathCrossesActiveFled(World server, Entity player, int2 target, AIWalkStep walk, float now, out int spotId, bool graveApproach = false)
    {
        spotId = -1;
        if (walk == null || !AIWayLayer.Memory.HasFledSpots) return false;
        var policy = AIWayLayer.Memory.ResolveGoalFledPolicy(server, player, FledStep(graveApproach), AIBrain.DestApproachOn);
        if (!policy.avoidFled) return false;
        var rem = walk.RemainingPath();
        if (rem == null || rem.Count == 0) return false;
        float3 pos = AIBody.Pos(server, player);
        bool gate = AIWayLayer.Memory.LiveFledGate(server, player);
        int2 end = rem[rem.Count - 1];
        bool blocked = AIWayLayer.Memory.HasActiveDangerForRoute(
            AIAgent.Cur?.Id, pos.x, pos.z,
            end.x, end.y,
            now, gate,
            rem.Count >= 2 ? rem : null, out var spot, true, policy.hasAllyPos ? policy.allyX : target.x,
            policy.hasAllyPos ? policy.allyY : target.y, policy.exemptNearDest);
        spotId = spot?.Id ?? -1;
        return blocked;
    }
    private int RemainingMaxFills => MoveBlindRules.RemainingFillBudget(MaxFills, _crossFilled);
    // Walls this walk keeps closed in every plan (null: none). Populated at Start via AIWayLayer.WalkPolicy.
    public Func<int2, ObjectID, bool> CloseWall;
    // Every wall closed (a fill tile is asked with ObjectID.None: open) — a walk that fills but mines nothing.
    public static readonly Func<int2, ObjectID, bool> WallsClosed = (p, o) => o != ObjectID.None;
    public int2 Target => _target;
    private readonly DigFillWalk _fw = new DigFillWalk();
    private bool _fillChild;
    // crossfill X3 (2026-11-24 물건너기 설계 3-4b): the fill child — a PlaceSkill in FillMode on the route's next fill tile from the route tile
    // before it (the dig-fill child's pattern, apart from it: no debt), watched from here (M1: AIFillCross.WatchCut); a cell it failed to
    // fill is banned for this walk (planned again round it: BanClose; its second failure stops the walk); the tiles filled (Summary)
    private bool _crossChild, _crossCutPresses; private FillKind _crossKind; private ObjectID _crossItem;   // (재검수 R2: _crossCutPresses — the watch cut after 4 presses: the game refused)
    private readonly AIFillCross.Ban _ban = new AIFillCross.Ban();
    private readonly HashSet<int2> _banned = new HashSet<int2>();
    private int _crossFilled; private string _banWhy, _banWhyShape;
    // Banned fill tiles and failed fill kinds for this walk, passed separately from CloseWall.
    private Func<int2, FillKind, bool> BanFillNow => (_banned.Count > 0 || _kindFails.AnyOff)
        ? (Func<int2, FillKind, bool>)((p, k) => _banned.Contains(p) || _kindFails.AnyOff && _kindFails.Off(k))
        : null;
    private readonly AIFillCross.KindFails _kindFails = new AIFillCross.KindFails();
    private ObjectID _childObj, _fillBlock; private bool _childMine;
    internal override bool TryGetActiveDigFillMine(out int wallObj, out int2 tile)
    {
        wallObj = 0; tile = default;
        if (!_childMine || !(_child is MineSkill ms) || ms.Status != SkillStatus.Running) return false;
        ObjectID obj = ms.WallObj != ObjectID.None ? ms.WallObj : _childObj;
        wallObj = (int)obj;
        tile = _childTarget;
        return obj != ObjectID.None;
    }
    internal override bool TryGetActiveRootTile(out int2 tile)
    {
        if (_child != null && _child.Status == SkillStatus.Running) return _child.TryGetActiveRootTile(out tile);
        tile = default;
        return false;
    }
    internal override bool HasDugCellFor(int obj, float2 pos, float radius = 2.5f)
    {
        if (obj == 0 || _fw.Dug.Count == 0) return false;
        for (int i = 0; i < _fw.Dug.Count; i++)
        {
            var c = _fw.Dug[i];
            if (c.Obj == obj && math.distance(pos, new float2(c.X, c.Y)) <= radius) return true;
        }
        return false;
    }
    private bool _initAllowEdge; private List<int2> _initEdgeOk;
    private string _who = "";
    private string _originWorld = "";
    private readonly bool _fastWalk;
    private readonly float _fastTol = AIFarDest.OldTolerance;
    private readonly bool _allowBlockedTarget;
    private readonly bool _withNavTail = true;
    private readonly AIFastWalkRunner _segWalk = new AIFastWalkRunner();
    private int _segHoldSlot = -1;
    private bool HasRunningStep => _segWalk.Active || _child != null;
    public bool IsFastWalk => _fastWalk;
    public override bool IsWalkSkill => true;
    public override bool IsDigTunnel => !IsFastWalk && !WalkOnly;
    public override bool IsWalkOnly => WalkOnly;
    public override bool CanDigOrFill => !WalkOnly && !_fastWalk;
    public override bool HoldsDoor => _segWalk.HoldsDoor || (_child != null && _child.HoldsDoor);
    public override bool Searching => _segWalk.Active && _segWalk.Walk.Searching || _child != null && _child.Searching;
    internal bool FillMode => _fw.FillMode;
    public bool FillPending => _fw.Pending(_childMine);
    // True only when already-dug placed-wall cells are queued or actively being refilled.
    public bool FillPendingDug => _fw.Pending(false);
    // C: the walk ended in Start with the body already "there" (no step taken) — where it stood (AIBrain.InstantDone)
    public bool ArrivedAtStart { get; private set; }
    public float3 ArrivedAtStartPos { get; private set; }

    // crossfill2 F3 (HEAD 결정 2026-11-25): the retreat that fills (digFillOnly: CloseWall WallsClosed, AIActions) — in a fight it is offered as
    // the running action ("continue", first) as the walking retreat is
    public bool FillRetreat => ReferenceEquals(_preClose ?? CloseWall, WallsClosed);

    public TunnelSkill(int2 target, bool targetIsWall, bool openIsEnough, string what)
    {
        Name = "파들어가기";
        _target = target; _targetIsWall = targetIsWall; _openIsEnough = openIsEnough; _what = what;
        SetWorkKey($"dig:{target.x},{target.y}", FailureWorkKeyFact.AtTile("dig:#,#", target.x, target.y));
    }

    private TunnelSkill(int2 target, string what, float tolerance, bool allowBlockedTarget, bool withNavTail)
    {
        Name = "걷기";
        _target = target;
        _what = what;
        _fastWalk = true;
        _fastTol = tolerance;
        _allowBlockedTarget = allowBlockedTarget;
        _withNavTail = withNavTail;
        SetWorkKey($"goto:{target.x},{target.y}", FailureWorkKeyFact.AtTile("goto:#,#", target.x, target.y));
    }

    public static TunnelSkill FastWalk(int2 target, string what, float tolerance = AIFarDest.OldTolerance, bool allowBlockedTarget = false, bool withNavTail = true)
        => new TunnelSkill(target, what, tolerance, allowBlockedTarget, withNavTail);

    // ---- multi-segment walk along a remembered route (AIFarExplore "far:" or AIDestGlobalPath "destfar:")
    private readonly List<int2> _farRoute;
    private List<bool> _farModes;
    private int _consecutiveSeaFills;
    private bool _limitedFill;
    private readonly HashSet<int2> _waterFilled = new HashSet<int2>();
    private int2 _fillOrigin;
    private bool FarBoat(int i) => _farModes != null && _farModes[i];
    private bool _shoreMine;
    private bool StartBoatChild(World server, Entity player, float now, AISkill child)
    {
        _segWalk.Stop();
        _child = child;
        _child.StartTime = now;
        _child.StartPos = AIBody.Pos(server, player);
        if (_child.Start(server, player, now)) return true;
        AIBoat.CleanupChild(server, player, _child);
        Finish(SkillStatus.Failed, Carry(_child, ""), _child.End);
        _child = null;
        return false;
    }

    private BodyInput TickBoatChild(World server, Entity player, float now)
    {
        var c = _child;
        var input = c.Status == SkillStatus.Running ? c.Tick(server, player, now) : BodyInput.Idle;
        if (c.Status == SkillStatus.Running) return input;
        _child = null;
        AIBoat.CleanupChild(server, player, c);
        bool mined = _shoreMine;
        _shoreMine = false;
        if (c.Status != SkillStatus.Done) return Finish(SkillStatus.Failed, Carry(c, ""), c.End);
        _lastProgress = now;
        if (mined && !(_targetIsWall && _childTarget.Equals(_target)))
            StartBoatChild(server, player, now, BoatTransitionSkill.DisembarkAndRecover(_childTarget));
        else if (_farRoute != null) StartLeg(server, player, now);
        else
        {
            if (mined) _minedTarget = true;
            _plan = null;
            DropTicket(ref _ahead, _aheadAsk0);
            NextStep(server, player, now, null);
        }
        return BodyInput.Idle;
    }

    private bool? BoatSegment(World w, Entity p, float now, TunnelPlan plan)
    {
        bool riding = AIBoat.IsRiding(w, p);
        int boundary = plan.pathOnBoat.FindIndex(b => b != riding);
        int len = boundary < 0 ? plan.path.Count : boundary;
        if (!riding && plan.walls.Count > 0 && plan.path.IndexOf(plan.walls[0].p) < len) return null;
        if (len > 0)
        {
            int2 end = plan.path[Math.Min(len, MaxWalkSegment) - 1];
            if (riding) AIPlayerSpikeMod.Log($"BOAT-SAIL {end}");
            return StartWalkSegment(w, p, now, end, riding ? "보트 항해" : "진수 지점", 0.4f, -1);
        }
        if (boundary < 0) { Finish(SkillStatus.Done, "목적지 도착"); return false; }
        _childTarget = plan.path[0];
        if (!riding) return StartBoatChild(w, p, now, BoatTransitionSkill.LaunchAndBoard(AIBoat.StandTile(w, p), _childTarget));
        if (plan.shoreMineWalls.Contains(_childTarget))
        {
            var limit = AIGathering.WallLimitFact(w, p, _childTarget, "보트에서 해안 벽 채굴");
            if (limit.HasValue) { Finish(SkillStatus.Failed, limit.Value); return false; }
            _shoreMine = true;
            return StartBoatChild(w, p, now, new MineSkill(_childTarget, false, fromBoat: true) { NoPickupWait = true });
        }
        return StartBoatChild(w, p, now, BoatTransitionSkill.DisembarkAndRecover(_childTarget));
    }
    private readonly bool _isDestFar;
    private readonly bool _destFarFrontier;
    private readonly bool _destExemptAvoid;
    private readonly int2 _destGoalTile;
    private Func<(int x, int y, int r)[]> _destZones;
    private int _farAt, _farLeg;   // the route's tile nearest the body, and the one walked to now
    private float _farLegAt;       // the next leg is looked for from then on (it could not be walked to a moment ago)
    public bool IsFarWalk => _farRoute != null && !_isDestFar;
    public bool IsDestFarWalk => _farRoute != null && _isDestFar;
    public bool HasFarRoute => _farRoute != null;
    internal override bool TryGetDestFarLeft(out int left) { if (IsDestFarWalk) { left = FarLeft; return true; } left = -1; return false; }
    internal override bool HasCompleteLocalDestPlan => !HasFarRoute && PlanNow is TunnelPlan p && !p.partial && p.path != null && p.path.Count > 0;
    internal int FarLeft => _farRoute.Count - 1 - _farAt;
    private readonly HashSet<int2> _farWalked;   // the tiles the body stood on, over every leg and door
    internal IReadOnlyCollection<int2> FarWalked => _farWalked;
    // what is left of the route, from the tile nearest the body on
    internal List<int2> FarRouteLeft() => _farRoute.GetRange(_farAt, _farRoute.Count - _farAt);

    private TunnelSkill(List<int2> route, string what) : this(route[route.Count - 1], what, AIFarDest.OldTolerance, false, true)
    {
        _farRoute = route; _farWalked = new HashSet<int2>();
        SetWorkKey($"{MoveRunState.FarKeyHead}{_target.x},{_target.y}", FailureWorkKeyFact.AtTile(MoveRunState.FarKeyHead + "#,#", _target.x, _target.y));
    }
    public static TunnelSkill FarWalk(List<int2> route, string what, List<bool> modes = null) => new TunnelSkill(route, what) { _farModes = modes };

    private TunnelSkill(List<int2> route, int2 goalTile, string what, bool avoidFled, bool exemptAvoid, bool isFrontier)
        : this(route[route.Count - 1], what, AIFarDest.OldTolerance, false, true)
    {
        _farRoute = route;
        _farWalked = new HashSet<int2>();
        _isDestFar = true;
        _destFarFrontier = isFrontier;
        _destExemptAvoid = exemptAvoid;
        _destGoalTile = goalTile;
        WalkOnly = true;
        AvoidFled = avoidFled;
        SetWorkKey($"{MoveRunState.DestFarKeyHead}{_target.x},{_target.y}", FailureWorkKeyFact.AtTile(MoveRunState.DestFarKeyHead + "#,#", _target.x, _target.y));
    }
    public static TunnelSkill DestFarWalk(List<int2> route, int2 goalTile, string what, bool avoidFled, bool exemptAvoid, bool isFrontier, List<bool> modes = null)
        => new TunnelSkill(route, goalTile, what, avoidFled, exemptAvoid, isFrontier) { _farModes = modes };

    private static bool RouteSliceCrossesZones((int x, int y, int r)[] zones, List<int2> route, int fromIdx, int toIdx, int2 me, out int spotId)
    {
        spotId = -1;
        if (zones == null || zones.Length == 0 || route == null || route.Count == 0) return false;
        int start = math.clamp(fromIdx, 0, route.Count - 1);
        int end = math.clamp(toIdx, start, route.Count - 1);
        for (int i = start; i <= end; i++)
            if (AITravelRules.AvoidTileBlocked(zones, route[i].x, route[i].y, me.x, me.y))
            {
                spotId = AIWayLayer.Memory.BlockingFledSpotId(zones, route[i].x, route[i].y, me);
                return true;
            }
        return false;
    }

    private bool StartFar(World server, Entity player, float now)
    {
        if (_isDestFar)
        {
            AIDestGlobalPath.Started(Key, _destFarFrontier, _target);
            _destZones = () => AIDestGlobalPath.Zones(server, player, _destGoalTile, AvoidFled, _destExemptAvoid);
            _segWalk.Walk.ZonesOverride = _destZones;
        }
        else
        {
            AIFarExplore.Started(Key);
            _segWalk.Walk.ZonesOverride = () => AIFarExplore.Zones(server, player);
        }
        _farAt = math.max(0, MoveRunState.NearestRouteIndex(_farRoute, AIBoat.StandTile(server, player), out _));
        return StartLeg(server, player, now);
    }
    private bool StartLeg(World server, Entity player, float now)
    {
        bool riding = AIBoat.IsRiding(server, player);
        if (FarBoat(_farAt) != riding)
        {
            var tile = _farRoute[_farAt];
            return StartBoatChild(server, player, now, riding ? BoatTransitionSkill.DisembarkAndRecover(tile)
                : BoatTransitionSkill.LaunchAndBoard(AIBoat.StandTile(server, player), tile));
        }
        _farLeg = NextLeg(server, player);
        bool ok = _segWalk.Start(server, player, _farRoute[_farLeg], _what, _farModes == null ? _fastTol : 0.4f, _allowBlockedTarget, now, out string startFact, out string failReason, riding);
        Facts.Add(startFact);
        if (!ok) Finish(SkillStatus.Failed, failReason, SkillEnd.NoPath);
        return ok;
    }
    private int NextLeg(World server, Entity player)
    {
        var zones = _isDestFar
            ? (_destZones != null ? _destZones() : AIDestGlobalPath.Zones(server, player, _destGoalTile, AvoidFled, _destExemptAvoid))
            : AIFarExplore.Zones(server, player);
        int2 me = AIBoat.StandTile(server, player);
        return FarExploreRules.LegIndex(_farRoute, _farAt, t => FarBoat(_farAt) ? !AITravel.KnownWater(t) : !AITravel.KnownWalkable(t) || AIEdge.PassDoorTile(t),
            t => AITravelRules.AvoidTileBlocked(zones, t.x, t.y, me.x, me.y), _farModes == null ? (Func<int, bool>)null : i => FarBoat(i) != FarBoat(_farAt));
    }
    private BodyInput TickFar(World server, Entity player, float now)
    {
        int last = _farRoute.Count - 1;
        int2 me = AIBoat.StandTile(server, player);
        _farWalked.Add(me);
        for (int i = _farAt, best = int.MaxValue, to = math.min(last, _farLeg + FarExploreRules.LegNextTiles); i <= to; i++)
        {
            if (FarBoat(i) != FarBoat(_farAt)) break;
            int d = math.abs(_farRoute[i].x - me.x) + math.abs(_farRoute[i].y - me.y);
            if (d <= best) { best = d; _farAt = i; }
        }
        if (_farLeg < last && _farLeg - _farAt <= FarExploreRules.LegNextTiles && now >= _farLegAt)
        {
            int next = NextLeg(server, player);
            if (_segWalk.Retarget(server, _farRoute[next], now, FarBoat(next))) _farLeg = next; else _farLegAt = now + 0.25f;
        }
        var res = _segWalk.Step(server, player, now, withNavTail: _withNavTail);
        if (_segWalk.Walk.ThroughZones)
        {
            int blockedId = -1;
            bool fledBlocked = _isDestFar && AvoidFled
                && (WalkPathCrossesActiveFled(server, player, _destGoalTile, _segWalk.Walk, now, out blockedId)
                    || RouteSliceCrossesZones(ExtraAvoidZonesNowFor(server, player, _destGoalTile), _farRoute, _farAt, _farLeg, me, out blockedId));
            _segWalk.Stop();
            if (_isDestFar) AIDestGlobalPath.Invalidate();
            if (fledBlocked)
            {
                long sig = AITravelRules.AvoidZonesHash(ExtraAvoidZonesNowFor(server, player, _destGoalTile));
                AIBrain.InvalidateMoveFledRound(_destGoalTile, guardCancelled: true, fledSig: sig, now: now, spotId: blockedId);
                return Finish(SkillStatus.Cancelled, "위험 구역을 피해 가는 보행 경로가 막힘", SkillEnd.None);
            }
            return Finish(SkillStatus.Failed, "위험 구역을 피해 가는 길이 막힘", SkillEnd.NoPath);
        }
        if (res.Status == WalkStatus.Arrived)
        {
            Facts.Add(res.ArrivedFact);
            if (_farLeg >= last) { _farAt = last; return Finish(SkillStatus.Done, res.ArrivedReason); }
            _farAt = FarBoat(_farLeg) != FarBoat(_farLeg + 1) ? _farLeg + 1 : _farLeg;
            StartLeg(server, player, now);
            return BodyInput.Idle;
        }
        if (res.Status == WalkStatus.Failed)
        {
            Facts.Add(res.FailFact);
            return FinishWalkFail(_segWalk.Walk, "", _withNavTail ? $" (길찾기 {_segWalk.Mode})" : "");
        }
        return res.Input;
    }

    public bool Retarget(World server, int2 target, float now)
    {
        if (!_fastWalk || !_segWalk.Retarget(server, target, now, AIBoat.S.ActiveRiding != null)) return false;
        _target = target;
        return true;
    }

    internal static int2 RangeEnd(AISkill owner, string who, World server, Entity player, int2 end, HashSet<int2> inView, out bool moved)
        => AIFastWalkRunner.RangeEnd(owner, who, server, player, end, inView, out moved);

    public override bool Start(World server, Entity player, float now)
    {
        if (_farRoute != null) return StartFar(server, player, now);
        if (AvoidFled)
            _segWalk.Walk.ZonesOverride = () => MergeAvoidZones(AIWalkStep.AvoidZonesFor?.Invoke(), ExtraAvoidZonesNowFor(server, player, _target));
        if (_fastWalk)
        {
            if (!_segWalk.Start(server, player, _target, _what, _fastTol, _allowBlockedTarget, now, out string startFact, out string failReason))
            {
                Facts.Add(startFact);
                Status = SkillStatus.Failed;
                Reason = failReason;
                End = SkillEnd.None;
                return false;
            }
            Facts.Add(startFact);
            return true;
        }
        _invBefore = AIBody.InventoryCounts(server, player);
        _lastProgress = now;
        _who = AIAgent.Cur?.Id ?? "";
        _originWorld = AIPlayerSpikeMod.WorldIdNow ?? "";
        float3 startPos = AIBody.Pos(server, player);
        if (AIVision.CanSee(startPos, _target))
        {
            var startTr = new AITileReader(server);
            startTr.Read(_target, out var targetCell);
            if (targetCell.HasWall && targetCell.HasImmune)
            {
                Status = SkillStatus.Failed;
                SetFailure(FailureReasonFact.Fixed(AIMapWhy.ImmuneWallReason, AIMapWhy.ImmuneWallReason));
                return false;
            }
        }
        else if (AITravel.MapWhy(_target) == AIMapWhy.ImmuneWall)
        {
            string immWhy = UserCommand
                ? "마지막 관측에서 게임 보호(피해 면역) 벽으로 기록됨(시야 밖 현재 상태 미확인 — 인근 열린 칸으로 이동해 재확인 필요)"
                : AIMapWhy.ImmuneWallReason;
            Status = SkillStatus.Failed;
            SetFailure(FailureReasonFact.Fixed(immWhy, immWhy));
            return false;
        }
        var preClose = CloseWall;
        _preClose = preClose;
        _initAllowEdge = _allowEdge;
        _initEdgeOk = EdgeOk;
        var policy = AIWayLayer.WalkPolicy(server, player, this, preClose, _allowEdge);
        if (policy.OpenOwnEdge) { _allowEdge = true; EdgeOk = null; AIPlayerSpikeMod.Log($"SKILL 파들어가기: {Key} own base edge open — trapped, it digs out"); }
        _placedWall = policy.ClosePlaced;
        _fw.FillOn = policy.FillOn && _placedWall != null;
        _fw.OpenIsEnough = _openIsEnough;
        _fw.WalkOnly = WalkOnly;
        if (_fw.FillOn)
        {
            if (policy.StartTrapped && _fw.StartTrapped(true))
            {
                CloseWall = _fw.TrappedCloser(_preClose, _placedWall);
                AIPlayerSpikeMod.Log($"SKILL 파들어가기: {Key} dig-fill on: {_fw.Why}");
            }
            else
            {
                CloseWall = _fw.CountOthers(_placedWall, _preClose);
            }
        }
        _lastPlanUnseen = false;
        if (!TryPlan(server, player, out var plan, out string why)) { _startPending = true; _startAt = now; return true; }
        return StartWith(server, player, now, plan, why);
    }
    private string _lastPlanShape = "";
    private bool StartWith(World server, Entity player, float now, TunnelPlan plan, string why)
    {
        if (plan == null) { Status = SkillStatus.Failed; Reason = NoteWalk(WalkFailWords.Of("", why + FillWhyText, null, null, "", NavFail.None, null, "", (_lastPlanShape ?? why) + FillWhyShape)); return false; }
        _firstWalls = plan.walls.Count;
        Facts.Add($"target={_what} ({_target.x},{_target.y}) wall={_targetIsWall}; plan: path {plan.path.Count} tiles, walls {plan.walls.Count} [{plan.WallSummary()}], est hits {plan.totalHits}, damage {plan.damage} ({plan.damageNote}), tool-short walls avoided {plan.toolShortSeen}");
        AIPlayerSpikeMod.Log($"SKILL 파들어가기: plan to {_what} ({_target.x},{_target.y}): path {plan.path.Count}, walls {plan.walls.Count} [{plan.WallSummary()}], hits {plan.totalHits}, damage {plan.damage} ({plan.damageNote}), tool-short {plan.toolShortSeen}{(plan.fills.Count > 0 ? $", fill tiles {plan.fills.Count}" : "")}");
        return NextStep(server, player, now, plan);
    }

    // Plans one step via DigFillWalk, opening placed walls until one cell is mined on normal walks.
    private TunnelPlan PlanWay(World server, Entity player, out string whyOut, AIBodyPlans.Ticket pre = null, int ask0 = 0)
    {
        string closedWhy = "", closedWhyShape = "";
        bool closedUnseen = false;
        bool openUnseen = false;
        int2 me = AIEdge.StandTile(server, AIBody.Pos(server, player));
        TunnelPlan got;
        bool gotUnseen = false;
        bool wasFenced = _fw.Fenced && !_fw.Escaped;
        Func<TunnelPlan> closed = () =>
        {
            var plan = AITunnel.Plan(server, player, _target, out string why, allowEdge: wasFenced && _fw.Escaped ? _initAllowEdge : _allowEdge, walkOnly: WalkOnly, noExplosive: AvoidExplosive, closeWall: CloseWall, legHint: _trip?.Hint ?? _walkHint, banFill: BanFillNow, maxFills: RemainingMaxFills, extraAvoidZones: AvoidFled ? ExtraAvoidZonesNowFor(server, player, _target) : null);
            closedWhy = why;
            closedWhyShape = AITunnel.LastReasonShape;
            closedUnseen = plan == null && AITunnel.LastUnseenBlocked;
            return wasFenced && _fw.Escaped && plan != null && plan.edgeRoute && !_initAllowEdge ? null : plan;
        };
        if (pre != null)
        {
            int ask1 = Asks();
            SetAsks(ask0);
            bool taken = false;
            closed = () =>
            {
                if (!taken) { taken = true; SetAsks(ask1); }
                closedWhy = pre.Reason;
                closedWhyShape = pre.ReasonShape;
                closedUnseen = pre.Result == null && pre.UnseenBlocked;
                return pre.Result;
            };
        }
        try
        {
            got = _fw.Plan(closed, () => _fw.Asked, DigFillRules.LowerBound(me.x, me.y, _target.x, _target.y),
                () =>
                {
                    var openPlan = AITunnel.Plan(server, player, _target, out _, allowEdge: true, walkOnly: WalkOnly, noExplosive: AvoidExplosive, closeWall: _preClose, legHint: _trip?.Hint ?? _walkHint, banFill: BanFillNow, maxFills: RemainingMaxFills, extraAvoidZones: AvoidFled ? ExtraAvoidZonesNowFor(server, player, _target) : null);
                    openUnseen = openPlan == null && AITunnel.LastUnseenBlocked;
                    return openPlan;
                },
                p => p.TotalEst, p => FirstFill(p) != ObjectID.None,
                () => AIEdge.WallBlocks(server, player).Count > 0, p => AIBody.BagHasRoomFor(server, player, FirstFill(p)),
                line => AIPlayerSpikeMod.Log($"SKILL 파들어가기: {Key} {line}"),
                out gotUnseen,
                () => closedUnseen,
                () => openUnseen,
                () => AIWayLayer.Trapped(server, player, placedWall: _placedWall, protectOwnEdge: !_initAllowEdge),
                p => p.partial);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("SKILL 파들어가기: dig-fill plan failed (closed way)", e); got = closed(); gotUnseen = got == null && closedUnseen; }
        whyOut = closedWhy;
        _lastPlanShape = string.IsNullOrEmpty(closedWhyShape) ? closedWhy : closedWhyShape;
        if (wasFenced && _fw.Escaped)
        {
            _allowEdge = _initAllowEdge; EdgeOk = _initEdgeOk;
            CloseWall = _fw.CountOthers(_placedWall, _preClose);
            DropTicket(ref _ahead, _aheadAsk0); DropTicket(ref _pending, _pendingAsk0); _plan = null;
        }
        if (_fw.OpenedNow)
        {
            _allowEdge = true; EdgeOk = null;
            CloseWall = _fw.Fenced && !_fw.Escaped ? _fw.TrappedCloser(_preClose, _placedWall) : _preClose;
            Facts.Add($"dig-fill: {_fw.Why}");
        }
        _lastPlanUnseen = got == null && gotUnseen;
        return got;
    }

    // ---- 모드성능 S5 (설계 5-1, 5-2): the plan on the path worker, the next leg measured ahead, segment travel (AITrip)
    private AIBodyPlans.Ticket _pending, _ahead;
    private int _pendingAsk0, _aheadAsk0;
    private bool _startPending, _lastWalkDone; private float _startAt;
    private bool _pendingAhead, _planAhead; private int _planAsk0;
    private AITrip _trip;
    internal int WaitFrames;
    private readonly AILegHint _walkHint = new AILegHint();
    private int _frontSegs, _frontRuns; private AIWindowLeg.Facts _lastFacts;
    private int _childHits;
    private int Asks() => _fw.Asked;
    private void SetAsks(int v) => _fw.Asked = v;
    private bool AsyncOk => !(_fw.Fenced && !_fw.Escaped);
    private AITunnel.PlanJob WayJob(World server, Entity player, float3 at)
    {
        var hint = _trip?.Hint ?? _walkHint;
        return AITunnel.BeginBodyPlan(server, player, at, _target, allowEdge: _allowEdge, walkOnly: WalkOnly, noExplosive: AvoidExplosive, closeWall: CloseWall, legHint: hint, banFill: BanFillNow, maxFills: RemainingMaxFills, extraAvoidZones: AvoidFled ? ExtraAvoidZonesNowFor(server, player, _target) : null);
    }
    private void DropTicket(ref AIBodyPlans.Ticket t, int ask0)
    {
        if (t == null) return;
        if (!t.Done) { AIBodyPlans.Cancel(t); SetAsks(ask0); }
        else if (!ReferenceEquals(t, _pending)) SetAsks(ask0);
        t = null;
    }
    // The plan from where the body stands: true with it (null: no way, why) when ready now — a next leg measured ahead from this tile
    // (within a tile), one answered on the spot, or the one the walk waited for; false while it is searched (_pending: Tick waits)
    private bool TryPlan(World server, Entity player, out TunnelPlan plan, out string why)
    {
        plan = null; why = ""; _lastPlanShape = "";
        if (!AsyncOk) { DropTicket(ref _ahead, _aheadAsk0); plan = PlanWay(server, player, out why); return true; }
        float3 pos = AIBody.Pos(server, player); int2 me = AIEdge.StandTile(server, pos);
        if (_pending == null && _ahead != null)
        {
            if (math.cmax(math.abs(_ahead.Start - me)) <= 1) { _pending = _ahead; _pendingAsk0 = _aheadAsk0; _ahead = null; _pendingAhead = true; }
            else DropTicket(ref _ahead, _aheadAsk0);
        }
        _planAhead = false;
        if (_pending == null) { _pendingAsk0 = Asks(); _pending = AIBodyPlans.Begin("dig", WayJob(server, player, pos), me, _target, AIBrain.InCombatNow); _pendingAhead = false; }
        if (!_pending.Done) return false;
        var t = _pending; _pending = null; bool fromAhead = _pendingAhead; _pendingAhead = false;
        if (t.Changed)
        {
            // the tiles it read changed while it ran (the walk's own mining, a door): once more from here
            SetAsks(_pendingAsk0);
            _pendingAsk0 = Asks(); _pending = AIBodyPlans.Begin("dig", WayJob(server, player, pos), me, _target, AIBrain.InCombatNow);
            if (!_pending.Done) return false;
            t = _pending; _pending = null; fromAhead = false;
            if (t.Changed) { SetAsks(_pendingAsk0); plan = PlanWay(server, player, out why); return true; }   // (twice: the old way, synchronous)
        }
        if (t.Failed) { SetAsks(_pendingAsk0); plan = PlanWay(server, player, out why); return true; }   // the old way
        if (_trip != null && _plan != null && _plan.partial && math.cmax(math.abs(me - _plan.gate)) <= 1) _trip.Reached();
        plan = PlanWay(server, player, out why, t, _pendingAsk0);
        _planAhead = fromAhead; _planAsk0 = _pendingAsk0;   // 검수 H1: a plan measured ahead (at the gate, before the body saw past it)
        return true;
    }
    // A first leg walked on (S5 5-2): after a walk segment of a leg that ends more than PrefetchTiles past where the body stands, the
    // rest of the same leg (no search: the window recentred on every segment would hand the member a new gate 40 tiles on each time)
    private bool ContinueLeg(World server, Entity player, out TunnelPlan rest)
    {
        rest = null;
        bool confirmed = _plan != null && !_plan.partial && _plan.front.ConfirmedDetour;
        if (!_lastWalkDone || _plan == null || _plan.usesBoat || (!_plan.partial && !confirmed) || _plan.path.Count == 0) return false;
        int2 me = AIEdge.StandTile(server, AIBody.Pos(server, player));
        // walkfix A1: the rest begins after the tile the walk was sent to (the body within a tile of it), not after the last route tile within a
        // tile of the body — that skipped the wall / fill tile / unseen tile in front of a walk to it (AITrip.RestStart)
        var path0 = _plan.path; int2 end0 = _childTarget;
        int at = AITrip.RestStart(path0.Count, i => (path0[i].x, path0[i].y), (end0.x, end0.y), (me.x, me.y));
        if (at < 0 || (!confirmed && _plan.path.Count - 1 - at <= AITrip.PrefetchTiles) || at >= _plan.path.Count - 1) return false;
        var p = new TunnelPlan { damage = _plan.damage, miningEffect = _plan.miningEffect, damageNote = _plan.damageNote, edgeRoute = _plan.edgeRoute, edgeClosed = _plan.edgeClosed, walkOnly = _plan.walkOnly, noExplosive = _plan.noExplosive,
            partial = _plan.partial, gate = _plan.gate, estRestTiles = _plan.estRestTiles, toolShortSeen = _plan.toolShortSeen, sharedSearch = _plan.sharedSearch,
            frontRun = _plan.frontRun, front = _plan.front, frontFacts = _plan.frontFacts, planDrift = _plan.planDrift, noFill = _plan.noFill, fillBag = _plan.fillBag };
        for (int i = at + 1; i < _plan.path.Count; i++) p.path.Add(_plan.path[i]);
        var left = new HashSet<int2>(p.path);
        var wallAt = new HashSet<int2>();
        foreach (var w in _plan.walls) if (left.Contains(w.p)) { p.walls.Add(w); wallAt.Add(w.p); p.totalHits += w.hits; if (_plan.breaks.TryGetValue(w.p, out var b)) p.breaks[w.p] = b; }
        Dictionary<int2, FillKind> fillAt = null;
        if (!confirmed)
        {
            foreach (var f in _plan.fills) if (left.Contains(f.p)) return false;
        }
        else
        {
            foreach (var f in _plan.fills)
            {
                if (!left.Contains(f.p)) continue;
                if (ReferenceEquals(p.fills, TunnelPlan.NoFills)) p.fills = new List<(int2, FillKind)>();
                p.fills.Add(f);
                (fillAt ?? (fillAt = new Dictionary<int2, FillKind>()))[f.p] = f.kind;
            }
        }
        AITravel.ObserveView(server, player, true);
        var pos = AIBody.Pos(server, player);
        HashSet<int2> fillOccupied = null;
        if (confirmed && p.fills.Count > 0)
        {
            if (RemainingMaxFills >= 0 && p.fills.Count > RemainingMaxFills) return false;
            FillCaps caps = null;
            var capsFor = AITunnel.PlanBatch.FillCapsFor;
            if (capsFor != null) caps = capsFor(server, player, pos);
            int nw = 0, np = 0, nl = 0;
            for (int i = 0; i < p.fills.Count; i++)
            {
                var f = p.fills[i];
                if (BanFillNow != null && BanFillNow(f.p, f.kind)) return false;
                if (caps == null || !AIFillCross.Fillable(caps, f.kind, f.p.x, f.p.y)) return false;
                if (f.kind == FillKind.Water) nw++;
                else if (f.kind == FillKind.Pit) np++;
                else if (f.kind == FillKind.Lava) nl++;
            }
            if (!AIFillCross.Enough(caps.Items, nw, np, nl, out _)) return false;
            fillOccupied = AIObjects.OccupiedInView(server, player);
        }
        var tr = new AITileReader(server);
        var em = server.EntityManager;
        int bad = AITrip.RestChanged(p.path.Count,
            i => fillAt != null && fillAt.ContainsKey(p.path[i]) ? AITrip.RestTile.Break : !wallAt.Contains(p.path[i]) ? AITrip.RestTile.Open : p.breaks.ContainsKey(p.path[i]) ? AITrip.RestTile.Break : AITrip.RestTile.Wall,
            i => AITravel.KnownWalkable(p.path[i]) || AIEdge.PassDoorTile(p.path[i]) && !AIEdge.IsWalkDoorTile(p.path[i]),
            i => AIVision.CanSee(pos, p.path[i]) ? HasMineableWall(tr, p.path[i]) : AITravel.MapWhy(p.path[i]) == AIMapWhy.Wall,
            i => fillAt != null && fillAt.TryGetValue(p.path[i], out var fk)
                ? FillThere(tr, pos, p.path[i], fk, fillOccupied)
                : BreakThere(em, tr, pos, p.path[i], p.breaks[p.path[i]]));
        if (bad >= 0)
        {
            var c = p.path[bad];
            string whatChanged = fillAt != null && fillAt.ContainsKey(c) ? "the fill tile changed" : p.breaks.ContainsKey(c) ? "the break obstacle is gone" : wallAt.Contains(c) ? "the wall is gone" : AITravel.MapState(c) == AITravel.MapBlocked ? "blocked now" : "not observed walkable";
            AIPlayerSpikeMod.Log($"SKILL 파들어가기: step {_steps}: the leg's rest changed at ({c.x},{c.y}) ({whatChanged}) — planned again from here");
            _lastWalkDone = false;   // (the plan searched now is the one taken, not this rest read again once it is there)
            return false;
        }
        rest = p;
        return true;
    }

    private static bool FillThere(AITileReader tr, float3 pos, int2 tile, FillKind expected, HashSet<int2> occupiedInView)
    {
        if (expected == FillKind.None) return false;
        if (AIVision.CanSee(pos, tile))
        {
            if (occupiedInView != null && occupiedInView.Contains(tile)) return false;
            tr.Read(tile, out var cell);
            return !cell.Walkable && !cell.HasWall && !cell.HasRoot
                && AIFillCross.KindOf(cell.Top.tileType == TileType.water, cell.Top.tileset, cell.Top.tileType == TileType.pit) == expected;
        }
        return AIMapWhy.FillKindFromWhy(AITravel.MapWhy(tile)) == expected;
    }

    private static bool BreakThere(EntityManager em, AITileReader tr, float3 pos, int2 tile, (PathBreak kind, Entity e) bk)
    {
        if (AIVision.CanSee(pos, tile))
            return bk.kind == PathBreak.RootTile ? RootSkill.IsRoot(tr, tile) : BreakSkill.IsAlive(em, bk.e);
        byte why = AITravel.MapWhy(tile);
        return bk.kind == PathBreak.RootTile ? why == AIMapWhy.Root : why == AIMapWhy.Object;
    }

    private bool TryConsumeTargetGone(int2 tile)
    {
        if (_targetGoneTotal >= MaxTargetGoneTotal) return false;
        if (_targetGoneCount == null) _targetGoneCount = new Dictionary<int2, int>();
        _targetGoneCount.TryGetValue(tile, out int n);
        if (n >= MaxTargetGonePerTile) return false;
        _targetGoneCount[tile] = n + 1;
        _targetGoneTotal++;
        return true;
    }

    private bool ReplanFresh(World server, Entity player, float now)
    {
        AITravel.ObserveView(server, player, true);
        _plan = null;
        _lastWalkDone = false;
        DropTicket(ref _ahead, _aheadAsk0);
        DropTicket(ref _pending, _pendingAsk0);
        AIBrain.ForgetPlan(_target);
        return NextStep(server, player, now, null);
    }
    // TUNNEL-SEG: a new leg of the trip (설계 5-3); every plan of a first leg goes through AITrip.Leg, which counts a new leg only by the
    // way the body made (검수 3 M1: a replan after each wall dug keeps the leg, its gate replaced)
    private bool TripLeg(World server, Entity player, TunnelPlan plan)
    {
        if (!plan.partial)
        {
            _lastFacts = plan.frontRun ? plan.frontFacts : default;
            if (_trip != null)
            {
                if (plan.front.ConfirmedDetour) _trip.ApproveDetour(plan.planDrift);
                else _trip.ClearApprovedDetour();
            }
            return true;
        }
        if (_trip == null) _trip = new AITrip((_target.x, _target.y));
        _trip.ClearApprovedDetour();
        int2 me = AIEdge.StandTile(server, AIBody.Pos(server, player));
        if (plan.frontRun) { _frontRuns++; if (plan.front.Found) _frontSegs++; _lastFacts = plan.frontFacts; }
        // farleg F1 (D2): no known tile brings it closer — it stops here before walking, with the facts (the old gate's leg is not walked)
        _trip.NextWordsShape = plan.frontWordsShape;
        if (plan.noCloser)
        {
            _trip.NoCloser((me.x, me.y), plan.frontWords);
            AIPlayerSpikeMod.Log($"TUNNEL-NOCLOSER trip={Key} at=({me.x},{me.y}) h={AITrip.Dist((me.x, me.y), (_target.x, _target.y)):F0} best={_trip.Best:F0} segs={_trip.Legs} wait={WaitFrames}{FrontWords(plan)}");
            return false;
        }
        _trip.NextWordsShape = null;
        if (_trip.Leg((me.x, me.y), (plan.gate.x, plan.gate.y), plan.legTurned))
            AIPlayerSpikeMod.Log($"TUNNEL-SEG trip={Key} seg={_trip.Legs} at=({me.x},{me.y}) gate=({plan.gate.x},{plan.gate.y}) leg={plan.path.Count} walls={plan.walls.Count} rest={plan.estRestTiles} h={AITrip.Dist((me.x, me.y), (_target.x, _target.y)):F0} best={_trip.Best:F0} turned={(plan.legTurned ? 1 : 0)} taboo={_trip.Hint.Taboo.Count} edgeTaboo={plan.legTaboo} wait={WaitFrames}{FrontWords(plan)}");
        return _trip.Stop == null;
    }
    // farleg F0: TUNNEL-SEG's front part ("" when the front gate was not computed for this plan)
    private string FrontWords(TunnelPlan plan) => !plan.frontRun ? ""
        : AIWindowLeg.SegWords(plan.gateFront, AITrip.Dist((plan.gate.x, plan.gate.y), (_target.x, _target.y)), plan.planDrift, plan.gateScore, plan.front, plan.frontFacts);
    private bool TripStop(World server, Entity player)
    {
        if (_child != null) NoteBrokenMineChild(server, _child, false);
        if (_lastFacts.Unknown > 0) _tripStopUnseen = true;
        string stop = _trip.Stop;
        AIPlayerSpikeMod.Log($"SKILL 파들어가기: {stop}");
        Facts.Add($"trip stopped: {stop}");
        AIBrain.ForgetPlan(_target);
        AIWayLayer.Memory.NoteTripStop(_target, _trip.At, _trip.BestAt, _trip.Best, stop, Key);   // the member's failure memory (TripStop): the target's option says it, the code's choosing leaves it out
        Finish(SkillStatus.Failed, SummaryFact(server, player, stop, _trip.StopShape ?? stop), _trip.StopFacts());
        return false;
    }
    // the member's stopped trip to this target, as a fact of its option ("" when none holds)
    internal static string TripMemoryNote(World server, int2 target) => AIWayLayer.Memory.TripNote(target);
    // the next plan measured ahead: a walk segment within PrefetchTiles of its end, the end a route tile (not the target), and a search
    // needed there (a leg walked on needs none until near its gate)
    private void MaybeAhead(World server, Entity player)
    {
        if (_ahead != null || _pending != null || !AsyncOk || !_segWalk.Active || _plan == null || math.all(_childTarget == _target)) return;
        if (_plan.front.ConfirmedDetour) return;
        if (_plan.partial && !math.all(_childTarget == _plan.gate)) return;
        float3 pos = AIBody.Pos(server, player);
        if (math.distance(pos.xz, (float2)_childTarget) > AITrip.PrefetchTiles) return;
        _aheadAsk0 = Asks();
        _ahead = AIBodyPlans.Begin("dig.ahead", WayJob(server, player, new float3(_childTarget.x, pos.y, _childTarget.y)), _childTarget, _target, AIBrain.InCombatNow, 0);   // (no work on the spot: the worker has the segment's last tiles)
    }
    private Func<int2, ObjectID, bool> _preClose, _placedWall;
    private bool IsFillCell(int2 p, ObjectID obj) => _placedWall != null && _placedWall(p, obj);
    private ObjectID FirstFill(TunnelPlan p)
    {
        if (p == null) return ObjectID.None;
        foreach (var w in p.walls) if (!p.breaks.ContainsKey(w.p) && IsFillCell(w.p, w.obj)) return w.obj;
        return ObjectID.None;
    }
    private string FillWhyText => DigFillWhyText + BanWhyText;
    private string FillWhyShape => DigFillWhyShape + BanWhyShape;
    private string DigFillWhyText => string.IsNullOrEmpty(_fw.Why) || _fw.Opened ? "" : $" · {DigFillRules.WallWord()}: {_fw.Why}";
    private string DigFillWhyShape => string.IsNullOrEmpty(_fw.Why) || _fw.Opened ? "" : $" · {DigFillRules.WallWord()}: {(string.IsNullOrEmpty(_fw.WhyShape) ? _fw.Why : _fw.WhyShape)}";

    // 파고메우기: the next due cell (Core DigFillWalk.NextFill: past PassTiles and off the way left, or the walk over and the body off it;
    // the farthest from the body first, the inner ring first when the blocks are short) is filled by one PlaceSkill child (true); the cells
    // with no block are owed
    private bool TryFill(World server, Entity player, float now, bool walkOver)
    {
        while (true)
        {
            var bag = new List<(int id, int n)>();
            try { foreach (var b in AIEdge.WallBlocks(server, player)) bag.Add(((int)b.id, b.n)); } catch { }
            var owe = new List<DigFillCell>();
            float3 pos = AIBody.Pos(server, player);
            bool next = _fw.NextFill(pos.x, pos.z, PathNow(), walkOver, bag, owe, out var cell, out int block);
            foreach (var c in owe) Owe(c, DigFillWhyKind.Other, "메울 벽 블록 없음");
            if (!next) return false;
            var t = new int2(cell.X, cell.Y);
            var place = new PlaceSkill((ObjectID)block, t) { Key = $"digfill:{cell.X},{cell.Y}" };
            _child = place; _childTarget = t; _fillChild = true; _fillBlock = (ObjectID)block;
            _child.StartTime = now; _child.StartPos = pos;
            bool ok;
            try { ok = _child.Start(server, player, now); }
            catch (Exception e) { AIPlayerSpikeMod.LogError("SKILL 파들어가기: fill start threw", e); ok = false; _child.Status = SkillStatus.Failed; _child.Reason = e.GetType().Name; }
            if (ok && _child.Status == SkillStatus.Running) { AIPlayerSpikeMod.Log($"SKILL 파들어가기: {Key} fill ({cell.X},{cell.Y}) with {(ObjectID)block}{(block == cell.Obj ? "" : $" (its own {(ObjectID)cell.Obj} not in the bag)")}"); return true; }
            var c2 = _child; _child = null; _fillChild = false;
            bool alreadyWalled = c2.Status == SkillStatus.Done || DigFillRules.DebtAlreadyResolved(c2.End);
            _fw.FillEnded(alreadyWalled);
            try { c2.Cleanup(server); } catch { }
            if (alreadyWalled)
            {
                Facts.Add($"base wall ({cell.X},{cell.Y}) already filled");
                AIPlayerSpikeMod.Log($"SKILL 파들어가기: {DigFillRules.Line("filled", cell.X, cell.Y, _fillBlock.ToString(), $"{Key} (already wall)")}");
                AIEdge.NoteSharedEscape(new int2(cell.X, cell.Y), _who, refilled: true, detail: "already-wall");
                continue;
            }
            FillFailed(cell, c2);
        }
    }
    private List<(int x, int y)> PathNow()
    {
        var l = new List<(int x, int y)>();
        if (_plan != null) foreach (var p in _plan.path) l.Add((p.x, p.y));
        return l;
    }
    private void Owe(DigFillCell c, DigFillWhyKind whyKind, string whyDetail = "")
    {
        string why = DigFillDebt.FormatWhy(whyKind, whyDetail);
        if (DigFillDebt.OnEnsureWorldFor == null || !DigFillDebt.OnEnsureWorldFor(_originWorld))
        {
            DigFillDebt.Defer(_originWorld, _who, c.X, c.Y, c.Obj, c.Depth, Key, whyKind, whyDetail, c.Placed, onApplied: () => _fw.OwedN++);
            Facts.Add($"base wall ({c.X},{c.Y}) debt deferred: book unavailable for world '{_originWorld}'");
            AIPlayerSpikeMod.Log($"SKILL 파들어가기: {DigFillRules.Line("left-open", c.X, c.Y, ((ObjectID)c.Obj).ToString(), $"debt deferred (world '{_originWorld}' mismatch or book unreadable)")}");
            return;
        }
        _fw.OwedN++;
        DigFillDebt.Of(_who).Add(c.X, c.Y, c.Obj, c.Depth, Key, whyKind, whyDetail, c.Placed);
        Facts.Add($"base wall ({c.X},{c.Y}) left open: {why}");
        AIPlayerSpikeMod.Log($"SKILL 파들어가기: {DigFillRules.Line("left-open", c.X, c.Y, ((ObjectID)c.Obj).ToString(), $"{why} ({Key}; 메울 빚으로 남김)")}");
        AIEdge.NoteSharedEscape(new int2(c.X, c.Y), _who, refilled: false, $"owed={why}");
    }
    // Non-overlap tile faults are dropped and reported once; transient failures are owed for retry.
    private void FillFailed(DigFillCell c, AISkill place)
    {
        if (place is PlaceSkill ps && ps.TileFault && !DigFillRules.IsOverlapStale(place.Reason))
        {
            _fw.OwedN++;
            Facts.Add($"base wall ({c.X},{c.Y}) cannot be placed: {place.Reason}");
            AIPlayerSpikeMod.Log($"SKILL 파들어가기: {DigFillRules.Line("left-open", c.X, c.Y, ((ObjectID)c.Obj).ToString(), $"놓을 수 없는 칸 — 빚에 남기지 않음: {place.Reason} ({Key})")}");
            try { AIPlanner.AddEventRecord(EventRecord.BaseWorldDigFillDropped(c.X, c.Y, DigFillDropKind.PlaceFailed, detail: place.Reason), force: false); } catch { }
            return;
        }
        Owe(c, DigFillWhyKind.PlaceFailed, place.Reason);
    }

    // crossfill X3 (3-4b): the fill child on the route's fill tile `at` (kind k) from `stand` — the tile read right before (M2: walkable with no
    // wall already: planned again, no press; water over ground / a bridge: failed), the item read from the bag now (a bridge first on water,
    // else the fill block with the most: AIFillCross.Pick). true: the child is set (NextStep starts it); false: handled here — alive is
    // NextStep's answer (planned again) or false (finished)
    private bool StartCross(World server, Entity player, float now, int2 at, FillKind k, int2 stand, out bool alive)
    {
        alive = true;
        if (MoveBlindRules.FillBudgetReached(MaxFills, _crossFilled))
        {
            Finish(SkillStatus.Failed, FailureReasonFact.Fixed($"탐험 메우기 한도({MaxFills}칸)에 도달해 멈춤(지금까지 {_crossFilled}칸 메움)", "탐험 메우기 한도(#칸)에 도달해 멈춤(지금까지 #칸 메움)"));
            alive = false;
            return false;
        }
        var tr = new AITileReader(server);
        var layers = new List<TileCD>(8); tr.Read(at, out var cell, layers);
        var pv = AIFillCross.Before(cell.Walkable, cell.HasWall, AIPlaceSpot.GroundOrBridge(layers), AIPlaceSpot.FillKindOf(cell) != FillKind.None);
        if (pv == AIFillCross.Press.AlreadyFilled)
        {
            AIPlayerSpikeMod.Log(AIFillCross.Line(Key, at.x, at.y, k, "-", 0f, AIBody.WalkSpeed, "already", LayersText(server, at)));
            alive = NextStep(server, player, now, null); return false;
        }
        if (pv != AIFillCross.Press.Press) { alive = CrossFailed(server, player, now, at, k, AIFillCross.PressWords(pv), true); return false; }   // (재검수 R2: the tile's own fault)
        _limitedFill = false;
        if (k == FillKind.Water)
        {
            var pos = AIBody.Pos(server, player);
            var caps = AIFillCrossGame.Capture(server, player, pos);
            _limitedFill = caps != null && (caps.HasBagBoat || caps.RidingBoat || caps.IsSeaWater(at.x, at.y));
            if (!AIFillCross.Fillable(caps, k, at.x, at.y) || _limitedFill && caps.RemainingSeaFillBudget == 0)
            {
                AIPlayerSpikeMod.Log($"BOAT-SEA-FILL-BLOCK {at}");
                Finish(SkillStatus.Failed, "현재 수면 메우기 불가");
                alive = false;
                return false;
            }
            if (_consecutiveSeaFills == 0) _fillOrigin = AIBody.TileOf(pos);
        }
        var bag = AIFillCrossGame.Bag(server, player);
        int i = AIFillCross.Pick(bag, k);
        if (i < 0) { alive = CrossFailed(server, player, now, at, k, "가방에 이 칸을 메울 블록 없음", false); return false; }   // (재검수 R2: no fault of the tile — not kept 10 min)
        _crossItem = (ObjectID)bag[i].Id; _crossKind = k; _crossChild = true;
        _child = new PlaceSkill(_crossItem, at, false, stand) { FillMode = true, Key = $"crossfill:{at.x},{at.y}" };
        _childTarget = at;
        AIPlayerSpikeMod.Log($"SKILL 파들어가기: step {_steps}: fill {k} ({at.x},{at.y}) with {_crossItem} from ({stand.x},{stand.y}); fill tiles on route {(_plan != null ? _plan.fills.Count : 0)}, walls {(_plan != null ? _plan.walls.Count : 0)}");
        return true;
    }
    // crossfill X3 (3-4b, M1): a fill that failed — the cell banned for this walk and planned again round it (its second failure, or no way
    // round: the walk stops with "(x,y) 물을 메우지 못함: 이유")
    private string _nextCrossFailShape;
    private bool CrossFailed(World server, Entity player, float now, int2 at, FillKind k, string why, bool cellFault, string whyShape = null)
    {
        bool twice = _ban.Fail(at.x, at.y); _banned.Add(at);
        // 검수 I3 (나) · 재검수 R2: the tile's own faults count toward the kind and go into the member's 10-min book (a missing block, a stand
        // not reached, the aim, the 40 s: banned for this walk only)
        bool kindOff = cellFault && _kindFails.Fail(k);
        if (cellFault) try { AIWayLayer.Memory.NoteFill(_who, at, k, why, kindOff); } catch { }
        string ws = whyShape ?? _nextCrossFailShape ?? why; _nextCrossFailShape = null;
        string cellWords = $"({at.x},{at.y}) {AIFillCross.WordObj(k)} 메우지 못함: {why}";
        string cellShape = $"(#,#) {AIFillCross.WordObj(k)} 메우지 못함: {ws}";
        _banWhy = twice ? $"{cellWords} — 같은 칸 두 번째라 걸음을 멈춤" : kindOff ? AIFillCross.KindOffWords(k, at.x, at.y, why) : cellWords;   // 재검수 R5: the stop said as the stop
        _banWhyShape = twice ? $"{cellShape} — 같은 칸 두 번째라 걸음을 멈춤" : kindOff ? AIFillCross.KindOffShape(k, ws) : cellShape;
        Facts.Add($"fill ({at.x},{at.y}) {k} failed: {why}{(cellFault ? "" : " (not the tile's fault)")}");
        AIPlayerSpikeMod.Log($"SKILL 파들어가기: {Key} fill ({at.x},{at.y}) {k} failed: {why} — {(twice ? "the second time: the walk stops" : kindOff ? $"the second {k} failure: {k} closed for this walk (and 10 min for this member), planned again" : cellFault ? "banned for this walk (and 10 min for this member), planned again round it" : "banned for this walk only (not the tile's fault), planned again round it")}");
        AIBrain.ForgetPlan(_target);
        if (twice) { Finish(SkillStatus.Failed, SummaryFact(server, player, _banWhy, _banWhyShape)); return false; }
        return NextStep(server, player, now, null);
    }
    private string BanWhyText => _banWhy == null ? "" : $" · {_banWhy}";
    private string BanWhyShape => _banWhy == null ? "" : $" · {(_banWhyShape ?? _banWhy)}";
    // TUNNEL-FILL's layers after (e.g. "ground/0" — a wall layer there is the M2 failure)
    private static string LayersText(World server, int2 t)
    {
        try { var l = new List<TileCD>(8); new AITileReader(server).Read(t, out _, l); var s = new List<string>(); foreach (var x in l) s.Add($"{x.tileType}/{x.tileset}"); return string.Join(",", s); }
        catch { return "?"; }
    }

    private bool TargetDone(World server, Entity player, out string why, TunnelPlan plan = null)
    {
        why = "";
        var tr = new AITileReader(server);
        float3 pos = AIBody.Pos(server, player);
        if (_targetIsWall)
        {
            // judged only when the target is in view (a remembered target is not known until seen again)
            if (!AIVision.CanSee(pos, _target)) return false;
            tr.Read(_target, out var cell);
            if (!cell.HasWall && !cell.HasRoot)
            {
                if (_minedTarget) { why = $"목표 벽 ({_target.x},{_target.y}) 부숨"; return true; }
                why = $"와서 보니 목표 ({_target.x},{_target.y})에 벽이 이미 없음(기억이 옛것)";
                _goneOnArrival = true;
                return true;
            }
            return false;
        }
        if (AIBoat.IsTransitionActive || AIBoat.IsRiding(server, player) && !AIBoat.WaterAt(server, player, _target)) return false;
        if (math.distance(pos.xz, (float2)_target) <= ArriveTiles)
        {
            var checkPlan = plan ?? _plan;
            if (AIVision.CanSee(pos, _target) && checkPlan != null && checkPlan.walls.Exists(w => math.all(w.p == _target)))
            {
                tr.Read(_target, out var cell);
                if (cell.HasWall || cell.HasRoot) return false;
            }
            why = $"목표 ({_target.x},{_target.y}) 도착";
            if (_steps == 0) { ArrivedAtStart = true; ArrivedAtStartPos = pos; }
            return true;
        }
        return false;
    }

    // Picks and starts the next child step. Returns false when the skill finished (Status set).
    // crossfill2 검수 I4 (HEAD 결정): a walk to a tile (not a wall) whose tile shows an object once in view (a chest, a station —
    // the goal was set with it out of view) moves its end to the side of it: the known-walkable neighbour nearest the body; once a walk. true: moved
    private bool _retargeted;
    private bool RetargetBeside(World server, Entity player)
    {
        if (_retargeted || _targetIsWall) return false;
        float3 pos = AIBody.Pos(server, player);
        if (!AIVision.CanSee(pos, (float2)_target)) return false;
        HashSet<int2> blocked;
        try { blocked = AIObjects.BlockedInView(server, player, out _); } catch { return false; }
        if (!blocked.Contains(_target)) return false;
        try { if (AIObjects.CritterOnly(player, _target)) return false; } catch { }   // 재검수 S-g: a critter standing there moves on — not an object to walk round
        int2 best = _target; float bd = float.MaxValue;
        foreach (var d in new[] { new int2(1, 0), new int2(-1, 0), new int2(0, 1), new int2(0, -1) })
        {
            var n = _target + d;
            if (blocked.Contains(n) || !AITravel.KnownWalkable(n)) continue;
            float dd = math.distance(pos.xz, (float2)n);
            if (dd < bd) { bd = dd; best = n; }
        }
        if (math.all(best == _target)) return false;
        AIPlayerSpikeMod.Log($"SKILL 파들어가기: {Key} the target ({_target.x},{_target.y}) holds an object now in view — the walk ends beside it at ({best.x},{best.y})");
        Facts.Add($"target ({_target.x},{_target.y}) holds an object: walked to its side ({best.x},{best.y})");
        _retargeted = true; _target = best; _plan = null;
        DropTicket(ref _ahead, _aheadAsk0); DropTicket(ref _pending, _pendingAsk0);
        return true;
    }

    private bool NextStep(World server, Entity player, float now, TunnelPlan plan)
    {
        if (RetargetBeside(server, player)) plan = null;   // crossfill2 검수 I4: the end moved beside an object — planned again to it
        if (TargetDone(server, player, out string doneWhy, plan))
        {
            if (TryFill(server, player, now, true)) return true;   // 파고메우기: the walk over — the cells dug are filled first (this step again after each)
            if (_goneOnArrival) Finish(SkillStatus.Failed, SummaryFact(server, player, doneWhy, "와서 보니 목표 (#,#)에 벽이 이미 없음(기억이 옛것)"), SkillEnd.TargetGone);
            else Finish(SkillStatus.Done, Summary(server, player, doneWhy));
            return false;
        }
        bool walkedOn = false;
        if (plan == null)
        {
            // 모드성능 S5: the rest of a first leg (no search), else the plan from the path worker — the walk holds while it is searched
            if (ContinueLeg(server, player, out var rest)) { plan = rest; walkedOn = true; }
            else
            {
                if (!TryPlan(server, player, out plan, out string why)) return true;
                if (plan == null) { SummaryTail(server, player, out string sTail, out string sTailShape); Finish(SkillStatus.Failed, NoteWalk(WalkFailWords.Of("", why + FillWhyText + sTail, null, null, "", NavFail.None, null, "", (_lastPlanShape ?? why) + FillWhyShape + sTailShape))); return false; }
                // 검수 H1: a plan measured ahead (before the body reached the gate and saw past it) that finds no closer tile is not a stop —
                // planned once more from here with what is in view now (its asks set back); only that plan's "no closer" stops the walk
                if (AITrip.NoCloserReplan(plan != null && plan.noCloser, _planAhead))
                {
                    _planAhead = false; SetAsks(_planAsk0);
                    AIPlayerSpikeMod.Log($"SKILL 파들어가기: step {_steps}: the plan measured ahead finds no closer tile — planned again here with the ground now in view");
                    if (!TryPlan(server, player, out plan, out why)) return true;
                    if (plan == null) { SummaryTail(server, player, out string sTail, out string sTailShape); Finish(SkillStatus.Failed, NoteWalk(WalkFailWords.Of("", why + FillWhyText + sTail, null, null, "", NavFail.None, null, "", (_lastPlanShape ?? why) + FillWhyShape + sTailShape))); return false; }
                }
            }
        }
        // crossfill2 검수5 M3 (I1의 같은 규칙): the retreat that fills — a pocket's leg goes back to its old edge leg when that
        // mines and breaks nothing, as the option chose it (TunnelPlan.RetreatLeg); other walks: the plan as it is
        if (!walkedOn && FillRetreat && plan.ShutLeg) plan = plan.RetreatLeg;
        _lastWalkDone = false;
        // crossfill2 검수 S1: the walk that fills but mines nothing (the retreat that fills: CloseWall WallsClosed) breaks no root or object either — a plan
        // that would: stopped with the fact (the walls are closed by CloseWall; the breaks are not a wall)
        if (ReferenceEquals(_preClose, WallsClosed) && plan.breaks.Count > 0) { Finish(SkillStatus.Failed, SummaryFact(server, player, "메우며 물러나는 길이 이제 부술 것을 지나야 함 — 멈춤", "메우며 물러나는 길이 이제 부술 것을 지나야 함 — 멈춤")); return false; }
        if (!walkedOn && !TripLeg(server, player, plan)) return TripStop(server, player);   // 모드성능 S5: a new leg; the stop rule
        if (NoExplosive && AIExploreJudge.RouteRefused(plan.RiskText(server)))
        {
            if (!AvoidExplosive)
            {
                var round = AITunnel.Plan(server, player, _target, out _, allowEdge: _allowEdge, walkOnly: WalkOnly, noExplosive: true, closeWall: CloseWall, legHint: _trip?.Hint ?? _walkHint, banFill: BanFillNow, maxFills: RemainingMaxFills, extraAvoidZones: AvoidFled ? ExtraAvoidZonesNowFor(server, player, _target) : null);
                if (round != null && !round.noCloser && !AIExploreJudge.RouteRefused(round.RiskText(server)) && AIDetonateRules.AvoidWayOk(round.path.Count, plan.path.Count))
                {
                    int diff = round.path.Count - plan.path.Count;
                    AIPlayerSpikeMod.Log($"SKILL 파들어가기: step {_steps}: explosive wall on route ({plan.path.Count} tiles) — detouring round ({round.path.Count} tiles, {AIDetonateRules.FormatDelta(diff)})");
                    Facts.Add($"explosive detour: {plan.path.Count}->{round.path.Count} tiles");
                    AvoidExplosive = true;
                    DropTicket(ref _ahead, _aheadAsk0);
                    DropTicket(ref _pending, _pendingAsk0);
                    plan = round;
                    if (!walkedOn && !TripLeg(server, player, round)) return TripStop(server, player);
                }
            }
            if (AIExploreJudge.RouteRefused(plan.RiskText(server)))
            {
                string stop = AIDetonateRules.ExplosiveStopFor(_steps);
                AIPlayerSpikeMod.Log($"SKILL 파들어가기: {stop}");
                AIBrain.ForgetPlan(_target);
                Finish(SkillStatus.Failed, Summary(server, player, stop));
                return false;
            }
        }
        if (EdgeOk != null && AIEdge.AnyPlanActive)
        {
            var edgeOk = new HashSet<(int x, int y)>(); foreach (var e in EdgeOk) edgeOk.Add((e.x, e.y));
            var edge = AIBaseGuard.EdgeWallsOn(plan.walls.ConvertAll(w => (w.p.x, w.p.y)), t => AIEdge.WallFact(new int2(t.x, t.y)), edgeOk);
            if (edge.Count > 0)
            {
                string stop = AIBaseGuard.DigEdgeStopText(edge);
                string stopShape = AIBaseGuard.DigEdgeStopShape(edge);
                AIPlayerSpikeMod.Log($"SKILL 파들어가기: {stop}");
                try { AIPlaceGoal.NoteStop(stop); } catch (Exception e) { AIPlayerSpikeMod.LogError("place: note stop failed", e); }
                // 검수 E3: this target's cached route is dropped, so the next option for it plans afresh: it comes back
                // only with the edge walls in its facts and EdgeOk (not offered again blind; a choice of it goes on); the
                // failure also counts toward leaving the key out (AIBrain fails)
                AIBrain.ForgetPlan(_target);
                Finish(SkillStatus.Failed, SummaryFact(server, player, stop, stopShape));
                return false;
            }
        }
        _plan = plan;
        _steps++;
        _childMine = false;
        if (plan.usesBoat)
        {
            bool? started = BoatSegment(server, player, now, plan);
            if (started.HasValue) return started.Value;
        }
        if (plan.walls.Count == 0 && plan.fills.Count == 0)
        {
            if (_openIsEnough && !plan.partial) { Finish(SkillStatus.Done, Summary(server, player, "길이 열림(이제 걸어서 갈 수 있음)")); return false; }
            // Long walks go in segments along the planned (known-tile) route: the game's pathfinding searches 40
            // tiles around, and each segment end is a replanning point.
            int last = Math.Min(plan.path.Count, MaxWalkSegment) - 1;
            int2 wpt = _target; bool cut30 = false;
            if (last >= 0)
            {
                int reach = WalkableUpTo(server, player, plan.path, last);
                if (reach < 0) return WalkMismatch(server, player, plan.path[0], now);
                wpt = plan.path[reach]; cut30 = reach == last && plan.path.Count > MaxWalkSegment;   // (재검수 사소 A: as the before-wall walk and the retreat — the route goes on past the 30th tile)
                if (reach < last) AIPlayerSpikeMod.Log($"SKILL 파들어가기: step {_steps}: walk cut at ({wpt.x},{wpt.y}): route tile ({plan.path[reach + 1].x},{plan.path[reach + 1].y}) not observed walkable");
            }
            // fardest 2: a segment's end an object holds — the nearest standable tile in range; the dig's tolerance for a 30-tile cut or a moved
            // end only (검수 사소 4: a walk cut before an unseen tile goes up to it as before — 1.2 short of it, the next plan gave it again: no progress)
            bool moved = false;
            if (!math.all(wpt == _target)) wpt = TunnelSkill.RangeEnd(this, $"SKILL 파들어가기: step {_steps}", server, player, wpt, null, out moved);
            bool seg = !math.all(wpt == _target);
            if (!math.all(wpt == _target)) AIPlayerSpikeMod.Log($"SKILL 파들어가기: step {_steps}: walk segment to ({wpt.x},{wpt.y}) (route {plan.path.Count} tiles, open)");
            return StartWalkSegment(server, player, now, wpt, seg ? _what + " 경유" : _what, AIFarDest.SegmentTolerance(seg && (cut30 || moved)), -1);
        }
        else
        {
            // crossfill X3 (3-4): the first on the route of the walls and the fill tiles (none filled: the first wall, as before)
            int wIdx = plan.walls.Count > 0 ? plan.path.IndexOf(plan.walls[0].p) : int.MaxValue;
            int fIdx = plan.fills.Count > 0 ? plan.path.IndexOf(plan.fills[0].p) : int.MaxValue;
            bool fillFirst = fIdx >= 0 && fIdx < (wIdx < 0 ? int.MaxValue : wIdx);
            (int2 p, ObjectID obj, int hits) w = fillFirst ? (plan.fills[0].p, ObjectID.None, 0) : plan.walls[0];
            int idx = fillFirst ? fIdx : plan.path.IndexOf(w.p);
            float3 pos = AIBody.Pos(server, player);
            int2 before = AIEdge.StandTile(server, pos);
            if (idx > 0)
            {
                int last = Math.Min(idx - 1, MaxWalkSegment - 1);
                int reach = WalkableUpTo(server, player, plan.path, last);
                // a cut walk that would not move the AI cannot reach the wall: the plan and the walk disagree
                if (reach < 0 || (reach < last && math.distance(pos.xz, (float2)plan.path[reach]) <= 1.0f)) return WalkMismatch(server, player, plan.path[reach + 1], now);
                before = plan.path[reach];
                if (reach < last) AIPlayerSpikeMod.Log($"SKILL 파들어가기: step {_steps}: walk cut at ({before.x},{before.y}): route tile ({plan.path[reach + 1].x},{plan.path[reach + 1].y}) not observed walkable");
            }
            if (fillFirst && idx > 0 && _consecutiveSeaFills > 0 && !_waterFilled.Contains(before)
                && !before.Equals(_fillOrigin) && !AIBody.TileOf(pos).Equals(before))
                return StartWalkSegment(server, player, now, before, "수역 사이 육지", 0.3f, -1);
            if (idx > 0 && math.distance(pos.xz, (float2)before) > 1.0f)
            {
                // The route is open up to the first wall: walk there first (the wall may still be out of view).
                // fardest 2: a segment cut before the tile in front of the wall (30 tiles, an unseen tile) is a point on the way — its end in range;
                // the dig's tolerance for a 30-tile cut or a moved end only (검수 사소 4, as the open walk)
                bool seg = !math.all(before == plan.path[idx - 1]), moved = false;
                bool cut30 = seg && idx - 1 > MaxWalkSegment - 1 && math.all(before == plan.path[MaxWalkSegment - 1]);
                if (seg) before = TunnelSkill.RangeEnd(this, $"SKILL 파들어가기: step {_steps}", server, player, before, null, out moved);
                AIPlayerSpikeMod.Log($"SKILL 파들어가기: step {_steps}: walk to ({before.x},{before.y}) before {(fillFirst ? $"fill tile {plan.fills[0].kind}" : $"wall {w.obj}")} ({w.p.x},{w.p.y}); walls left on route {plan.walls.Count}, est hits {plan.totalHits}{(plan.fills.Count > 0 ? $", fill tiles {plan.fills.Count}" : "")}");
                return StartWalkSegment(server, player, now, before, "굴 입구", AIFarDest.SegmentTolerance(cut30 || moved), AIBody.ChooseSlot(server, player, true, out _));
            }
            else if (!WalkOnly && !UserCommand && AIBrain.DestApproachWalkOnlyForBody)
            {
                Finish(SkillStatus.Failed, SummaryFact(server, player, "기지 안 벽 보호(WalkOnly) 접근 중이라 벽 파기·메우기 중단", "기지 안 벽 보호(WalkOnly) 접근 중이라 벽 파기·메우기 중단"));
                return false;
            }
            else if (fillFirst) { if (!StartCross(server, player, now, w.p, plan.fills[0].kind, before, out bool alive)) return alive; }   // crossfill X3: the fill child (none set: planned again or finished — alive as NextStep says)
            else
            {
                // 2026-11-08 (AIPathBreak): a big root or a natural object on the route is broken like a wall is mined
                bool brk = plan.breaks.TryGetValue(w.p, out var bk);
                bool isTargetWall = _targetIsWall && math.all(w.p == _target);
                if (!isTargetWall && AIVision.CanSee(pos, w.p))
                {
                    var liveTr = new AITileReader(server);
                    bool obstacleGone;
                    if (!brk) { liveTr.Read(w.p, out var liveCell); obstacleGone = !liveCell.HasWall; }
                    else if (bk.kind == PathBreak.RootTile) obstacleGone = !RootSkill.IsRoot(liveTr, w.p);
                    else obstacleGone = !BreakSkill.IsAlive(server.EntityManager, bk.e);
                    if (obstacleGone)
                    {
                        if (TryConsumeTargetGone(w.p))
                        {
                            AIPlayerSpikeMod.Log($"SKILL 파들어가기: step {_steps}: midway {(brk ? bk.kind.ToString() : "wall")} ({w.p.x},{w.p.y}) already gone before child start — refreshing view and replanning");
                            return ReplanFresh(server, player, now);
                        }
                        Finish(SkillStatus.Failed, SummaryFact(server, player, $"경유 장애물 ({w.p.x},{w.p.y}) 상태 불일치 재계획 한도 초과", "경유 장애물 (#,#) 상태 불일치 재계획 한도 초과", $"({w.p.x},{w.p.y})"));
                        return false;
                    }
                }
                if (!brk)
                {
                    if (AIVision.CanSee(pos, w.p))
                    {
                        var immTr = new AITileReader(server);
                        immTr.Read(w.p, out var immCell);
                        if (immCell.HasWall && immCell.HasImmune)
                        {
                            AITravel.ObserveView(server, player, true);
                            AIBrain.ForgetPlan(_target);
                            if (_targetIsWall && math.all(w.p == _target))
                            {
                                Finish(SkillStatus.Failed, SummaryFact(server, player, AIMapWhy.ImmuneWallReason, AIMapWhy.ImmuneWallReason));
                                return false;
                            }
                            if ((_immuneReplanned ?? (_immuneReplanned = new HashSet<int2>())).Add(w.p))
                            {
                                AIPlayerSpikeMod.Log($"SKILL 파들어가기: step {_steps}: midway wall ({w.p.x},{w.p.y}) is immune; replanning detour");
                                return NextStep(server, player, now, null);
                            }
                            SetWorkKey(Key, FailureWorkKeyFact.Named(Key, "dig:#,#"));
                            Finish(SkillStatus.Failed, SummaryFact(server, player, $"경유 벽 ({w.p.x},{w.p.y})이 {AIMapWhy.ImmuneWallReason}", "경유 벽 (#,#)이 " + AIMapWhy.ImmuneWallReason, $"({w.p.x},{w.p.y})"));
                            return false;
                        }
                    }
                    bool inEdgeOk = EdgeOk != null && EdgeOk.Contains(w.p);
                    string edgeStop = AIBaseGuard.TunnelMineProtectedWallStop(AIEdge.IsProtectedWall(w.p), _targetIsWall && math.all(w.p == _target), _allowEdge, inEdgeOk);
                    if (edgeStop != null)
                    {
                        AIPlayerSpikeMod.Log($"SKILL 파들어가기: protected wall stop at ({w.p.x},{w.p.y}): {edgeStop}");
                        AIBrain.ForgetPlan(_target);
                        Finish(SkillStatus.Failed, SummaryFact(server, player, edgeStop, edgeStop));
                        return false;
                    }
                }
                else if (bk.kind == PathBreak.RootTile)
                {
                    bool inEdgeOk = EdgeOk != null && EdgeOk.Contains(w.p);
                    string edgeStop = AIBaseGuard.TunnelBreakProtectedRootStop(AIEdge.IsProtectedRoot(w.p), _allowEdge, inEdgeOk);
                    if (edgeStop != null)
                    {
                        AIPlayerSpikeMod.Log($"SKILL 파들어가기: protected root stop at ({w.p.x},{w.p.y}): {edgeStop}");
                        AIBrain.ForgetPlan(_target);
                        Finish(SkillStatus.Failed, SummaryFact(server, player, edgeStop, edgeStop));
                        return false;
                    }
                }
                FailureReasonFact? limitFact = !brk ? AIGathering.WallLimitFact(server, player, w.p, "TunnelSkill 다음 파괴 자식 시작 전")
                    : bk.kind == PathBreak.RootTile ? AIGathering.RootLimitFact(server, player, w.p, "TunnelSkill 길의 큰 뿌리") : (FailureReasonFact?)null;
                if (limitFact.HasValue) { ObserveOnce("explicit-max:" + w.p, limitFact.Value.Text); Finish(SkillStatus.Failed, SummaryFact(server, player, limitFact.Value.Text, limitFact.Value.Shape)); return false; }
                _childMine = !brk && _fw.FillOn && IsFillCell(w.p, w.obj);
                _child = !brk ? new MineSkill(w.p, false) { NoPickupWait = DigFillRules.MineNoPickupWait(_targetIsWall && math.all(w.p == _target), _childMine) }
                    : bk.kind == PathBreak.RootTile ? (AISkill)new RootSkill(w.p) : new BreakSkill(bk.e) { OnRoute = true };   // 첫채집 2-2: a host-kept rare find broken here is told
                _childTarget = w.p;
                _childObj = w.obj; _childHits = w.hits;
                AIPlayerSpikeMod.Log($"SKILL 파들어가기: step {_steps}: mine {w.obj} ({w.p.x},{w.p.y}) ~{w.hits} hits; walls left on route {plan.walls.Count}, est hits {plan.totalHits}{(_childMine ? (_fw.FillMode && !_openIsEnough && !(_targetIsWall && math.all(w.p == _target)) ? " (base wall: filled once past)" : " (base wall: owed at the end)") : "")}");
            }
        }

        _child.StartTime = now;
        _child.StartPos = AIBody.Pos(server, player);
        bool ok;
        try { ok = _child.Start(server, player, now); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("SKILL 파들어가기: child start threw", e); ok = false; _child.Status = SkillStatus.Failed; _child.Reason = e.GetType().Name; }
        if (!ok || _child.Status != SkillStatus.Running)
        {
            if (_child.Status == SkillStatus.Running) _child.Status = SkillStatus.Failed;
            return ChildEnded(server, player, now);
        }
        return true;
    }

    // 실기 D4 (2026-11-09): a walk step ends on a route tile the walk skill accepts, over route tiles it accepts (AITravel:
    // observed walkable by this character; the view is recorded first, as AIFastWalkRunner.Start does). The planner prices
    // out-of-view open tiles by the same map, so a fresh plan is never cut; this keeps a plan that disagrees from starting
    // a walk that fails at once. The farthest such index <= last, -1 when the first route tile is not one.
    private static int WalkableUpTo(World server, Entity player, List<int2> path, int last)
    {
        AITravel.ObserveView(server, player, true);
        int i = -1;
        // 이동탐험 커밋 5 실기(2026-11-15 ⑤): a host door the move rules let through is walked as the navigator's allowed tile
        // takes it (the saved map keeps own doors only, 검수 4 K6) — false with the hook off (PassDoorTile = IsWalkDoorTile)
        while (i < last && (AITravel.KnownWalkable(path[i + 1]) || AIEdge.PassDoorTile(path[i + 1]) && !AIEdge.IsWalkDoorTile(path[i + 1]))) i++;
        return i;
    }

    private static bool HasMineableWall(AITileReader tr, int2 t) { tr.Read(t, out var cell); return cell.HasWall && !cell.HasImmune; }

    // The plan says open where the walk cannot go: the cached route to this target is dropped (the next option plans
    // afresh) and the skill stops with that fact, instead of a walk child failing at 0.0 s.
    // 검수 3 M2: the fact as observed — a tile this character saw blocked since the plan (a critter, an object, a wall) is said so; only
    // a tile it never saw walkable is "no memory of it"
    // critterpass C: a tile held only by a critter (one that still counts blocked: its body collides) does not end the dig — the plan and
    // the next leg go, the dig waits and plans again (CritterRetry; at most AICritterWalk.MaxRetries a dig)
    private bool WalkMismatch(World server, Entity player, int2 at, float now)
    {
        if (CritterRetry(server, player, now, "plan/walk mismatch", at)) return true;
        if (_walkMismatchReplans < MaxWalkMismatchReplan)
        {
            _walkMismatchReplans++;
            AIPlayerSpikeMod.Log($"SKILL 파들어가기: plan/walk mismatch at ({at.x},{at.y}) — refreshing view and replanning ({_walkMismatchReplans}/{MaxWalkMismatchReplan})");
            return ReplanFresh(server, player, now);
        }
        bool shut = AITravel.MapState(at) == AITravel.MapBlocked;
        AIPlayerSpikeMod.Log($"SKILL 파들어가기: plan/walk mismatch at ({at.x},{at.y}): planned open, {(shut ? "observed blocked now" : "not observed walkable")}");
        AIBrain.ForgetPlan(_target);
        Finish(SkillStatus.Failed, SummaryFact(server, player,
            shut
                ? $"계획한 길의 칸 ({at.x},{at.y})이 지금 막힌 칸으로 관측됨(계획한 뒤 바뀜; 계획을 버림, 다시 계획해야 함)"
                : $"계획한 길의 칸 ({at.x},{at.y})을 걸을 수 있다고 직접 관측한 기억이 없음(계획을 버림, 다시 계획해야 함)",
            shut
                ? "계획한 길의 칸 (#,#)이 지금 막힌 칸으로 관측됨(계획한 뒤 바뀜; 계획을 버림, 다시 계획해야 함)"
                : "계획한 길의 칸 (#,#)을 걸을 수 있다고 직접 관측한 기억이 없음(계획을 버림, 다시 계획해야 함)"));
        return false;
    }

    // critterpass C (2026-11-26, Core/AICritterWalk.Retry): tile t stopped the walk and is held only by a critter in view now (blocked: its
    // body collides with the player's; the ground under it walkable) — while retries are left the stale plan and the next leg measured ahead
    // are dropped, the dig waits AICritterWalk.WaitSeconds (Tick, the critter moves on) and plans again from where it stands (true: the dig goes
    // on). Each retry is one line; spent, one line and false (the dig ends as before)
    private readonly AICritterWalk.Retry _critterRetry = new AICritterWalk.Retry();
    private bool CritterRetry(World server, Entity player, float now, string where, int2 t)
    {
        var ob = ViewBlocked(server, player);
        return Retried(player, _critterRetry, CritterHeld(server, player, t, ob), now, t, ob,
            (what, n) => AICritterWalk.RetryLine(_steps, where, t.x, t.y, what, n), what => AICritterWalk.SpentLine(_steps, where, t.x, t.y, what),
            n => $"critter on ({t.x},{t.y}): waited and planned again ({n}/{AICritterWalk.MaxRetries})");
    }
    private static HashSet<int2> ViewBlocked(World server, Entity player)
    {
        try { return AIObjects.BlockedInView(server, player, out _); } catch { return null; }
    }
    // the one body of the critter and the object retries (fardest 검수 사소 8): taken — the line, the fact, the stale plan and the next leg
    // dropped (true: the dig goes on and plans again; the critter's waits first in Tick); spent — the line, false; not held — false, nothing said
    private bool Retried(Entity player, AICritterWalk.Retry r, bool held, float now, int2 t, HashSet<int2> ob, Func<string, int, string> retryLine, Func<string, string> spentLine, Func<int, string> fact)
    {
        var o = r.Take(held, now);
        if (o == AICritterWalk.Outcome.NotCritter) return false;
        string what = AIObjects.BlockWhat(player, t, ob);
        if (o == AICritterWalk.Outcome.Spent) { AIPlayerSpikeMod.Log(spentLine(what)); return false; }
        AIPlayerSpikeMod.Log(retryLine(what, r.Count));
        Facts.Add(fact(r.Count));
        _plan = null; _lastWalkDone = false;
        DropTicket(ref _ahead, _aheadAsk0); DropTicket(ref _pending, _pendingAsk0);
        return true;
    }
    // fardest 3 (Core/AIFarDest; 2026-11-25 걷기불일치-고침 impl.md 4절 'B 동작 고침'): a walk that found no way because an object (no critter: those
    // wait, CritterRetry) holds a route tile in view now does not end the dig — the stale plan and the next leg go and it plans again at once
    // from where it stands, the object now in the planner's view (the same Retry as the critter's, no wait; at most AIFarDest.MaxRetries a dig).
    // Each retry is one line; spent, one line and false (the dig ends)
    private readonly AICritterWalk.Retry _objectRetry = new AICritterWalk.Retry(AIFarDest.RetryWait);
    private bool ObjectRetry(World server, Entity player, float now, string where, int2 t)
    {
        var ob = ViewBlocked(server, player);
        bool held = false;
        try { held = ob != null && ob.Contains(t) && !AIObjects.CritterOnly(player, t); } catch { }
        return Retried(player, _objectRetry, held, now, t, ob,
            (what, n) => AIFarDest.RetryLine(_steps, where, t.x, t.y, what, n), what => AIFarDest.SpentLine(_steps, where, t.x, t.y, what),
            n => $"object on ({t.x},{t.y}): planned again ({n}/{AIFarDest.MaxRetries})");
    }
    // a tile in the blocked tiles of the view only because of a critter, over walkable ground (a critter over water is the water's)
    private static bool CritterHeld(World server, Entity player, int2 t, HashSet<int2> ob)
    {
        try { return ob != null && ob.Contains(t) && AIObjects.CritterOnly(player, t) && new AITileReader(server).Walkable(t); }
        catch { return false; }
    }

    // walkfix B: the first route tile of the plan up to the walk's end that is blocked now — an object in view (AIObjects.BlockWhat: its id,
    // a critter only, a stuck mark) or a tile the walk does not take (the travel map) — and what holds it; the log's words only
    // (critterpass C: blockedAt, the tile — null when none)
    private string RouteBlockWords(World server, Entity player, out int2? blockedAt)
    {
        blockedAt = null;
        if (_plan == null || _plan.path.Count == 0) return "no route in hand";
        HashSet<int2> ob = null;
        try { ob = AIObjects.BlockedInView(server, player, out _); } catch { }
        int end = _plan.path.IndexOf(_childTarget); if (end < 0) end = _plan.path.Count - 1;
        for (int i = 0; i <= end; i++)
        {
            var t = _plan.path[i];
            bool obj = ob != null && ob.Contains(t) && !math.all(t == _target);   // (the walk takes an object on its target: AIWalkStep)
            if (!obj && (AITravel.KnownWalkable(t) || AIEdge.PassDoorTile(t))) continue;
            blockedAt = t;
            return $"route tile ({t.x},{t.y}) blocked: {AIObjects.BlockWhat(player, t, ob)}";
        }
        return "no route tile up to its end reads blocked now";
    }

    // Records a dug placed-wall cell once when a MineSkill child breaks the wall (covering normal completion and cuts).
    private void NoteBrokenMineChild(World server, AISkill child, bool confirmedDone)
    {
        if (!(child is MineSkill ms) || !_childMine) return;
        _childMine = false;
        bool broken = confirmedDone || ms.WallBroken;
        if (!broken && server != null)
        {
            bool ok = AIWallData.TryReadLoadedWall(server, _childTarget, out bool loaded, out bool hasWall, out _);
            broken = ok && loaded && !hasWall;
        }
        if (!broken) return;
        var k = _fw.Mined(_childTarget.x, _childTarget.y, (int)_childObj, 1, true, _targetIsWall && math.all(_childTarget == _target), true);
        if (k != DigFillRules.Mined.None)
        {
            AIPlayerSpikeMod.Log($"SKILL 파들어가기: {DigFillRules.Line("opened", _childTarget.x, _childTarget.y, _childObj.ToString(), $"{(k == DigFillRules.Mined.Fill ? _fw.Why : "메우지 않고 걸음 끝에 빚으로 남김")} ({Key})")}");
            AIEdge.NoteSharedEscape(_childTarget, _who, refilled: false, $"opened={_childObj}");
        }
        if (_fw.RecloseAfterMine())
        {
            CloseWall = _fw.CountOthers(_placedWall, _preClose);
            _allowEdge = _initAllowEdge; EdgeOk = _initEdgeOk;
            DropTicket(ref _ahead, _aheadAsk0); DropTicket(ref _pending, _pendingAsk0); _plan = null;
        }
    }

    // Starts a planned-route walk segment using the shared runner.
    private bool StartWalkSegment(World server, Entity player, float now, int2 target, string what, float tolerance, int holdSlot)
    {
        _childTarget = target;
        _segHoldSlot = holdSlot;
        if (_segWalk.Start(server, player, target, what, tolerance, allowBlockedTarget: false, now, out _, out string failReason, boatMode: AIBoat.IsRiding(server, player)))
            return true;
        _segHoldSlot = -1;
        AIPlayerSpikeMod.Log($"SKILL 파들어가기: child 걷기 goto:{target.x},{target.y} 실패: {failReason}");
        if (RetargetBeside(server, player)) return NextStep(server, player, now, null);
        if (!math.all(target == _target) && _walkMismatchReplans < MaxWalkMismatchReplan)
        {
            _walkMismatchReplans++;
            AIPlayerSpikeMod.Log($"SKILL 파들어가기: midway walk segment start failed for ({target.x},{target.y}) — refreshing view and replanning ({_walkMismatchReplans}/{MaxWalkMismatchReplan})");
            return ReplanFresh(server, player, now);
        }
        int2 at = AIEdge.StandTile(server, AIBody.Pos(server, player));
        string lead = $"({at.x},{at.y})에 서서 ({target.x},{target.y}) 쪽으로 가다가 같은 곳에서 실행 실패: ";
        string leadShape = "(#,#)에 서서 (#,#) 쪽으로 가다가 같은 곳에서 실행 실패: ";
        Walk = null;
        Stop = WalkStop.None;
        StopFacts = null;
        Finish(SkillStatus.Failed, SummaryFact(server, player, lead + failReason, leadShape + failReason), SkillEnd.None);
        return false;
    }

    // Retry temporary blockers before refreshing a boat route or propagating the walk failure.
    private bool WalkSegmentFailed(World server, Entity player, float now, in FastWalkStepResult res)
    {
        _segHoldSlot = -1;
        _lastWalkDone = false;
        string reason = res.FailWords?.Reason ?? "";
        AIPlayerSpikeMod.Log($"SKILL 파들어가기: child 걷기 goto:{_childTarget.x},{_childTarget.y} 실패: {reason}");
        if (RetargetBeside(server, player)) return NextStep(server, player, now, null);
        if (res.FailEnd == SkillEnd.NoPath)
        {
            AIPlayerSpikeMod.Log($"SKILL 파들어가기: step {_steps}: the walk to ({_childTarget.x},{_childTarget.y}) found no way — {RouteBlockWords(server, player, out int2? blockedAt)}");
            if (blockedAt.HasValue && CritterRetry(server, player, now, "the walk found no way", blockedAt.Value)) return true;
            if (blockedAt.HasValue && ObjectRetry(server, player, now, "the walk found no way", blockedAt.Value)) return true;
        }
        int2 k = _childTarget;
        bool replanBoat = _walkMismatchReplans < MaxWalkMismatchReplan && (_plan?.usesBoat == true || AIBoat.IsRiding(server, player));
        if (!replanBoat)
        {
            int2 at = AIEdge.StandTile(server, AIBody.Pos(server, player));
            string lead = $"({at.x},{at.y})에 서서 ({k.x},{k.y}) 쪽으로 가다가 같은 곳에서 실행 실패: ";
            string leadShape = "(#,#)에 서서 (#,#) 쪽으로 가다가 같은 곳에서 실행 실패: ";
            SummaryTail(server, player, out string tail, out string tailShape);
            Stop = WalkStop.None;
            StopFacts = null;
            Finish(SkillStatus.Failed, NoteWalk(WalkFailWords.Carry(res.FailWords, reason, lead, tail, leadShape, tailShape, $"({at.x},{at.y})")), res.FailEnd);
            return false;
        }
        _walkMismatchReplans++;
        AIPlayerSpikeMod.Log($"BOAT-REPLAN 구간 ({k.x},{k.y}) 이동 실패, 시야 갱신 후 재계획 ({_walkMismatchReplans}/{MaxWalkMismatchReplan})");
        return ReplanFresh(server, player, now);
    }

    // Handles a finished child; returns false when this skill finished.
    private bool ChildEnded(World server, Entity player, float now)
    {
        var c = _child;
        _child = null;
        _lastWalkDone = false;
        try { c.Cleanup(server); } catch { }
        string st = c.Status == SkillStatus.Done ? "완료" : c.Status == SkillStatus.Failed ? "실패" : "취소";
        AIPlayerSpikeMod.Log($"SKILL 파들어가기: child {c.Name} {c.Key} {st}: {c.Reason}");
        if (_crossChild)
        {
            // crossfill X3 (3-4b): a fill ended — TUNNEL-FILL (3-2), then on (filled), the walk's end (down) or the cell banned and planned again
            _crossChild = false;
            var at = _childTarget;
            bool already = c.End == SkillEnd.TargetGone;
            AIPlayerSpikeMod.Log(AIFillCross.Line(Key, at.x, at.y, _crossKind, _crossItem.ToString(), now - c.StartTime, AIBody.WalkSpeed,
                already ? "already" : c.Status == SkillStatus.Done ? "filled" : "fail:" + (c.Reason ?? "").Replace(' ', '_'), LayersText(server, at)));
            if (c.Status == SkillStatus.Done)
            {
                _lastProgress = now;
                if (!already)
                {
                    _crossFilled++;
                    if (_limitedFill)
                    {
                        _waterFilled.Add(at);
                        AIBoat.S.FilledWater = _waterFilled;
                        AIBoat.S.SeaFillBudget = Math.Max(0, AIBoatRules.SeaWaterMaxFillWidth - ++_consecutiveSeaFills);
                        DropTicket(ref _ahead, _aheadAsk0);
                    }
                }
                Facts.Add($"{_crossKind} ({at.x},{at.y}) {(already ? "already filled" : $"filled with {_crossItem}")}");
                if (_plan != null && !_plan.partial && _plan.front.ConfirmedDetour) _lastWalkDone = true;
                return NextStep(server, player, now, null);
            }
            if (c.End == SkillEnd.TargetGone)
            {
                _crossCutPresses = false;
                _lastProgress = now;
                Facts.Add($"{_crossKind} ({at.x},{at.y}) already filled");
                if (TryConsumeTargetGone(at))
                    return ReplanFresh(server, player, now);
                Finish(SkillStatus.Failed, SummaryFact(server, player, $"경유 메우기 ({at.x},{at.y}) 상태 불일치 재계획 한도 초과", "경유 메우기 (#,#) 상태 불일치 재계획 한도 초과", $"({at.x},{at.y})"));
                return false;
            }
            if (c.End == SkillEnd.Down) { Finish(SkillStatus.Failed, SummaryFact(server, player, "AI가 쓰러짐", "AI가 쓰러짐"), SkillEnd.Down); return false; }
            bool cellFault = c is PlaceSkill fps && (fps.TileFault || fps.FillCellFault) || _crossCutPresses; _crossCutPresses = false;   // 재검수 R2: the tile's fault (it refused the item, a wall stood, the block left no ground, the game refused 4 presses) — not a stand / aim / the time
            _nextCrossFailShape = c.ResolveFailure().Shape;
            return CrossFailed(server, player, now, at, _crossKind, c.Reason, cellFault);
        }
        if (_fillChild)
        {
            // 파고메우기: a fill ended — filled, or owed (the walk goes on either way; down ends it as any child's)
            _fillChild = false; var cell = _fw.FillCell;
            bool filledOk = c.Status == SkillStatus.Done || DigFillRules.DebtAlreadyResolved(c.End);
            _fw.FillEnded(filledOk);
            if (filledOk)
            {
                _lastProgress = now;
                bool alreadyWall = c.End == SkillEnd.TargetGone;
                Facts.Add($"base wall ({cell.X},{cell.Y}) {(alreadyWall ? "already filled" : "filled")}");
                AIPlayerSpikeMod.Log($"SKILL 파들어가기: {DigFillRules.Line("filled", cell.X, cell.Y, _fillBlock.ToString(), alreadyWall ? $"{Key} (already wall)" : Key)}");
                AIEdge.NoteSharedEscape(new int2(cell.X, cell.Y), _who, refilled: true, alreadyWall ? "already-wall" : $"block={_fillBlock}");
            }
            else if (c.End == SkillEnd.Down) { Owe(cell, DigFillWhyKind.Other, "AI가 쓰러짐"); Finish(SkillStatus.Failed, SummaryFact(server, player, "AI가 쓰러짐", "AI가 쓰러짐"), SkillEnd.Down); return false; }
            else FillFailed(cell, c);
            return NextStep(server, player, now, null);
        }
        if (c.Status == SkillStatus.Done || BreakSkill.GoneOther(c))   // 검수 1 중2 (c): an object someone else broke is out of the way as well
        {
            if (c is MineSkill || c is RootSkill || c is BreakSkill) { _wallsMined++; if (math.all(_childTarget == _target)) _minedTarget = true; }
            if (c is RootSkill && c.Status == SkillStatus.Done) AIFarm.ReleaseAccessHoldsAfterRootCut(_childTarget);
            // farleg F0 (D1 실기 확인): a wall mined on a trip — the plan's cost 1 + 2·hits against the time it took, as walking tiles (WalkSpeed)
            if (c is MineSkill && _trip != null) AIPlayerSpikeMod.Log(AIWindowLeg.DigWords(Key, _childTarget.x, _childTarget.y, _childObj.ToString(), _childHits, now - c.StartTime, AIBody.WalkSpeed));
            NoteBrokenMineChild(server, c, true);
            _lastProgress = now;
            if (TryFill(server, player, now, false)) return true;   // 파고메우기: a cell already past (the walk went on beyond it)
            if (_plan != null && !_plan.partial && _plan.front.ConfirmedDetour) _lastWalkDone = true;
        }
        else
        {
            NoteBrokenMineChild(server, c, false);
            // refactor S2b: decided by the value (AISkill.End); with the test switch, the sentence is compared (OUTCOME-MISMATCH)
            bool down = c.End == SkillEnd.Down;
            if (AITestSwitches.Test)
            {
                string mm = AIOutcomes.Mismatch("skill-down", AIOutcomes.DownText(c.Reason), down, $"skill={c.Name} key={c.Key} end={c.End} reason='{c.Reason}' (child of {Name})");
                if (mm != null) AIPlayerSpikeMod.Log("OUTCOME-MISMATCH " + mm);
            }
            if (down) { Finish(SkillStatus.Failed, SummaryFact(server, player, "AI가 쓰러짐", "AI가 쓰러짐"), SkillEnd.Down); return false; }
            int2 k = _childTarget;
            if ((c is MineSkill || c is RootSkill || c is BreakSkill) && c.End == SkillEnd.TargetGone && !(_targetIsWall && math.all(k == _target)))
            {
                if (TryConsumeTargetGone(k))
                {
                    AIPlayerSpikeMod.Log($"SKILL 파들어가기: step {_steps}: midway {c.Name} ({k.x},{k.y}) already gone (TargetGone); refreshing view and replanning");
                    return ReplanFresh(server, player, now);
                }
                Finish(SkillStatus.Failed, SummaryFact(server, player, $"경유 장애물 ({k.x},{k.y}) 상태 불일치 재계획 한도 초과", "경유 장애물 (#,#) 상태 불일치 재계획 한도 초과", $"({k.x},{k.y})"));
                return false;
            }
            if (c is MineSkill && c.Reason == AIMapWhy.ImmuneWallReason && !(_targetIsWall && math.all(k == _target)))
            {
                AITravel.ObserveView(server, player, true);
                AIBrain.ForgetPlan(_target);
                if ((_immuneReplanned ?? (_immuneReplanned = new HashSet<int2>())).Add(k))
                {
                    AIPlayerSpikeMod.Log($"SKILL 파들어가기: step {_steps}: midway mine ({k.x},{k.y}) hit immune wall; replanning detour");
                    return NextStep(server, player, now, null);
                }
                SetWorkKey(Key, FailureWorkKeyFact.Named(Key, "dig:#,#"));
            }
            int2 at = AIEdge.StandTile(server, AIBody.Pos(server, player));
            bool isTileAction = c is MineSkill || c is RootSkill || c is BreakSkill;
            string where = isTileAction ? $"같은 칸 ({k.x},{k.y})에서" : $"({at.x},{at.y})에 서서 ({k.x},{k.y}) 쪽으로 가다가 같은 곳에서";
            string whereShape = isTileAction ? "같은 칸 (#,#)에서" : "(#,#)에 서서 (#,#) 쪽으로 가다가 같은 곳에서";
            string leadTarget = isTileAction ? $"({k.x},{k.y})" : $"({at.x},{at.y})";
            // the step's end inside this walk's words: Summary adds its counts after the words, so they go as the carried tail
            string lead = $"{where} 실행 실패: ", leadShape = $"{whereShape} 실행 실패: ";
            SummaryTail(server, player, out string tail, out string tailShape);
            Finish(SkillStatus.Failed, Carry(c, lead, tail, leadShape, tailShape, leadTarget), c.End);
            return false;
        }
        return NextStep(server, player, now, null);
    }

    private void SummaryTail(World server, Entity player, out string tail, out string tailShape)
    {
        var after = AIBody.InventoryCounts(server, player);
        string diff = AIBody.InventoryDiff(_invBefore ?? new Dictionary<ObjectID, int>(), after);
        Facts.Add($"walls mined {_wallsMined}/{(_firstWalls < 0 ? "?" : _firstWalls.ToString())} planned at start, steps {_steps}, inventory {diff}");
        int open = _fw.OwedN + _fw.Dug.Count + _fw.OweAtEnd.Count + (_fw.Filling ? 1 : 0);
        string fill = _fw.DugN == 0 ? "" : $" · {DigFillRules.WallWord()} {_fw.DugN}칸 파고 {_fw.FilledN}칸 메움{(open > 0 ? $", {open}칸 열어 둠(메울 빚)" : "")}";
        string fillShape = _fw.DugN == 0 ? "" : $" · {DigFillRules.WallWord()} #칸 파고 #칸 메움{(open > 0 ? ", #칸 열어 둠(메울 빚)" : "")}";
        string cross = _crossFilled > 0 ? $" · 물·구덩이 {_crossFilled}칸 메움" : "";
        string crossShape = _crossFilled > 0 ? " · 물·구덩이 #칸 메움" : "";
        tail = $" · 벽 {_wallsMined}개 뚫음{fill}{cross} · 가방 {diff}";
        tailShape = $" · 벽 #개 뚫음{fillShape}{crossShape}";
    }

    private string Summary(World server, Entity player, string why)
    {
        SummaryTail(server, player, out string tail, out string tailShape);
        string text = why + tail;
        PrepareFailure((why ?? "") + tailShape);
        return text;
    }

    private FailureReasonFact SummaryFact(World server, Entity player, string why, string whyShape, string target = null)
    {
        SummaryTail(server, player, out string tail, out string tailShape);
        string text = (why ?? "") + tail;
        return new FailureReasonFact(text, (whyShape ?? why ?? "") + tailShape, text, target, false);
    }

    // Steps a FastWalk tunnel directly without route planning; arriveNow lets callers signal immediate reach.
    internal BodyInput TickFast(World server, Entity player, float now, bool arriveNow)
    {
        var res = _segWalk.Step(server, player, now, arriveNow: arriveNow, holdSlot: -1, withNavTail: _withNavTail);
        if (res.Status == WalkStatus.Moving && AvoidFled && _segWalk.Walk.ThroughZones
            && WalkPathCrossesActiveFled(server, player, _target, _segWalk.Walk, now))
        {
            _segWalk.Stop();
            return Finish(SkillStatus.Failed, "위험 구역을 피해 가는 보행 경로가 막힘", SkillEnd.NoPath);
        }
        if (res.Status == WalkStatus.Arrived)
        {
            Facts.Add(res.ArrivedFact);
            return Finish(SkillStatus.Done, res.ArrivedReason);
        }
        if (res.Status == WalkStatus.Failed)
        {
            Facts.Add(res.FailFact);
            return FinishWalkFail(_segWalk.Walk, "", _withNavTail ? $" (길찾기 {_segWalk.Mode})" : "");
        }
        return res.Input;
    }

    public override BodyInput Tick(World server, Entity player, float now)
    {
        if (_child is BoatTransitionSkill || _shoreMine) return TickBoatChild(server, player, now);
        if (_consecutiveSeaFills > 0)
        {
            var t = AIBody.TileOf(AIBody.Pos(server, player));
            if (!t.Equals(_fillOrigin) && !_waterFilled.Contains(t) && AITravel.KnownWalkable(t))
            {
                _consecutiveSeaFills = 0;
                _waterFilled.Clear();
                AIBoat.S.FilledWater = null;
                AIBoat.S.SeaFillBudget = AIBoatRules.SeaWaterMaxFillWidth;
            }
        }
        if (_farRoute != null) return TickFar(server, player, now);
        if (_fastWalk) return TickFast(server, player, now, false);
        if (!WalkOnly && !UserCommand && AIBrain.DestApproachWalkOnlyForBody && !_fillChild)
        {
            if (_child != null && (_crossChild || _child is MineSkill || _child is RootSkill || _child is BreakSkill))
            {
                NoteBrokenMineChild(server, _child, false);
                try { _child.Cleanup(server); } catch { }
                _child = null;
                _childMine = false;
                _crossChild = false;
            }
            return Finish(SkillStatus.Failed, SummaryFact(server, player, "기지 안 벽 보호(WalkOnly) 접근 중이라 벽 파기·메우기 중단", "기지 안 벽 보호(WalkOnly) 접근 중이라 벽 파기·메우기 중단"));
        }
        float3 pos = AIBody.Pos(server, player);
        float d = math.distance(pos.xz, (float2)_target);
        if (d < _bestDist - 0.5f) { _bestDist = d; _lastProgress = now; }
        if (now - _lastProgress > 30f) ObserveOnce("tunnel-no-progress", "30초 동안 진전 없음");
        if (now - StartTime > 300f) ObserveOnce("tunnel-duration", "파들어가기 300초 경과");
        // 파고메우기: a walk segment past a dug band cell stops there for its fill (read 4 times a second)
        if (_fw.FillMode && _fw.Dug.Count > 0 && _segWalk.Active)
        {
            float3 bp = AIBody.Pos(server, player);
            if (_fw.Interrupt(true, now, bp.x, bp.z, PathNow))   // 검수 2 중5 (M): the Core walk state's choice
            {
                _segWalk.Stop();
                _segHoldSlot = -1;
                if (!TryFill(server, player, now, false) && !NextStep(server, player, now, null)) return BodyInput.Idle;
            }
        }
        // Segment travel drift and no-gain watch stay active across in-window full routes and approved confirmed detours.
        if (_trip != null && _trip.Stop == null)
        {
            int2 st = AIEdge.StandTile(server, pos);
            bool confirmed = _plan != null && !_plan.partial && _plan.front.ConfirmedDetour;
            bool watchDrift = AITrip.ShouldWatchDrift(_plan != null, _plan != null && _plan.partial, _trip.Active, confirmed);
            bool trackNoGain = _plan != null && !_plan.partial;
            if (_trip.Moved((st.x, st.y), watchDrift, confirmed, trackNoGain) != null)
            {
                _segWalk.Stop();
                _segHoldSlot = -1;
                if (_child != null) { NoteBrokenMineChild(server, _child, false); try { _child.Cleanup(server); } catch { } _child = null; }
                TripStop(server, player);
                return BodyInput.Idle;
            }
        }
        // critterpass C: a walk stopped by a critter waits where it stands (AICritterWalk.WaitSeconds), then plans again below
        if (!HasRunningStep && _critterRetry.Waiting(now)) return BodyInput.Idle;
        // 모드성능 S5: the plan searched on the path worker — the walk holds where it stands until it is there (then Start's rest or the
        // next step with it)
        if (_pending != null)
        {
            if (!_pending.Done) { WaitFrames++; return BodyInput.Idle; }
            if (_startPending)
            {
                _startPending = false;
                if (!TryPlan(server, player, out var p0, out string w0)) { _startPending = true; return BodyInput.Idle; }
                if (!StartWith(server, player, now, p0, w0)) { if (Status == SkillStatus.Running) Status = SkillStatus.Failed; return BodyInput.Idle; }
            }
            else if (!HasRunningStep && !NextStep(server, player, now, null)) return BodyInput.Idle;
            if (!HasRunningStep) return BodyInput.Idle;
        }
        if (!HasRunningStep)
        {
            if (!NextStep(server, player, now, null)) return BodyInput.Idle;
            if (!HasRunningStep) return BodyInput.Idle;   // 모드성능 S5: waits for its plan
        }
        if (_child is BoatTransitionSkill || _shoreMine) return TickBoatChild(server, player, now);
        if (_plan?.usesBoat != true) MaybeAhead(server, player);   // 모드성능 S5: the next plan measured ahead of the segment's end
        if (_segWalk.Active)
        {
            FastWalkStepResult res;
            try { res = _segWalk.Step(server, player, now, arriveNow: false, holdSlot: _segHoldSlot, withNavTail: true); }
            catch (Exception e)
            {
                AIPlayerSpikeMod.LogError("SKILL 파들어가기: child tick threw", e);
                _segWalk.Stop();
                _segHoldSlot = -1;
                int2 at = AIEdge.StandTile(server, AIBody.Pos(server, player));
                string lead = $"({at.x},{at.y})에 서서 ({_childTarget.x},{_childTarget.y}) 쪽으로 가다가 같은 곳에서 실행 실패: ";
                string leadShape = "(#,#)에 서서 (#,#) 쪽으로 가다가 같은 곳에서 실행 실패: ";
                Walk = null;
                Stop = WalkStop.None;
                StopFacts = null;
                Finish(SkillStatus.Failed, SummaryFact(server, player, lead + "오류 " + e.GetType().Name, leadShape + "오류 " + e.GetType().Name), SkillEnd.None);
                return BodyInput.Idle;
            }
            if (res.Status == WalkStatus.Moving && AvoidFled && _segWalk.Walk.ThroughZones && WalkPathCrossesActiveFled(server, player, _target, _segWalk.Walk, now, out int guardSpotId))
            {
                _segWalk.Stop();
                _segHoldSlot = -1;
                long sig = AITravelRules.AvoidZonesHash(ExtraAvoidZonesNowFor(server, player, _target));
                AIBrain.InvalidateMoveFledRound(_target, guardCancelled: true, fledSig: sig, now: now, spotId: guardSpotId);
                Finish(SkillStatus.Cancelled, SummaryFact(server, player, "위험 구역을 피해 가는 보행 경로가 막힘", "위험 구역을 피해 가는 보행 경로가 막힘"), SkillEnd.None);
                return BodyInput.Idle;
            }
            if (res.Status == WalkStatus.Moving) return res.Input;
            if (res.Status == WalkStatus.Arrived)
            {
                _segHoldSlot = -1;
                _lastWalkDone = true;
                _lastProgress = now;
                AIPlayerSpikeMod.Log($"SKILL 파들어가기: child 걷기 goto:{_childTarget.x},{_childTarget.y} 완료: {res.ArrivedReason}");
                if (TryFill(server, player, now, false)) return BodyInput.Idle;
                if (!NextStep(server, player, now, null)) return BodyInput.Idle;
                return BodyInput.Idle;
            }
            WalkSegmentFailed(server, player, now, in res);
            return BodyInput.Idle;
        }
        BodyInput bi;
        try { bi = _child.Tick(server, player, now); }
        catch (Exception e)
        {
            AIPlayerSpikeMod.LogError("SKILL 파들어가기: child tick threw", e);
            _child.Status = SkillStatus.Failed; _child.Reason = "오류 " + e.GetType().Name; bi = BodyInput.Idle;
        }
        // crossfill X3 (M1): the place child does not fail on its own (it presses again every 0.8 s) — cut here as the widen seal does
        if (_crossChild && _child is PlaceSkill cps && _child.Status == SkillStatus.Running)
        {
            string cut = AIFillCross.WatchCut(cps.Presses, bi.secondary, now - _child.StartTime);
            if (cut != null)
            {
                string cutShape = AIFillCross.WatchCutShape(cps.Presses, bi.secondary, now - _child.StartTime);
                _child.Status = SkillStatus.Failed;
                _child.SetFailure(FailureReasonFact.Fixed(cut, cutShape));
                bi = BodyInput.Idle;
                _crossCutPresses = cps.Presses >= AIFillCross.PressesMax;
            }
        }
        if (_fillChild && _child is PlaceSkill fps && _child.Status == SkillStatus.Running)
        {
            string cut = DigFillRules.FillWatchCut(fps.Presses, bi.secondary, now - _child.StartTime);
            if (cut != null)
            {
                string cutShape = DigFillRules.FillWatchCutShape(fps.Presses, bi.secondary, now - _child.StartTime);
                bool nowWall = AIWallData.TryReadLoadedWall(server, _childTarget, out bool loaded, out bool hasWall, out ObjectID actualWall) && loaded && hasWall;
                if (nowWall)
                {
                    if (actualWall == _fillBlock && _fillBlock != ObjectID.None && fps.Presses > 0)
                    {
                        try { AIEdge.NotePlaced(server, _fillBlock, _childTarget); } catch (Exception e) { AIPlayerSpikeMod.LogError("edge: note placed failed", e); }
                        AIPlacedWallBook.Note(server, _fillBlock, _childTarget);
                    }
                    else if (actualWall != ObjectID.None && (actualWall != _fillBlock || fps.Presses == 0))
                        AIPlacedWallBook.NoteFallback(server, actualWall, _childTarget);
                }
                _child.Status = nowWall ? SkillStatus.Done : SkillStatus.Failed;
                if (nowWall) _child.Reason = "벽이 놓임";
                else _child.SetFailure(FailureReasonFact.Fixed(cut, cutShape));
                bi = BodyInput.Idle;
            }
        }
        if (_child.Status != SkillStatus.Running)
        {
            if (!ChildEnded(server, player, now)) return BodyInput.Idle;
            return BodyInput.Idle;
        }
        return bi;
    }

    public override void Cleanup(World server)
    {
        if (_consecutiveSeaFills > 0)
        {
            AIBoat.S.FilledWater = null;
            AIBoat.S.SeaFillBudget = AIBoatRules.SeaWaterMaxFillWidth;
        }
        _segWalk.Stop();
        _segHoldSlot = -1;
        if (_farRoute != null && _child != null)
        {
            _child.Cleanup(server);
            _child = null;
        }
        if (_fastWalk) return;
        // crossfill2 C2 (실기 P1:9230·9250): a fill child cut with the walk (a fight, another choice) says its end too — the tile as it is now
        // (the block may have gone down: result=cut-filled, else cut), so the TUNNEL-FILL lines count every block the walk put
        if (_crossChild && _child != null)
        {
            try
            {
                var at = _childTarget; new AITileReader(server).Read(at, out var cc);
                bool filled = AIFillCross.Filled(cc.Walkable, cc.HasWall); if (filled) _crossFilled++;
                AIPlayerSpikeMod.Log(AIFillCross.Line(Key, at.x, at.y, _crossKind, _crossItem.ToString(), Time.realtimeSinceStartup - _child.StartTime, AIBody.WalkSpeed, filled ? "cut-filled" : "cut", LayersText(server, at)));
            }
            catch { }
        }
        NoteBrokenMineChild(server, _child, false);
        if (_child != null) { try { _child.Cleanup(server); } catch { } _child = null; }
        // 모드성능 S5: the plans still searched are dropped; a trip on first legs says its numbers once (TUNNEL-TRIP)
        DropTicket(ref _pending, _pendingAsk0); DropTicket(ref _ahead, _aheadAsk0);
        if (_trip != null && (_trip.Active || _trip.Stop != null))   // farleg F1: a trip stopped before its first leg (D2) says its numbers too (before: a stop only after a leg)
        {
            if (_trip.Stop != null && _lastFacts.Unknown > 0) _tripStopUnseen = true;
            string result = _trip.Stop != null ? "stopped" : Status == SkillStatus.Done ? "done" : Status == SkillStatus.Failed ? "failed" : "cut";
            AIPlayerSpikeMod.Log(_trip.Line(Key, result) + $" wait={WaitFrames} fronts={_frontSegs}/{_frontRuns} lastBlock={AIWindowLeg.FactsShort(_lastFacts)}");   // farleg F0: the plans with a front gate / with it computed, the last one's blocks
            if (result == "done") AIWayLayer.Memory.Arrived(_target);   // reached: its stop and its way not found no longer hold
            _trip = null;
        }
        // 파고메우기 커밋 3: the walk cut (a fight, the goal changed, a failure) or over with cells still open — each owed (Core DigFillDebt:
        // the next build offers "기지 벽 (x,y) 메우기"); a fill cut in the middle too
        _fillChild = false; _crossChild = false;
        if (_fw.AnyOpen)
        {
            DigFillWhyKind whyKind;
            string whyDetail = "";
            if (_openIsEnough) whyKind = DigFillWhyKind.OpenIsEnough;
            else if (Status == SkillStatus.Done) whyKind = DigFillWhyKind.DoneOnTile;
            else { whyKind = DigFillWhyKind.WalkStopped; whyDetail = string.IsNullOrEmpty(Reason) ? Status.ToString() : Reason; }
            foreach (var c in _fw.EndOwes()) Owe(c, whyKind, whyDetail);
        }
    }

    public override string Progress(World server, Entity player)
    {
        if (_farRoute != null) return $"{_what} ({_target.x},{_target.y})까지 약 {FarLeft}걸음 남음";
        if (_fastWalk) return _segWalk.Progress(server, player);
        float d = math.distance(AIBody.Pos(server, player).xz, (float2)_target);
        // progressfix (2026-11-13): no route search here. The walls left and the hazard are those of the plan this skill
        // follows now (_plan, made at the start of this step); with no plan held the part is left out.
        string left = "";
        try { if (_plan != null) left = $", 남은 벽 {_plan.walls.Count}개{_plan.RiskText(server)}" + AIFillCross.LeftNote(_plan.fills.Count); } catch { }   // crossfill X3: the fill tiles left ("" none)
        string step = _segWalk.Active ? ", 지금 단계: 걷기"
            : _child == null ? "" : $", 지금 단계: {_child.Name}{(_child is MineSkill ? $" ({_childTarget.x},{_childTarget.y})" : "")}";
        return $"대상 {_what} ({_target.x},{_target.y})까지 {d:F1}칸{left}, 지금까지 벽 {_wallsMined}개 뚫음{step}";
    }

}
