// CombatScriptSkill — 전투 스크립트 2a-2: running away (design 5.6). The rules' leave (the engage at the takeover, or the
// escape rows during the fight — Core/AICombatDecide.cs) no longer lets the fight go: the combat skill keeps the body and
// runs. The decisions are Core/AICombatFlee.cs; here the walk:
//   - 실기 뒤 고침 A: where to run is ONE judgement — PlanFlight (Core: AICombatFlee.PlanFlight) — called where the leave is
//     decided (FleeCanStart: the engage at the takeover, the skill's Leave) and its plan handed over (CombatScriptState.
//     FleePlanned): the body's first plan IS that plan, so a take is never followed by a same-frame 'cannot flee' ①.
//   - the skill holds an AIWalkStep ITSELF and Steps it; the way to the retreat point is AITunnel.Plan walk-only (precedents
//     KeepAwaySkill / RetreatSkill, S/AICombat.cs). Where to (고침 B/C): the retreat point (AIBaseInside.RetreatPoint) when its open
//     way does not enter an enemy's zone (walked in legs of FleeLegTiles); its way not known (unseen tiles) → a leg over known
//     tiles toward it; the open tile away from the enemy (zone-free walk, 7 steps) — before the two retreat rows only when the
//     chaser is slower (design 5.6 row 3). In contact (the chaser within its zone / 1.5 tiles) the first ContactSteps steps
//     may be in its zone while they go away from it: the body back-steps straight to that tile first, then the navigator.
//     A dead end of the open tiles away re-targets to the retreat point once before ①. No heading exists in this tree, so this
//     is the last row of design 5.6's table: Released(Escaped), never Deferred. The rows that need the move side's Heading
//     have ONE spot here ("HEADING SPOT").
//   - a wind-up during the flight is dodged by the fighting body's own danger logic (AICombatBody.Step: its Dodge state
//     only; the rest of its states are not used here). The navigator is not ticked while dodging. When the dodge ends more
//     than FleeOffPathTiles (1.5) off the way — or it was dodged in the middle of an own-door step — the way is planned
//     again and a NEW navigator made (design 5.6; ~0.18 s before it moves: meanwhile the body walks straight away from the
//     enemy, design 9.6-9). While the navigator returns no move the body walks away from the enemy likewise.
//   - own-door steps (_fWalk.InDoorStep): AIWalkStep returns the door BodyInput directly; the skill returns it as-is and skips its Step only for
//     a dodge (above). The door stays owed (the tail / the next walk closes it).
//   - 2a 실기 2 (user: the goal is the aggro drop, not the base): no enemy targeted / hit me for FleeAggroOffSeconds (3 s) ends
//     the flight; the retreat point's leg is the LAST one (still chased there: open tiles away never nearer to it); a dead end
//     on the way to it tries the open tile away once (wide) before ①.
//   - ends: arrived at the retreat point, or the enemy 10 tiles away for 2 s after 4 tiles of running (RetreatSkill's),
//     or the combat mode ends (the hook / the skill's own check) — all Released(Escaped). FleeMaxSeconds without an end lets
//     the fight go (Dropped). 'Cannot flee' (design 3.1: ① no way found, ② a threat as fast as my walk within 3 tiles,
//     ③ 5 s of running without 1 tile gained) ends the flight: a health leave fights on, any other leave lets the fight go.
//     고침 D: every end of a flight writes ONE `flee end` line (AIBrain.CombatScriptFlightEnd → CombatEpisode.EndFlight).
//   - 검수 S2: while the enemy's attack is on and I am outside its zone the body's Dodge is a standing one: no dodge end
//     (no off-way check, no new navigator) until the attack is over, and no navigator step toward the attacking enemy.
//   - the navigator's observation lines land on this skill; the hand-back drops them (AIBrain.CombatScriptSkillEnded).
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

public sealed partial class CombatScriptSkill
{
    private AIWalkStep _fWalk;
    private bool _fHasDoor; private int2 _fDoorTile;
    private bool _fFollowWay, _fDetourWay, _fThroughHazard, _fLastHazardRejected; private int _fWayIdx; private float _fWayRecheckAt = -99f;
    private float _fDetourWayAt = -99f;
    [ThreadStatic] private static bool _planNoHazardFallback;
    [ThreadStatic] private static bool _planBossFlee;
    [ThreadStatic] private static bool _planRetreatToEnd;
    [ThreadStatic] private static bool _planRespawnEvacuate;
    [ThreadStatic] private static bool _planAllowStagedFallback;
    [ThreadStatic] private static bool _planHasLastStagedFrom;
    [ThreadStatic] private static int _planLastStagedFromX, _planLastStagedFromY;
    [ThreadStatic] private static bool _planBossDisengage;
    private string _fAnchorLabel = "";
    private (int x, int y) _fAnchorTile;
    private bool _fEmergencyOppositeDetour;

    internal static bool SetPlanRespawnEvacuate(bool v)
    {
        bool prev = _planRespawnEvacuate;
        _planRespawnEvacuate = v;
        return prev;
    }
    private readonly List<KeepAwayFoe> _fLiveFoes = new List<KeepAwayFoe>(16);
    private readonly List<(int x, int y)> _fLiveWay = new List<(int x, int y)>(20);
    private readonly List<(int x, int y)> _fPlanWay = new List<(int x, int y)>(20);
    private bool _fRangedWalk; private string _fRangedWhy = "";   // TPC 실기 결함 1: the flight's end waits for a ranged enemy's range / line

    // ace247e3 실기 결함 2 · 4: why a ranged enemy no longer holds the flight — out of the sense, its 10 s memory over, its line shut,
    // out of its range (AICombatFlee.RangedOutWhy); the end line says it
    private Entity _fRangedFoe = Entity.Null;
    internal bool TracksRangedFlightFoe(Entity e) => _fActive && _fRangedWalk && _fRangedFoe == e;

    private void ClearRangedWalk()
    {
        _fRangedWalk = false;
        _fRangedWhy = "";
        _fRangedFoe = Entity.Null;
        _fDodging = false; _st.Dodging = false;
    }

    private static string RangedOut(AICombatSense.Reads sense, float now, Entity e)
    {
        var P = CombatScriptParams.Default;
        if (!sense.By.TryGetValue(e, out var f)) return AICombatFlee.RangedOutWhy(false, 0f, false, 0f, 0f, P);
        return AICombatFlee.RangedOutWhy(true, f.TargetsMe ? 0f : now - Math.Max(f.TargetsMeAt, f.HitMeAt), f.Blocked, f.Dist, f.Kind != null ? f.Kind.RangeMax : 0f, P);
    }
    // … and at an ordinary end: each ranged kind in the sense and why it does not hold the flight ("" none)
    private static string RangedNote(AICombatSense.Reads sense, float now)
    {
        var parts = new List<string>();
        foreach (var f in sense.Foes)
            if (f.Kind != null && f.Kind.RangeMax > 0f && parts.Count < 3) parts.Add($"{f.Name} {f.Dist:F1}칸: {RangedOut(sense, now, f.E)}");
        return parts.Count == 0 ? "" : $" [원거리 {string.Join("; ", parts)}]";
    }

    private void StartRangedWalk(AICombatSense.Foe rn, string why)
    {
        _fRangedFoe = rn.E;
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT flee ranged fight=#{_st.FightN} e={rn.E.Index} {rn.Name} {rn.Dist:F1} tiles (range {rn.Kind.RangeMax:F1} + {CombatScriptParams.Default.RangedClearPad:F1}, line open) — the end '{why}' waits: walking on away until out of its range or line");
        _fRangedWalk = true; _fRangedWhy = why; _fThroughHazard = false;
        _fDodging = false; _st.Dodging = false;
    }
    // Walk away from the shooter while keeping clear of other enemies.
    private BodyInput RangedWalk(World server, Entity player, AICombatSense.Reads sense, AICombatSense.Foe rf, float now)
    {
        var P = CombatScriptParams.Default;
        var others = new List<KeepAwayFoe>();
        foreach (var f in sense.Foes)
            if (f.E != rf.E && f.Dist <= 20f)
                others.Add(new KeepAwayFoe(f.Pos.x, f.Pos.z, AICombatFlee.RangedWalkOtherRadius(f.Zone, f.Kind != null ? f.Kind.RangeMax : 0f, f.Blocked, P)));
        var g = GroundNow(server, player, sense, now);
        var d = AICombatFlee.RangedWalkDir(sense.Me.x, sense.Me.z, sense.Me.x - rf.Pos.x, sense.Me.z - rf.Pos.z, others, P.RangedWalkLook, out _,
            stepOk: (dx, dy) => g == null || g.StepOk(sense.Me.x, sense.Me.z, dx, dy, P.StepLook, out _, out _, out _));
        var bw = BodyInput.Idle;
        if (_st.WeaponSlot >= 0 && _st.WeaponSlot < 10) bw.slot = _st.WeaponSlot;
        var want = new float2(d.x, d.y);
        bw.move = Walk(server, player, sense, want, now, alts: 1, requireSafeStep: true);
        if (math.lengthsq(bw.move) <= 1e-6f) bw.move = Walk(server, player, sense, want, now, alts: 5);
        bw.face = math.lengthsq(bw.move) > 1e-6f ? bw.move : AIBody.DirTo(sense.Me, rf.Pos.xz);
        return bw;
    }

    // R 몸: the flight's input while a straight shot is dodged — the side step (zero: stand clear until it passed), facing the walk or the shooter
    private BodyInput RangeFleeInput(World server, Entity player, AICombatSense.Reads sense, float2 move, float now)
    {
        var bw = BodyInput.Idle;
        if (_st.WeaponSlot >= 0 && _st.WeaponSlot < 10) bw.slot = _st.WeaponSlot;
        if (_rLast.Go) { _turn = 0; StopWalk(); }
        if (math.lengthsq(move) > 1e-6f) bw.move = Walk(server, player, sense, move, now, avoidHazard: false); else StopWalk();
        if (math.lengthsq(bw.move) > 1e-6f) bw.face = bw.move;
        else if (_rShooter != Entity.Null && sense.By.TryGetValue(_rShooter, out var sf)) bw.face = AIBody.DirTo(sense.Me, sf.Pos.xz);
        return bw;
    }

    // TPC 실기 결함 1: the nearest ranged enemy that was after me (targets me, or targeted / hit me within RangedMemorySeconds) and
    // has me within its range + RangedClearPad with nothing between (AICombatFlee.RangedThreat); null none
    private static AICombatSense.Foe RangedNear(AICombatSense.Reads sense, float now)
    {
        var P = CombatScriptParams.Default;
        AICombatSense.Foe best = null;
        foreach (var f in sense.Foes)
        {
            if (f.Kind == null || !(f.Kind.RangeMax > 0f)) continue;
            bool after = f.TargetsMe || now - Math.Max(f.TargetsMeAt, f.HitMeAt) <= P.RangedMemorySeconds;
            if (after && AICombatFlee.RangedThreat(f.Dist, f.Blocked, f.Kind.RangeMax, P) && (best == null || f.Dist < best.Dist)) best = f;
        }
        return best;
    }
    private List<(int x, int y)> _fPath; private int _fSeg; private int2 _fDest; private bool _fFinal, _fAway, _fActive, _fRetargeted, _fAwayRetried; private string _fLabel = "";
    private float _fStartAt = -1f, _fClearSince = -1f, _fRuleAt = -99f; private float3 _fFrom;
    private int _fPlans, _fRetries; private bool _fDodging, _fDodgedInDoor;
    private bool _fBack; private int2 _fBackTo; private float _fBackUntil, _fNavTol = 0.5f; private CombatFlightKind _fKind; private bool _fUsedPlanned; private int _fContactSteps;   // 고침 B: the back-step out of contact
    private bool _fStagedFallback;
    private bool _fDisengageExtended;
    private int _fPlanFrame = -1; private double _fPlanMs, _fRetreatMs;   // 모드성능 S0: the first plan's frame and time (COMBAT-REACT)
    // 모드성능 S3: the retreat way's source of the leg taken (home= of COMBAT-REACT), and a flight planned while the home map was not
    // ready for my tile (_fHomeWait since _fHomeWaitFrame, toward _fHomeRp): it takes the retreat leg once the map is (COMBAT-HOME)
    private string _fHome = ""; private double _fHomeMs; private bool _fHomeWait; private int _fHomeWaitFrame = -1; private int2 _fHomeRp;
    private int _fHomeTryFrame = -1000; private const int HomeTryFrames = 6;   // a try that did not take the leg (a leg tile shut now) waits 6 frames
    private readonly CombatBodyMemory _fBody = new CombatBodyMemory();
    // 재확인 G1: whether the retreat point was reached, and which, belong to the FLIGHT (CombatEpisode: cleared at a new flight,
    // kept across a restarted skill) — not to this skill object, or a restart would allow the leg toward the base again
    private readonly CombatEpisode _fEpLocal = new CombatEpisode();   // only when no episode is read (never while the hook runs)
    private CombatEpisode FEp => AIBrain.CombatScriptEpisode ?? _fEpLocal;
    private bool _fRetreatDone { get => FEp.RetreatDone; set => FEp.RetreatDone = value; }
    private bool _fHasRetreat { get => FEp.HasRetreat; set => FEp.HasRetreat = value; }
    private (int x, int y) _fRetreatTile { get => FEp.RetreatTile; set => FEp.RetreatTile = value; }
    private readonly CombatFleeWatch _fWatch = new CombatFleeWatch();
    private CombatFleeRoute _fRoute;
    private bool _fPending;   // 검수 3 M4: the last FleePlan found no leg only because the last way is still searched

    // Clears running flight timers and path state when a plain boss flee transitions into boss combat assist.
    internal void ResetFlightStateForAssist()
    {
        _fActive = false;
        _fStartAt = -1f;
        _fClearSince = -1f;
        ClearRangedWalk();
        _fDodgedInDoor = false;
        _fBack = false;
        _fHomeWait = false;
        if (_fWalk != null) { try { _fWalk.Stop(); } catch { } _fWalk = null; }
        _fPath = null;
        _fFollowWay = false;
        _fStagedFallback = false;
        _fDetourWay = false;
        _fThroughHazard = false;
        _fPlans = 0;
        _fRetries = 0;
        _fAnchorLabel = "";
        _fAnchorTile = default;
        _fEmergencyOppositeDetour = false;
        _fWatch.Reset();
        _fBody.Reset();
        _st.FleePlanned = null;
        AIBrain.ClearActiveFleeStatus();
        StopWalk();
    }

    // the enemy after me: the held one, or one that targets me (고침 A: the same pick at the engage, in Leave and in the body)
    internal static AICombatSense.Foe Chaser(AICombatSense.Reads sense, Entity held, AICombatSense.Foe fallback)
        => sense.Nearest(f => f.E == held || f.TargetsMe) ?? fallback;

    // 고침 A: the one "can a flight start" judgement. Plans the flight (kept for the body's first plan) or latches 'cannot flee'
    // ① with the plan's why. Called where a leave is decided: AICombatRules.Engage, CombatScriptSkill.Leave.
    internal static bool FleeCanStart(World server, Entity player, AICombatSense.Reads sense, AICombatSense.Foe fallback, CombatScriptState st, float now, bool quiet = false, bool requireExit = false, bool allowStagedFallback = false)
    {
        var P = CombatScriptParams.Default;
        if (AICombatFlee.UsePlanned(st.FleePlanned, st.FightN, now)
            && st.FleePlanned.BossContext == ((st.BossFlee || st.FleeByBoss) && !st.RespawnEvacuate)) return true;
        st.FleePlanned = null;
        bool reqExit = requireExit || st.CannotFleeCount > 0;
        bool prevBoss = _planBossFlee, prevRetreatEnd = _planRetreatToEnd, prevRespawn = _planRespawnEvacuate;
        _planBossFlee = st.BossFlee || st.FleeByBoss;
        _planRetreatToEnd = st.RetreatToEnd;
        _planRespawnEvacuate = st.RespawnEvacuate;
        CombatFlightPlan plan;
        try
        {
            bool hasLastStaged = allowStagedFallback && st.HasLastStagedEscape && now - st.LastStagedAt < P.BossStagedPingPongSeconds;
            plan = PlanFlight(server, player, sense, Chaser(sense, AIBrain.CombatScriptHeld, fallback), st.FightN, now, false, false,
                requireExit: reqExit, allowStagedFallback: allowStagedFallback,
                hasLastStagedFrom: hasLastStaged, lastStagedFromX: st.LastStagedFromX, lastStagedFromY: st.LastStagedFromY,
                bossDisengage: st.FleeByBossDisengage);
        }
        finally
        {
            _planBossFlee = prevBoss;
            _planRetreatToEnd = prevRetreatEnd;
            _planRespawnEvacuate = prevRespawn;
        }
        if (plan.Ok) { st.FleePlanned = plan; return true; }
        if (plan.Pending)
        {
            // 검수 3 M4: the last way is still searched on the combat lane — 'cannot flee' only FleePendingSeconds (the leave is judged
            // again then and the plan from here takes the finished way); a health leave is not held in the fight 15 s by a search
            st.LatchFleePending("① " + plan.Why, now, P);
            if (!quiet) AIPlayerSpikeMod.Log($"COMBAT-SCRIPT fleepending fight=#{st.FightN} why='{st.FleePendingWhy}' — the last way is still searched (combat lane): judged again in {P.FleePendingSeconds:F2}s, the body dodges meanwhile (no strike)");
            return false;
        }
        st.CannotFleeCount++;
        st.LatchCannotFlee("① " + plan.Why, now, P, sense.Me.x, sense.Me.z, CannotFleeKind.NoPath);
        if (!quiet) AIPlayerSpikeMod.Log($"COMBAT-SCRIPT cannotflee fight=#{st.FightN} why='{st.CannotFleeWhy}' — found where the leave was decided (nothing is taken to run; held {P.CannotFleeHoldSeconds:F0}s)");
        return false;
    }

    // 고침 A/B/C: THE flight judgement — the reads into Core's AICombatFlee.PlanFlight
    internal static CombatFlightPlan PlanFlight(World server, Entity player, AICombatSense.Reads sense, AICombatSense.Foe chaser, int fightN, float now, bool awayOnly, bool retreatOnly, bool wide = false, bool hasAvoid = false, (int x, int y) avoid = default, bool hasAvoidSpot = false, float avoidX = 0f, float avoidY = 0f, float avoidRadius = 0f, bool requireExit = false, bool noHazardFallback = false, bool allowStagedFallback = false, bool hasLastStagedFrom = false, int lastStagedFromX = 0, int lastStagedFromY = 0, bool bossDisengage = false)
    {
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp(); double retreatMs = 0;   // 모드성능 S0: COMBAT-REACT
        var P = CombatScriptParams.Default;
        int2 me = AIEdge.StandTile(server, sense.Me);
        var foes = new List<KeepAwayFoe>();
        foreach (var f in sense.Foes)
        {
            if (f.Dist > 20f) continue;
            bool attacking = f.Phase == 1 || f.Phase == 2
                || f.JumpPhase == CombatJumpPhase.Windup || f.JumpPhase == CombatJumpPhase.Air;
            if (!attacking && CommitKind(f))
            {
                var cv = CommitView(f, player, out _);
                if (cv != null && (cv.phase == ChargePhase.Anticipation || cv.phase == ChargePhase.Charging))
                    attacking = true;
            }
            foes.Add(new KeepAwayFoe(f.Pos.x, f.Pos.z, f.Zone + P.FleeZonePad, attacking));
        }
        if (foes.Count == 0 && hasAvoidSpot) foes.Add(new KeepAwayFoe(avoidX, avoidY, Math.Max(2f, avoidRadius)));
        var tr = new AITileReader(server);
        HashSet<int2> blocked;
        try { blocked = AIObjects.BlockedInView(server, player, out _); } catch { blocked = new HashSet<int2>(); }
        float3 mp = sense.Me;
        bool onBoat = AIBoat.IsRiding(server, player);
        HashSet<int2> walkDoors;
        try { walkDoors = AIEdge.WalkDoorTilesNow(server, mp, me, P.FleeTowardSteps + 1); } catch { walkDoors = new HashSet<int2>(); }
        // A tile a walk may step on: passable closed/open own doors first, then walkable tile map in view or remembered walk map out of view.
        Func<int, int, bool> open = (x, y) =>
        {
            var n = new int2(x, y);
            if (onBoat) return !blocked.Contains(n) && (AIVision.CanSee(mp, (float2)n) ? AIBoat.IsNavigableWaterTile(tr, n) : AITravel.KnownWater(n));
            if (walkDoors.Contains(n)) return true;
            if (blocked.Contains(n)) return false;
            return AIVision.CanSee(mp, (float2)n) ? tr.Walkable(n) : AITravel.KnownWalkable(n);
        };
        bool slower = chaser != null && chaser.Kind != null && AICombatFlee.Slower(chaser.Kind.Chase, P.Walk, chaser.Kind.Range, P);
        var fi = new CombatFlightIn
        {
            Start = (me.x, me.y), MeX = mp.x, MeY = mp.z, Foes = foes, Open = open,
            ChaserDist = chaser != null ? chaser.Dist : -1f, ChaserZone = chaser != null ? chaser.Zone : 0f, PreferRetreat = !slower || bossDisengage || _planBossDisengage,
            AwayOnly = awayOnly, RetreatOnly = retreatOnly, AwayWide = wide, HasAvoid = hasAvoid, AvoidTile = avoid, RequireExit = requireExit,
            Hazard = (x, y) => AIContinuousHazard.IsTileHazardous(server, tr, x, y),
            NoHazardFallback = noHazardFallback || _planNoHazardFallback,
            Visited = _planRespawnEvacuate ? null : (Func<int, int, bool>)((x, y) => AITravel.HasVisited(x, y)),
            AllowStagedFallback = allowStagedFallback || _planAllowStagedFallback,
            HasLastStagedFrom = hasLastStagedFrom || _planHasLastStagedFrom,
            LastStagedFromX = hasLastStagedFrom ? lastStagedFromX : _planLastStagedFromX,
            LastStagedFromY = hasLastStagedFrom ? lastStagedFromY : _planLastStagedFromY,
        };
        var bossFoe = sense.Nearest(f => f.Hp > 0 && f.Kind != null && f.Kind.Boss);
        if (bossFoe != null) { fi.HasBossPos = true; fi.BossX = bossFoe.Pos.x; fi.BossY = bossFoe.Pos.z; }
        // flee 고침 (c): the chaser is a charging beast — no leg nearer to it (AICombatFlee.NearerCharger); any other enemy: as before
        if (chaser != null && CommitKind(chaser)) { fi.HasCharger = true; fi.ChargerX = chaser.Pos.x; fi.ChargerY = chaser.Pos.z; }

        bool hasLlmGoal = false;
        FleeAnchor llmGoal = default;
        if (!_planRespawnEvacuate && TryResolveLlmGoal(server, player, out llmGoal))
        {
            hasLlmGoal = true;
            float2 gDelta = (float2)llmGoal.Tile - (float2)me;
            float gDist = math.length(gDelta);
            if (gDist > 2f)
            {
                fi.HasLlmGoalDir = true;
                fi.LlmGoalDirX = gDelta.x / gDist;
                fi.LlmGoalDirY = gDelta.y / gDist;
                fi.LlmGoalLabel = llmGoal.Label;
            }
        }

        var rawEp = _planRespawnEvacuate ? null : AIBrain.CombatScriptEpisode;
        var ep = rawEp != null && rawEp.FlightOn && rawEp.FightN == fightN ? rawEp : null;
        bool bossContext = _planBossFlee && !_planRespawnEvacuate;
        fi.BossContext = bossContext;
        var anchors = new List<FleeAnchor>(3);
        CollectRetreatAnchors(server, player, sense, me, P, awayOnly, hasLlmGoal, llmGoal, bossContext, ep, anchors);

        void SetAnchorDir(ref CombatFlightIn target, int2 pt, bool isBossEntry)
        {
            target.AnchorDirWeight = isBossEntry && target.BossContext && foes.Count >= 2
                ? AICombatFlee.BossEntryAnchorDirWeight : AICombatFlee.DefaultAnchorDirWeight;
            if (hasAvoid || _planRespawnEvacuate) { target.HasAnchorDir = false; return; }
            float2 d = (float2)pt - (float2)me;
            float len = math.length(d);
            if (len > 2f) { target.HasAnchorDir = true; target.AnchorDirX = d.x / len; target.AnchorDirY = d.y / len; }
            else target.HasAnchorDir = false;
        }

        CombatFlightPlan r = null;
        FleeAnchor chosenAnchor = default;
        CombatFlightPlan primaryPlan = null;
        FleeAnchor primaryAnchor = default;
        CombatFlightPlan fallbackAlt = null;
        FleeAnchor fallbackAnchor = default;
        bool origNoFallback = fi.NoHazardFallback;
        int anchorIdx = 0;
        bool tryAltHazard = false;
        bool exactUsedInCall = false;
        int cachedAltHomeIdx = -1;
        AIHomePath.Leg cachedAltHome = default;
        Func<int, int, int> cachedAltHomeDist = null;
        int cachedAltHomeStartCost = 0;

        if (awayOnly)
        {
            if (anchors.Count > 0) { chosenAnchor = anchors[0]; SetAnchorDir(ref fi, anchors[0].Tile, chosenAnchor.Kind == CombatFleeAnchorKind.BossEntry); }
            else if (fi.HasLlmGoalDir) SetAnchorDir(ref fi, llmGoal.Tile, false);
        }
        else if (anchors.Count == 0)
        {
            fi.HasRetreat = false;
            fi.AwayWide = true;
            if (fi.HasLlmGoalDir) SetAnchorDir(ref fi, llmGoal.Tile, false);
        }

        while (true)
        {
            r = null;
            if (!awayOnly && anchors.Count > 0)
            {
                var cand = anchors[anchorIdx];
                int2 rp = cand.Tile;
                fi.HasRetreat = true; fi.RetreatTile = (rp.x, rp.y); fi.RetreatLabel = cand.Label;
                fi.RetreatWay = null; fi.RetreatFail = null; fi.HomeDist = null; fi.HomeStartCost = 0;
                SetAnchorDir(ref fi, rp, cand.Kind == CombatFleeAnchorKind.BossEntry);
                bool useHomePath;
                if (anchorIdx == 0)
                {
                    chosenAnchor = cand;
                    primaryAnchor = cand;
                    fi.NoHazardFallback = origNoFallback;
                    bool allowHomePath = cand.IsBase || (math.max(math.abs(rp.x - me.x), math.abs(rp.y - me.y)) <= 48 && AITravel.KnownWalkable(rp));
                    useHomePath = allowHomePath;
                }
                else
                {
                    fi.NoHazardFallback = !tryAltHazard;
                    fi.PreferRetreat = true;
                    useHomePath = cand.IsBase;
                }
                if (useHomePath && math.distance((float2)rp, (float2)me) > 2f)
                {
                    bool cached = tryAltHazard && anchorIdx == cachedAltHomeIdx;
                    AIHomePath.Leg home;
                    if (cached)
                    {
                        home = cachedAltHome;
                        fi.HomeDist = cachedAltHomeDist;
                        fi.HomeStartCost = cachedAltHomeStartCost;
                    }
                    else
                    {
                        home = AIHomePath.Ask(server, me, rp, P.FleeLegTiles + 1, mp, blocked);
                        fi.HomeDist = AIHomePath.DistReader(me, rp, home, out fi.HomeStartCost);
                        if (anchorIdx > 0)
                        {
                            cachedAltHomeIdx = anchorIdx;
                            cachedAltHome = home;
                            cachedAltHomeDist = fi.HomeDist;
                            cachedAltHomeStartCost = fi.HomeStartCost;
                        }
                    }
                    var hk = home.Kind == AIHomePath.Kind.Ready ? AICombatFlee.HomeWayKind.Ready : home.Kind == AIHomePath.Kind.Wait ? AICombatFlee.HomeWayKind.Wait : AICombatFlee.HomeWayKind.Unreachable;
                    bool allowExactNow = !exactUsedInCall && !tryAltHazard;
                    if (allowExactNow)
                    {
                        bool lastWayPending = false;
                        r = AICombatFlee.PlanFlightHome(fi, P, hk, home.Way, home.Why, () =>
                        {
                            exactUsedInCall = true;
                            long x0 = System.Diagnostics.Stopwatch.GetTimestamp();
                            var ft = AIBodyPlans.Named("flee.old");
                            if (ft != null && (ft.FightN != fightN || math.cmax(math.abs(ft.Start - me)) > 1 || !math.all(ft.Target == rp) || ft.Changed)) { AIBodyPlans.Cancel(ft); ft = null; }
                            if (ft == null) { ft = AIBodyPlans.Begin("flee.old", AITunnel.BeginBodyPlan(server, player, mp, rp, walkOnly: true), me, rp, true, AIPrepBudget.Combat(AIBrain.PreparationBudgetMs)); ft.FightN = fightN; AIBodyPlans.SetNamed("flee.old", ft); }
                            retreatMs += (System.Diagnostics.Stopwatch.GetTimestamp() - x0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                            if (!ft.Done) { lastWayPending = true; return (null, "물러날 곳 쪽 길을 창 안에서 계산하는 중(전투 차선)"); }
                            AIBodyPlans.SetNamed("flee.old", null);
                            var plan = ft.Result; string pwhy = ft.Reason;
                            AIHomePath.CountExact();
                            if (plan != null && plan.walls.Count == 0 && plan.path.Count > 0)
                            {
                                var w = new List<(int x, int y)>(plan.path.Count);
                                foreach (var t in plan.path) w.Add((t.x, t.y));
                                return (w, null);
                            }
                            return (null, plan == null ? pwhy : "열린 길 없음");
                        }, out bool exact, () => lastWayPending);
                        r.Home = exact ? "exact" : home.Word;
                    }
                    else
                    {
                        r = AICombatFlee.PlanFlightHome(
                            fi, P, hk, home.Way, home.Why, exact: null, usedExact: out _);
                        r.Home = home.Word;
                    }
                    if (!cached) retreatMs += home.Ms;
                    r.HomeMs = home.Ms;
                    if (home.Kind != AIHomePath.Kind.Ready) r.Home += $"({home.Why})";
                }
            }
            if (r == null) r = AICombatFlee.PlanFlight(fi, P);

            if (awayOnly || anchors.Count <= 1) break;
            if (anchorIdx == 0)
            {
                primaryPlan = r;
                bool primaryDone = r.Pending
                    || (r.Ok && !r.ThroughHazard && (r.Kind == CombatFlightKind.Retreat || r.Kind == CombatFlightKind.Toward));
                if (primaryDone) break;
                anchorIdx = 1;
                tryAltHazard = false;
                continue;
            }
            if (!tryAltHazard)
            {
                if (r.Ok && !r.ThroughHazard && (r.Kind == CombatFlightKind.Retreat || r.Kind == CombatFlightKind.Toward))
                {
                    chosenAnchor = anchors[anchorIdx];
                    fallbackAlt = null;
                    break;
                }
                if (r.Pending && !primaryPlan.Ok && fallbackAlt == null)
                {
                    fallbackAlt = r;
                    fallbackAnchor = anchors[anchorIdx];
                    chosenAnchor = fallbackAnchor;
                    break;
                }
                if (!primaryPlan.Ok)
                {
                    if (r.Ok && (fallbackAlt == null || fallbackAlt.ThroughHazard))
                    {
                        fallbackAlt = r;
                        fallbackAnchor = anchors[anchorIdx];
                    }
                    else if (!r.Ok && fallbackAlt == null && !origNoFallback)
                    {
                        tryAltHazard = true;
                        continue;
                    }
                }
            }
            else
            {
                if (r.Ok && fallbackAlt == null)
                {
                    fallbackAlt = r;
                    fallbackAnchor = anchors[anchorIdx];
                }
                tryAltHazard = false;
            }
            anchorIdx++;
            if (anchorIdx >= anchors.Count)
            {
                if (fallbackAlt != null) { r = fallbackAlt; chosenAnchor = fallbackAnchor; }
                else { r = primaryPlan; chosenAnchor = primaryAnchor; }
                break;
            }
        }
        r.AnchorKind = chosenAnchor.Kind;
        r.AnchorIsBase = chosenAnchor.IsBase;
        r.AnchorTile = chosenAnchor.Kind != CombatFleeAnchorKind.None ? (chosenAnchor.Tile.x, chosenAnchor.Tile.y) : default;
        r.AnchorLabel = chosenAnchor.Label ?? "";
        r.LlmGoalLabel = fi.LlmGoalLabel ?? "";
        r.EmergencyOppositeDetour = r.Ok && AICombatFlee.IsOppositeDetour(fi.HasLlmGoalDir, fi.LlmGoalDirX, fi.LlmGoalDirY, fi.MeX, fi.MeY, r.Dest.x, r.Dest.y);
        if (r.Ok && r.Way != null && walkDoors.Count > 0)
        {
            for (int k = 1; k < r.Way.Count; k++)
            {
                var wt = new int2(r.Way[k].x, r.Way[k].y);
                if (!walkDoors.Contains(wt)) continue;
                r.HasDoor = true;
                r.DoorTile = r.Way[k];
                if (r.BackIdx >= k) r.BackIdx = k - 1;
                break;
            }
        }
        r.FightN = fightN; r.At = now;
        r.BossContext = fi.BossContext;
        r.Frame = UnityEngine.Time.frameCount; r.RetreatMs = retreatMs;
        r.PlanMs = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        return r;
    }

    private struct FleeAnchor
    {
        public CombatFleeAnchorKind Kind;
        public int2 Tile;
        public string Label;
        public bool IsBase;
    }

    // Resolves the current upper LLM Home/Goto retreat target (excluding boss/shape/non-tile targets).
    private static bool TryResolveLlmGoal(World server, Entity player, out FleeAnchor anchor)
    {
        anchor = default;
        var g = AIBrain.Goal;
        if (g == null) return false;
        if (g.kind == GoalKind.Home)
        {
            int2 pt = AIBaseInside.RetreatPoint(server, player, out string lbl, out _);
            anchor = new FleeAnchor { Kind = CombatFleeAnchorKind.LlmGoal, Tile = pt, Label = string.IsNullOrEmpty(lbl) ? "기지" : lbl, IsBase = true };
            return true;
        }
        if (g.kind == GoalKind.Goto)
        {
            PlaceRef pr = null;
            bool ok = false;
            try { ok = AIPlaces.Parse(g.where, out pr, out _); } catch { ok = false; }
            if (!ok || pr == null) return false;
            if (pr.Kind == "base")
            {
                int2 pt = AIBaseInside.RetreatPoint(server, player, out string lbl, out _);
                anchor = new FleeAnchor { Kind = CombatFleeAnchorKind.LlmGoal, Tile = pt, Label = string.IsNullOrEmpty(lbl) ? "기지" : lbl, IsBase = true };
                return true;
            }
            if (pr.Kind == "core")
            {
                anchor = new FleeAnchor { Kind = CombatFleeAnchorKind.LlmGoal, Tile = int2.zero, Label = "코어", IsBase = false };
                return true;
            }
            if (pr.Kind == "boss") return false;
            if (pr.HasTile)
            {
                string lbl = pr.Kind == "tile" ? $"({pr.X},{pr.Y})" : pr.Kind;
                anchor = new FleeAnchor { Kind = CombatFleeAnchorKind.LlmGoal, Tile = new int2(pr.X, pr.Y), Label = lbl, IsBase = false };
                return true;
            }
        }
        return false;
    }

    // Collects ordered safe retreat anchor candidates (1: LLM goal, 2: BossEntry in boss context, 3: Base).
    private static void CollectRetreatAnchors(World server, Entity player, AICombatSense.Reads sense, int2 me, CombatScriptParams P, bool awayOnly, bool hasLlmGoal, in FleeAnchor llmGoal, bool bossContext, CombatEpisode ep, List<FleeAnchor> dst)
    {
        dst.Clear();
        bool Safe(int2 pt) => math.distance((float2)pt, (float2)me) > 2f && !FoeNearPoint(sense.Foes, pt, P.FleeClearTiles);
        if (_planRespawnEvacuate)
        {
            if (!awayOnly)
            {
                int2 rPt = AIBaseInside.RetreatPoint(server, player, out string rLbl, out _);
                if (Safe(rPt)) dst.Add(new FleeAnchor { Kind = CombatFleeAnchorKind.Base, Tile = rPt, Label = rLbl, IsBase = true });
            }
            return;
        }
        if (_planRetreatToEnd)
        {
            int2 basePt = AIBaseInside.RetreatPoint(server, player, out string baseLbl, out _);
            if (Safe(basePt)) dst.Add(new FleeAnchor { Kind = CombatFleeAnchorKind.Base, Tile = basePt, Label = baseLbl, IsBase = true });
            return;
        }
        if (hasLlmGoal && !(!llmGoal.IsBase && ep != null && ep.LlmGoalReached) && Safe(llmGoal.Tile))
            dst.Add(llmGoal);
        if (bossContext && (ep == null || !ep.BossEntryReached))
        {
            bool gotEntry = false;
            int2 entry = default;
            try { gotEntry = AICombatBossRead.TryGetBossEntryTile(out entry); } catch { gotEntry = false; }
            if (gotEntry)
            {
                var nearby = new List<(float x, float y, bool boss)>(sense.Foes.Count);
                foreach (var f in sense.Foes)
                    nearby.Add((f.Pos.x, f.Pos.z, f.Kind != null && f.Kind.Boss));
                if (AICombatFlee.IsBossEntryAnchorUsable(me.x, me.y, entry.x, entry.y, nearby))
                    dst.Add(new FleeAnchor { Kind = CombatFleeAnchorKind.BossEntry, Tile = entry, Label = "보스 굴 입구", IsBase = false });
            }
        }
        int2 bPt = AIBaseInside.RetreatPoint(server, player, out string bLbl, out _);
        if (Safe(bPt))
        {
            bool dup = dst.Count > 0 && dst[0].IsBase && math.all(dst[0].Tile == bPt);
            if (!dup) dst.Add(new FleeAnchor { Kind = CombatFleeAnchorKind.Base, Tile = bPt, Label = bLbl, IsBase = true });
        }
    }

    private static bool FoeNearPoint(IList<AICombatSense.Foe> foes, int2 pt, float radius)
    {
        if (foes == null) return false;
        float2 p = new float2(pt.x, pt.y);
        for (int i = 0; i < foes.Count; i++)
            if (math.distance(foes[i].Pos.xz, p) <= radius) return true;
        return false;
    }

    private BodyInput Flee(World server, Entity player, float now)
    {
        var P = CombatScriptParams.Default;
        var sense = AICombatSense.Frame(server, player, now);
        _st.UpdateMaxFromTake(sense.Me.x, sense.Me.z);
        var held = AIBrain.CombatScriptHeld;
        var target = Target(sense);
        var chaser = Chaser(sense, held, target);
        if (chaser == null && _st.RespawnEvacuate) chaser = sense.Nearest(f => f.Kind == null || !f.Kind.Boss);
        var ep = _st.RespawnEvacuate ? null : AIBrain.CombatScriptEpisode;
        if (!_st.Fleeing || !_fActive)   // a new flight (also in a restarted skill: the state's order outlives the skill object)
        {
            _st.Fleeing = true; _fActive = true; ClearRangedWalk();
            if (_st.BossFlee && _st.BossFleeStartAt < 0f) _st.BossFleeStartAt = now;
            var cause = _st.RespawnEvacuate ? CombatFleeCause.RespawnEvacuate
                : _st.BossFlee ? CombatFleeCause.Boss
                : _st.FleeUnwinnable ? CombatFleeCause.Unwinnable
                : (_st.FleeHealth && _st.FleeEarlyHealth) ? CombatFleeCause.EarlyHealth
                : _st.FleeHealth ? CombatFleeCause.Health
                : CombatFleeCause.Other;
            string foeName = !string.IsNullOrEmpty(_st.FleeFoeName) ? _st.FleeFoeName : (chaser != null ? chaser.Name : "");
            bool newFlight = ep == null || ep.BeginFlight(now, sense.Me.x, sense.Me.z, cause, foeName);   // false: a restarted skill goes on with the same flight (its one end line)
            _fStartAt = !newFlight && ep.FlightAt >= 0f ? ep.FlightAt : now;
            if (ep == null) { _fEpLocal.RetreatDone = false; _fEpLocal.HasRetreat = false; }   // 재확인 G1: a new flight clears them (CombatEpisode.BeginFlight)
            _floorEsc.Reset(); _fDisengageExtended = false;
            _mLiveRangeDodge = false; _st.Dodging = false;
            _fFrom = sense.Me; _fClearSince = -1f; _fPlans = 0; _fRetries = 0; _fWatch.Reset(); _fBody.Reset(); _fDodging = false; _fDodgedInDoor = false; _fRetargeted = false; _fAwayRetried = false; _fBack = false; _fHomeWait = false; _fThroughHazard = false; _turn = 0; StopWalk();
            _st.Stance = "달아남";
            // P1a (전투 전종 설계 3.5.1-6, R2-S5): the third flight from the same enemy within 60 s walks to the retreat point (the core
            // side) to its end; with no way there it is an ordinary flight ('retreat none')
            bool retreatPlanned = false;
            string why = "";
            if (_st.RetreatToEnd)
            {
                retreatPlanned = FleePlan(server, player, sense, chaser, now, false, false, out string rwhy, true);
                if (!retreatPlanned && _fPending) why = rwhy;
                else if (!retreatPlanned) { _st.RetreatToEnd = false; AIPlayerSpikeMod.Log($"COMBAT-SCRIPT flee retreat none fight=#{_st.FightN} why='{rwhy}' — the third flight from e={_st.HeldId} has no way to the retreat point: an ordinary flight"); }
                else AIPlayerSpikeMod.Log($"COMBAT-SCRIPT flee retreat fight=#{_st.FightN} e={_st.HeldId} to={_fLabel} ({_fDest.x},{_fDest.y}) way={_fPath.Count} tiles — the third flight from it within {P.HealthEscWindowSeconds:F0}s: walked to the retreat point (the 3 s aggro end does not end it)");
            }
            if (!retreatPlanned && (_fPending || !FleePlan(server, player, sense, chaser, now, false, false, out why))) return FleeCannot(server, player, now, "① " + why, CannotFleeKind.NoPath);
            if (ep != null) ep.Fled = true;
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT flee start fight=#{_st.FightN}{(newFlight ? "" : " (restarted skill, same flight)")} planned={(_fUsedPlanned ? 1 : 0)} why='{_st.FleeWhy}' health={(_st.FleeHealth ? 1 : 0)} route={_fRoute.Row} ('{_fRoute.Why}') to={_fLabel} kind={_fKind} ({_fDest.x},{_fDest.y}) way={_fPath.Count} tiles final={(_fFinal ? 1 : 0)} contact={(_fBack ? $"1 backstep to ({_fBackTo.x},{_fBackTo.y}) of {_fContactSteps} steps" : "0")} foe={(chaser != null ? $"{chaser.Name} {chaser.Dist:F1} tiles chase {(chaser.Kind != null ? chaser.Kind.Chase : -1f):F1}" : "-")} at=({sense.Me.x:F1},{sense.Me.z:F1})");
            // 모드성능 S0 (설계 4-5): frames from the plan the leave was decided with to this first flee input, and that plan's time
            // (its retreat search is the sync AITunnel.Plan of the fight's long frames)
            AIPlayerSpikeMod.Log($"COMBAT-REACT fight=#{_st.FightN} frames={(_fPlanFrame >= 0 ? UnityEngine.Time.frameCount - _fPlanFrame : -1)} planned={(_fUsedPlanned ? 1 : 0)} planMs={_fPlanMs:F1} retreatMs={_fRetreatMs:F1} homeMs={_fHomeMs:F2} home={(_fHome == "" ? "-" : _fHome)}");
        }

        Entity passBoss = Entity.Null; string passName = "";
        bool bossPassBy = !_st.BossAllowed && AICombatBossRead.TryReadNonTargetPassByDodge(server, player, sense, now, out _, out passBoss, out passName, includeNonAllowedTargets: true);
        // ---- the ends
        // 2a 실기 2 (user decision): the goal is the aggro drop — no enemy read has targeted or hit me for FleeAggroOffSeconds
        float lastAggro = -999f;
        foreach (var f in sense.Foes) if (f.Dist <= 20f) lastAggro = math.max(lastAggro, math.max(f.TargetsMeAt, f.HitMeAt));
        bool retreating = AICombatFlee.RetreatHolds(_st.RetreatToEnd, _fRetreatDone, _fHasRetreat);   // P1a: to the retreat point first
        bool aggroOff = !retreating && AICombatFlee.AggroOff(now, lastAggro, _fStartAt, P);
        bool clear = chaser == null || chaser.Dist >= P.FleeClearTiles;
        bool clearDue = false;
        if (!retreating && clear && math.distance(sense.Me.xz, _fFrom.xz) >= P.FleeMinTiles)
        {
            if (_fClearSince < 0f) _fClearSince = now;
            clearDue = now - _fClearSince >= P.FleeClearSeconds;
        }
        else _fClearSince = -1f;
        if (bossPassBy) { aggroOff = false; clearDue = false; _fClearSince = -1f; }
        bool bossInDanger = AIBrain.CombatScriptBossRetreatDanger(server, sense, _st);
        if (bossInDanger) { aggroOff = false; clearDue = false; _fClearSince = -1f; }
        float limit = retreating ? P.RetreatMaxSeconds : P.FleeMaxSeconds;
        // TPC 실기 결함 1 · 검수 4 B4: ONE order for the ends of a flight (AICombatFlee.EndStep) — the time limit; then the walk away from a
        // ranged enemy that still has me in its range and line (it runs in THIS frame, also on the frame an end is first reached — the
        // 3 s aggro end stays true frame after frame, it must not stand the body still); then the aggro end and the 10-tile end
        var rn = RangedNear(sense, now);
        // R 몸 (설계 3.3 R): a straight shot at me is stepped out of before any walk of the flight (a shot from behind too)
        bool rDodge = RangeDodge(server, player, now, sense, "flee", out float2 rMove);
        // … and while it is stepped out of, the aggro end and the 10-tile end wait for it to pass (the time limit does not)
        if (_st.BossFlee) CheckBossBlockedReport(server, player, sense, chaser ?? target, now);
        UpdateFleeStatusNow(now);
        if (_fRangedWalk && !bossPassBy && now - _fStartAt < limit)
        {
            AICombatSense.Foe nearestOther = null;
            foreach (var f in sense.Foes)
            {
                if (f.E == _fRangedFoe || f.Dist >= P.FleeClearTiles) continue;
                if (!f.TargetsMe && !(f.HitMeAt > -900f && now - f.HitMeAt <= P.HitTargetsMeSeconds)) continue;
                if (nearestOther == null || f.Dist < nearestOther.Dist) nearestOther = f;
            }
            if (nearestOther != null)
            {
                ClearRangedWalk();
                aggroOff = false; clearDue = false; _fClearSince = -1f;
                _fWatch.Reset();
                if (chaser == null || nearestOther.Dist < chaser.Dist) chaser = nearestOther;
                if (!FleeReplan(server, player, sense, chaser, now, awayOnly: false, retry: false, out string replanWhy))
                    return FleeNoLeg(server, player, now, sense, chaser, true, replanWhy, "근접 위협");
            }
        }
        if (bossPassBy && now - _fStartAt < limit)
        {
            _st.Dodging = true;
            _st.Stance = "달아남: 보스 통과 비킴";
            bool inDoor = _fWalk != null && _fWalk.InDoorStep;
            if (!_fDodging) { _fDodging = true; _fDodgedInDoor = inDoor; _turn = 0; StopWalk(); }
            else if (inDoor) _fDodgedInDoor = true;
            // a frame with every way past the boss shut stands: the flight's own walk does not go on
            var pb = BodyInput.Idle;
            if (_st.WeaponSlot >= 0 && _st.WeaponSlot < 10) pb.slot = _st.WeaponSlot;
            pb.move = PassByWalk(server, player, sense, now, passBoss, passName, "flee");
            if (math.lengthsq(pb.move) > 1e-6f) pb.face = pb.move;
            return WithFleeEat(server, player, sense, now, pb);
        }
        switch (AICombatFlee.EndStep(_fRangedWalk, rn != null || rDodge && _fRangedWalk, now - _fStartAt >= limit, aggroOff && !rDodge, clearDue && !rDodge))
        {
            case AICombatFlee.FlightEndStep.Limit:
                ClearRangedWalk();
                return HandleFleeLimit(server, player, sense, chaser, target, held, limit, now);
            case AICombatFlee.FlightEndStep.RangedClear: _fRangedWalk = false;
                if (bossInDanger) { ClearRangedWalk(); break; }
                return FleeEnd(server, player, now, $"원거리 적의 사거리·탄 줄 밖({RangedOut(sense, now, _fRangedFoe)}; {_fRangedWhy})", sense);
            case AICombatFlee.FlightEndStep.RangedWalk:
                if (!_fRangedWalk) StartRangedWalk(rn, aggroOff ? $"쫓던 적이 {P.FleeAggroOffSeconds:F0}초 동안 나를 노리지 않음" : $"쫓는 적이 {P.FleeClearTiles:F0}칸 밖 {P.FleeClearSeconds:F0}초");
                if (TryReadSideTellDodge(server, player, sense, null, now, "flee", out float2 rwSideMv, out _))
                {
                    _fDodging = true; _st.Dodging = true;
                    var rwSide = BodyInput.Idle;
                    if (_st.WeaponSlot >= 0 && _st.WeaponSlot < 10) rwSide.slot = _st.WeaponSlot;
                    rwSide.move = Walk(server, player, sense, rwSideMv, now, alts: 1);
                    if (math.lengthsq(rwSide.move) > 1e-6f) rwSide.face = rwSide.move;
                    return WithFleeEat(server, player, sense, now, rwSide);
                }
                if (rDodge && !_rLast.Waits)
                {
                    _fDodging = true; _st.Dodging = true;
                    if (_rLastLive) NoteLiveDodgeUsed("flee", sense.Hp);
                    return WithFleeEat(server, player, sense, now, RangeFleeInput(server, player, sense, rMove, now));
                }
                _fDodging = false; _st.Dodging = false;
                // EndStep picks the ranged walk with rn null while a shot is dodged (rDodge && _fRangedWalk): walk away from the started foe, else stand.
                var rf = rn ?? (sense.By.TryGetValue(_fRangedFoe, out var rf0) ? rf0 : null);
                if (rf == null) return WithFleeEat(server, player, sense, now, RangeFleeInput(server, player, sense, float2.zero, now));
                { var rw = RangedWalk(server, player, sense, rf, now); if (rDodge && !RangeKeepsClear(sense, rw.move)) { rw.move = float2.zero; StopWalk(); } return WithFleeEat(server, player, sense, now, rw); }
            case AICombatFlee.FlightEndStep.AggroEnd: return FleeEnd(server, player, now, $"쫓던 적이 {P.FleeAggroOffSeconds:F0}초 동안 나를 노리지 않음(어그로 풀림{(chaser != null ? $", {chaser.Name} {chaser.Dist:F1}칸" : "")}){RangedNote(sense, now)}", sense);
            case AICombatFlee.FlightEndStep.ClearEnd: return FleeEnd(server, player, now, $"쫓는 적이 {P.FleeClearTiles:F0}칸 밖 {P.FleeClearSeconds:F0}초{RangedNote(sense, now)}", sense);
        }
        // 검수 5 중-2: one 'still near' for every failed re-plan of this frame (the arrival, a navigator failure, the rebuild, the look again)
        bool stillNear = chaser != null && chaser.Dist < P.FleeClearTiles;
        if (!stillNear && chaser == null && _st.RespawnEvacuate)
            stillNear = AIBrain.HasActiveDangerAtLive(server, player, sense.Me.x, sense.Me.z, now);
        if (!stillNear && bossInDanger) stillNear = true;
        bool TryExtendDisengage()
        {
            if (!_st.FleeByBossDisengage || _fRetreatDone || chaser == null || aggroOff || _fDisengageExtended) return false;
            _fDisengageExtended = true;
            return FleeReplan(server, player, sense, chaser, now, awayOnly: false, retry: false, out _);
        }
        bool charger = chaser != null && CommitKind(chaser);   // 검수 5 중-1: the way left is measured again against where it stands now
        // ---- 'cannot flee' ② / ③ (design 3.1), every RuleSeconds
        if (now - _fRuleAt >= P.RuleSeconds)
        {
            _fRuleAt = now;
            if (!_st.RespawnEvacuate && AICombatRules.CannotFleeNow(sense, _st, now)) return FleeCannot(server, player, now, _st.CannotFleeWhy, _st.CannotFleeKind);
            if (chaser == null || chaser.Dist >= P.FleeClearTiles) _fWatch.Reset();
            else if (_fWatch.NoGain(now, chaser.Dist, P)) return FleeCannot(server, player, now, $"③ {P.FleeNoGainSeconds:F0}초 달렸는데 {chaser.Name}와의 거리가 {P.FleeNoGainTiles:F0}칸도 안 늘어남({chaser.Dist:F1}칸)", CannotFleeKind.NoGain);
            // 검수 5 중-1: between dodges, the way left comes nearer to the charging beast where it stands now → planned again
            if (charger && AICombatFlee.ChargerRecheck(true, _fDodging, sense.Me.x, sense.Me.z, _fPath, _fSeg, chaser.Pos.x, chaser.Pos.z, P))
            {
                AIPlayerSpikeMod.Log($"COMBAT-SCRIPT flee recheck fight=#{_st.FightN} the way left to {_fLabel} ({_fDest.x},{_fDest.y}) comes nearer to {chaser.Name} at ({chaser.Pos.x:F1},{chaser.Pos.z:F1}) {chaser.Dist:F1} tiles — the way is planned again");
                if (!FleeReplan(server, player, sense, chaser, now, _fAway, false, out string rwhy)) return FleeNoLeg(server, player, now, sense, chaser, stillNear, rwhy, "다시 잼");
            }
            else if (!_fDodging && !_fFollowWay)
            {
                BuildLiveFleeFoes(sense, player, P, _fLiveFoes);
                var meTile = AIEdge.StandTile(server, sense.Me);
                BuildRemainingLiveWay(meTile, sense.Me, P.FleeZoneLookTiles, _fLiveWay, out bool liveDestInLook);
                bool checkLiveDest = liveDestInLook || _st.CannotFleeCount > 0;
                bool checkHazard = !_fThroughHazard;
                Func<int, int, bool> liveHazard = checkHazard ? MakeFleeLiveHazard(server) : null;
                if (AICombatFlee.RemainingWayBlocked((meTile.x, meTile.y), _fLiveWay, (_fDest.x, _fDest.y), _fLiveFoes, P, checkLiveDest, liveHazard))
                {
                    bool switchedToDetour = false;
                    if (!_fBack && !_fDetourWay && !_fHasDoor && _fWalk != null && _fWalk.PathTiles != null && _fWalk.PathTiles.Count > 0
                        && _fPath != null && _fPath.Count >= 2)
                    {
                        BuildRemainingFromPlannedPath(meTile, sense.Me, _fPath, _fSeg, P.FleeZoneLookTiles, _fPlanWay, out bool planDestInLook);
                        bool checkPlanDest = planDestInLook || _st.CannotFleeCount > 0;
                        if (!AICombatFlee.RemainingWayBlocked((meTile.x, meTile.y), _fPlanWay, (_fDest.x, _fDest.y), _fLiveFoes, P, checkPlanDest, liveHazard))
                        {
                            StartDetourFollow(sense.Me, now);
                            switchedToDetour = true;
                            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT flee path-recheck fight=#{_st.FightN} A* shortcut invaded foe/hazard — following verified {_fLabel} path ({_fPath.Count} tiles)");
                        }
                    }
                    if (!switchedToDetour)
                    {
                        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT flee path-recheck fight=#{_st.FightN} remaining way to {_fLabel} ({_fDest.x},{_fDest.y}) invaded by foe/hazard — replanning");
                        if (FleeReplan(server, player, sense, chaser, now, _fAway, false, out string rwhy))
                        {
                            if (!_fFollowWay && !_fBack && !_fHasDoor && _fPath != null && _fPath.Count >= 2)
                                StartDetourFollow(sense.Me, now);
                        }
                        else
                        {
                            if (liveHazard != null && !AICombatFlee.RemainingWayBlocked((meTile.x, meTile.y), _fLiveWay, (_fDest.x, _fDest.y), _fLiveFoes, P, checkLiveDest, null))
                                _fThroughHazard = true;
                            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT flee path-recheck fight=#{_st.FightN} no cleaner detour ('{rwhy}') — continuing current way");
                        }
                    }
                }
            }
        }

        var bi = BodyInput.Idle;
        if (_st.WeaponSlot >= 0 && _st.WeaponSlot < 10) bi.slot = _st.WeaponSlot;   // 2b: a pick still in the bag (10..) is not a hand slot
        // ---- a wind-up on the way: the fighting body's danger logic (its Dodge only)
        bool dodge = false; CombatBodyOut o = default; string chargeDodge = "";
        AICombatSense.Foe chargeFoe = null;
        // Dodge jump landings, any non-boss charger's anticipation/run (target or chaser), or melee wind-ups while fleeing.
        if (target != null && JumpKind(target))
        {
            if (JumpDodge(server, player, now, sense, target, out float2 jm, out _)) { dodge = true; o.State = CombatBodyState.Dodge; o.MoveX = jm.x; o.MoveY = jm.y; o.FaceX = jm.x; o.FaceY = jm.y; }
        }
        if (!dodge && target != null && CommitDodge(server, player, now, sense, target, out float2 cm, out chargeDodge))
        {
            chargeFoe = target;
            dodge = math.lengthsq(cm) > 1e-6f; o.State = CombatBodyState.Dodge; o.MoveX = cm.x; o.MoveY = cm.y; o.FaceX = cm.x; o.FaceY = cm.y;
        }
        if (!dodge && chargeDodge == "" && chaser != null && chaser != target && CommitDodge(server, player, now, sense, chaser, out float2 cm2, out chargeDodge))
        {
            chargeFoe = chaser;
            dodge = math.lengthsq(cm2) > 1e-6f; o.State = CombatBodyState.Dodge; o.MoveX = cm2.x; o.MoveY = cm2.y; o.FaceX = cm2.x; o.FaceY = cm2.y;
        }
        if (!dodge && chargeDodge == "" && target != null && !JumpKind(target) && !CommitKind(target))
        {
            float swingLeft = 0f;
            try { AIMotion.Swing(server, player, out swingLeft, out _, out _); } catch { }
            var bin = new CombatBodyIn
            {
                Now = now, MeX = sense.Me.x, MeY = sense.Me.z, HasTarget = true, FoeX = target.Pos.x, FoeY = target.Pos.z,
                Foe = AICombatSense.ReadOf(target, sense, now), Zone = target.Zone, TargetsMe = target.TargetsMe,
                SwingLeft = swingLeft, SwingLen = _swingLen > 0f ? _swingLen : P.SwingSeconds, HandReady = false,
                Ground = GroundNow(server, player, sense, now),
            };
            o = AICombatBody.Step(bin, _fBody, P);
            dodge = o.State == CombatBodyState.Dodge && o.MoveX * o.MoveX + o.MoveY * o.MoveY > 1e-6f;
        }
        AICombatSense.Foe sideDodgeFoe = null;
        bool sideWeighed = false;
        var sideExcept = dodge ? (chargeFoe ?? target) : null;
        if (TryReadSideTellDodge(server, player, sense, sideExcept, now, "flee", out float2 sideMv, out sideDodgeFoe))
        {
            dodge = true;
            sideWeighed = true;
            o.State = CombatBodyState.Dodge;
            o.MoveX = sideMv.x; o.MoveY = sideMv.y;
            o.FaceX = sideMv.x; o.FaceY = sideMv.y;
        }
        if (rDodge)
        {
            if (!sideWeighed)
            {
                bool takeRange = false;
                float2 rangeMv = rMove;
                if (_rLastLive)
                {
                    if (!_rLast.Hold && math.lengthsq(rMove) > 1e-6f
                        && (!dodge || target == null || math.dot(rMove, sense.Me.xz - target.Pos.xz) >= 0f))
                    {
                        NoteLiveDodgeUsed("flee", sense.Hp);
                        takeRange = true;
                    }
                }
                else
                {
                    bool jumpOrCharge = chargeDodge != "" || (target != null && (JumpKind(target) || CommitKind(target)));
                    var rpick = AICombatRange.Arbitrate(_rLast, _rm, new V2(sense.Me.x, sense.Me.z), P.Walk * sense.MySlow, dodge, new V2(o.MoveX, o.MoveY), false,
                        target != null, target != null ? new V2(target.Pos.x, target.Pos.z) : new V2(0f, 0f), out V2 rmv, out _, jumpOrCharge ? -1f : MeleeIn(target), jumpOrCharge ? 0f : target != null ? target.Zone : 0f, GroundNow(server, player, sense, now));
                    if (rpick == AICombatRange.OverPick.Range || rpick == AICombatRange.OverPick.StandClear || rpick == AICombatRange.OverPick.Slide || rpick == AICombatRange.OverPick.WaitShot)
                    {
                        takeRange = true;
                        rangeMv = new float2(rmv.x, rmv.y);
                    }
                }
                if (takeRange)
                {
                    bool inDoor = _fWalk != null && _fWalk.InDoorStep;
                    if (!_fDodging) { _fDodging = true; _fDodgedInDoor = inDoor; _turn = 0; StopWalk(); }
                    else if (inDoor) _fDodgedInDoor = true;
                    return WithFleeEat(server, player, sense, now, RangeFleeInput(server, player, sense, rangeMv, now));
                }
            }
        }
        var dodgeFoe = chargeDodge != "" && chargeFoe != null ? chargeFoe : sideDodgeFoe ?? target;
        bool attackOn = dodgeFoe != null && AICombatCommit.FleeAttackOn(dodgeFoe.Phase, o.NextSrc == "hitPending", chargeDodge != "");
        if (sideDodgeFoe != null && (sideDodgeFoe.Phase != 0 || sideDodgeFoe.JumpPhase == CombatJumpPhase.Windup || sideDodgeFoe.JumpPhase == CombatJumpPhase.Air || ChargeOn(sideDodgeFoe, player))) attackOn = true;
        bool sideStand = AICombatCommit.FleeSideStand(chargeDodge, dodge);
        if (dodge || sideStand)
        {
            bool inDoor = _fWalk != null && _fWalk.InDoorStep;
            if (!_fDodging) { _fDodging = true; _fDodgedInDoor = inDoor; _turn = 0; StopWalk(); AIPlayerSpikeMod.Log($"COMBAT-SCRIPT flee dodge fight=#{_st.FightN} dist={(dodgeFoe != null ? dodgeFoe.Dist : 0f):F2} foePhase={(dodgeFoe != null ? dodgeFoe.Phase : 0)} dodgeAlt={AICombatScript.AltTurnsDeg[o.DodgeAlt]:F0}° inDoorStep={(inDoor ? 1 : 0)}{(chargeDodge != "" ? " charge=" + chargeDodge : "")}"); }
            else if (inDoor) _fDodgedInDoor = true;
            if (sideStand) { if (dodgeFoe != null) bi.face = new float2(dodgeFoe.Pos.x - sense.Me.x, dodgeFoe.Pos.z - sense.Me.z); return WithFleeEat(server, player, sense, now, bi); }
            if (sideWeighed)
            {
                bi.move = Walk(server, player, sense, new float2(o.MoveX, o.MoveY), now, alts: 1);
                bi.face = math.lengthsq(bi.move) > 1e-6f ? bi.move : new float2(o.FaceX, o.FaceY);
                return WithFleeEat(server, player, sense, now, bi);
            }
            bi.move = Walk(server, player, sense, new float2(o.MoveX, o.MoveY), now);
            if (rDodge && _rLastLive && !RangeKeepsClear(sense, bi.move))
            {
                float meleeIn = chargeDodge == "" && target != null && !JumpKind(target) && !CommitKind(target) ? MeleeIn(target) : -1f;
                if (meleeIn < 0f || meleeIn - Math.Max(0f, _rLast.ImpactIn) - AICombatRange.PassWait >= AICombatRange.MeleeOutSeconds)
                {
                    bi.move = float2.zero;
                    StopWalk();
                }
            }
            bi.face = math.lengthsq(bi.move) > 1e-6f ? bi.move : new float2(o.FaceX, o.FaceY);
            return WithFleeEat(server, player, sense, now, bi);
        }
        if (AICombatFlee.DodgeEnds(dodge, attackOn, _fDodging))   // 검수 S2: only once its attack is over (a standing dodge is not the end)
        {
            _fDodging = false; _st.Dodging = false;
            _st.Stance = "달아남";
            float off = AICombatFlee.OffPath(sense.Me.x, sense.Me.z, _fPath, _fSeg, out int offSeg);
            bool nearer = charger && AICombatFlee.WayNearerCharger(sense.Me.x, sense.Me.z, _fPath, offSeg, chaser.Pos.x, chaser.Pos.z, P);   // 검수 5 중-1
            if (AICombatFlee.Rebuild(true, _fDodgedInDoor, off, P, nearer))
            {
                AIPlayerSpikeMod.Log($"COMBAT-SCRIPT flee rebuild fight=#{_st.FightN} after a dodge: {(_fDodgedInDoor ? "dodged in an own-door step" : off > P.FleeOffPathTiles ? $"{off:F2} tiles off the way (> {P.FleeOffPathTiles:F1})" : $"the way left comes nearer to {chaser.Name} at ({chaser.Pos.x:F1},{chaser.Pos.z:F1})")} — the way is planned again and a new navigator made");
                if (!FleeReplan(server, player, sense, chaser, now, _fAway, false, out string why)) return FleeNoLeg(server, player, now, sense, chaser, stillNear, why, "회피 뒤");   // 검수 S2: not counted (① is "no place", not "dodged often"); 검수 5 중-2
            }
            _fDodgedInDoor = false; _turn = 0; StopWalk();
        }

        // ---- Emergency gap escape: strictly follow verified tile sequence _fPath step-by-step (never enemy-blind A* or straight shortcut).
        if (_fFollowWay)
        {
            if (_fPath == null || _fPath.Count < 2)
            {
                _fFollowWay = false;
            }
            else
            {
                // Re-validate remaining gap edges every RuleSeconds against dynamic attacking/closing foes.
                if (now - _fWayRecheckAt >= P.RuleSeconds && _fWayIdx < _fPath.Count)
                {
                    _fWayRecheckAt = now;
                    var liveFoes = _fLiveFoes;
                    BuildLiveFleeFoes(sense, player, P, liveFoes);
                    if (liveFoes.Count > 0 && !AICombatFlee.ValidateEmergencyWay(_fPath, _fWayIdx, liveFoes))
                    {
                        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT flee gap-recheck fight=#{_st.FightN} remaining gap step invalidated by dynamic enemy/attack — replanning");
                        _fFollowWay = false;
                        if (!FleeReplan(server, player, sense, chaser, now, _fAway, true, out string why))
                            return FleeNoLeg(server, player, now, sense, chaser, stillNear, why, "비상 틈새 동적 재검사 뒤");
                        return WithFleeEat(server, player, sense, now, bi);
                    }
                }
                while (_fWayIdx < _fPath.Count && math.distance(sense.Me.xz, new float2(_fPath[_fWayIdx].x, _fPath[_fWayIdx].y)) <= 0.45f)
                    _fWayIdx++;
                if (_fWayIdx >= _fPath.Count)
                {
                    _fFollowWay = false;
                    bool replanAwayOnly = _fStagedFallback ? false : _fAway;
                    _fStagedFallback = false;
                    string why = "", arrived = _fLabel;
                    var arr = AICombatFlee.OnArrival(replanAwayOnly, stillNear, () => FleeReplan(server, player, sense, chaser, now, replanAwayOnly, false, out why));
                    if (arr == AICombatFlee.Arrival.Escaped && _fAway && TryExtendDisengage())
                        return WithFleeEat(server, player, sense, now, bi);
                    if (arr == AICombatFlee.Arrival.Escaped) return FleeEnd(server, player, now, $"{arrived} 도착{(why != "" ? ", 다음 다리 없음" : "")}(쫓는 적 {(chaser != null ? chaser.Dist.ToString("F1") + "칸" : "없음")})", sense);
                    if (arr == AICombatFlee.Arrival.CannotFlee) return FleeNoLeg(server, player, now, sense, chaser, stillNear, why, arrived + " 도착");
                    return WithFleeEat(server, player, sense, now, bi);
                }
                var nextPt = new float2(_fPath[_fWayIdx].x, _fPath[_fWayIdx].y);
                bi.move = Walk(server, player, sense, nextPt - sense.Me.xz, now, alts: 3);
                if (math.lengthsq(bi.move) < 1e-6f)
                {
                    _fFollowWay = false;
                    if (!FleeReplan(server, player, sense, chaser, now, _fAway, true, out string why))
                        return FleeNoLeg(server, player, now, sense, chaser, stillNear, why, "비상 틈새 경로 막힘 뒤");
                    return WithFleeEat(server, player, sense, now, bi);
                }
                if (rDodge && !RangeKeepsClear(sense, bi.move)) { bi.move = float2.zero; StopWalk(); }
                if (math.lengthsq(bi.move) > 1e-6f) bi.face = bi.move;
                return WithFleeEat(server, player, sense, now, bi);
            }
        }

        // Verified detour path following when enemy-blind A* shortcuts through an enemy zone.
        if (_fDetourWay)
        {
            if (_fPath == null || _fPath.Count < 2 || _fHasDoor)
            {
                _fDetourWay = false;
            }
            else
            {
                int nextIdx = AICombatFlee.AdvanceDetourWayIdx(sense.Me.x, sense.Me.z, _fPath, _fWayIdx);
                if (nextIdx != _fWayIdx) { _fWayIdx = nextIdx; _fDetourWayAt = now; }
                if (_fWayIdx < _fPath.Count && now - _fDetourWayAt >= 1.5f)
                {
                    AIPlayerSpikeMod.Log($"COMBAT-SCRIPT flee detour-stall fight=#{_st.FightN} way[{_fWayIdx}/{_fPath.Count}] ({_fPath[_fWayIdx].x},{_fPath[_fWayIdx].y}) stalled {now - _fDetourWayAt:F1}s — replanning");
                    _fDetourWay = false;
                    if (!FleeReplan(server, player, sense, chaser, now, _fAway, false, out _))
                        FleeNav(server, player, now, _fNavTol);
                    return WithFleeEat(server, player, sense, now, bi);
                }
                if (_fWayIdx >= _fPath.Count)
                {
                    _fDetourWay = false;
                    if (!_fRetreatDone && AICombatFlee.RetreatReached(_fKind, _fFinal, sense.Me.x, sense.Me.z, _fRetreatTile, _fHasRetreat, P))
                    {
                        if (!stillNear && TryExtendDisengage()) return WithFleeEat(server, player, sense, now, bi);
                        if (!stillNear) return FleeEnd(server, player, now, $"{_fLabel} 도착", sense);
                        if (FEp.RetreatAnchorIsBase) _fRetreatDone = true;
                        else
                        {
                            if (FEp.RetreatAnchorKind == CombatFleeAnchorKind.BossEntry) FEp.BossEntryReached = true;
                            else if (FEp.RetreatAnchorKind == CombatFleeAnchorKind.LlmGoal) FEp.LlmGoalReached = true;
                            _fAway = false;
                        }
                    }
                    string why = "", arrived = _fLabel;
                    var arr = AICombatFlee.OnArrival(_fAway, stillNear, () => FleeReplan(server, player, sense, chaser, now, _fAway, false, out why));
                    if (arr == AICombatFlee.Arrival.Escaped && _fAway && TryExtendDisengage())
                        return WithFleeEat(server, player, sense, now, bi);
                    if (arr == AICombatFlee.Arrival.Escaped) return FleeEnd(server, player, now, $"{arrived} 도착{(why != "" ? ", 다음 다리 없음" : "")}(쫓는 적 {(chaser != null ? chaser.Dist.ToString("F1") + "칸" : "없음")})", sense);
                    if (arr == AICombatFlee.Arrival.CannotFlee) return FleeNoLeg(server, player, now, sense, chaser, stillNear, why, arrived + " 도착");
                    return WithFleeEat(server, player, sense, now, bi);
                }
                var nextPt = new float2(_fPath[_fWayIdx].x, _fPath[_fWayIdx].y);
                bi.move = Walk(server, player, sense, nextPt - sense.Me.xz, now, alts: 3);
                if (math.lengthsq(bi.move) < 1e-6f)
                {
                    _fDetourWay = false;
                    FleeNav(server, player, now, _fNavTol);
                    return WithFleeEat(server, player, sense, now, bi);
                }
                if (rDodge && !RangeKeepsClear(sense, bi.move)) { bi.move = float2.zero; StopWalk(); }
                if (math.lengthsq(bi.move) > 1e-6f) bi.face = bi.move;
                return WithFleeEat(server, player, sense, now, bi);
            }
        }

        // ---- 고침 B: the back-step out of contact — straight to its tile (away from the enemy), then the navigator
        if (_fBack)
        {
            var to = new float2(_fBackTo.x, _fBackTo.y);
            bool reached = math.distance(sense.Me.xz, to) <= 0.45f;
            if (reached || now >= _fBackUntil)
            {
                _fBack = false; _turn = 0; StopWalk();
                AIPlayerSpikeMod.Log($"COMBAT-SCRIPT flee backstep fight=#{_st.FightN} {(reached ? "reached" : "time up")} ({_fBackTo.x},{_fBackTo.y}) foe={(chaser != null ? chaser.Dist.ToString("F1") : "-")} tiles — the navigator to {_fLabel} ({_fDest.x},{_fDest.y})");
                FleeNav(server, player, now, _fNavTol);
            }
            else
            {
                bi.move = Walk(server, player, sense, to - sense.Me.xz, now);
                if (rDodge && !RangeKeepsClear(sense, bi.move)) { bi.move = float2.zero; StopWalk(); }
                if (math.lengthsq(bi.move) > 1e-6f) bi.face = bi.move;
                return WithFleeEat(server, player, sense, now, bi);
            }
        }
        // 모드성능 S3 (설계 4-2 2): planned while the home map was not ready for my tile (the leg toward the retreat point / away) — the
        // retreat leg as soon as the map answers here, so the first leg becomes the exact way home a few frames after the flight began
        if (_fHomeWait && !_fRetreatDone && !_fRangedWalk && UnityEngine.Time.frameCount - _fHomeTryFrame >= HomeTryFrames && AIHomePath.ReadyFor(AIEdge.StandTile(server, sense.Me), _fHomeRp)) FleeUpgrade(server, player, sense, chaser, now);
        if (_fWalk == null) FleeNav(server, player, now, _fNavTol);

        // ---- the walk
        AICombatFlee.OffPath(sense.Me.x, sense.Me.z, _fPath, _fSeg, out _fSeg);
        var ns = _fWalk.Step(server, player, now, out var walkIn, holdSlot: bi.slot);
        if (ns == WalkStatus.Moving && _fWalk.InDoorStep && rDodge && !RangeKeepsClear(sense, walkIn.move)) { walkIn.move = float2.zero; StopWalk(); return WithFleeEat(server, player, sense, now, walkIn); }
        if (ns == WalkStatus.Moving && _fWalk.InDoorStep) { PauseEatForDoor(now); _turn = 0; StopWalk(); return walkIn; }
        float2 move = walkIn.move;
        if (ns == WalkStatus.Arrived)
        {
            // 2a 실기 2: the retreat point's leg is the last one — reached and nobody near: escaped; still chased: on with open
            // tiles away that never go nearer to it (the base / facility side), never another leg toward it
            if (!_fRetreatDone && AICombatFlee.RetreatReached(_fKind, _fFinal, sense.Me.x, sense.Me.z, _fRetreatTile, _fHasRetreat, P))
            {
                if (!stillNear && TryExtendDisengage()) return WithFleeEat(server, player, sense, now, bi);
                if (!stillNear) return FleeEnd(server, player, now, $"{_fLabel} 도착", sense);
                if (FEp.RetreatAnchorIsBase)
                {
                    _fRetreatDone = true;
                    AIPlayerSpikeMod.Log($"COMBAT-SCRIPT flee retreat-reached fight=#{_st.FightN} {_fLabel} ({_fDest.x},{_fDest.y}) with {(chaser != null ? $"{chaser.Name} {chaser.Dist:F1} tiles" : "foe")} on me — on with open tiles away, never nearer to the retreat point ({_fRetreatTile.x},{_fRetreatTile.y})");
                }
                else
                {
                    if (FEp.RetreatAnchorKind == CombatFleeAnchorKind.BossEntry) FEp.BossEntryReached = true;
                    else if (FEp.RetreatAnchorKind == CombatFleeAnchorKind.LlmGoal) FEp.LlmGoalReached = true;
                    _fAway = false;
                    AIPlayerSpikeMod.Log($"COMBAT-SCRIPT flee anchor-reached fight=#{_st.FightN} kind={FEp.RetreatAnchorKind} {_fLabel} ({_fDest.x},{_fDest.y}) — advancing to next retreat anchor");
                }
            }
            // the next leg toward the retreat point, or another open tile away while it is still near (고침 C: its dead end re-targets once).
            // flee 고침 (b): an open tile away reached with nobody near ends at once; with no next leg the flight is escaped when
            // nobody is within FleeClearTiles whatever the leg was, ① only while the chaser is still near
            string why = "", arrived = _fLabel;
            var arr = AICombatFlee.OnArrival(_fAway, stillNear, () => FleeReplan(server, player, sense, chaser, now, _fAway, false, out why));
            if (arr == AICombatFlee.Arrival.Escaped && _fAway && TryExtendDisengage())
                return WithFleeEat(server, player, sense, now, bi);
            if (arr == AICombatFlee.Arrival.Escaped) return FleeEnd(server, player, now, $"{arrived} 도착{(why != "" ? ", 다음 다리 없음" : "")}(쫓는 적 {(chaser != null ? chaser.Dist.ToString("F1") + "칸" : "없음")})", sense);
            if (arr == AICombatFlee.Arrival.CannotFlee) return FleeCannot(server, player, now, "① " + why);
            move = float2.zero;
        }
        else if (ns == WalkStatus.Failed)
        {
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT flee navfail fight=#{_st.FightN} to ({_fDest.x},{_fDest.y}): {_fWalk.FailReason}");
            if (!FleeReplan(server, player, sense, chaser, now, _fAway, true, out string why)) return FleeNoLeg(server, player, now, sense, chaser, stillNear, why, "길찾기 실패 뒤");
            move = float2.zero;
        }
        // 검수 S2: while its attack is on a navigator step toward it is not taken — straight away instead
        if (chaser != null ? AICombatFlee.UseNav(move.x, move.y, chaser.Pos.x - sense.Me.x, chaser.Pos.z - sense.Me.z, attackOn) : math.lengthsq(move) > 1e-6f)
        {
            if (TryGuardFleeNavStep(server, player, sense, move, now, out float2 guarded)) bi.move = guarded;
            else { bi.move = move; _turn = 0; StopWalk(); }
        }
        else if (chaser != null) bi.move = Walk(server, player, sense, sense.Me.xz - chaser.Pos.xz, now);   // design 9.6-9: no move from the navigator yet — straight away from the enemy
        if (math.lengthsq(bi.move) < 1e-6f && !_fDodging && !rDodge && !(_fThroughHazard && (_fFollowWay || _fDetourWay)))
        {
            float2 escape = float2.zero;
            if (ApplyCombatFloorEscape(server, player, sense, chaser ?? target, now, _rLast.Dodging, ref escape, ref bi.primary))
                bi.move = Walk(server, player, sense, escape, now, avoidHazard: false);
        }
        if (rDodge && !RangeKeepsClear(sense, bi.move)) { bi.move = float2.zero; StopWalk(); }   // 검수 8 I3: holding clear of a shot's line — no walk back into it
        if (math.lengthsq(bi.move) > 1e-6f) bi.face = bi.move;
        return WithFleeEat(server, player, sense, now, bi);
    }

    // Runs walking eat evaluation/input while fleeing and merges food slot + secondary after movement/door steps.
    private BodyInput WithFleeEat(World server, Entity player, AICombatSense.Reads sense, float now, BodyInput bi)
    {
        var eat = EatStep(server, player, sense, null, now, fleeing: true);
        if (eat.Active) { bi.slot = eat.Slot; bi.secondary = eat.Secondary; }
        return bi;
    }

    private AITileReader _fHazardReader;
    private int _fHazardReaderFrame = -1;

    private AITileReader FleeHazardReader(World server)
    {
        int frame = UnityEngine.Time.frameCount;
        if (_fHazardReaderFrame != frame || _fHazardReader == null)
        {
            _fHazardReader = new AITileReader(server);
            _fHazardReaderFrame = frame;
        }
        return _fHazardReader;
    }

    private Func<int, int, bool> MakeFleeLiveHazard(World server)
    {
        var htr = FleeHazardReader(server);
        return (x, y) => AIContinuousHazard.IsTileHazardous(server, htr, x, y);
    }

    // Guards an A* Steer step against stepping onto damage floors or active continuous hazards.
    private bool TryGuardFleeNavStep(World server, Entity player, AICombatSense.Reads sense, float2 move, float now, out float2 guarded)
    {
        guarded = move;
        if (_fThroughHazard || _fDodging || _st.Dodging || _rLast.Dodging || _mLiveRangeDodge || (_fWalk != null && _fWalk.InDoorStep) || math.lengthsq(move) <= 1e-6f)
            return false;
        var g = GroundNow(server, player, sense, now);
        bool hasFloor = g != null && g.Built && g.DamageFloorCount > 0;
        bool hasCont = AIContinuousHazard.TryGetFrameSnapshot(server, out var snap) && snap != null && snap.Count > 0;
        if (!hasFloor && !hasCont) return false;

        var P = CombatScriptParams.Default;
        float2 dir = math.normalize(move);
        int meTx = CombatGround.TileOf(sense.Me.x), meTy = CombatGround.TileOf(sense.Me.z);
        int nx = CombatGround.TileOf(sense.Me.x + dir.x * P.StepLook);
        int ny = CombatGround.TileOf(sense.Me.z + dir.y * P.StepLook);
        if (nx == meTx && ny == meTy)
        {
            nx = meTx + CombatGround.TileOf(dir.x);
            ny = meTy + CombatGround.TileOf(dir.y);
        }

        bool nextHaz = (hasFloor && g.IsDamageFloor(nx, ny))
            || (hasCont && AIContinuousHazard.IsTileInHazard(server, nx, ny, FleeHazardReader(server)));
        if (!nextHaz) return false;

        if (!_fBack && !_fDetourWay && !_fHasDoor && _fPath != null && _fPath.Count >= 2)
        {
            var meTile = AIEdge.StandTile(server, sense.Me);
            BuildLiveFleeFoes(sense, player, P, _fLiveFoes);
            BuildRemainingFromPlannedPath(meTile, sense.Me, _fPath, _fSeg, P.FleeZoneLookTiles, _fPlanWay, out bool planDestInLook);
            bool checkPlanDest = planDestInLook || _st.CannotFleeCount > 0;
            Func<int, int, bool> liveHazard = MakeFleeLiveHazard(server);
            if (!AICombatFlee.RemainingWayBlocked((meTile.x, meTile.y), _fPlanWay, (_fDest.x, _fDest.y), _fLiveFoes, P, checkPlanDest, liveHazard))
            {
                StartDetourFollow(sense.Me, now);
                AIPlayerSpikeMod.Log($"COMBAT-SCRIPT flee nav-hazard fight=#{_st.FightN} A* step into hazard ({nx},{ny}) — following verified {_fLabel} path ({_fPath.Count} tiles)");
                _fWayIdx = AICombatFlee.AdvanceDetourWayIdx(sense.Me.x, sense.Me.z, _fPath, _fWayIdx);
                if (_fWayIdx < _fPath.Count)
                {
                    var nextPt = new float2(_fPath[_fWayIdx].x, _fPath[_fWayIdx].y);
                    float2 detourMove = Walk(server, player, sense, nextPt - sense.Me.xz, now, alts: 3);
                    if (math.lengthsq(detourMove) > 1e-6f)
                    {
                        guarded = detourMove;
                        return true;
                    }
                }
            }
        }

        float2 safeMove = Walk(server, player, sense, move, now);
        guarded = math.lengthsq(safeMove) > 1e-6f ? safeMove : move;
        return true;
    }

    // Where to run (design 5.6, 고침 A–C) and a new navigator there (or the back-step first). false (why): no place (design 3.1
    // '달아날 수 없음' ①). The first plan of a flight is the one the leave was decided with (CombatScriptState.FleePlanned).
    private bool FleePlan(World server, Entity player, AICombatSense.Reads sense, AICombatSense.Foe chaser, float now, bool awayOnly, bool retry, out string why, bool retreatOnly = false, bool wide = false, bool noHazardFallback = false)
    {
        var P = CombatScriptParams.Default;
        why = "";
        _fLastHazardRejected = false;
        _fPlans++;
        var ep = _st.RespawnEvacuate ? null : AIBrain.CombatScriptEpisode;
        if (ep != null) ep.FlightPlans++;
        if (retry && ++_fRetries > P.FleeMaxReplans) { why = $"길을 {P.FleeMaxReplans}번 넘게 다시 찾음(길찾기 실패·회피 뒤·새 칸)"; return false; }
        // ---- HEADING SPOT (design 5.6). The move side's Heading(member) — its Via and Dest — is NOT in this tree (the move /
        // explore conversation's commit 6). When it arrives, fill HasHeading and WayPassesFoe from it HERE; when the route says
        // ToVia, walk to Via instead of the retreat point; when its EndWhy is Deferred, FleeEnd sends Released(Deferred) with
        // the Via (or the blocked tile) — CombatEpisode / CombatScriptReleased take HasDeferred then. Until then every flight
        // is the table's last row (Escaped, never Deferred).
        var rin = new CombatFleeRouteIn { HasHeading = false, WayPassesFoe = false, FoeChase = chaser != null && chaser.Kind != null ? chaser.Kind.Chase : -1f, FoeRanged = chaser != null && chaser.Kind != null && chaser.Kind.Range, MyWalk = P.Walk };
        _fRoute = AICombatFlee.Route(rin, P);
        // 고침 A: the plan the leave was decided with (same function, same inputs, this moment), else planned now
        // Hook can promote a normal flight to a boss retreat after the first plan was made.
        bool usePlanned = !noHazardFallback && !awayOnly && !retreatOnly && !wide && !retry && !_fRetreatDone
            && AICombatFlee.UsePlanned(_st.FleePlanned, _st.FightN, now)
            && _st.FleePlanned.BossContext == ((_st.BossFlee || _st.FleeByBoss) && !_st.RespawnEvacuate);
        // 2a 실기 2: past the retreat point only open tiles away, never nearer to it
        bool hasAvoidSpot = false; float avoidX = 0f, avoidY = 0f, avoidR = 0f;
        if (!usePlanned && _st.RespawnEvacuate && chaser == null)
            hasAvoidSpot = AIBrain.TryActiveDangerSpotLive(server, player, sense.Me.x, sense.Me.z, now, out avoidX, out avoidY, out avoidR);
        bool prevNoFallback = _planNoHazardFallback, prevBoss = _planBossFlee, prevRetreatEnd = _planRetreatToEnd, prevRespawn = _planRespawnEvacuate;
        bool allowStagedReplan = (_st.BossFlee || _st.FleeByBoss) && !_st.RespawnEvacuate && _st.CannotFleeCount > 0 && _st.BossFleePathFails >= 1;
        bool hasLastStagedReplan = allowStagedReplan && _st.HasLastStagedEscape && now - _st.LastStagedAt < P.BossStagedPingPongSeconds;
        bool prevStaged = _planAllowStagedFallback, prevLast = _planHasLastStagedFrom, prevDisengage = _planBossDisengage;
        int prevX = _planLastStagedFromX, prevY = _planLastStagedFromY;
        _planAllowStagedFallback = allowStagedReplan;
        _planHasLastStagedFrom = hasLastStagedReplan;
        _planLastStagedFromX = _st.LastStagedFromX;
        _planLastStagedFromY = _st.LastStagedFromY;
        _planBossDisengage = _st.FleeByBossDisengage;
        _planNoHazardFallback = noHazardFallback;
        _planBossFlee = _st.BossFlee || _st.FleeByBoss;
        _planRetreatToEnd = _st.RetreatToEnd;
        _planRespawnEvacuate = _st.RespawnEvacuate;
        CombatFlightPlan plan;
        try
        {
            plan = usePlanned ? _st.FleePlanned : PlanFlight(server, player, sense, chaser, _st.FightN, now, awayOnly || _fRetreatDone, retreatOnly && !_fRetreatDone, wide, _fRetreatDone, _fRetreatTile, hasAvoidSpot, avoidX, avoidY, avoidR, requireExit: _st.CannotFleeCount > 0);
        }
        finally
        {
            _planAllowStagedFallback = prevStaged;
            _planHasLastStagedFrom = prevLast;
            _planLastStagedFromX = prevX;
            _planLastStagedFromY = prevY;
            _planBossDisengage = prevDisengage;
            _planNoHazardFallback = prevNoFallback;
            _planBossFlee = prevBoss;
            _planRetreatToEnd = prevRetreatEnd;
            _planRespawnEvacuate = prevRespawn;
        }
        _fUsedPlanned = usePlanned;   // 검수 F2: the flee start line says whether the first plan was the handed one
        _fPlanFrame = plan.Frame; _fPlanMs = plan.PlanMs; _fRetreatMs = plan.RetreatMs;   // 모드성능 S0: COMBAT-REACT
        _st.FleePlanned = null;
        _fPending = !plan.Ok && plan.Pending;   // 검수 3 M4: FleeCannot holds it only FleePendingSeconds
        _fLastHazardRejected = !plan.Ok && plan.HazardRejected;
        if (!plan.Ok) { why = plan.Why; return false; }
        FleeAdopt(server, player, plan, now);
        return true;
    }

    // the plan of a leg taken: where to, the navigator (or the back-step first)
    private void FleeAdopt(World server, Entity player, CombatFlightPlan plan, float now)
    {
        var P = CombatScriptParams.Default;
        var ep = _st.RespawnEvacuate ? null : AIBrain.CombatScriptEpisode;
        _fHome = plan.Home; _fHomeMs = plan.HomeMs;   // 모드성능 S3: COMBAT-REACT home=
        if (plan.HomeWait) { if (!_fHomeWait) _fHomeWaitFrame = plan.Frame >= 0 ? plan.Frame : UnityEngine.Time.frameCount; _fHomeWait = true; _fHomeRp = new int2(plan.RetreatTile.x, plan.RetreatTile.y); }
        else _fHomeWait = false;
        if (plan.HasRetreat && !_fRetreatDone) { _fHasRetreat = true; _fRetreatTile = plan.RetreatTile; }
        FEp.RetreatAnchorKind = plan.AnchorKind;
        FEp.RetreatAnchorIsBase = plan.AnchorIsBase;
        _fAnchorLabel = plan.AnchorLabel ?? "";
        _fAnchorTile = plan.AnchorTile;
        _fEmergencyOppositeDetour = plan.EmergencyOppositeDetour;
        _fContactSteps = plan.ContactSteps; _fKind = plan.Kind; _fAway = plan.Kind == CombatFlightKind.Away; _fFinal = plan.Final; _fDest = new int2(plan.Dest.x, plan.Dest.y); _fPath = plan.Way; _fLabel = plan.Label; _fSeg = 0;
        _fHasDoor = plan.HasDoor; _fDoorTile = new int2(plan.DoorTile.x, plan.DoorTile.y);
        _fFollowWay = plan.FollowWay && plan.Way != null && plan.Way.Count >= 2;
        _fStagedFallback = plan.StagedFallback;
        if (plan.StagedFallback)
        {
            float3 curPos = _fFrom;
            try { curPos = AIBody.Pos(server, player); } catch { }
            _st.HasLastStagedEscape = true;
            _st.LastStagedFromX = CombatGround.TileOf(curPos.x);
            _st.LastStagedFromY = CombatGround.TileOf(curPos.z);
            _st.LastStagedAt = now;
        }
        else if (plan.Ok && (plan.Kind == CombatFlightKind.Retreat || plan.Kind == CombatFlightKind.Toward))
        {
            _st.BossFleeRetryFails = 0;
            _st.BossFleePathFails = 0;
        }
        _bossFleeManyUntil = -999f;
        _fDetourWay = false;
        _fDetourWayAt = -99f;
        _fThroughHazard = plan.ThroughHazard;
        _fWayIdx = 1;
        _fWayRecheckAt = now;
        if (ep != null) ep.FlightTo = plan.Label;
        if (plan.EmergencyOppositeDetour && ep != null && !ep.OppositeDetourReported)
        {
            ep.OppositeDetourReported = true;
            string goalLbl = !string.IsNullOrEmpty(plan.LlmGoalLabel) ? plan.LlmGoalLabel : "지정 목표";
            AIBrain.ReportCombatUpper(server, player, $"도주 중 목표({goalLbl}) 방향이 막혀 반대쪽({plan.Dest.x},{plan.Dest.y})으로 비상 우회 중", immediate: false);
        }
        UpdateFleeStatusNow(now);
        _fNavTol = plan.Kind == CombatFlightKind.Retreat && _fFinal ? 1.5f : plan.Kind == CombatFlightKind.Away ? 0.5f : 0.6f;
        if (_fFollowWay)
        {
            _fBack = false;
            if (_fWalk != null) { try { _fWalk.Stop(); } catch { } _fWalk = null; }
        }
        else if (plan.Contact && plan.BackIdx > 0)
        {
            // 고침 B: in contact — walk the way's first tiles (away from the enemy) straight, then the navigator
            _fBack = true; _fBackTo = new int2(plan.Way[plan.BackIdx].x, plan.Way[plan.BackIdx].y); _fBackUntil = now + P.FleeBackStepSeconds;
            if (_fWalk != null) { try { _fWalk.Stop(); } catch { } _fWalk = null; }
        }
        else { _fBack = false; FleeNav(server, player, now, _fNavTol); }
    }

    // Collects current enemy positions, padded zones, and active attack-tell flags into dst for dynamic flee validation.
    private static void BuildLiveFleeFoes(AICombatSense.Reads sense, Entity player, CombatScriptParams P, List<KeepAwayFoe> dst)
    {
        dst.Clear();
        foreach (var f in sense.Foes)
        {
            if (f.Hp <= 0 || f.Dist > 20f) continue;
            bool attacking = f.Phase == 1 || f.Phase == 2 || f.JumpPhase == CombatJumpPhase.Windup || f.JumpPhase == CombatJumpPhase.Air;
            if (!attacking && CommitKind(f))
            {
                var cv = CommitView(f, player, out _);
                if (cv != null && (cv.phase == ChargePhase.Anticipation || cv.phase == ChargePhase.Charging)) attacking = true;
            }
            dst.Add(new KeepAwayFoe(f.Pos.x, f.Pos.z, f.Zone + P.FleeZonePad, attacking));
        }
    }

    private void StartDetourFollow(float3 pos, float now)
    {
        _fDetourWay = true;
        _fDetourWayAt = now;
        int bi = 0;
        float bd = float.MaxValue;
        for (int k = 0; k < _fPath.Count; k++)
        {
            float d = math.distancesq(pos.xz, new float2(_fPath[k].x, _fPath[k].y));
            if (d < bd) { bd = d; bi = k; }
        }
        _fWayIdx = (bi == 0 && _fPath.Count > 1) ? 1 : bi;
        if (_fWalk != null) { try { _fWalk.Stop(); } catch { } _fWalk = null; }
    }

    // Builds the remaining planned path tiles from me without skipping the first unreached tile.
    private static void BuildRemainingFromPlannedPath(int2 me, float3 pos, List<(int x, int y)> path, int fromIdx, int maxLook, List<(int x, int y)> dst, out bool destWithinLook)
    {
        dst.Clear();
        dst.Add((me.x, me.y));
        destWithinLook = true;
        if (path == null || path.Count == 0) return;
        int startSearch = Math.Max(0, Math.Min(fromIdx, path.Count - 1));
        int bi = startSearch;
        float bd = float.MaxValue;
        for (int k = startSearch; k < path.Count; k++)
        {
            float d = math.distancesq(pos.xz, new float2(path[k].x, path[k].y));
            if (d < bd) { bd = d; bi = k; }
        }
        int first = (path[bi].x == me.x && path[bi].y == me.y) ? bi + 1 : bi;
        int added = 0;
        int idx = first;
        for (; idx < path.Count && added < maxLook; idx++)
        {
            var t = path[idx];
            if (t.Equals(dst[dst.Count - 1])) continue;
            dst.Add(t);
            added++;
        }
        destWithinLook = idx >= path.Count;
    }

    // Builds the remaining live walk tiles from the current tile using AIWalkStep.PathTiles, back-step planned tiles, or _fPath fallback.
    private void BuildRemainingLiveWay(int2 me, float3 pos, int maxLook, List<(int x, int y)> dst, out bool destWithinLook)
    {
        dst.Clear();
        dst.Add((me.x, me.y));
        destWithinLook = true;
        if (!_fBack && !_fDetourWay && _fWalk != null && _fWalk.PathTiles != null && _fWalk.PathTiles.Count > 0)
        {
            var tiles = _fWalk.PathTiles;
            int bi = 0;
            float bd = float.MaxValue;
            for (int k = 0; k < tiles.Count; k++)
            {
                float d = math.distancesq(pos.xz, new float2(tiles[k].x, tiles[k].y));
                if (d < bd) { bd = d; bi = k; }
            }
            int first = (tiles[bi].x == me.x && tiles[bi].y == me.y) ? bi + 1 : bi;
            int added = 0;
            int idx = first;
            for (; idx < tiles.Count && added < maxLook; idx++)
            {
                var t = (x: tiles[idx].x, y: tiles[idx].y);
                if (t.Equals(dst[dst.Count - 1])) continue;
                dst.Add(t);
                added++;
            }
            destWithinLook = idx >= tiles.Count;
            return;
        }
        if (_fBack)
        {
            if (_fPath != null && _fPath.Count > 0)
            {
                BuildRemainingFromPlannedPath(me, pos, _fPath, 0, maxLook, dst, out destWithinLook);
                return;
            }
            var bt = (x: _fBackTo.x, y: _fBackTo.y);
            if (!bt.Equals(dst[dst.Count - 1])) dst.Add(bt);
            return;
        }
        int startIdx = _fDetourWay ? Math.Max(0, _fWayIdx - 1) : _fSeg;
        BuildRemainingFromPlannedPath(me, pos, _fPath, startIdx, maxLook, dst, out destWithinLook);
    }

    // Refreshes the active flee snapshot exposed for read-only upper reporting.
    private void UpdateFleeStatusNow(float now)
    {
        if (_st.RespawnEvacuate) return;
        var ep = AIBrain.CombatScriptEpisode;
        if (ep == null || !ep.FlightOn) return;
        var st = new CombatFleeStatus
        {
            Active = true,
            FightN = _st.FightN,
            Cause = ep.FlightKind.ToString(),
            AnchorKind = ep.RetreatAnchorKind,
            AnchorX = ep.RetreatAnchorKind != CombatFleeAnchorKind.None ? _fAnchorTile.x : 0,
            AnchorY = ep.RetreatAnchorKind != CombatFleeAnchorKind.None ? _fAnchorTile.y : 0,
            AnchorLabel = _fAnchorLabel ?? "",
            DestX = _fDest.x,
            DestY = _fDest.y,
            FlightKind = _fKind,
            ThroughHazard = _fThroughHazard,
            EmergencyOppositeDetour = _fEmergencyOppositeDetour,
            ElapsedSec = _fStartAt >= 0f ? Math.Max(0f, now - _fStartAt) : 0f,
            UpdatedAt = UnityEngine.Time.realtimeSinceStartup,
        };
        AIBrain.UpdateActiveFleeStatus(in st);
    }

    // 모드성능 S3: the home map answers my tile now — planned again with the retreat way; taken only when the plan is the retreat leg (a
    // way that crosses a zone or nears a charger leaves the leg walked as it is). Counted as a plan of the flight; COMBAT-HOME says the
    // frames from the plan that waited to this exact leg (설계 4-3: 120 Hz 25~50 ms, a 2x slower PC at 60 Hz 65~115 ms)
    private void FleeUpgrade(World server, Entity player, AICombatSense.Reads sense, AICombatSense.Foe chaser, float now)
    {
        _fHomeTryFrame = UnityEngine.Time.frameCount;
        bool prevBoss = _planBossFlee, prevRetreatEnd = _planRetreatToEnd, prevRespawn = _planRespawnEvacuate;
        _planBossFlee = _st.BossFlee || _st.FleeByBoss;
        _planRetreatToEnd = _st.RetreatToEnd;
        _planRespawnEvacuate = _st.RespawnEvacuate;
        try
        {
            var up = PlanFlight(server, player, sense, chaser, _st.FightN, now, false, false, requireExit: _st.CannotFleeCount > 0);
            int waited = _fHomeWaitFrame >= 0 ? UnityEngine.Time.frameCount - _fHomeWaitFrame : -1;
            if (!up.Ok || up.Kind != CombatFlightKind.Retreat || (up.ThroughHazard && !_fThroughHazard))
            {
                if (!up.HomeWait) { _fHomeWait = false; AIPlayerSpikeMod.Log($"COMBAT-HOME fight=#{_st.FightN} frames={waited} taken=0 why='{(up.Ok ? (up.ThroughHazard && !_fThroughHazard ? "지속 피해·위험 바닥 통과 경로라 현재 안전 다리 유지" : up.Label) : up.Why)}' — the home map answers, the retreat leg is not taken: the {_fLabel} leg goes on"); }
                return;
            }
            _fPlans++; var ep = _st.RespawnEvacuate ? null : AIBrain.CombatScriptEpisode; if (ep != null) ep.FlightPlans++;
            AIPlayerSpikeMod.Log($"COMBAT-HOME fight=#{_st.FightN} frames={waited} taken=1 from={_fKind} to={up.Label} ({up.Dest.x},{up.Dest.y}) way={up.Way.Count} tiles homeMs={up.HomeMs:F2} — the exact way home replaces the leg planned while the home map was not ready");
            _turn = 0; StopWalk();
            FleeAdopt(server, player, up, now);
        }
        finally
        {
            _planBossFlee = prevBoss;
            _planRetreatToEnd = prevRetreatEnd;
            _planRespawnEvacuate = prevRespawn;
        }
    }

    // 고침 C: a dead end of the open tiles away (no farther open tile while it is still near) re-targets to the retreat point
    // ONCE in a flight before 'cannot flee' ①
    private bool FleeReplan(World server, Entity player, AICombatSense.Reads sense, AICombatSense.Foe chaser, float now, bool awayOnly, bool retry, out string why)
    {
        bool canAltBeforeFallback = !(retry && _fRetries + 1 > CombatScriptParams.Default.FleeMaxReplans)
            && (AICombatFlee.AwayRetry(awayOnly, _fAwayRetried, false)
                || (!_fRetreatDone && AICombatFlee.Retarget(awayOnly, _fRetargeted, false)));
        if (canAltBeforeFallback)
        {
            if (FleePlan(server, player, sense, chaser, now, awayOnly, retry, out why, noHazardFallback: true)) return true;
            if (_fPending) return false;
            bool primaryHadHazard = _fLastHazardRejected;
            string firstSafe = why;
            if (AICombatFlee.AwayRetry(awayOnly, _fAwayRetried, false))
            {
                if (FleePlan(server, player, sense, chaser, now, true, false, out string whySafe0, false, true, noHazardFallback: true))
                {
                    _fAwayRetried = true;
                    AIPlayerSpikeMod.Log($"COMBAT-SCRIPT flee awaytry fight=#{_st.FightN} the way to the retreat point ran out ('{firstSafe}') — the open tile away once ({CombatScriptParams.Default.FleeTowardSteps} steps): {_fLabel} ({_fDest.x},{_fDest.y}) way={_fPath.Count} tiles");
                    return true;
                }
                if (!primaryHadHazard && !_fLastHazardRejected)
                {
                    _fAwayRetried = true;
                    AIPlayerSpikeMod.Log($"COMBAT-SCRIPT flee awaytry fight=#{_st.FightN} the way to the retreat point ran out ('{firstSafe}') — the open tile away once ({CombatScriptParams.Default.FleeTowardSteps} steps): none: {whySafe0}");
                    why = firstSafe + " · 적 반대쪽 칸 한 번 더: " + whySafe0;
                    return false;
                }
            }
            else if (!_fRetreatDone && AICombatFlee.Retarget(awayOnly, _fRetargeted, false))
            {
                if (FleePlan(server, player, sense, chaser, now, false, false, out string whySafe2, true, false, noHazardFallback: true))
                {
                    _fRetargeted = true;
                    AIPlayerSpikeMod.Log($"COMBAT-SCRIPT flee retarget fight=#{_st.FightN} the open tiles away ran out ('{firstSafe}') — to the retreat point once: {_fLabel} ({_fDest.x},{_fDest.y}) way={_fPath.Count} tiles");
                    return true;
                }
                if (_fPending) { why = whySafe2; return false; }
                if (!primaryHadHazard && !_fLastHazardRejected)
                {
                    _fRetargeted = true;
                    AIPlayerSpikeMod.Log($"COMBAT-SCRIPT flee retarget fight=#{_st.FightN} the open tiles away ran out ('{firstSafe}') — to the retreat point once: none: {whySafe2}");
                    why = firstSafe + " · 물러날 곳으로 다시 겨눔: " + whySafe2;
                    return false;
                }
            }
            // Safe primary and alternative both failed with at least one hazard rejection: retry with hazard fallback without double-counting retry.
            retry = false;
        }
        if (FleePlan(server, player, sense, chaser, now, awayOnly, retry, out why)) return true;
        if (_fPending) return false;
        bool replansOut = retry && _fRetries > CombatScriptParams.Default.FleeMaxReplans;
        bool towardSide = !awayOnly;   // the dead end was on the way to the retreat point (its leg / the leg toward it) or at it
        if (AICombatFlee.AwayRetry(!towardSide, _fAwayRetried, replansOut))
        {
            // 2a 실기 2 (live b4): the mirror of the re-target — the open tile away once (wide) before ①
            _fAwayRetried = true;
            string first0 = why;
            bool ok0 = FleePlan(server, player, sense, chaser, now, true, false, out string why0, false, true);
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT flee awaytry fight=#{_st.FightN} the way to the retreat point ran out ('{first0}') — the open tile away once ({CombatScriptParams.Default.FleeTowardSteps} steps): {(ok0 ? $"{_fLabel} ({_fDest.x},{_fDest.y}) way={_fPath.Count} tiles" : "none: " + why0)}");
            if (!ok0) why = first0 + " · 적 반대쪽 칸 한 번 더: " + why0;
            return ok0;
        }
        if (_fRetreatDone || !AICombatFlee.Retarget(awayOnly, _fRetargeted, replansOut)) return false;   // 2a 실기 2: no re-target back toward the base once its point is reached
        _fRetargeted = true;
        string first = why;
        bool ok = FleePlan(server, player, sense, chaser, now, false, false, out string why2, true);
        if (!ok && _fPending) { _fRetargeted = false; why = why2; return false; }
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT flee retarget fight=#{_st.FightN} the open tiles away ran out ('{first}') — to the retreat point once: {(ok ? $"{_fLabel} ({_fDest.x},{_fDest.y}) way={_fPath.Count} tiles" : "none: " + why2)}");
        if (!ok) why = first + " · 물러날 곳으로 다시 겨눔: " + why2;
        return ok;
    }

    // Merges active continuous hazard tiles onto the global avoid zones for flee pathfinding.
    private static (int x, int y, int r)[] FleeZones(World server, Entity player)
    {
        (int x, int y, int r)[] baseZones = null;
        try { var fn = AIWalkStep.AvoidZonesFor; baseZones = fn != null ? fn() : null; } catch { }
        if (!AIContinuousHazard.TryGetFrameSnapshot(server, out var snap) || snap == null || snap.Count == 0)
            return baseZones;
        return AIContinuousHazard.MergeAvoidZones(server, AIBody.Pos(server, player), baseZones, 28f);
    }

    private void FleeNav(World server, Entity player, float now, float tolerance)
    {
        if (_fWalk != null) { try { _fWalk.Stop(); } catch { } }
        _fWalk = new AIWalkStep { CombatLane = true };
        _fWalk.ZonesOverride = () => FleeZones(server, player);
        if (_fHasDoor) _fWalk.ConfigureDoorOptions(mustPassDoor: _fDoorTile);
        _fWalk.Start(server, player, _fDest, tolerance, now);
        _fSeg = 0;
    }

    // 검수 5 중-2: a re-plan failed outside the arrival (a navigator failure, the rebuild after a dodge, the look again): the
    // same judgement as the arrival's (AICombatFlee.OnReplanFail) — escaped when nobody is within FleeClearTiles, else ①
    private BodyInput FleeNoLeg(World server, Entity player, float now, AICombatSense.Reads sense, AICombatSense.Foe chaser, bool stillNear, string why, string when)
        => AICombatFlee.OnReplanFail(stillNear) == AICombatFlee.Arrival.Escaped
            ? FleeEnd(server, player, now, $"{when} 다음 다리 없음(쫓는 적 {(chaser != null ? chaser.Dist.ToString("F1") + "칸" : "없음")})", sense)
            : FleeCannot(server, player, now, "① " + why, CannotFleeKind.NoPath);

    private BodyInput FleeEnd(World server, Entity player, float now, string why, AICombatSense.Reads sense)
    {
        _fDetourWayAt = -99f;
        _fDodging = false; _st.Dodging = false;
        var rn = RangedNear(sense, now);
        if (rn != null)
        {
            if (!_fRangedWalk) StartRangedWalk(rn, why);
            return BodyInput.Idle;
        }
        ClearRangedWalk();
        _fDisengageExtended = false;
        SettleEatenStage1(server, player, sense, now, fleeing: true);
        _fActive = false; _fFollowWay = false; _fStagedFallback = false; _fDetourWay = false; _fThroughHazard = false; _fWayIdx = 0;
        if (_st.RespawnEvacuate)
        {
            _st.RespawnEvacuate = false; _st.FleeOrder = false; _st.Fleeing = false; _fBack = false;
            if (_fWalk != null) { try { _fWalk.Stop(); } catch { } _fWalk = null; }
            AIBrain.CombatScriptOnRespawnEvacuateDone();
            return EndSelf(CombatSelfEnd.Released, "부활 대피 완료: " + why);
        }
        AIBrain.CombatScriptFlightEnd(CombatFlightEnd.Escaped, why, now, sense.Me.x, sense.Me.z, "self");   // 고침 D: the one end line (Escaped set on the episode)
        _st.EscapeEnd(now, "달아남: " + why, sense.Hp, sense.Measure.HitsCounted);
        return EndSelf(CombatSelfEnd.Released, "달아남: " + why);
    }

    // design 3.1 '달아날 수 없음': held 15 s; a health leave fights on (the rules then say 'cannot flee → fight'), any other leave
    // (no weapon, no damage, the weapon broke) lets the fight go as 1b did
    private BodyInput FleeCannot(World server, Entity player, float now, string why, CannotFleeKind kind = CannotFleeKind.None)
    {
        ClearRangedWalk();
        _fDetourWayAt = -99f;
        _fDisengageExtended = false;
        var P = CombatScriptParams.Default;
        bool pending = _fPending && kind != CannotFleeKind.NoGain && kind != CannotFleeKind.FastChaser;
        _fPending = false;
        if (_st.RespawnEvacuate)
        {
            _st.RespawnEvacuate = false; _st.FleeOrder = false; _st.Fleeing = false; _fActive = false; _fBack = false; _fThroughHazard = false;
            if (_fWalk != null) { try { _fWalk.Stop(); } catch { } _fWalk = null; }
            return EndSelf(CombatSelfEnd.Released, "부활 대피 경로 차단: " + why);
        }
        if (!pending) _st.CannotFleeCount++;
        float3 at = _fFrom; try { at = AIBody.Pos(server, player); } catch { }
        if (!_st.CannotFlee(now)) { if (pending) _st.LatchFleePending(why, now, P); else _st.LatchCannotFlee(why, now, P, at.x, at.z, kind); }
        _st.Fleeing = false; _st.FleeOrder = false; _fActive = false; _fBack = false; _fFollowWay = false; _fStagedFallback = false; _fDetourWay = false; _fThroughHazard = false; _fWayIdx = 0;
        if (_fWalk != null) { try { _fWalk.Stop(); } catch { } _fWalk = null; }
        if (!_st.HasArm && LastResortPick(server, player, _st, now, why)) _st.FleeFightOn = true;   // R1 실기 결함 3: no way to run and no weapon — the last resort fights on
        bool fight = (_st.FleeHealth || _st.FleeFightOn) && _st.HasArm;   // 원거리 R1: a ranged weapon fights on too   // 2c-p (design 8.3): a non-health leave that answers 'cannot flee' with 'fight on' too
        // P1a (3.5.1-4, R2-B1): a health leave, the leave of a fight the script did not hold, a boss's — the answer table, never a
        // release: a body and a melee weapon fight on, a body without one holds, no body tries the flight again
        // P2 (3.3 J) · 검수 1 I3: a jump kind's flight and any flight with no melee weapon (bow only / nothing) are answered by the table too (hold)
        var table = AICombatHandoff.CannotFleeAnswer(_st.Category, _st.HasArm, _st.BossFlee);
        if (table == CombatHandAnswer.FightOn) fight = true;
        else if (table == CombatHandAnswer.Hold || table == CombatHandAnswer.FleeRetry) fight = false;
        if (pending && table == CombatHandAnswer.None && _st.HasArm) fight = true;   // 검수 3 M4: the last way still searched — not let go: the fight body (no strike) until the leave is judged again
        DropEat("cannotflee", now);   // 검수 중2: back to the fight — no eat goes on from before the flight (EatStep starts over with its gap)
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT cannotflee fight=#{_st.FightN} why='{why}' leave='{_st.FleeWhy}' — {(fight ? (_st.FleeHealth ? "a health leave: fights on" : "answer=fightOn (design 8.3): fights on") : table == CombatHandAnswer.Hold ? "answer=Hold: holds (P1a)" : "answer=FleeRetry: tries again (P1a)")} (held {(pending ? $"{AIFmt.F(P.FleePendingSeconds, 2)}s — the last way still searched (combat lane), no strike meanwhile" : $"{AIFmt.F(P.CannotFleeHoldSeconds, 0)}s")})");
        bool kept = fight || table == CombatHandAnswer.Hold || table == CombatHandAnswer.FleeRetry;
        AIBrain.CombatScriptFlightEnd(kept ? CombatFlightEnd.FoughtOn : CombatFlightEnd.Dropped, "달아날 수 없음 " + why, now, at.x, at.z, "cannotflee");   // 고침 D
        if (fight)
        {
            if (!_st.FleeHealth && !pending) _st.StuckIgnoresHurt = true;   // review-2cp 중-1: a non-health 'fight on' — only my damage is progress
            FleeCannotClock(pending, now);
            ResetFightOnClocks(now); _bodyStarted = false; _bodySaid = CombatBodyState.Idle; _body.Reset(); _turn = 0; StopWalk();
            _st.Stance = "싸움";
            return Fight(server, player, now);
        }
        if (table == CombatHandAnswer.Hold || table == CombatHandAnswer.FleeRetry)
        {
            if (table == CombatHandAnswer.Hold) { _st.HoldNoStrike = true; _st.HoldStartAt = now; _st.HoldRetryTries = 0; }
            else
            {
                _st.FleeRetry = true; _st.FleeRetryAt = now; _st.FleeRetryTries = 0; _st.FleeRetries++;
                if (_st.BossFlee || _st.FleeByBoss)
                {
                    if (_st.BossFleeStartAt < 0f) _st.BossFleeStartAt = now;
                    _st.FleeRetryHasProbe = true; _st.FleeRetryProbeX = at.x; _st.FleeRetryProbeY = at.z;
                    if (!pending)
                    {
                        if (why.StartsWith("① ", StringComparison.Ordinal)) _st.BossFleePathFails++;
                        _st.BossFleeRetryFails++;
                        if (_st.BossFlee) CheckBossBlockedReport(server, player, AICombatSense.Cur, null, now);
                    }
                }
            }
            RecordCannotFleeAnswer(table.ToString(), $"leave='{_st.FleeWhy}' cannotFlee='{why}' cat={AICombatHandoff.Word(_st.Category)} weapon=slot{_st.MeleeSlot} — found while running: not released");
            _st.RestartProgressClock(now); _bodyStarted = false; _bodySaid = CombatBodyState.Idle; _body.Reset(); _turn = 0; StopWalk();
            _st.Stance = table == CombatHandAnswer.Hold ? "버팀" : "달아남 다시 시도";
            return Fight(server, player, now);
        }
        return BodyInput.Idle;
    }

    private BodyInput HandleFleeLimit(World server, Entity player, AICombatSense.Reads sense, AICombatSense.Foe chaser, AICombatSense.Foe target, Entity held, float limit, float now)
    {
        var P = CombatScriptParams.Default;
        _fDodging = false; _st.Dodging = false;
        string lw = $"달아나기 {AIFmt.F(limit, 0)}초 안에 못 벗어남({_st.FleeWhy})";
        _fActive = false; _fPending = false;
        if (_st.RespawnEvacuate)
        {
            _st.RespawnEvacuate = false; _st.FleeOrder = false; _st.Fleeing = false; _fBack = false;
            if (_fWalk != null) { try { _fWalk.Stop(); } catch { } _fWalk = null; }
            AIBrain.CombatScriptOnRespawnEvacuateDone();
            return EndSelf(CombatSelfEnd.Released, "부활 대피 시간 종료: " + lw);
        }
        AIBrain.CombatScriptFlightEnd(CombatFlightEnd.Dropped, lw, now, sense.Me.x, sense.Me.z, "limit");
        var limFoe = chaser ?? target;
        Entity limE = limFoe != null ? limFoe.E : held;
        string limName = limFoe != null ? limFoe.Name : "?";
        bool isBoss = _st.BossFlee || _st.Category == CombatFightCategory.Boss || _st.Category == CombatFightCategory.SlimeBoss || (limFoe != null && limFoe.Kind != null && limFoe.Kind.Boss);
        if (isBoss)
        {
            _st.BossFlee = true;
            return FleeCannot(server, player, now, lw);
        }
        int rep = AIBrain.NoteCombatFleeLimitRepeat(server, player, limE, limName, sense.Hp, _st.FleeWhy, now);
        if (rep >= 2)
        {
            if (limE != Entity.Null) AIApproachRules.MarkStuckPass(limE, now, P.StuckPassSeconds);
            string endWhy = $"전투 도주 한도 {rep}회 반복 — 15초 지나치기 후 비전투 복귀";
            AICombatChoices.End(endWhy);
            AIBrain.SyncCombatModeOff();
            return EndSelf(CombatSelfEnd.ModeEnded, endWhy);
        }
        return FleeCannot(server, player, now, lw);
    }

    private void FleeCannotClock(bool pending, float now)
    {
        if (pending) _st.EngageClockPending = true;
        else _st.BeginEngageClock(now, AIBrain.CombatScriptEngageClockKeys());
    }

    private void FleeCleanup(World server)
    {
        _fFollowWay = false; _fStagedFallback = false; _fDetourWay = false; _fThroughHazard = false; _fWayIdx = 0;
        if (_fWalk != null) { try { _fWalk.Stop(); } catch { } _fWalk = null; }
    }
}
