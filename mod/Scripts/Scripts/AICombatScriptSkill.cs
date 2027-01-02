// CombatScriptSkill — 전투 스크립트 1a · 1b-1: the combat skill (design 2.1). It is AIBody.Current while the script holds a
// fight; AIBody.Tick calls Tick once per frame and sends its one input. It ends only when the fight ends, the script
// releases the fight, the switch goes off (it ends itself, done) or from outside (a stop, a down, an exception).
// Its state is NOT here: the brain's member id table keeps it (CombatScriptState), so a restart loses nothing.
// The end handling is in Cleanup (AIBody.EndSkill calls it for every end, the hook's own restart included — the cause is
// told apart there, AICombatScript.EndCause): AIBrain.cs / AIBrain.StepScript.cs are not touched.
//
// 1b-2: the body is the FIGHTING body (Fight below; its state machine is Core/AICombatBody.cs: approach, strike while the
// strike gate is open, bait, step back from a wind-up the frame it is seen). The hand holds the melee weapon / damaging
// tool picked when the fight was taken (2b: AICombatDecide.PickWeapon over the hotbar and the bag — AICombatScriptSkill.Kit.cs
// moves a bag pick into the hotbar, picks again when it breaks, and eats in a safe gap). While combatmeasure.on is honoured (TEST ONLY; AICombatSwitch) a measure program
// takes the body instead: the simplest motions that let the game be measured (measure-1b1.md) —
//   stand         stand and face the enemy (the hit's time after the wind-up's end, hits per attack, the lunge)
//   back [s]      stand; when a wind-up is seen (after s seconds) walk straight away until the attack is over
//                 (the time to leave the zone, the reach of the hit). Between attacks it walks back toward where it
//                 started while the enemy's cooldown runs. One "backwalk" line per attack says whether that walk was
//                 straight and free (clean=1), and if not, which cell refused the step and why.
//   side [s]      stand; s seconds before the wind-up's end (default 0: at its end) walk sideways — at a right angle to
//                 the line from the enemy — until the attack is over. One "sidewalk" line per attack. (Is the hit as late
//                 as my health shows it, and does a side step get out of it?)
//   swing         1.0 s legs on the straightest free line the walk map has: out walking, back swinging, on walking, back
//                 swinging — facing the way it walks (the walk while swinging: k). The primary is not held while the
//                 enemy is right in front (the measuring must not kill it): those frames are left out of the measured
//                 window, the rest of the leg counts. A blocked or turned leg, one in which I was hit are not counted. Every swing's start has a "swing" line with the enemy's cooldown and
//                 where that number comes from.
//   once          go to swing reach, one swing (the swing's length, when the target's health drops)
//   eat           put a healing food in the hand and hold the secondary while walking (the time to eat, eating while walking)
// Walking goes by the walk map (AICombatSense.Ground, Core/AICombatGround.cs): one read of the cells around me per 0.25 s
// or new tile, instead of a tile reader and a door query per direction per frame.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using PugTilemap;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

public struct CombatWalkState
{
    public int Turn;
    public float MoveAt;
    public float3 MoveFrom;
    public int NoMoveLogs;
    public bool Turned, Blocked, NoMove;
    public string Refused;

    public static CombatWalkState Initial => new CombatWalkState { MoveAt = -1f, Refused = "" };

    public void Reset()
    {
        Turn = 0;
        MoveAt = -1f;
        MoveFrom = float3.zero;
        NoMoveLogs = 0;
        ClearFlags();
    }

    public void Stop() { MoveAt = -1f; }
    public void ClearFlags() { Turned = false; Blocked = false; NoMove = false; Refused = ""; }
    public string FlagsText() => $"turned={(Turned ? 1 : 0)} blocked={(Blocked ? 1 : 0)} nomove={(NoMove ? 1 : 0)}{(!string.IsNullOrEmpty(Refused) ? " refused=" + Refused : "")}";
}

public sealed partial class CombatScriptSkill : AISkill
{
    public const string SkillKey = "combat";
    internal CombatSelfEnd SelfEnd;
    internal bool ThrewException;
    internal readonly string Why;            // why the hook started it: takeover | restart | tail cut
    private readonly CombatScriptState _st;
    private GuardBreachPlan _guardPlan;
    private bool _safeCombatLogged;
    private bool _safeCombatCorneredLogged;

    private void LogSafeCombatChange(bool on, bool cornered)
    {
        if (on == _safeCombatLogged && (!on || cornered == _safeCombatCorneredLogged)) return;
        _safeCombatLogged = on;
        _safeCombatCorneredLogged = on && cornered;
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT safe-combat fight=#{_st.FightN} on={(on ? 1 : 0)} hitsICanTake={_st.HitsICanTakeNow} cornered={(on && cornered ? 1 : 0)}");
    }
    private NoThreatStepState _nth; private int _nthEats0;
    private CombatMeasurePlan _plan; private int _planVersion = -1;
    private float _firstTick = -1f, _progAt;
    // walking: per-skill walk state (turn index, no-move watch, and flags since cleared)
    private CombatFloorEscapeState _floorEsc;
    private CombatWalkState _wk = CombatWalkState.Initial;
    private int _turn { get => _wk.Turn; set => _wk.Turn = value; }
    private float _mvAt { get => _wk.MoveAt; set => _wk.MoveAt = value; }
    private bool _wkTurned => _wk.Turned;
    private bool _wkBlocked => _wk.Blocked;
    private bool _wkNoMove => _wk.NoMove;
    private bool _groundSaid;
    // the weapon hand: the melee slot picked when the fight was taken (CombatScriptState.MeleeSlot)
    private int _slot = -1; private bool _handSaid;
    // the fighting body
    private readonly CombatBodyMemory _body = new CombatBodyMemory();
    private CombatBodyState _bodySaid = CombatBodyState.Idle; private bool _bodyStarted; private int _lastTargetHp = -1; private Entity _lastTarget;
    private CombatBodyOut _lastOut; private float _interimAt = -99f;
    // back / side
    private float _backSince = -1f; private float3 _backHome; private bool _backHomeSet, _backHoming, _backHomingAtTell; private int _backE = -1, _backN;
    private bool _sideOn, _sideWalked; private float2 _sideDir; private float _sideStartLeft;
    // swing
    private readonly CombatWalkRatio _walk = new CombatWalkRatio();
    private int _seg = -1, _segSeq0, _swingSeqSaid; private float _segStart, _segDist, _segTime, _segSwingT, _segHeldBackT, _segLastT, _segFrameT, _swingLen; private bool _segHurt, _segHas, _segWin; private float3 _segLast;
    private float2 _legDir, _lineDir; private bool _lineSet; private string _legNote = "";
    // once
    private int _onceStage, _onceSeq0, _onceHp0; private double _onceT; private float _onceAt; private Entity _onceTarget;
    // eat
    private int _eatStage, _eatVar, _eatSlot, _eatCount0, _eatHp0, _eatBackSlot = -1; private ObjectID _eatId;
    private float _eatAt, _eatHandAt = -1f, _eatDoneAt, _eatDist, _eatAfterDist; private float3 _eatLast; private bool _eatHas, _eatStood; private float2 _eatDir;
    // local attack detour & non-target pass-by boss dodge & ally-near attribution check
    private readonly List<(int x, int y)> _detourPath = new List<(int x, int y)>(24);
    private readonly HashSet<(int x, int y)> _detourExcluded = new HashSet<(int x, int y)>();
    private readonly AICombatBody.LocalAttackPathScratch _detourScratch = new AICombatBody.LocalAttackPathScratch();
    private int _detourIdx;
    private Entity _detourFoe = Entity.Null;
    private (int x, int y) _detourFoeTile;
    private float _detourLastDist = -1f, _detourStepAt = -1f, _detourProgressAt = -1f, _detourLastTickAt = -1f, _detourClockAt = -1f;
    private (int meX, int meY, int foeX, int foeY, int builds, int excl) _detourFailKey;
    private bool _detourFailValid;
    private CombatEntityKey _guardAltFoe = CombatEntityKey.Null;
    private float _passByLogAt = -99f; private int _passBySaid = -1;
    private static EntityQuery _allyPlayerQ;
    private static World _allyPlayerQWorld;

    public CombatScriptSkill(CombatScriptState st, string why, GuardBreachPlan guardPlan = null) { Name = "전투 스크립트"; Key = SkillKey; _st = st; Why = why ?? ""; _guardPlan = guardPlan; }

    public override bool Start(World server, Entity player, float now)
    {
        _floorEsc.Reset();
        AIBrain.CombatScriptClearRestarting();
        try
        {
            Facts.Add($"fight #{_st.FightN} {Why} start {_st.Starts} restarts {_st.Restarts} tail cuts {_st.TailCuts}");
            return true;
        }
        catch (Exception ex)
        {
            ThrewException = true;
            AIPlayerSpikeMod.LogError($"combat script: Start threw (fight=#{_st.FightN})", ex);
            Finish(SkillStatus.Failed, "예외: " + ex.GetType().Name);
            return false;
        }
    }

    public override string Progress(World server, Entity player) => _st.Stance;

    public override BodyInput Tick(World server, Entity player, float now)
    {
        // the step's cost is the skill's own: the read (when it runs inside this Tick, i.e. the hook did not read first) and the
        // walk map's read have their own
        var cost = AICombatSense.Cur;
        double other0 = cost.SenseCost.Sum + cost.GroundCost.Sum; long t0 = Stopwatch.GetTimestamp();
        try
        {
            BodyInput res;
            _st.ActiveParams = AIPlanner.CombatParamsFor(AIAgent.Cur?.Id);
            if (_st.GuardOnly && !_st.ActiveParams.Retreat.IsEffectivelyDefault)
                AICombatRules.RefreshGuardFightFacts(server, player, _st, now);
            using (AIFrameProf.S("combat.step")) res = Step(server, player, now);
            CheckCleanAttackTick(now);
            if (AIBoat.IsRiding(server, player)) res.usePress = 0;
            return res;
        }
        catch (Exception ex)
        {
            ThrewException = true;
            AIPlayerSpikeMod.LogError($"combat script: Tick threw (fight=#{_st.FightN})", ex);
            return Finish(SkillStatus.Failed, "예외: " + ex.GetType().Name);
        }
        finally { cost.StepCost.Add(Math.Max(0.0, (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency - Math.Max(0.0, cost.SenseCost.Sum + cost.GroundCost.Sum - other0))); }
    }

    private void CheckCleanAttackTick(float now)
    {
        if (Status == SkillStatus.Running && !_st.EmergencyStopped && !_st.NoThreatOnly && !_nth.Active)
            NoteCleanAttackTick(now);
    }

    // Resets exception count and consecutive outside-stop burst strikes after continuous clean attack ticks.
    private void NoteCleanAttackTick(float now)
    {
        if (_st.Exceptions > 0 || AIBrain.CombatScriptHasBurstStrikes)
        {
            if (_st.AttackSkillCleanSince < 0f) _st.AttackSkillCleanSince = now;
            else if (now - _st.AttackSkillCleanSince >= CombatScriptParams.Default.EmergencyResetSeconds)
            {
                _st.Exceptions = 0; _st.AttackSkillCleanSince = -1f;
                AIBrain.CombatScriptClearBurstStrikes();
                AIPlayerSpikeMod.Log($"COMBAT-SCRIPT exception-reset fight=#{_st.FightN} clean={AIFmt.F(CombatScriptParams.Default.EmergencyResetSeconds, 1)}s");
            }
        }
        else _st.AttackSkillCleanSince = -1f;
    }

    private BodyInput EndSelf(CombatSelfEnd self, string reason) { _st.InstantPotionEating = false; SelfEnd = self; return Finish(SkillStatus.Done, reason); }

    // Tracks melee swing starts for bodies that do not run the 1:1 melee gate logger.
    private void TrackMeleeSwing(World server, Entity player, bool eating, AICombatSense.Foe target = null, float now = -1f)
    {
        if (AIMotion.SwingSeq == _swingSeqSaid) return;
        _swingSeqSaid = AIMotion.SwingSeq;
        int held = AIBody.HeldHotbarSlot(server.EntityManager, player);
        if (_st.Swings >= 0 && AICombatDecide.CountsAsSwing(held, _st.MeleeSlot, eating || _ceStage == 1))
        {
            _st.Swings++;
            RecordMeleeSwingStart(server, player, target, held, now >= 0f ? now : Time.realtimeSinceStartup);
        }
    }

    // Resets fight-on progress and ranged no-progress clocks together so FightOn recovery never re-triggers Idle loops.
    private void ResetFightOnClocks(float now)
    {
        if (!_st.IsFleeingNow && !_st.FleePending(now) && !_st.HoldNoStrike) _st.ClearFleeReasons();
        _st.RestartProgressClock(now);
        _mm.ResetRangedStuck(_st.Shots);
        _shStretchAt = -1f;
        _shStretchShots = 0;
    }

    // Bare-hand fallback is allowed only for non-boss main-base fights (never allowed boss fights).
    private bool AllowBareHand(AICombatSense.Foe target)
        => _st.BaseFight && !_st.BossAllowed && (target == null || target.Kind == null || !target.Kind.Boss);

    private bool IsStuckBoss(AICombatSense.Foe target)
        => _st.BossFlee || _st.BossAllowed || _st.Category == CombatFightCategory.Boss
            || _st.Category == CombatFightCategory.SlimeBoss || (target != null && target.Kind != null && target.Kind.Boss);

    // Reads conservative per-hit damage for a specific hotbar/bag weapon slot (or bare hands when bareHand is true).
    private static int EstimateSlotPerHit(World server, Entity player, int slot, float now, bool bareHand = false)
    {
        try
        {
            if (bareHand)
            {
                var bdi = new CombatDealtIn { Me = AICombatRules.MyEffects(server, player, now), WeaponBase = AICombatArms.BareHandBaseDamage };
                return AICombatFacts.PerSwing(bdi).PerSwingLow;
            }
            var em = server.EntityManager;
            if (slot < 0 || !em.Exists(player) || !em.HasBuffer<ContainedObjectsBuffer>(player)) return 0;
            var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
            if (slot >= buf.Length) return 0;
            var it = buf[slot];
            if (it.objectID == ObjectID.None || PlayerController.ItemIsBroken(it.objectData)) return 0;
            var di = new CombatDealtIn { Me = AICombatRules.MyEffects(server, player, now) };
            di.HasStats = AIVitals.HitStats(AIVitals.HitKey(it.objectID, false), out di.StatsPerHit, out _);
            if (AIVitals.WeaponData(server, it.objectID, out int wd, out _, it.variation)) di.WeaponBase = wd;
            return AICombatFacts.PerSwing(di).PerSwingLow;
        }
        catch { return 0; }
    }

    // Records the exact weapon identity, slot, target, and swing sequence when a melee swing begins.
    private void RecordMeleeSwingStart(World server, Entity player, AICombatSense.Foe target, int slot, float now)
    {
        try
        {
            var em = server.EntityManager;
            if (slot < 0 || !em.Exists(player) || !em.HasBuffer<ContainedObjectsBuffer>(player)) return;
            var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
            bool bare = _st.BareHand && !_st.Ranged && slot == _st.MeleeSlot;
            if (!bare && (slot >= buf.Length || buf[slot].objectID == ObjectID.None)) return;
            _st.LastMeleeSwingSeq = (uint)AIMotion.SwingSeq;
            _st.LastMeleeSwingAt = now;
            _st.LastMeleeSwingSlot = slot;
            _st.LastMeleeSwingWeaponId = bare ? "BareHand" : buf[slot].objectID.ToString();
            _st.LastMeleeSwingVar = bare ? 0 : buf[slot].variation;
            _st.LastMeleeSwingTarget = target != null ? AIBrain.EntityKey(target.E) : CombatEntityKey.Null;
        }
        catch { }
    }

    // Shares the cached player-ghost query with boss arena ally scanning.
    internal static EntityQuery EnsureAllyPlayerQuery(World server)
    {
        if (_allyPlayerQWorld != server || server == null || !server.IsCreated)
        {
            _allyPlayerQ = server.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<PlayerGhost>(), ComponentType.ReadOnly<Unity.Transforms.LocalTransform>());
            _allyPlayerQWorld = server;
        }
        return _allyPlayerQ;
    }

    // Returns true when another player entity is within radius of pos (prevents attributing ally damage to this AI's weapon).
    private static bool HasOtherPlayerNear(World server, Entity player, float3 pos, float radius = 2.5f)
    {
        try
        {
            var allyQ = EnsureAllyPlayerQuery(server);
            using (var es = allyQ.ToEntityArray(Unity.Collections.Allocator.Temp))
            using (var xfs = allyQ.ToComponentDataArray<Unity.Transforms.LocalTransform>(Unity.Collections.Allocator.Temp))
            {
                float r2 = radius * radius;
                for (int i = 0; i < es.Length && i < xfs.Length; i++)
                {
                    if (es[i] == player) continue;
                    if (math.distancesq(xfs[i].Position.xz, pos.xz) <= r2) return true;
                }
            }
        }
        catch { return true; }
        return false;
    }

    // Attributes observed target HP drop to MyHitSum/MyHitN only when it strictly matches a recent solo melee swing with the same weapon.
    private void TryAttributeMeleeDamage(World server, Entity player, AICombatSense.Foe target, int dealt, bool capCountAllowed, float now)
    {
        if (dealt <= 0 || target == null || !capCountAllowed) return;
        if (_st.Ranged || _shots.Count > 0) return;
        if (_st.LastMeleeSwingSeq == 0 || _st.LastMeleeSwingSeq == _st.LastAttributedSwingSeq) return;
        if (now - _st.LastMeleeSwingAt > 0.45f) return;
        var tKey = AIBrain.EntityKey(target.E);
        if (tKey != _st.LastMeleeSwingTarget) return;
        try
        {
            var em = server.EntityManager;
            int held = AIBody.HeldHotbarSlot(em, player);
            if (held < 0 || held != _st.MeleeSlot || held != _st.LastMeleeSwingSlot) return;
            if (!em.HasBuffer<ContainedObjectsBuffer>(player)) return;
            var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
            bool bare = _st.BareHand && !_st.Ranged && held == _st.MeleeSlot;
            if (!bare && (held >= buf.Length || buf[held].objectID == ObjectID.None)) return;
            string wid = bare ? "BareHand" : buf[held].objectID.ToString();
            int wvar = bare ? 0 : buf[held].variation;
            if (!string.Equals(wid, _st.LastMeleeSwingWeaponId, StringComparison.Ordinal) || wvar != _st.LastMeleeSwingVar) return;
            if (HasOtherPlayerNear(server, player, target.Pos, 2.5f))
            {
                if (em.Exists(target.E) && em.HasComponent<LastAttackerCD>(target.E))
                {
                    Entity att = AIJumpRead.Resolve(em, em.GetComponentData<LastAttackerCD>(target.E).Value);
                    if (att == player
                        || (AICombatExperience.IsAllyPlayer(server, player, att)
                            && em.Exists(att)
                            && em.HasComponent<Unity.Transforms.LocalTransform>(player)
                            && em.HasComponent<Unity.Transforms.LocalTransform>(att)
                            && AIVision.CanSee(
                                em.GetComponentData<Unity.Transforms.LocalTransform>(player).Position,
                                em.GetComponentData<Unity.Transforms.LocalTransform>(att).Position.xz,
                                AIVision.HalfExtents())))
                    {
                        AICombatExperience.NotePlayerMeleeHit(em, target.E);
                    }
                }
                return;
            }

            if (!string.Equals(_st.MyHitWeaponId, wid, StringComparison.Ordinal) || _st.MyHitWeaponVar != wvar || _st.MyHitTarget != tKey)
            {
                _st.MyHitSum = 0;
                _st.MyHitN = 0;
                _st.MyHitWeaponId = wid;
                _st.MyHitWeaponVar = wvar;
                _st.MyHitTarget = tKey;
            }
            _st.MyHitSum += dealt;
            _st.MyHitN++;
            AICombatExperience.NotePlayerMeleeHit(em, target.E);
            _st.LastAttributedSwingSeq = _st.LastMeleeSwingSeq;
            _st.MeleeMissCount = 0;
            _st.MeleeMissRelocated = false;
            _st.MeleeMissRepositioning = false;
            _st.MeleeMissHoldUntil = -1f;
            _st.MeleeMissCheckedSeq = _st.LastMeleeSwingSeq;
            if (_st.JumpSoftTradeActive)
            {
                _st.JumpDealtFirstStrike = true;
                _st.JumpSoftTradeActive = false;
            }
            else if (JumpKind(target))
            {
                _st.JumpDealtFirstStrike = true;
            }
        }
        catch { }
    }

    // Auxiliary safeguard: detects consecutive confirmed solo melee swings that dealt zero damage, repositions once to a different tile, then aborts on repeat.
    private bool CheckMeleeMisses(World server, Entity player, AICombatSense.Reads sense, AICombatSense.Foe target, float now, out BodyInput missOut)
    {
        missOut = BodyInput.Idle;
        var P = CombatScriptParams.Default;
        if (_st.MeleeMissRepositioning)
        {
            bool targetGone = target == null || target.Hp <= 0 || AIBrain.EntityKey(target.E) != _st.MeleeMissTarget;
            bool movedOff = math.distance(sense.Me.xz, new float2(_st.MeleeMissOriginX, _st.MeleeMissOriginY)) >= 0.85f;
            bool timedOut = _st.MeleeMissRepositionStartAt >= 0f && now - _st.MeleeMissRepositionStartAt >= 2.5f;
            if (targetGone || movedOff || timedOut)
            {
                _st.MeleeMissRepositioning = false;
                _detourFailValid = false;
            }
        }
        if (_st.Ranged || target == null || target.Hp <= 0 || _shots.Count > 0) return false;
        if (_st.LastMeleeSwingSeq == 0 || _st.LastMeleeSwingSeq == _st.LastAttributedSwingSeq || _st.LastMeleeSwingSeq == _st.MeleeMissCheckedSeq) return false;
        if (now - _st.LastMeleeSwingAt < P.MeleeMissSettleSeconds) return false;

        _st.MeleeMissCheckedSeq = _st.LastMeleeSwingSeq;
        var tKey = AIBrain.EntityKey(target.E);
        if (tKey != _st.LastMeleeSwingTarget || _st.LastMeleeSwingSlot != _st.MeleeSlot) return false;
        if (HasOtherPlayerNear(server, player, target.Pos, 2.5f)) return false;

        if (_st.MeleeMissTarget != tKey || _st.MeleeMissSlot != _st.MeleeSlot)
        {
            _st.MeleeMissTarget = tKey;
            _st.MeleeMissSlot = _st.MeleeSlot;
            _st.MeleeMissCount = 0;
            _st.MeleeMissRelocated = false;
            _st.MeleeMissRepositioning = false;
        }
        _st.MeleeMissCount++;
        if (_st.JumpSoftTradeActive)
        {
            _st.JumpSoftTradeActive = false;
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT jump soft-trade end fight=#{_st.FightN} why=whiff");
        }
        if (_st.MeleeMissCount < P.MeleeMissRelocateCount) return false;

        if (!_st.MeleeMissRelocated)
        {
            _st.MeleeMissRelocated = true;
            _st.MeleeMissRepositioning = true;
            _st.MeleeMissOriginX = CombatGround.TileOf(sense.Me.x);
            _st.MeleeMissOriginY = CombatGround.TileOf(sense.Me.z);
            _st.MeleeMissRepositionStartAt = now;
            _st.MeleeMissCount = 0;
            _detourPath.Clear();
            _detourIdx = 0;
            _detourFailValid = false;
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT melee-miss relocate fight=#{_st.FightN} e={target.E.Index} misses={P.MeleeMissRelocateCount} from=({_st.MeleeMissOriginX},{_st.MeleeMissOriginY})");
            return false;
        }

        _st.MeleeMissCount = 0;
        _st.MeleeMissRepositioning = false;
        if (_st.GuardOnly)
        {
            missOut = HandleGuardApproachFail(server, player, sense, target, "연속 무피해 근접 헛스윙(재배치 후 3회)", now, allowAltDetour: false);
            return true;
        }
        if (_st.BaseFight && !IsStuckBoss(target))
        {
            if (_mStarted) ManyEnd(now, "stuck");
            if (target != null && target.E != Entity.Null) AIApproachRules.MarkStuckPass(target.E, now, P.StuckPassSeconds);
            string endWhy = "본 기지 근접 연속 헛스윙 — 15초 지나치기 후 비전투 복귀";
            AICombatChoices.End(endWhy);
            AIBrain.SyncCombatModeOff();
            missOut = EndSelf(CombatSelfEnd.ModeEnded, endWhy);
            return true;
        }
        if (_st.CannotFlee(now))
        {
            _st.MeleeMissHoldUntil = now + 2.0f;
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT melee-miss hold fight=#{_st.FightN} e={target.E.Index} cannotFlee=1 hold=2.0s");
            return false;
        }
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT melee-miss leave fight=#{_st.FightN} e={target.E.Index} misses={P.MeleeMissRelocateCount} after-relocate");
        missOut = Leave(server, player, sense, target, "근접 연속 헛스윙(재배치 후 무피해)", now, false, true, stuck: true);
        return true;
    }

    // Non-target patrolling multi-segment boss pass-by lateral sidestep inside combat (no BossFlee, no LLM report, no fled-zone).
    private bool TryPassByBossDodge(World server, Entity player, AICombatSense.Reads sense, EatOut eat, float now, out BodyInput outIn)
    {
        outIn = BodyInput.Idle;
        if (_st.BossAllowed || _st.BossFlee) return false;
        if (!AICombatBossRead.TryReadNonTargetPassByDodge(server, player, sense, now, out _, out Entity passBoss, out string passName, includeNonAllowedTargets: true))
            return false;
        _st.Dodging = true;
        _st.Stance = "싸움: 보스 통과 비킴";
        if (eat.Active) { outIn.slot = eat.Slot; outIn.secondary = eat.Secondary; }
        else if (_st.WeaponSlot >= 0 && _st.WeaponSlot < 10) outIn.slot = _st.WeaponSlot;
        outIn.move = PassByWalk(server, player, sense, now, passBoss, passName, "fight");
        if (math.lengthsq(outIn.move) > 1e-6f) outIn.face = outIn.move;
        outIn.primary = false;
        return true;
    }

    // The walk of a frame that passes a boss (after TryReadNonTargetPassByDodge) — one for the 1:1 body, the many body, the quiet of a guard fight
    // and the flight: past the boss and out of the other enemies' foretold attacks when a way does both, else out of what hits harder
    // (AICombatBoss.PassByAmong), the way as it is or none. The shots a way leaves me in are one of those attacks (ShotCost); their own dodge, or
    // the stand clear of their lines, is one of the ways. Only a walk past the boss can make its kept side count as one that does not move.
    private float2 PassByWalk(World server, Entity player, AICombatSense.Reads sense, float now, Entity boss, string bossName, string body)
    {
        var P = CombatScriptParams.Default;
        bool shotOn = RangeDodgeOnce(server, player, now, sense, body, out float2 shotMove) && !_rLast.Waits && math.lengthsq(shotMove) > 1e-6f;
        if (!shotOn) shotMove = float2.zero;
        var g = GroundNow(server, player, sense, now);
        float3 me = sense.Me;
        TellsNow(server, player, sense, now, boss.Index);
        bool shots = _rLast.Dodging || _rLiveProjs.Count > 0;
        int ShotCost(float x, float y) => this.ShotCost(server, player, sense, now, new float2(x, y));
        int bossHit = (_tells.Count > 0 || shots) && sense.By.TryGetValue(boss, out var bossFoe) ? OneHitOf(server, player, bossFoe, now) : 0;   // nothing else foretold: nothing to weigh it against
        bool found = AICombatBoss.PassByAmong(me.x, me.z, AICombatBossRead.PassByWays, bossHit, _tells, RealWalkNow(server, player, sense, now), SwingRest(server, player), g,
            (x, y) => x * x + y * y < 1e-6f ? !shotOn : g.StepOk(me.x, me.z, x, y, P.StepLook, out _, out _, out _),
            P, out float dx, out float dy, out int others, out var pick, shots ? ShotCost : (Func<float, float, int>)null, _rLast.Dodging ? (shotMove.x, shotMove.y) : ((float x, float y)?)null);
        float2 move = float2.zero;
        if (found && pick != PassByPick.Shot) move = Walk(server, player, sense, new float2(dx, dy), now, alts: 1);
        else if (shotOn)
        {
            NoteLiveDodgeUsed(body, sense.Hp);
            if (found || _rLast.Go) { _turn = 0; StopWalk(); }
            move = Walk(server, player, sense, shotMove, now, found ? 1 : 3);   // weighed: as it is
        }
        AICombatBossRead.NotePassByWalk(found && pick != PassByPick.Attack && pick != PassByPick.Shot ? move : float2.zero);
        if (AICombatBossRead.PassByLineDue(now, ref _passByLogAt, ref _passBySaid, out string text, (int)pick))
        {
            string among = pick == PassByPick.None ? "pick=-"
                : $"pick={pick.ToString().ToLowerInvariant()} bossHit={(bossHit > 0 ? bossHit.ToString() : "-")} othersHit={(others < 0 || others >= ShotHitUnread ? "-" : others.ToString())} foes={string.Join(",", _tells.ConvertAll(t => "e" + t.EntityId))}";
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT boss-passby fight=#{_st.FightN} boss={bossName} at=({AIFmt.F(me.x, 1)},{AIFmt.F(me.z, 1)}) {text} {among}");
        }
        return move;
    }

    private Entity _sideTellFoe = Entity.Null;

    private static bool TryReadMeleeDanger(AICombatSense.Foe f, AICombatSense.Reads sense, float now, CombatScriptParams P, out bool pending, out float hitIn)
    {
        return AICombatBody.MeleeAttackDanger(AICombatSense.ReadOf(f, sense, now), P, out _, out pending, out hitIn, out _);
    }

    // Zero-allocation fast path detecting nearby active melee/jump/charge tells from non-primary enemies.
    private bool TryReadSideTellDodge(
        World server, Entity player, AICombatSense.Reads sense, AICombatSense.Foe exceptFoe,
        float now, string body, out float2 dodgeMove, out AICombatSense.Foe urgentSide, bool onlyNonMine = false)
    {
        dodgeMove = float2.zero;
        urgentSide = null;
        if (sense == null || sense.Foes == null || sense.Foes.Count == 0)
        {
            _sideTellFoe = Entity.Null;
            return false;
        }
        var P = CombatScriptParams.Default;
        float bestLeft = float.MaxValue;
        float bestDist = float.MaxValue;
        float awayX = 1f, awayY = 0f;

        for (int i = 0; i < sense.Foes.Count; i++)
        {
            var f = sense.Foes[i];
            if (f == null || f.Hp <= 0 || f.Dist > 12f || (exceptFoe != null && f.E == exceptFoe.E)) continue;
            if (onlyNonMine)
            {
                if (f.Kind != null && f.Kind.Boss) continue;
                bool onMe = f.TargetsMe
                    || AICombatScript.HitTargetsMe(false, f.HitMeAt > -900f ? now - f.HitMeAt : -1f, P)
                    || now - f.TargetsMeAt < P.HoldOffTargetSeconds;
                if (onMe) continue;
            }

            float hyst = (_sideTellFoe != Entity.Null && f.E == _sideTellFoe) ? P.DodgeEdgeHold : 0f;
            float fLeft = float.MaxValue;
            float fAwayX = sense.Me.x - f.Pos.x, fAwayY = sense.Me.z - f.Pos.z;
            bool covered = false;

            if (f.Zone > 0.3f && f.Dist <= f.Zone + P.DodgeReachPad + hyst
                && TryReadMeleeDanger(f, sense, now, P, out _, out float hitIn))
            {
                covered = true;
                fLeft = hitIn;
            }

            if (!f.Blocked && f.Dist <= 6.5f && (f.JumpPhase == CombatJumpPhase.Windup || f.JumpPhase == CombatJumpPhase.Air))
            {
                float2 land = (f.JumpPhase == CombatJumpPhase.Air && f.JumpHasLand) ? f.JumpLand : f.Pos.xz;
                float jr = (f.Kind != null && f.Kind.JumpP != null ? f.Kind.JumpP.ClearTiles : 2.1f) + 0.6f;
                if (math.distance(sense.Me.xz, land) <= jr + hyst)
                {
                    float jl = f.JumpPhase == CombatJumpPhase.Air ? f.JumpStateLeft : f.JumpLeft;
                    float jLeft = jl >= 0f ? jl : 0.25f;
                    if (!covered || jLeft < fLeft)
                    {
                        covered = true;
                        fLeft = jLeft;
                        fAwayX = sense.Me.x - land.x;
                        fAwayY = sense.Me.z - land.y;
                    }
                }
            }

            if (!f.Blocked && HasChargeDodge(f)
                && AIChargeWatch.TryGetActiveChargeLane(f.E, f.Kind != null ? f.Kind.CommitP : null,
                    out float px, out float py, out float dx, out float dy, out float laneLen, out float laneHalfW, out float cl))
            {
                float lx = sense.Me.x - px, ly = sense.Me.z - py;
                float proj = lx * dx + ly * dy;
                float side = lx * (-dy) + ly * dx;
                float perp = Math.Abs(side);
                if (proj >= -0.5f && proj <= laneLen && perp <= laneHalfW + hyst)
                {
                    float cLeft = cl >= 0f ? cl : 0f;
                    if (!covered || cLeft < fLeft)
                    {
                        covered = true;
                        fLeft = cLeft;
                        float sign = side >= 0f ? 1f : -1f;
                        fAwayX = -dy * sign;
                        fAwayY = dx * sign;
                    }
                }
            }

            if (!covered) continue;
            if (urgentSide == null || fLeft < bestLeft - 1e-3f || (Math.Abs(fLeft - bestLeft) <= 1e-3f && f.Dist < bestDist))
            {
                urgentSide = f;
                bestLeft = fLeft;
                bestDist = f.Dist;
                awayX = fAwayX;
                awayY = fAwayY;
            }
        }

        if (urgentSide == null)
        {
            _sideTellFoe = Entity.Null;
            return false;
        }
        _sideTellFoe = urgentSide.E;
        return PickSideTellDodgeWithWeighing(server, player, sense, now, body, awayX, awayY, out dodgeMove);
    }

    // Weighs all nearby attack tells (including pending melee hit windows) and live projectiles to pick the safest sidestep.
    private bool PickSideTellDodgeWithWeighing(
        World server, Entity player, AICombatSense.Reads sense, float now, string body,
        float awayX, float awayY, out float2 dodgeMove)
    {
        var P = CombatScriptParams.Default;
        RangeDodgeOnce(server, player, now, sense, body, out _);
        bool shots = _rLast.Dodging || _rLiveProjs.Count > 0;
        TellsNow(server, player, sense, now);

        // Exclude melee wind-up tells from attackers currently under hit immunity so weighing reflects real damage.
        for (int k = _tells.Count - 1; k >= 0; k--)
        {
            var t = _tells[k];
            if (t.IsLane) continue;
            for (int i = 0; i < sense.Foes.Count; i++)
            {
                var f = sense.Foes[i];
                if (f == null || f.E.Index != t.EntityId) continue;
                bool isJump = !f.Blocked && (f.JumpPhase == CombatJumpPhase.Windup || f.JumpPhase == CombatJumpPhase.Air);
                if (!isJump && f.Phase == 1 && !TryReadMeleeDanger(f, sense, now, P, out _, out _))
                    _tells.RemoveAt(k);
                break;
            }
        }

        for (int i = 0; i < sense.Foes.Count; i++)
        {
            var f = sense.Foes[i];
            if (f == null || f.Hp <= 0 || f.Zone <= 0.3f || f.Dist > 10f) continue;
            if (!TryReadMeleeDanger(f, sense, now, P, out bool pending, out float hitIn) || !pending) continue;
            bool exists = false;
            for (int k = 0; k < _tells.Count; k++)
                if (_tells[k].EntityId == f.E.Index && !_tells[k].IsLane) { exists = true; break; }
            if (exists) continue;
            _tells.Add(new AIHazardStep.NonCombatTellThreat
            {
                EntityId = f.E.Index,
                X = f.Pos.x,
                Y = f.Pos.z,
                Radius = f.Zone + P.DodgeReachPad,
                Pad = P.DodgeReachPad,
                Left = Math.Max(0.01f, hitIn),
                Hit = OneHitOf(server, player, f, now),
                Blocked = f.Blocked,
            });
        }

        Func<float, float, int> shotCostFn = shots
            ? (x, y) => ShotCost(server, player, sense, now, new float2(x, y))
            : (Func<float, float, int>)null;
        bool ok = AIHazardStep.PickSideTellDodge(
            sense.Me.x, sense.Me.z, awayX, awayY,
            RealWalkNow(server, player, sense, now), SwingRest(server, player),
            GroundNow(server, player, sense, now), _tells, shotCostFn, P,
            out float mx, out float my);
        dodgeMove = ok ? new float2(mx, my) : float2.zero;
        return ok;
    }

    private bool TrySideTellDodge(World server, Entity player, AICombatSense.Reads sense, AICombatSense.Foe target, EatOut eat, float now, out BodyInput outIn, bool onlyNonMine = false)
    {
        outIn = BodyInput.Idle;
        if (!TryReadSideTellDodge(server, player, sense, target, now, onlyNonMine ? "many" : "fight", out float2 mv, out _, onlyNonMine))
            return false;
        _st.Dodging = true;
        _st.Stance = "싸움: 옆 적 전조 비킴";
        if (eat.Active) { outIn.slot = eat.Slot; outIn.secondary = eat.Secondary; }
        else if (_st.WeaponSlot >= 0 && _st.WeaponSlot < 10) outIn.slot = _st.WeaponSlot;
        outIn.move = Walk(server, player, sense, mv, now, alts: 1);
        if (math.lengthsq(outIn.move) > 1e-6f) outIn.face = outIn.move;
        outIn.primary = false;
        return true;
    }

    // Clears active local attack detour state.
    private void ClearLocalDetour()
    {
        _detourPath.Clear();
        _detourExcluded.Clear();
        _detourIdx = 0;
        _detourFoe = Entity.Null;
        _detourLastDist = -1f;
        _detourStepAt = -1f;
        _detourClockAt = -1f;
        _detourFailValid = false;
    }

    private bool DetourMadeProgressRecently(float now) => _detourPath.Count > 0 && _detourIdx < _detourPath.Count && _detourProgressAt >= 0f && now - _detourProgressAt <= 1.2f;

    // Pauses the 15s quiet no-progress clock only by the actual elapsed progress step (never resetting the whole clock on replans).
    private void PauseQuietClockForDetour(float now)
    {
        _detourProgressAt = now;
        if (_detourClockAt >= 0f && !_st.StuckIgnoresHurt && _st.TargetHpAt >= 0f)
        {
            float dt = Math.Min(0.5f, Math.Max(0f, now - _detourClockAt));
            if (dt > 0f) _st.TargetHpAt = Math.Min(now, _st.TargetHpAt + dt);
        }
        _detourClockAt = now;
    }

    // Walks toward a melee target using cardinal 4-neighbor local BFS detour when walls/objects/diagonal corners block direct approach.
    private float2 WalkToAttack(World server, Entity player, AICombatSense.Reads sense, AICombatSense.Foe target, float2 directWant, float swingReach, float now, int alts = 5)
    {
        if (target == null) { ClearLocalDetour(); return Walk(server, player, sense, directWant, now, alts); }
        var P = CombatScriptParams.Default;
        var g = GroundNow(server, player, sense, now);
        if (_detourLastTickAt >= 0f && now - _detourLastTickAt > 0.3f && _detourStepAt >= 0f)
        {
            _detourStepAt = now;
            _detourClockAt = now;
        }
        _detourLastTickAt = now;

        bool repositioning = _st.MeleeMissRepositioning && AIBrain.EntityKey(target.E) == _st.MeleeMissTarget;
        bool lineClear = AICombatBody.MeleeLineClear(g, sense.Me.x, sense.Me.z, target.Pos.x, target.Pos.z);
        float2 toFoe = target.Pos.xz - sense.Me.xz;
        float dist = math.length(toFoe);
        bool directOpen = lineClear && dist > 1e-4f && g != null && g.Built
            && g.StepOk(sense.Me.x, sense.Me.z, toFoe.x / dist, toFoe.y / dist, P.StepLook, out _, out _, out _);

        if (!repositioning && lineClear && dist <= swingReach)
        {
            ClearLocalDetour();
            return Walk(server, player, sense, directWant, now, alts);
        }
        if (!repositioning && directOpen && _detourPath.Count == 0)
        {
            return Walk(server, player, sense, directWant, now, alts);
        }

        int meX = CombatGround.TileOf(sense.Me.x), meY = CombatGround.TileOf(sense.Me.z);
        var foeTile = (CombatGround.TileOf(target.Pos.x), CombatGround.TileOf(target.Pos.z));
        bool needPlan = _detourPath.Count == 0 || _detourIdx >= _detourPath.Count || _detourFoe != target.E
            || Math.Abs(foeTile.Item1 - _detourFoeTile.x) + Math.Abs(foeTile.Item2 - _detourFoeTile.y) >= 2;
        if (!needPlan && g != null && g.Built)
        {
            var wpCheck = _detourPath[_detourIdx];
            if (!g.IsOpen(wpCheck.x, wpCheck.y)) needPlan = true;
        }
        if (!needPlan && _detourStepAt >= 0f && now - _detourStepAt >= 0.75f)
        {
            if (_detourIdx == 0 && _detourPath.Count > 0) { _detourExcluded.Add(_detourPath[0]); _detourFailValid = false; }
            needPlan = true;
        }
        if (needPlan)
        {
            if (_detourFoe != target.E) { _detourExcluded.Clear(); _detourFailValid = false; }
            _detourFoe = target.E;
            _detourFoeTile = foeTile;
            _detourIdx = 0;
            _detourStepAt = now;
            _detourClockAt = now;
            var fKey = (meX, meY, foeTile.Item1, foeTile.Item2, g != null ? g.Builds : -1, _detourExcluded.Count);
            if (_detourFailValid && _detourFailKey == fKey)
            {
                _detourPath.Clear();
                return Walk(server, player, sense, directWant, now, alts);
            }
            if (!AICombatBody.FindLocalAttackPath(g, sense.Me.x, sense.Me.z, target.Pos.x, target.Pos.z, swingReach, _detourExcluded, _detourPath, _detourScratch, excludeOriginGoal: repositioning))
            {
                _detourPath.Clear();
                _detourFailKey = fKey;
                _detourFailValid = true;
                return Walk(server, player, sense, directWant, now, alts);
            }
            _detourFailValid = false;
            _detourLastDist = math.distance(sense.Me.xz, new float2(_detourPath[0].x, _detourPath[0].y));
        }

        while (_detourIdx < _detourPath.Count)
        {
            var wp = _detourPath[_detourIdx];
            float dWp = math.distance(sense.Me.xz, new float2(wp.x, wp.y));
            if (dWp <= 0.35f)
            {
                _detourIdx++;
                _detourStepAt = now;
                PauseQuietClockForDetour(now);
                if (_detourIdx < _detourPath.Count)
                    _detourLastDist = math.distance(sense.Me.xz, new float2(_detourPath[_detourIdx].x, _detourPath[_detourIdx].y));
                continue;
            }
            if (dWp <= _detourLastDist - 0.15f)
            {
                _detourLastDist = dWp;
                _detourStepAt = now;
                PauseQuietClockForDetour(now);
            }
            float2 stepWant = new float2(wp.x - sense.Me.x, wp.y - sense.Me.z);
            return Walk(server, player, sense, stepWant, now, alts: 3);
        }

        ClearLocalDetour();
        return Walk(server, player, sense, directWant, now, alts);
    }

    // Handles voluntary mate-guard approach stall: retries at most one alternate local detour per foe (when melee detour applies), then this foe's help
    // fails (GuardFail: a 15s per-foe voluntary hold) and the guard fight goes on with another one, or in the quiet.
    private BodyInput HandleGuardApproachFail(World server, Entity player, AICombatSense.Reads sense, AICombatSense.Foe target, string why, float now, bool allowAltDetour = true)
    {
        var P = CombatScriptParams.Default;
        var key = AIBrain.EntityKey(target != null ? target.E : AIBrain.CombatScriptHeld);
        if (allowAltDetour && target != null && !key.IsNull && _guardAltFoe != key)
        {
            if (_detourPath.Count > 0) _detourExcluded.Add(_detourPath[0]);
            var g = GroundNow(server, player, sense, now);
            var altPath = new List<(int x, int y)>(24);
            if (AICombatBody.FindLocalAttackPath(g, sense.Me.x, sense.Me.z, target.Pos.x, target.Pos.z, P.SwingReach, _detourExcluded, altPath, _detourScratch))
            {
                _guardAltFoe = key;
                _detourPath.Clear();
                _detourPath.AddRange(altPath);
                _detourIdx = 0;
                _detourFoe = target.E;
                _detourFoeTile = (CombatGround.TileOf(target.Pos.x), CombatGround.TileOf(target.Pos.z));
                _detourLastDist = math.distance(sense.Me.xz, new float2(altPath[0].x, altPath[0].y));
                _detourStepAt = now;
                _detourClockAt = now;
                _detourProgressAt = now;
                _detourFailValid = false;
                ResetFightOnClocks(now);
                AIPlayerSpikeMod.Log($"COMBAT-SCRIPT guard alt-detour fight=#{_st.FightN} e={target.E.Index} steps={altPath.Count} why='{why}'");
                return BodyInput.Idle;
            }
        }
        ClearLocalDetour();
        return GuardFail(server, player, sense, key, target != null ? target.Name : "적", breach: false, why, now);
    }

    // Tracks ranged weapon shot starts for boss combat without projectile fate tracking.
    private void TrackBossRangedShot(World server, Entity player, bool eating = false)
    {
        uint start = RangedStart(server, player);
        if (!_shStartSet) { _shStartSet = true; _shStart0 = start; return; }
        if (start != 0 && start != _shStart0)
        {
            _shStart0 = start;
            if (!eating && _ceStage != 1 && _st.RangedSlot >= 0 && AIBody.HeldHotbarSlot(server.EntityManager, player) == _st.RangedSlot)
                _st.Shots++;
        }
    }

    private int EstimateBossOneHit(World server, Entity player, AICombatSense.Foe boss, in CombatMyEffects effects,
        int myMaxHp, float now)
    {
        var P = _st.ActiveParams ?? CombatScriptParams.Default;
        return AICombatFacts.Taken(AICombatRules.TakenIn(server, player, boss, effects, myMaxHp,
            seenMax: 0, slot: _st.WeaponSlot, now: now), P).OneHit;
    }

    // The one place a rule leaves the fight during it. 2a-2: the body runs away (design 5.6: AICombatScriptSkill.Flee.cs —
    // this skill holds an AIWalkStep itself) from the next frame on; with 'cannot flee' (design 3.1) the fight is let go as
    // 1b did (a health leave is not decided then: the escape rows say 'cannot flee → stay').
    // 실기 뒤 고침 A: the flight is planned HERE (CombatScriptSkill.PlanFlight, the one judgement) and handed to the body; no
    // place → 'cannot flee' ① latched now (a health leave fights on — the rows then say 'cannot flee → stay'; another lets go)
    // 2c-p (design-2c.md 8.3): fightOn = this leave is one the script answers with "fight on" when there is no way to run (the
    // no-progress door of a melee fight — AICombatHandoff.Answer); the weapon leaves are not (no weapon to fight on with)
    private BodyInput Leave(World server, Entity player, AICombatSense.Reads sense, AICombatSense.Foe target, string why, float now, bool health = false, bool fightOn = false, bool unwinnable = false, string unwinnableFoe = "", bool noDamage = false, bool stuck = false, bool bossRetreat = false)
    {
        AbortBossHoe(server, player, "leave");
        if (_st.RangedKiteOnly && !health && why != null && why.StartsWith("무기 — ", StringComparison.Ordinal))
        {
            if (TryKiteBreakLeave(server, player, sense, target, why, _shLastWeaponLost, now, out var kOut))
                return kOut;
        }
        DropEat("leave", now);   // 검수 중2 (2026-11-15): a leave wins over an eat under way; the next eat looks at its gap again
        if (noDamage)
        {
            _st.FleeByNoDamage = true;
            if (target != null && (_st.BaseFight || AIWayLayer.Memory.InBase(target.Pos.x, target.Pos.z)))
                AIApproachRules.MarkStuckPass(target.E, now, CombatScriptParams.Default.StuckPassSeconds);
        }
        if (stuck) _st.FleeByStuck = true;
        if (bossRetreat) _st.FleeByBoss = true;
        _st.FleeFightOn = fightOn;   // 2c-p: what the flight does when it finds no way (FleeCannot)
        _st.FleeUnwinnable = !_st.BossFlee && unwinnable;
        _st.FleeFoeName = _st.FleeUnwinnable ? (unwinnableFoe ?? "") : "";
        bool earlyHealth = false;
        if (health)
        {
            int maxHp = 0;
            try { var emL = server.EntityManager; if (emL.HasComponent<HealthCD>(player)) maxHp = AIExperience.MaxHp(emL, player, emL.GetComponentData<HealthCD>(player)); } catch { }
            int maxHict = maxHp > 0 && _st.LastOneHit > 0 ? AICombatFacts.HitsICanTake(maxHp, _st.LastOneHit) : int.MaxValue;
            earlyHealth = (_st.EngageStartedAt >= 0f && now - _st.EngageStartedAt < CombatScriptParams.Default.MinEngageSeconds) || maxHict <= 2;
        }
        _st.FleeEarlyHealth = earlyHealth;
        _st.FleeHealth = health;
        _st.FleeWhy = why ?? "";
        if (!_st.CannotFlee(now) && FleeCanStart(server, player, sense, target, _st, now))
        {
            _st.FleeOrder = true; _st.FleeHealth = health; _st.FleeWhy = why ?? ""; _st.EngageClockPending = false;
            if (health) AIBrain.SetCombatRecoveryWait(true, "health-flee-start");
            return BodyInput.Idle;
        }
        if (_st.FleePending(now))
        {
            _st.EngageClockPending = true;
            if (fightOn) ResetFightOnClocks(now);
            if (_st.BossFlee && !_st.FleeRetry)
            {
                _st.FleeRetry = true;
                _st.FleeRetryAt = now - CombatScriptParams.Default.FleeRetrySeconds;
                _st.FleeRetryTries = 0;
            }
            return BodyInput.Idle;
        }
        // P1a (전투 전종 설계 3.5.1-4, R2-B1): a health leave — or the leave of a fight the script did not hold, a boss's — that
        // cannot run is never let go: the 'cannot flee' answer (a body and a melee weapon fight on, a body without one holds,
        // no body tries the flight again every second)
        // 검수 1 S2 · I3: also a jump kind's leave and a leave with no melee weapon (the same answer as FleeCannot)
        if (!_st.HasArm && _st.CannotFlee(now) && LastResortPick(server, player, _st, now, _st.CannotFleeWhy)) return CannotFleeAnswer(why, now);   // R1 실기 결함 3: the last resort fights on
        if ((health || _st.LeaveTaken || _st.BossFlee || _st.Category == CombatFightCategory.Jump || !_st.HasArm) && _st.CannotFlee(now)) return CannotFleeAnswer(why, now);
        if (fightOn && _st.HasArm && _st.CannotFlee(now))
        {
            ResetFightOnClocks(now); _st.StuckIgnoresHurt = true;
            RecordCannotFleeAnswer("fightOn", $"leave='{why}' cannotFlee='{_st.CannotFleeWhy}' — no way to run: the script fights on");
            return BodyInput.Idle;
        }
        return CannotFleeAnswer(why, now);
    }

    // Unified safety-breakdown leave for ranged one-hit kiting: avoids Leave/Idle freeze loops while CannotFlee is latched
    // and prevents falling back to melee when the ranged arm is lost or cannot be equipped.
    private bool TryKiteBreakLeave(World server, Entity player, AICombatSense.Reads sense, AICombatSense.Foe target, string why, bool weaponLost, float now, out BodyInput outIn)
    {
        outIn = BodyInput.Idle;
        if (weaponLost)
        {
            _st.RangedSlot = -1;
            _st.Ranged = false;
        }
        if (_st.BaseFight)
        {
            _st.RangedKiteOnly = false;
            if (ToMelee(server, player, target, now, "base-kite-to-melee"))
                return true;
        }
        if (!_st.CannotFlee(now))
        {
            int maxHp = 0;
            try { var emK = server.EntityManager; if (emK.HasComponent<HealthCD>(player)) maxHp = AIExperience.MaxHp(emK, player, emK.GetComponentData<HealthCD>(player)); } catch { }
            int maxHict = maxHp > 0 && _st.LastOneHit > 0 ? AICombatFacts.HitsICanTake(maxHp, _st.LastOneHit) : int.MaxValue;
            bool isBoss = target != null && target.Kind != null && target.Kind.Boss;
            bool unw = !isBoss && AICombatDecide.IsUnwinnableFlee(maxHict, false, CombatScriptParams.Default);
            string foeName = unw && target != null ? (target.Name ?? "") : "";
            outIn = Leave(server, player, sense, target, why, now, health: true, fightOn: false, unwinnable: unw, unwinnableFoe: foeName);
            return true;
        }
        if (weaponLost)
        {
            outIn = CannotFleeAnswer(why, now);
            return true;
        }
        return false;
    }

    private void RecordCannotFleeAnswer(string answerText, string detailLog)
    {
        _st.Answers++;
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT answer fight=#{_st.FightN} branch=cannotflee answer={answerText} {detailLog}");
    }

    // Applies the cannot-flee fallback answer (FightOn, Hold, or FleeRetry) and records the transition once.
    private BodyInput CannotFleeAnswer(string why, float now)
    {
        var a = AICombatHandoff.CannotFleeAnswer(_st.Category, _st.HasArm, _st.BossFlee);
        if (a == CombatHandAnswer.Hold && !_st.HoldNoStrike) { _st.HoldNoStrike = true; _st.HoldStartAt = now; _st.HoldRetryTries = 0; }
        else if (a == CombatHandAnswer.FleeRetry && !_st.FleeRetry) { _st.FleeRetry = true; _st.FleeRetryAt = now; _st.FleeRetryTries = 0; _st.FleeRetries++; }
        else if (a == CombatHandAnswer.FightOn) { ResetFightOnClocks(now); return BodyInput.Idle; }
        else return BodyInput.Idle;   // the answer already runs
        RecordCannotFleeAnswer(a.ToString(), $"leave='{why}' cannotFlee='{_st.CannotFleeWhy}' cat={AICombatHandoff.Word(_st.Category)} weapon=slot{_st.MeleeSlot} — no way to run: {(a == CombatHandAnswer.Hold ? "the body holds (dodge, no strike)" : "the flight is tried again every " + CombatScriptParams.Default.FleeRetrySeconds.ToString("F0") + "s (fleeRetry), a melee wind-up dodged meanwhile")}");
        return BodyInput.Idle;
    }

    // P1a (3.5.1-4): the flight tried again (FleeRetry) every FleeRetrySeconds — the 'cannot flee' hold is lifted for the try; true:
    // a way was found, the body runs from this frame
    private bool FleeRetryGo(World server, Entity player, AICombatSense.Reads sense, AICombatSense.Foe target, float now)
    {
        var P = CombatScriptParams.Default;
        if (_st.CannotFleeKind == CannotFleeKind.NoGain && _st.CannotFlee(now)) return false;
        if (_st.BossFlee && _st.BossFleeStartAt < 0f) _st.BossFleeStartAt = now;
        if (_st.BossFlee && AICombatScript.ShouldResetFleeRetryOnMove(_st, sense.Me.x, sense.Me.z, P))
        {
            _st.FleeRetryTries = 0;
            _st.FleeRetryAt = -999f;
            _st.FleeRetryHasProbe = false;
        }
        float gap = _st.BossFlee ? AICombatScript.BossFleeRetryGap(_st.FleeRetryTries, P) : AICombatScript.FleeRetryGap(_st.FleeRetryTries, P);
        if (_st.FleePending(now)) return false;
        if (_st.FleePendingUntil >= 0f) _st.ClearFleePending();
        else if (now - _st.FleeRetryAt < gap) return false;
        _st.FleeRetryAt = now; _st.CannotFleeUntil = -1f;
        bool allowStaged = _st.BossFlee && _st.BossFleePathFails >= 1;
        bool blockedNow = AICombatRules.CannotFleeNow(sense, _st, now, true);
        bool pathFailed = !blockedNow && !FleeCanStart(server, player, sense, target, _st, now, true, requireExit: true, allowStagedFallback: allowStaged);
        if (blockedNow || pathFailed)
        {
            if (_st.FleePending(now)) return false;
            _st.FleeRetryTries++;
            if (_st.BossFlee)
            {
                _st.FleeRetryHasProbe = true;
                _st.FleeRetryProbeX = sense.Me.x;
                _st.FleeRetryProbeY = sense.Me.z;
                if (pathFailed) _st.BossFleePathFails++;
                _st.BossFleeRetryFails++;
                CheckBossBlockedReport(server, player, sense, target, now);
            }
            return false;
        }
        bool usedStaged = _st.FleePlanned != null && _st.FleePlanned.StagedFallback;
        bool fullRoute = _st.FleePlanned != null && !usedStaged
            && (_st.FleePlanned.Kind == CombatFlightKind.Retreat || _st.FleePlanned.Kind == CombatFlightKind.Toward);
        _st.FleeRetry = false; _st.FleeOrder = true; _st.FleeRetryTries = 0; _st.FleeRetryHasProbe = false;
        if (fullRoute) { _st.BossFleeRetryFails = 0; _st.BossFleePathFails = 0; }
        _st.EngageClockPending = false;
        if (_st.FleeHealth) AIBrain.SetCombatRecoveryWait(true, "flee-retry-start");
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT fleeRetry go fight=#{_st.FightN} e={(target != null ? target.E.Index : -1)}{(usedStaged ? " staged=1" : "")} — a way to run was found: the flight starts (why='{_st.FleeWhy}')");
        return true;
    }

    private static string ResolveBossName(AICombatSense.Reads sense, AICombatSense.Foe target)
    {
        string runBoss = AIBrain.CombatScriptBossNameRaw;
        if (!string.IsNullOrEmpty(runBoss)) return runBoss;
        if (target != null && target.Kind != null && target.Kind.Boss && !string.IsNullOrEmpty(target.Name)) return target.Name;
        if (sense != null)
        {
            foreach (var f in sense.Foes)
                if (f.Kind != null && f.Kind.Boss && !string.IsNullOrEmpty(f.Name)) return f.Name;
        }
        return AIBrain.CombatScriptBossName;
    }

    private void CheckBossBlockedReport(World server, Entity player, AICombatSense.Reads sense, AICombatSense.Foe target, float now)
    {
        if (!_st.BossFlee || _st.BossBlockedReported) return;
        if (_st.BossFleeStartAt < 0f) _st.BossFleeStartAt = now;
        float elapsed = Math.Max(0f, now - _st.BossFleeStartAt);
        if (!(_st.BossFleeRetryFails >= 2 && elapsed >= CombatScriptParams.Default.BossBlockedMinElapsedSeconds) && elapsed < 30f) return;
        _st.BossBlockedReported = true;
        string bossName = ResolveBossName(sense, target);
        int maxHp = 0;
        try { var em = server.EntityManager; if (em.HasComponent<HealthCD>(player)) maxHp = AIExperience.MaxHp(em, player, em.GetComponentData<HealthCD>(player)); } catch { }
        string text = $"보스 도주 경로 차단(대상 {bossName}, {AIFmt.F(elapsed, 0)}초 경과, HP {sense.Hp}/{maxHp}) — 회피·재시도 유지";
        AIBrain.ReportCombatUpper(server, player, text, immediate: false);
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT boss-blocked fight=#{_st.FightN} fails={_st.BossFleeRetryFails} elapsed={AIFmt.F(elapsed, 1)}s reported upward: '{text}'");
    }

    // 재검수 I5: a hold with no melee weapon (or a jump kind's hold) tries the flight again once the 15 s 'cannot flee' hold is over,
    // then 1 → 2 → 4 s apart (as FleeRetry); a way found: the hold ends and the body runs
    private bool HoldRetryGo(AICombatSense.Reads sense, AICombatSense.Foe target, float now, World server, Entity player)
    {
        var P = CombatScriptParams.Default;
        if (!AICombatScript.HoldRetryDue(_st, now, P)) return false;
        _st.HoldRetryAt = now; _st.HoldRetryTries++; _st.CannotFleeUntil = -1f;
        if (AICombatRules.CannotFleeNow(sense, _st, now, true) || !FleeCanStart(server, player, sense, target, _st, now, true, requireExit: true)) { if (!_st.FleePending(now) && !_st.CannotFlee(now)) _st.LatchCannotFlee(_st.CannotFleeWhy, now, P, sense.Me.x, sense.Me.z, _st.CannotFleeKind); return false; }
        _st.HoldNoStrike = false; _st.FleeOrder = true; _st.HoldRetryTries = 0; _st.EngageClockPending = false;
        if (_st.FleeHealth) AIBrain.SetCombatRecoveryWait(true, "hold-retry-start");
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT holdRetry go fight=#{_st.FightN} e={(target != null ? target.E.Index : -1)} weapon=slot{_st.MeleeSlot} cat={AICombatHandoff.Word(_st.Category)} — a way to run was found: the hold ends, the flight starts (재검수 I5)");
        return true;
    }

    private BodyInput Step(World server, Entity player, float now)
    {
        _shPlayer = player;
        if (_ceTempSwap && AICombatSense.Frame(server, player, now).Hp <= 0)
            RestoreTempEatSlot(server, player, "down");
        if (_bossHoeActive && AICombatSense.Frame(server, player, now).Hp <= 0)
        {
            try { AbortBossHoe(server, player, "down"); } catch { }
        }
        var P = CombatScriptParams.Default;
        if (_firstTick < 0f)
        {
            _firstTick = now;
            _swingSeqSaid = AIMotion.SwingSeq;
            AIPlayerSpikeMod.Log($"COMBAT-MEASURE entry fight=#{_st.FightN} why={Why.Replace(' ', '_')} fightSeenToStart={StartTime - _st.FightSeenAt:F3}s startToFirstTick={now - StartTime:F3}s (fightSeen = the first brain frame that saw this fight on)");
        }
        _floorEsc.ActiveThisTick = false;
        _precisionPick = default;
        _precisionPrepared = false;
        bool precisionActive = AIPlanner.Precision?.Active != null;
        if (_precisionHoeActive && (_st.FleeOrder || _st.FleeRetry || _st.FleePending(now) || !precisionActive))
            AbortBossHoe(server, player, "precision-safety-yield");
        if (precisionActive)
        {
            AIPrecisionTacticRuntime.HoeInProgress = _bossHoeActive;
            AIPrecisionTacticRuntime.PrepareMany = eating =>
                PreparePrecision(server, player, AICombatSense.Cur, now, eating, true)?.E.Index ?? -1;
        }
        try
        {
            var bi = StepBody(server, player, now, P);
            if (!_st.BossAllowed && (_precisionHoeActive || _precisionPick.Code != PrecisionCode.None))
                FinishPrecision(server, player, now, ref bi);
            if (_shots.Count > 0 && _shActiveFrame != Time.frameCount)
                ShotWatchActive(server, player, now, AICombatSense.Frame(server, player, now));
            return bi;
        }
        finally
        {
            if (precisionActive)
            {
                AIPrecisionTacticRuntime.PrepareMany = null;
                AIPrecisionTacticRuntime.HoeInProgress = false;
            }
        }
    }

    private BodyInput StepBody(World server, Entity player, float now, CombatScriptParams P)
    {
        if (_st.RespawnEvacuate && _st.FleeOrder) return Flee(server, player, now);
        if (!AIBrain.CombatModeOn || AIBrain.CombatModeNumber != _st.FightN) return EndSelf(CombatSelfEnd.ModeEnded, "전투 모드 끝");
        if (_st.Released) return EndSelf(CombatSelfEnd.Released, "내려놓음: " + _st.ReleaseWhy);
        if (_st.SafetyHeld && !_st.InCharge) return EndSelf(CombatSelfEnd.Released, "안전판으로 놓음(다시 맡을 수 있음): " + _st.HeldWhy);   // 2c-p: held, the hook takes it again when the valve passes
        // which body: the measure mode's program, or the fighting body
        if (!AICombatSwitch.Measure) return Fight(server, player, now);
        if (_planVersion != AICombatSwitch.PlanVersion)
        {
            FlushSegment(now);
            if (_planVersion != -1) AICombatSense.NewStretch(AICombatSense.Cur, now);   // a new measure line mid-fight: its summary and cost start here
            _planVersion = AICombatSwitch.PlanVersion; _plan = AICombatSwitch.Plan; _progAt = now;
            _backSince = -1f; _backHomeSet = false; _backHoming = false; _sideOn = false; _seg = -1; _lineSet = false; _onceStage = 0; _eatStage = 0; _turn = 0; _mvAt = -1f; ClearWalkFlags();
            _st.Stance = "측정: " + _plan.Text;
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT program fight=#{_st.FightN} measure='{_plan.Text}'");
        }

        var sense = AICombatSense.Frame(server, player, now);
        var target = Target(sense);
        // the release doors (review 2, 2.1-1; design 2.3 '위협 없음' 가)
        _st.Progress(target != null ? target.E.Index : -1, target != null ? target.Hp : -1, sense.HurtNow || sense.LastHurtAt == now, now);
        if (_st.Stuck(now, P, _plan.Door, measure: true))
            return EndSelf(CombatSelfEnd.ModeEnded, $"측정 진척 없음 {AIFmt.F(_st.StuckFor(now), 0)}초");
        if (_st.NoThreatHurt(_st.Threats == 0 && target == null, AIVitals.HurtRecently(AIBaseGuard.HurtSeconds, now), now, P))
            return EndSelf(CombatSelfEnd.ModeEnded, $"측정 위협 적 없이 {AIFmt.F(P.NoThreatHurtSeconds, 0)}초 동안 맞음");

        switch (_plan.Mode)
        {
            case CombatMeasurePlan.Back: return Back(server, player, now, sense, target);
            case CombatMeasurePlan.Side: return Side(server, player, now, sense, target);
            case CombatMeasurePlan.Swing: return Swing(server, player, now, sense, target);
            case CombatMeasurePlan.Once: return Once(server, player, now, sense, target);
            case CombatMeasurePlan.Eat: return Eat(server, player, now, sense, target);
            default: return Stand(sense, target);
        }
    }

    private static bool IsBossFoe(EntityManager em, AICombatSense.Foe f)
        => f != null && ((f.Kind != null && f.Kind.Boss) || AICombatSense.IsBossEntity(em, f.E, f.Id));

    // The enemy the body works on: the held one (the fight was taken against it) while the sense reads it, else the nearest
    // threat of the last heavy observation, else the nearest melee enemy that targets me.
    private static AICombatSense.Foe Target(AICombatSense.Reads sense)
    {
        var held = AIBrain.CombatScriptHeld;
        if (held != Entity.Null && sense.By.TryGetValue(held, out var h)) return h;
        return sense.Nearest(f => AIBrain.CombatScriptIsThreat(f.E)) ?? sense.Nearest(f => f.Kind.Melee && f.TargetsMe);
    }

    // Fight target lookup that skips a stale disallowed boss in Held whenever a non-boss threat is present.
    private AICombatSense.Foe TargetForFight(AICombatSense.Reads sense, EntityManager em)
    {
        var held = AIBrain.CombatScriptHeld;
        if (held != Entity.Null && sense.By.TryGetValue(held, out var h))
        {
            if (!IsBossFoe(em, h) || (_st.BossAllowed && !_st.BossFlee) || _st.BossFlee || _st.FleeOrder)
                return h;
            var nonBoss = sense.Nearest(f => AIBrain.CombatScriptIsThreat(f.E) && !IsBossFoe(em, f))
                ?? sense.Nearest(f => f.Kind != null && f.Kind.Melee && f.TargetsMe && !IsBossFoe(em, f));
            return nonBoss ?? h;
        }
        return sense.Nearest(f => AIBrain.CombatScriptIsThreat(f.E) && (!IsBossFoe(em, f) || _st.BossAllowed || _st.BossFlee))
            ?? sense.Nearest(f => AIBrain.CombatScriptIsThreat(f.E))
            ?? sense.Nearest(f => f.Kind.Melee && f.TargetsMe);
    }

    // ---- the fighting body (1b-2). Core/AICombatBody.Step decides; here: the reads into it, the walk on the map, the hand,
    // the lines (a state change, every swing's start with the strike gate), the release doors and the interim rule.
    private PrecisionChoice _precisionPick;
    private readonly List<AICombatSense.Foe> _precisionCandidates = new List<AICombatSense.Foe>();
    private bool _precisionMany, _precisionPrepared;
    private uint _lureStart;
    private bool _luring;

    private AICombatSense.Foe PreparePrecision(World server, Entity player, AICombatSense.Reads sense, float now, bool eating, bool many)
    {
        if (eating || _st.FleeOrder || _st.FleeRetry || _st.FleePending(now) || _st.BossFlee || AIPlanner.Precision?.Active == null)
            return null;
        _precisionMany = many;
        _precisionPrepared = true;
        if (_precisionHoeActive) return null;
        var candidates = sense.Foes;
        if (many || _st.GuardOnly)
        {
            var source = many ? _mF : sense.Foes;
            var help = _st.GuardOnly ? GuardHelpables(server, player, sense, now) : null;
            _precisionCandidates.Clear();
            for (int i = 0; i < source.Count; i++)
            {
                if (many && _mT[i].NoTarget) continue;
                if (help != null && !help.Contains(source[i])) continue;
                _precisionCandidates.Add(source[i]);
            }
            candidates = _precisionCandidates;
        }
        if (_luring)
        {
            uint start = RangedStart(server, player);
            if (start != 0 && start != _lureStart)
            {
                AIPrecisionTacticClient.LureFired(now);
                _luring = false;
            }
        }
        _precisionPick = AIPrecisionTacticClient.Tick(server, player, sense, now, many ? "다수전" : "일반전",
            candidates, _st.GuardOnly, now >= _bossHoeCooldownUntil,
            dir => ShotCost(server, player, sense, now, dir, false) == 0);
        var code = _precisionPick.Code;
        if (code != PrecisionCode.PokeLure) _luring = false;
        if (_precisionPick.Target.Kind != PrecisionTargetKind.Foe || _bossHoeActive) return null;
        foreach (var foe in candidates)
        {
            if (AIBrain.EntityKey(foe.E) != _precisionPick.Target.Foe) continue;
            if (_st.GuardOnly && AIBrain.CombatScriptHeld != foe.E && !GuardSwitch(server, player, sense, foe, now, "precision-tactic")) return null;
            if (many) { _mm.TargetId = foe.E.Index; _mm.TargetAt = now; }
            AIBrain.CombatScriptSetHeld(foe.E);
            if (code == PrecisionCode.EngageMelee && _st.Ranged) ToMelee(server, player, foe, now, "precision-tactic");
            if ((code == PrecisionCode.EngageRanged || code == PrecisionCode.PokeLure) && !_st.Ranged)
                TrySwitchToRangedFor(server, player, now, "precision-tactic", out _);
            if (code == PrecisionCode.PokeLure && !_luring)
            {
                _lureStart = RangedStart(server, player);
                _luring = true;
            }
            return foe;
        }
        return null;
    }

    private void FinishPrecision(World server, Entity player, float now, ref BodyInput bi)
    {
        bool safety = !_precisionPrepared || _floorEsc.ActiveThisTick || _st.Dodging || (_rLast.Dodging && !_rLast.Waits)
            || (_precisionMany ? _mLiveRangeDodge : _lastOut.State == CombatBodyState.Bait)
            || _st.FleeOrder || _st.FleeRetry || _st.FleePending(now);
        if (safety)
        {
            if (_precisionHoeActive) AbortBossHoe(server, player, "precision-safety-yield");
            return;
        }
        var sense = AICombatSense.Frame(server, player, now);
        if (_precisionHoeActive || _precisionPick.Code == PrecisionCode.HoeHazard)
        {
            float hp = sense.PrevMax > 0 ? (float)sense.Hp / sense.PrevMax : 0;
            if (_precisionHoeActive || TryStartPrecisionHoe(server, player, sense, _precisionPick.Target.Tile,
                false, hp, _st.ActiveParams.Retreat.HpFracThreshold, now))
                TickBossHoe(server, player, sense, now, ref bi);
            return;
        }
        PrecisionMove(server, player, sense, now, _precisionPick, ref bi, false, default);
    }

    private void PrecisionMove(World server, Entity player, AICombatSense.Reads sense, float now, PrecisionChoice pick,
        ref BodyInput bi, bool arena, BossFrameIn frame)
    {
        if (pick.Target.Kind != PrecisionTargetKind.Step && pick.Target.Kind != PrecisionTargetKind.SpotTile) return;
        var want = (float2)pick.Target.Tile - sense.Me.xz;
        if (pick.Code == PrecisionCode.SlipPast
            || (pick.Code == PrecisionCode.MoveSpot && AIPrecisionTacticClient.Peek?.Returning == true)) bi.primary = false;
        if (math.length(want) <= (pick.Code == PrecisionCode.HoldSpot ? 2f : 0.3f))
        {
            StopWalk();
            bi.move = float2.zero;
            return;
        }
        if (ShotCost(server, player, sense, now, math.normalizesafe(want), false) != 0) return;
        float2 step = arena
            ? WalkBoss(server, player, sense, want, now, true, new float2(frame.ArenaX, frame.ArenaY),
                math.max(2f, frame.Spec.SafeRadius - 0.5f), avoidDamageFloor: true, strictNoDamageFloor: true,
                hazards: frame.Hazards, hazardCount: frame.HazardCount)
            : Walk(server, player, sense, want, now);
        if (ShotCost(server, player, sense, now, step, false) == 0) bi.move = step;
    }

    private BodyInput Fight(World server, Entity player, float now)
    {
        if (_st.FleeOrder) GuardApproachPreCheck(server, player, null, null, now);
        if (!(_st.BossAllowed && !_st.BossFlee))
        {
            if (_bossHoeActive && !_precisionHoeActive) AbortBossHoe(server, player, "leave-boss");
            ClearBossTacticWhenNotFighting();
        }
        if (_st.FleeOrder) return Flee(server, player, now);   // 2a-2: a rule's leave runs away (AICombatScriptSkill.Flee.cs)
        var P = CombatScriptParams.Default;
        var em = server.EntityManager;
        var sense = AICombatSense.Frame(server, player, now);
        _st.UpdateMaxFromTake(sense.Me.x, sense.Me.z);
        var target = TargetForFight(sense, em);
        GuardApproachPreCheck(server, player, sense, target, now);
        // NoThreatHurt runs ahead of both 1:1 Fight and ManyFight; only a real targeting threat or approved guard target cancels it.
        if ((_st.NoThreatOnly || _nth.Active) && HasRealThreatForNoThreat(server, player, sense, now, P))
        {
            bool wasNoThreat = _st.NoThreatOnly;
            _st.NoThreatOnly = false;
            _nth.Cancel();
            if (wasNoThreat && !_st.GuardOnly) _st.NoThreatPromoting = true;
            AIBrain.CombatScriptWakeObserve();
        }
        else if (_st.NoThreatOnly || _nth.Active || (_st.Threats == 0 && target == null && sense.HurtNow && !AIBrain.CombatScriptNoThreatCooling(now)))
        {
            return NoThreatHurtStep(server, player, sense, now);
        }
        if (_st.GuardOnly && target != null && target.E != AIBrain.CombatScriptHeld) target = null;   // a guard fight strikes the held enemy only: the stand-in for one that is gone has neither its weapon nor its plan
        if (HoldRetryGo(sense, target, now, server, player)) return Flee(server, player, now);   // 재검수 I5
        if (_st.BossFlee && _st.FleeRetry && !_st.FleePending(now) && FleeRetryGo(server, player, sense, target, now))
        {
            if (_mStarted) ManyEnd(now, "flee");
            return Flee(server, player, now);
        }
        if (_st.BossAllowed && !_st.BossFlee) return BossFight(server, player, now, sense, target);
        ClearBossTacticWhenNotFighting();
        if (target != null && IsBossFoe(em, target) && !(_st.FleeRetry && _st.BossFlee))
        {
            bool hurtBoss = sense.HurtNow || sense.LastHurtAt == now;
            var bossGuard = AICombatScript.DisallowedBossAction(true, _st.BossAllowed, _st.BossFlee, target.TargetsMe, hurtBoss);
            if (bossGuard == AICombatScript.DisallowedBossGuardAction.EndMode)
            {
                AIBrain.CombatScriptClearHeldIfBoss(target.E);
                StopWalk();
                AICombatChoices.End("보스 교전 허용 해제");
                AIBrain.SyncCombatModeOff();
                return EndSelf(CombatSelfEnd.ModeEnded, "보스 교전 허용 해제");
            }
            if (bossGuard == AICombatScript.DisallowedBossGuardAction.Flee)
            {
                _st.BossFlee = true;
                return Leave(server, player, sense, target, "보스 교전 허용 해제 — 물러남", now);
            }
        }
        // ⑥r (여러 마리 원거리 design 3.1판 3.9, 재검수 R2): the many body — before the 1:1 flight-retry block (it tries the flight itself);
        // a shift between 1:1 and ⑥r (the hook's CategoryShift) is followed first (the hand, the held enemy)
        if (ManyShiftSeen(server, player, sense, target, now)) return ManyFight(server, player, now, sense, target);
        if (_st.GuardOnly && GuardOnlyStep(server, player, sense, ref target, now, out var guardOut)) return guardOut;
        // P1a (3.5.1-4): the flight tried again — found: it runs; meanwhile a kind with no melee attack read is walked away from
        // (검수 1 B1: a melee kind's wind-up is dodged by the melee body below, which never closes in while trying again)
        if (_st.FleeRetry)
        {
            if (!_st.FleePending(now))
                if (FleeRetryGo(server, player, sense, target, now)) return Flee(server, player, now);
            if (_st.BossFlee) CheckBossBlockedReport(server, player, sense, target, now);
            // 검수 1 S9: the enemy turned away (not targeting me for HoldOffTargetSeconds) — the stretch ends, as the hold's
            if (!_st.BossFlee && target != null && AICombatScript.OffTarget(target.TargetsMe, target.TargetsMeAt, StartTime, now, P))   // 결함 4: from this take on
            {
                _st.EscapeEnd(now, "다시 시도 끝: 적이 나를 노리지 않음", sense.Hp, sense.Measure.HitsCounted);
                AIPlayerSpikeMod.Log($"COMBAT-SCRIPT fleeRetry end fight=#{_st.FightN} e={target.E.Index} why=offTarget — the enemy turned away for {P.HoldOffTargetSeconds:F0}s: the stretch ends (not a release)");
                return EndSelf(CombatSelfEnd.Released, "다시 시도 끝: 적이 나를 노리지 않음");
            }
            if (target != null && (target.Kind == null || !target.Kind.Melee))
            {
                var retryEat = EatStep(server, player, sense, target, now);
                var bw = BodyInput.Idle;
                if (retryEat.Active) { bw.slot = retryEat.Slot; bw.secondary = retryEat.Secondary; }
                else if (_slot >= 0 && _slot < 10) bw.slot = _slot;
                if (RangeDodge(server, player, now, sense, "retry", out float2 rdm))
                {
                    float2 away = sense.Me.xz - target.Pos.xz;
                    float2 rwant = _rLast.Waits ? (RangeKeepsClear(sense, away) ? away : float2.zero) : rdm;
                    bw.move = math.lengthsq(rwant) > 1e-6f ? Walk(server, player, sense, rwant, now) : float2.zero;
                    bw.face = math.lengthsq(bw.move) > 1e-6f ? bw.move : AIBody.DirTo(sense.Me, target.Pos.xz);
                    _st.Stance = "달아남 다시 시도: 탄 비킴";
                    return bw;
                }
                _st.Dodging = false;
                if (TrySideTellDodge(server, player, sense, target, retryEat, now, out var retrySideOut))
                {
                    _st.Stance = "달아남 다시 시도: 옆 적 전조 비킴";
                    return retrySideOut;
                }
                float2 retryWant = sense.Me.xz - target.Pos.xz;
                bool dummyP = false;
                bool retryEsc = ApplyCombatFloorEscape(server, player, sense, target, now, _rLast.Dodging, ref retryWant, ref dummyP);
                bw.move = Walk(server, player, sense, retryWant, now, avoidHazard: !retryEsc);
                bw.face = math.lengthsq(bw.move) > 1e-6f ? bw.move : AIBody.DirTo(sense.Me, target.Pos.xz);
                _st.Stance = "달아남 다시 시도";
                return bw;
            }
        }
        // 2d-1a (design-2d.md 개정 2): a target of the charge body's kind is fought by it (AICombatScriptSkill.Commit.cs) — the
        // doors, the weapon, the escape rows and the eat below are the same; only the body differs
        bool commit = CommitKind(target); int chargeN = 0;
        var cview = commit ? CommitView(target, player, out chargeN) : null;
        if (!commit && _st.CommitBody.TrackN >= 0) CommitFlush(now, sense.HurtNow || sense.LastHurtAt == now, target == null ? "the brute is gone" : "another target");   // live-2d1a-2 결함 C
        if (!_bodyStarted)
        {
            _bodyStarted = true; _st.Stance = "싸움"; _swingSeqSaid = AIMotion.SwingSeq;
            if (!commit && !_st.Ranged) AIPlayerSpikeMod.Log($"COMBAT-SCRIPT program fight=#{_st.FightN} body=fight weapon=slot{_st.MeleeSlot} K={P.K:F2} victimHitDelay={P.VictimHitDelay:F2}s startDelay={P.StartDelay:F2}s swingReach={P.SwingReach:F2} walk={P.Walk:F1}");
        }
        bool hurt = sense.HurtNow || sense.LastHurtAt == now;
        _st.Progress(target != null ? target.E.Index : -1, target != null ? target.Hp : -1, hurt, now);
        bool safeBeforeStuck = _st.IsSafeCombat(now, P);
        if (_st.WasSafeCombat && !safeBeforeStuck) _st.RestartProgressClock(now);
        _st.WasSafeCombat = safeBeforeStuck;
        if (!GuardApproachActive && _st.Stuck(now, P))
        {
            bool oneSided = _st.StuckIsOneSided(now, P);
            string sw = oneSided
                ? $"진척 없음 {AIFmt.F(_st.OneSidedStuckFor(now), 0)}초(적에게 피해를 못 주고 일방 피격 정체)"
                : $"진척 없음 {AIFmt.F(_st.StuckFor(now), 0)}초(대상 체력 그대로이고 나도 안 맞음)";
            return HandleStuck(server, player, sense, target, sw, now, oneSided);
        }
        // Hold body (dodge and bait, no strike): ends on hit or after HoldMaxSeconds when armed; ends stretch on offTarget.
        if (_st.HoldNoStrike)
        {
            string end = hurt ? "hit" : now - _st.HoldStartAt >= P.HoldMaxSeconds ? "cap" : null;
            if (!_st.HasArm) end = null;   // P1a: a hold with no melee weapon (the 'cannot flee' answer) does not end in a strike
            if (end != null)
            {
                _st.EndHold(now);
                AIPlayerSpikeMod.Log($"COMBAT-SCRIPT hold end fight=#{_st.FightN} e={_st.HeldId} why={end} hp={sense.Hp} after {AIFmt.F(now - _st.HoldStartAt, 1)}s — {(end == "hit" ? "hit while holding" : $"the hold's {AIFmt.F(P.HoldMaxSeconds, 0)}s")}: the fighting body strikes");
            }
            else if (target != null && AICombatScript.OffTarget(target.TargetsMe, target.TargetsMeAt, StartTime, now, P))   // 결함 4: from this take on
            {
                // P1a (G7): the end of this stretch of the fight, not a release — when it targets this character again it is a new take
                _st.EscapeEnd(now, $"버팀 끝: 적이 {P.HoldOffTargetSeconds:F0}초 넘게 나를 노리지 않음", sense.Hp, sense.Measure.HitsCounted);
                AIPlayerSpikeMod.Log($"COMBAT-SCRIPT hold end fight=#{_st.FightN} e={_st.HeldId} why=offTarget — the enemy turned away from this character for {P.HoldOffTargetSeconds:F0}s: the stretch ends (P1a G7: not a release; a new take when it targets this character again)");
                return EndSelf(CombatSelfEnd.Released, $"버팀 끝: 적이 {P.HoldOffTargetSeconds:F0}초 넘게 나를 노리지 않음");
            }
        }
        // what this fight has shown: its hit on me (a drop the measure put on its attack this frame), mine on it
        if (target != null && sense.Measure.LastHitFoe == target.E.Index && sense.Drop > _st.OneHitSeen) _st.OneHitSeen = sense.Drop;
        if (target != null)
        {
            if (_lastTarget == target.E && _lastTargetHp > target.Hp)
            {
                int dealt = _lastTargetHp - target.Hp;
                if (dealt > _st.PerSwingSeen) _st.PerSwingSeen = dealt;
                bool capOk = AICombatCommit.CountsSeen(AICombatCommit.HasCapWindow(target.Id.ToString()), cview != null && cview.capOff);
                TryAttributeMeleeDamage(server, player, target, dealt, capOk, now);
            }
            _lastTarget = target.E; _lastTargetHp = target.Hp;
        }
        if (CheckMeleeMisses(server, player, sense, target, now, out var missOut)) return missOut;
        // 2b: the weapon (AICombatScriptSkill.Kit.cs) — a bag pick into the hotbar, a broken / gone one picked again, before the
        // escape rows (with a spare the 'weapon-broken' row never sees a broken weapon)
        // 원거리 R1: the ranged weapon kept instead while the body shoots (S/AICombatScriptSkill.Shoot.cs KeepRanged — a switch to melee goes on below)
        if (!_bossHoeActive)
        if (!_st.GuardOnly)
        {
            string noArm = _st.Ranged ? KeepRanged(server, player, sense, target, now) : KeepWeapon(server, player, target, now);
            if (noArm != null) return Leave(server, player, sense, target, "무기 — " + noArm, now);
        }
        EnsureEngageClock(now);
        if (!_st.GuardOnly && !_st.FleePending(now) && target != null && now - _interimAt >= P.RuleSeconds)
        {
            _interimAt = now;
            var call = AICombatRules.Escape(server, player, target, sense, _st, now);
            // P1a (3.5.1-4): the 'cannot flee' answer already runs — the flight tried again tries by itself; a hold with no melee weapon
            // asks again when the 15 s 'cannot flee' hold is over (no idle frame every RuleSeconds meanwhile)
            if (call.Health && (_st.FleeRetry || _st.HoldNoStrike && !_st.HasArm && _st.CannotFlee(now))) call = CombatCall.None;
            if (AICombatDecide.Acts(call, P)) return Leave(server, player, sense, target, "이탈 규칙 — " + call.Why + " (규칙 " + call.Rule + ")", now, call.Health, false, call.Unwinnable, call.UnwinnableFoe, noDamage: call.Rule == "no-damage");
        }

        // 2b: the eat (AICombatScriptSkill.Kit.cs) — while it runs the hand holds the food and the primary is let go; the body
        // still steps (a wind-up is dodged while eating)
        var eat = EatStep(server, player, sense, target, now);
        if (GuardApproachTick(server, player, now, sense, target, eat, out var gaIn)) { _st.Dodging = false; return gaIn; }
        if (TryPassByBossDodge(server, player, sense, eat, now, out var passOut)) return passOut;
        var chosen = PreparePrecision(server, player, sense, now, eat.Active, false);
        if (chosen != null && chosen != target)
        {
            target = chosen;
            commit = CommitKind(target);
            cview = commit ? CommitView(target, player, out chargeN) : null;
        }
        if (TrySideTellDodge(server, player, sense, target, eat, now, out var sideOut)) return sideOut;

        bool safeCombat = _st.IsSafeCombat(now, P);
        if (_st.WasSafeCombat && !safeCombat) _st.RestartProgressClock(now);
        _st.WasSafeCombat = safeCombat;
        LogSafeCombatChange(safeCombat, cornered: false);

        // 원거리 R1: the body with the ranged weapon (S/AICombatScriptSkill.Shoot.cs)
        // 원거리 R2: the melee weapon in the hand now — back to the ranged one (E1: far for 1 s and coming; 4.3 row 5: careful)
        if (_precisionPick.Code != PrecisionCode.EngageMelee && !_bossHoeActive)
            if (!_st.Ranged && !commit && ToRangedMaybe(server, player, sense, target, now)) { }
        if (_st.Ranged && !commit) return ShootFight(server, player, now, sense, target, eat, hurt, commit, safeCombat);
        bool safeMelee = _st.IsSafeCombat(now, P);
        _slot = _st.MeleeSlot;
        bool handReady = !eat.Active && _slot >= 0 && _slot < 10 && AIBody.HeldHotbarSlot(em, player) == _slot;
        float swingLeft = 0f, swingLen = 0f;
        try { AIMotion.Swing(server, player, out swingLeft, out swingLen, out _); } catch { }
        if (swingLen > 0f) _swingLen = swingLen;
        if (commit) return CommitFight(server, player, now, sense, target, cview, chargeN, eat, handReady, swingLeft, _swingLen > 0f ? _swingLen : P.SwingSeconds, hurt, safeMelee);
        if (JumpKind(target)) return JumpFight(server, player, now, sense, target, eat, handReady, swingLeft, hurt, safeMelee);
        var bin = new CombatBodyIn
        {
            Now = now, MeX = sense.Me.x, MeY = sense.Me.z, HasTarget = target != null,
            FoeX = target != null ? target.Pos.x : 0f, FoeY = target != null ? target.Pos.z : 0f,
            Foe = target != null ? AICombatSense.ReadOf(target, sense, now) : default,
            Zone = target != null ? target.Zone : 0f, TargetsMe = target != null && target.TargetsMe,
            SwingLeft = swingLeft, SwingLen = _swingLen > 0f ? _swingLen : P.SwingSeconds, HandReady = handReady,
            Ground = target != null ? GroundNow(server, player, sense, now) : null,
            NoStrike = _st.HoldNoStrike,   // 2c-p: the hold body (dodge and bait only)
            SafeRetreat = safeMelee,
            SwingReachOverride = _st.BareHand ? P.BareHandSwingReach : 0f,
            StrikeMinOverride = _st.BareHand ? P.BareHandStrikeMinTiles : 0f,
        };
        float2 escDir = float2.zero;
        bool hasEscDir = _st.BossFlee && _st.FleeRetry && BossFleeEscapeDir(sense, out escDir);
        bool bossFleeAddCounter = _st.BossFlee && _st.FleeRetry && !_st.FleePending(now) && !_st.HoldNoStrike
            && HasValidBossFleeMeleeArm(server, player)
            && IsBossFleeBlockingMeleeAdd(target, sense, hasEscDir ? escDir : float2.zero, hasEscDir, P);
        if (bossFleeAddCounter) { bin.SafeRetreat = true; bin.NoStrike = false; }
        else if (_st.FleeRetry || _st.FleePending(now) || now < _st.MeleeMissHoldUntil) bin.NoStrike = true;
        var o = AICombatBody.Step(bin, _body, P);
        _st.Dodging = o.State == CombatBodyState.Dodge;
        _st.JumpKeepingAway = false;
        if (_st.FleeRetry && target != null && !(bossFleeAddCounter && o.State == CombatBodyState.Strike)) AICombatScript.RetryKeepOut(ref o, sense.Me.x, sense.Me.z, target.Pos.x, target.Pos.z, AICombatScript.RetryKeepZone(target.Zone, target.Kind != null ? target.Kind.RangeMax : 0f, target.Blocked, P), P);
        // R 몸 (설계 3.3 R, AICombatScriptSkill.Range.cs): a straight shot's side step over the body (the fight, the hold, the flight tried
        // again); while none is on, the walk toward a shooter goes 35° off its line
        RangeOver(server, player, now, sense, target, ref o, _st.FleeRetry ? "retry" : _st.HoldNoStrike ? "hold" : "fight");
        if (o.State != _bodySaid)
        {
            _bodySaid = o.State; _turn = 0; StopWalk(); ClearWalkFlags();
            _st.Stance = "싸움: " + o.State;
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT body fight=#{_st.FightN} state={o.State} dist={(target != null ? target.Dist.ToString("F2") : "-")} foePhase={(target != null ? target.Phase : 0)} nextWindupIn={o.NextTell:F3}s({o.NextSrc}) lead={o.Lead:F3} gate={o.Gate:F3} open={(o.GateOpen ? 1 : 0)}{(o.State == CombatBodyState.Dodge ? $" dodgeAlt={AICombatScript.AltTurnsDeg[o.DodgeAlt]:F0}°" : "")} targetsMe={(bin.TargetsMe ? 1 : 0)} hp={sense.Hp} foeHp={(target != null ? target.Hp : 0)}");
        }
        // a swing of mine started: with the gate as it was when the primary was held for it (the frame before)
        if (AIMotion.SwingSeq != _swingSeqSaid)
        {
            _swingSeqSaid = AIMotion.SwingSeq;
            int heldSlot = AIBody.HeldHotbarSlot(em, player);
            // 검수 S1: only a timer start with the body's weapon in the hand and no eat running is my swing
            if (_bodyStarted && _st.Swings >= 0 && AICombatDecide.CountsAsSwing(heldSlot, _slot, eat.Active || _ceStage == 1))
            {
                _st.Swings++;
                RecordMeleeSwingStart(server, player, target, heldSlot, now);
                bool under = !_lastOut.GateOpen;
                if (under) _st.SwingsUnderGate++;
                bool overTick = AICombatBody.UnderGateOverTick(_lastOut, P);
                if (overTick) _st.SwingsUnderGateOverTick++;
                AIPlayerSpikeMod.Log($"COMBAT-SCRIPT swing start=@{sense.T:F3} fight=#{_st.FightN} e={(target != null ? target.E.Index : -1)} dist={(target != null ? target.Dist.ToString("F2") : "-")} foePhase={(target != null ? target.Phase : 0)} nextWindupIn={_lastOut.NextTell:F3}s src={(_lastOut.NextSrc ?? "")} lead={_lastOut.Lead:F3} gate={_lastOut.Gate:F3} underGate={(under ? 1 : 0)} underGateOverTick={(overTick ? 1 : 0)} swingLen={_swingLen:F3}s (the gate values are of the frame before: when the primary was held for this swing)");
            }
        }
        _lastOut = o;
        EatLock(server, player, o, handReady, swingLeft, swingLen, now);   // 2b: the attack lockout after an eat (measured)
        var bi = BodyInput.Idle;
        if (eat.Active) bi.slot = eat.Slot; else if (_slot >= 0 && _slot < 10) bi.slot = _slot;
        bi.face = new float2(o.FaceX, o.FaceY);
        bool missRepos = !safeMelee && _st.MeleeMissRepositioning && target != null && AIBrain.EntityKey(target.E) == _st.MeleeMissTarget;
        bi.primary = o.Primary && !eat.Active && !missRepos;
        if (_st.BossFlee && target != null && target.Kind != null && target.Kind.Boss) bi.primary = false;
        if (now == _shSwapAt) bi.primary = false;   // 원거리 R1 (R0 M6): the frame of the bow → sword swap lets go (held, the bow fires once more and the sword waits 0.5 s)
        bi.secondary = eat.Active && eat.Secondary;
        var want = new float2(o.MoveX, o.MoveY);
        float meleeReach = _st.BareHand ? P.BareHandSwingReach : P.SwingReach;
        bool floorEsc = ApplyCombatFloorEscape(server, player, sense, target, now,
            o.State == CombatBodyState.Dodge || _rLast.Dodging, ref want, ref bi.primary);
        if (floorEsc) bi.move = Walk(server, player, sense, want, now, avoidHazard: false);
        else if (missRepos && o.State != CombatBodyState.Dodge)
        {
            float2 dirWant = math.lengthsq(want) > 1e-6f ? want : (target.Pos.xz - sense.Me.xz);
            bi.move = WalkToAttack(server, player, sense, target, dirWant, meleeReach, now);
        }
        else if (math.lengthsq(want) > 1e-6f)
        {
            bi.move = WalksIn(server, player, sense, target, o.State, now)
                ? WalkToAttack(server, player, sense, target, want, meleeReach, now)
                : Walk(server, player, sense, want, now);
        }
        else StopWalk();
        if (target != null && !missRepos && o.State != CombatBodyState.Dodge && !_st.IsFleeingNow
            && math.dot(bi.move, target.Pos.xz - sense.Me.xz) > 0f && AIBoat.IsRiding(server, player))
            bi.move = AIBoat.Steer(server, player, bi.move, math.distance(target.Pos.xz, sense.Me.xz));
        GuardFinalRangeHold(sense, target, o.State == CombatBodyState.Dodge, ref bi.move);
        return bi;
    }

    // Shared 15s stuck handler for Fight and ManyFight. Non-boss base fights switch to melee,
    // keep fighting under one-sided hits, or pass a quiet target without fleeing.
    private BodyInput HandleStuck(World server, Entity player, AICombatSense.Reads sense, AICombatSense.Foe target, string why, float now, bool oneSided = false)
    {
        if (_st.GuardOnly) return HandleGuardApproachFail(server, player, sense, target, why, now);
        bool isBoss = IsStuckBoss(target);
        var P = CombatScriptParams.Default;
        _st.StuckAnswers++;
        Entity foe = target != null ? target.E : AIBrain.CombatScriptHeld;
        if (_st.BaseFight && !isBoss)
        {
            if (_st.Ranged && ToMelee(server, player, target, now, "noProgress:base-stuck"))
            {
                ResetFightOnClocks(now);
                AIPlayerSpikeMod.Log($"COMBAT-SCRIPT answer fight=#{_st.FightN} branch=stuck answer=baseToMelee why='{why}' cat={AICombatHandoff.Word(_st.Category)}");
                return BodyInput.Idle;
            }
            if (!oneSided)
            {
                if (_mStarted) ManyEnd(now, "stuck");
                if (foe != Entity.Null) AIApproachRules.MarkStuckPass(foe, now, P.StuckPassSeconds);
                AIPlayerSpikeMod.Log($"COMBAT-SCRIPT answer fight=#{_st.FightN} branch=stuck answer=baseEnd why='{why}' cat={AICombatHandoff.Word(_st.Category)}");
                string endWhy = "본 기지 전투 정체 — 15초 지나치기 후 비전투 복귀";
                AICombatChoices.End(endWhy);
                AIBrain.SyncCombatModeOff();
                return EndSelf(CombatSelfEnd.ModeEnded, endWhy);
            }
            ResetFightOnClocks(now);
            _st.MeleeMissCount = 0;
            _st.MeleeMissRelocated = false;
            _st.MeleeMissRepositioning = false;
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT answer fight=#{_st.FightN} branch=stuck answer=baseFightOn why='{why}' cat={AICombatHandoff.Word(_st.Category)}");
            return BodyInput.Idle;
        }
        if (_mStarted) ManyEnd(now, "stuck");
        string foeName = target != null ? target.Name : "?";
        if (!isBoss)
        {
            int repeatCount = AIBrain.NoteCombatStuckRepeat(server, player, foe, foeName, sense.Hp, now, oneSided);
            if (!oneSided && repeatCount >= 2)
            {
                if (foe != Entity.Null) AIApproachRules.MarkStuckPass(foe, now, P.StuckPassSeconds);
                string endWhy = $"전투 정체 {repeatCount}회 반복 — 15초 지나치기 후 비전투 복귀";
                AICombatChoices.End(endWhy);
                AIBrain.SyncCombatModeOff();
                return EndSelf(CombatSelfEnd.ModeEnded, endWhy);
            }
        }
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT answer fight=#{_st.FightN} branch=stuck answer=flee why='{why}' cat={AICombatHandoff.Word(_st.Category)} (stuck answers {_st.StuckAnswers}) — the script runs away");
        return Leave(server, player, sense, target, why, now, false, true, stuck: true);
    }

    // The fighting body's walk of this state goes up to the enemy to strike it (WalkToAttack's), it is no dodge, bait or step back.
    private bool WalksIn(World server, Entity player, AICombatSense.Reads sense, AICombatSense.Foe target, CombatBodyState state, float now)
        => target != null && (state == CombatBodyState.Approach
            || state == CombatBodyState.Strike && !AICombatBody.MeleeLineClear(GroundNow(server, player, sense, now), sense.Me.x, sense.Me.z, target.Pos.x, target.Pos.z));

    // Returns true only when an enemy to help against or a reachable/open-line threat actively targeting or hitting this AI exists.
    private bool HasRealThreatForNoThreat(World server, Entity player, AICombatSense.Reads sense, float now, CombatScriptParams P)
    {
        if (sense == null) return false;
        if (_st.GuardOnly && GuardHelpables(server, player, sense, now).Count > 0) return true;
        float range = AIBrain.Settings().combatRange;
        foreach (var f in sense.Foes)
        {
            if (AIApproachRules.IsStuckPassed(f.E, now)) continue;
            if (!(f.TargetsMe || AICombatScript.HitTargetsMe(false, f.HitMeAt > -900f ? now - f.HitMeAt : -1f, P))) continue;
            bool threat = false;
            try { threat = AIEdge.ObserveThreat(server, player, f.E, f.Id, f.Pos, f.Dist, range); } catch { }
            if (threat || AIBrain.CombatScriptRangedOpenFoe(f, now, allowMemory: true)) return true;
        }
        return false;
    }

    // Shared NoThreatHurt handler: step off damage floor -> optional single eat -> 5s cooldown & close combat mode.
    private BodyInput NoThreatHurtStep(World server, Entity player, AICombatSense.Reads sense, float now)
    {
        var P = CombatScriptParams.Default;
        if (!_nth.Active)
        {
            var g = GroundNow(server, player, sense, now);
            var meTile = AIBody.TileOf(sense.Me);
            AITileReader tr = null;
            try { tr = new AITileReader(server); } catch { tr = null; }
            Func<int, int, bool> open = (x, y) => g != null && g.Built && g.IsOpen(x, y);
            Func<int, int, bool> isDamage = (x, y) => AIContinuousHazard.IsTileHazardous(server, tr, x, y);
            bool hasDest = AIHazardStep.PickSafeStep((meTile.x, meTile.y), open, isDamage, out var dest);
            // Tile centers are integer coordinates matching AIBody.TileOf (math.round).
            _nth.Start(now, sense.Me.x, sense.Me.z, hasDest, dest.x, dest.y);
            _nthEats0 = _st.Eats;
            _st.Stance = "위협 없는 피격: 자리 비킴";
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT hazard-step start fight=#{_st.FightN} at=({AIFmt.F(sense.Me.x, 1)},{AIFmt.F(sense.Me.z, 1)}) dest={(hasDest ? $"({dest.x},{dest.y})" : "none")}");
            if (_nth.Stage == NoThreatStage.EatOnce && _ceStage == 0) _ceRuleAt = -99f;
        }
        if (_nth.Stage == NoThreatStage.StepOff)
        {
            var next = _nth.TickStepOff(now, sense.Me.x, sense.Me.z);
            if (next == NoThreatStage.StepOff)
            {
                var bi = BodyInput.Idle;
                var want = new float2(_nth.TargetX - sense.Me.x, _nth.TargetY - sense.Me.z);
                bi.move = math.lengthsq(want) > 1e-6f ? Walk(server, player, sense, want, now) : float2.zero;
                if (math.lengthsq(bi.move) > 1e-6f) bi.face = bi.move;
                bi.primary = false;
                return bi;
            }
            if (next == NoThreatStage.EatOnce && _ceStage == 0) _ceRuleAt = -99f;
        }
        if (_nth.Stage == NoThreatStage.EatOnce)
        {
            _st.Stance = "위협 없는 피격: 회복";
            var eat = EatStep(server, player, sense, null, now);
            bool ateNow = _st.Eats > _nthEats0;
            var next = _nth.TickEat(now, eat.Active, ateNow, P.EatGiveUpSeconds);
            if (next == NoThreatStage.EatOnce)
            {
                var bi = BodyInput.Idle;
                if (eat.Active) { bi.slot = eat.Slot; bi.secondary = eat.Secondary; }
                bi.primary = false;
                return bi;
            }
        }
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT hazard-step done fight=#{_st.FightN} moved={AIFmt.F(_nth.Moved, 1)} ate={(_nth.Ate ? 1 : 0)}");
        _nth.Reset();
        _st.NoThreatOnly = false;
        _st.NoThreatPromoting = false;
        AIBrain.SetCombatNoThreatCooldown(now + P.NoThreatCooldownSeconds);
        AIBrain.SetCombatNoThreatSuppress(now + AIBaseGuard.HurtSeconds);
        AICombatChoices.End("무위협 피격 정리 뒤 비전투 복귀");
        AIBrain.SyncCombatModeOff();
        return EndSelf(CombatSelfEnd.ModeEnded, "무위협 피격 정리 뒤 비전투 복귀");
    }

    private void EnsureEngageClock(float now)
    {
        if (_st.NeedsEngageClock(now))
            _st.BeginEngageClock(now, AIBrain.CombatScriptEngageClockKeys());
    }

    private BodyInput EndGuardHelp(string why)
    {
        _st.EndGuard();
        AICombatChoices.End(why);
        AIBrain.SyncCombatModeOff();
        return EndSelf(CombatSelfEnd.ModeEnded, why);
    }

    // The fight is over and the last thing in it was a help that failed, with nobody left to help against since: this skill's end asks the upper
    // decider nothing, and the failed enemy counts as seen.
    private void SuppressFailedGuardEnd()
    {
        if (_st.GuardFailFoe.IsNull || AICombatChoices.On) return;
        AIBrain.SuppressNextGuardEndCall(this, new Entity { Index = _st.GuardFailFoe.Index, Version = _st.GuardFailFoe.Version });
    }

    private bool GuardCurrentWeaponBroken(World server, Entity player)
    {
        int ws = _st.WeaponSlot;
        if (ws < 0) return true;
        if (_st.Ranged)
        {
            var ra = AICombatArms.RangedAt(server, player, ws);
            return !AICombatFire.RangedOk(ra, out _) || AICombatFire.Worn(ra, CombatScriptParams.Default);
        }
        if (_st.BareHand) return !AICombatArms.IsBareHandSlot(server, player, ws);
        return !AICombatArms.IsArm(server, player, ws, out _, out _);
    }

    // Checks weapon availability for a pure helper: returns a flee reason only when all melee and ranged weapons are broken/unusable.
    // Healthy-weapon ranged no-progress is returned separately via rangedNoProg so the helper exits cleanly without fleeing.
    private string GuardCheckWeapons(World server, Entity player, AICombatSense.Reads sense, AICombatSense.Foe target, float now, out string rangedNoProg)
    {
        rangedNoProg = null;
        bool wasBare = _st.BareHand;
        if (_st.Ranged)
        {
            if (GuardCurrentWeaponBroken(server, player)) _shKeepAt = -99f;
            string r = KeepRanged(server, player, sense, target, now, out bool rangedWeaponLost);
            _shLastWeaponLost = rangedWeaponLost;
            if (r != null)
            {
                if (rangedWeaponLost) return r;
                rangedNoProg = r;
                return null;
            }
        }
        else
        {
            if (GuardCurrentWeaponBroken(server, player)) _armAt = -99f;
            string m = KeepWeapon(server, player, target, now);
            if (m != null) return m;
        }
        if (!wasBare && _st.BareHand && !_st.Ranged && target != null && AICombatRules.Of(server, player, target, sense, _st, now).Dealt.NoDamage)
            return "no-damage";
        if (!GuardCurrentWeaponBroken(server, player)) return null;
        if (!_st.Ranged)
        {
            if (AICombatArms.Spare(server, player, _st.MeleeSlot)) return null;
            int rslot = AICombatArms.PickRangedQuiet(server, player, -1);
            if (rslot >= 0)
            {
                var ra = AICombatArms.RangedAt(server, player, rslot);
                _st.RangedSlot = rslot; _st.Ranged = true; _st.RangedWhy = "guard"; _st.RangedRecoil = ra.Recoil;
                _st.WeaponSwaps++; _st.Wields++; _shSwapAt = now; _st.SwapAt = now;
                return null;
            }
            if (AllowBareHand(target))
            {
                int bslot = AICombatArms.PickBareHand(server, player, _st.RangedSlot, out _);
                if (bslot >= 0)
                {
                    _st.MeleeSlot = bslot; _st.BareHand = true; _st.Ranged = false; _st.WeaponSwaps++; _st.SwapAt = now; NewWeapon();
                    if (target != null && AICombatRules.Of(server, player, target, sense, _st, now).Dealt.NoDamage) return "no-damage";
                }
                return null;
            }
        }
        else
        {
            if (_st.MeleeSlot >= 0 && AICombatArms.IsArm(server, player, _st.MeleeSlot, out _, out _)) return null;
            if (AICombatArms.Spare(server, player, -1) || AICombatArms.PickRangedQuiet(server, player, _st.RangedSlot) >= 0) return null;
            if (AllowBareHand(target))
            {
                int bslot = AICombatArms.PickBareHand(server, player, -1, out _);
                if (bslot >= 0)
                {
                    _st.MeleeSlot = bslot; _st.BareHand = true; _st.Ranged = false; _st.RangedKiteOnly = false;
                    _st.WeaponSwaps++; _st.Wields++; _shSwapAt = now; _st.SwapAt = now; NewWeapon();
                    if (target != null && AICombatRules.Of(server, player, target, sense, _st, now).Dealt.NoDamage) return "no-damage";
                }
                return null;
            }
        }
        return "무기가 부서졌고 바꿀 근접·원거리 무기가 없음";
    }

    // The range an enemy counts in for self-defence: the one it is read in without the guard fight's exception (a joined enemy is read farther off).
    private static bool InSelfDefenceRange(AICombatSense.Foe f, CombatScriptParams P)
        => f.Dist <= P.SenseTiles
           || f.Dist <= P.RangedSenseTiles && f.Kind != null && f.Kind.IsRanged;

    // The body's part of a promotion to self-defence, once: the approach ends and the hand takes the weapon back, the quiet ends, the many body
    // turns to the enemy the fight is held against and may strike threats outside their pass window.
    private void GuardFollowPromotion(World server, Entity player, float now)
    {
        if (!_st.GuardPromoted) return;
        _st.GuardPromoted = false;
        AbortGuardApproach(server, player, now, "자위전 승격", restoreWeapon: !_st.FleeOrder && !_st.BossFlee);
        GuardQuietEnd(now, "promote");
        _st.JumpApproachSlowFails = 0;
        _mm.TargetId = AIBrain.CombatScriptHeld.Index; _mm.TargetAt = now; _gPromotedAt = now;
        for (int i = 0; i < _mT.Count; i++)
        {
            var free = _mT[i];
            free.NoTarget = AIApproachRules.IsStuckPassed(_mF[i].E, now);
            _mT[i] = free;
        }
    }

    // One frame of a guard fight ahead of the bodies, in this order:
    // 1) boss join -> flee, 2) an enemy targets me -> promote to self-defence (keep clock), 3) all weapons broken -> flee,
    // 4) the enemies to help against: they keep the mode's clock; the held one stays while it is one of them, else a change to the nearest,
    // 5) none -> the quiet (the mode's own end rule closes the fight), 6) unsafe ranged-only help -> this foe fails,
    // 7) GuardHelpStop -> RecoveryWait + end mode without fleeing.
    // true: endOut is this frame's input; the guard fight is over when _st.GuardOnly is off then. false: the body fights `target`.
    private bool GuardOnlyStep(World server, Entity player, AICombatSense.Reads sense, ref AICombatSense.Foe target, float now, out BodyInput endOut)
    {
        endOut = BodyInput.Idle;
        var P = _st.ActiveParams ?? CombatScriptParams.Default;
        AICombatSense.Foe bossFoe = null, targetingMe = null;
        int onMeCount = 0; bool targetOnMe = false;
        foreach (var f in sense.Foes)
        {
            bool onMe = f.TargetsMe || AICombatScript.HitTargetsMe(false, f.HitMeAt > -900f ? now - f.HitMeAt : -1f, P);
            if ((onMe || target != null && f.E == target.E) && f.Kind != null && f.Kind.Boss) { bossFoe = f; break; }
            if (!onMe || f.Hp <= 0 || !InSelfDefenceRange(f, P)) continue;
            onMeCount++;
            if (targetingMe == null || f.Dist < targetingMe.Dist) targetingMe = f;
            if (target != null && f.E == target.E) targetOnMe = true;
        }
        // 1) Boss joined
        if (bossFoe != null)
        {
            AbortGuardApproach(server, player, now, "보스 합류", restoreWeapon: false);
            _st.EndGuard();
            _st.BossFlee = true; _st.LeaveRule = "boss:leave"; _st.EngageLeaveRule = "boss:leave";
            _st.Category = AICombatBoss.HasCap((int)bossFoe.Id, BossCapabilities.JumpLandingBox) ? CombatFightCategory.SlimeBoss : CombatFightCategory.Boss;
            AIBrain.CombatScriptSetBossName(bossFoe.Name);
            AIBrain.CombatScriptSetHeld(bossFoe.E);
            endOut = Leave(server, player, sense, bossFoe, $"보스 {bossFoe.Name}: 맞서지 않고 물러남", now, false);
            return true;
        }
        // 2) An enemy started targeting me -> promote to self-defence against it (inherit engage clock)
        if (targetingMe != null)
        {
            if (!targetOnMe) target = targetingMe;
            AIBrain.CombatScriptGuardPromote(target.E, onMeCount);
            GuardFollowPromotion(server, player, now);
            AIBrain.CombatScriptWakeObserve();
            return false;
        }
        // 3) All weapons broken with no replacement melee/ranged weapon -> flee
        string brokenWhy = GuardCheckWeapons(server, player, sense, target, now, out string rangedNoProg);
        if (brokenWhy != null)
        {
            bool noDmg = brokenWhy == "no-damage";
            AbortGuardApproach(server, player, now, noDmg ? "피해 0" : "무기 파손", restoreWeapon: false);
            _st.EndGuard();
            if (noDmg)
            {
                endOut = Leave(server, player, sense, target, "이탈 규칙 — 맨손 피해 0 (규칙 no-damage)", now, health: false, fightOn: false, unwinnable: true, unwinnableFoe: target != null ? (target.Name ?? "") : "", noDamage: true);
            }
            else
            {
                endOut = Leave(server, player, sense, target, "무기 — " + brokenWhy, now);
            }
            return true;
        }
        // 4) The enemies to help against (beyond 8 tiles too while in view), then the one the body fights
        var help = GuardHelpables(server, player, sense, now);
        if (_gMateThreat) AICombatChoices.NoteThreat(now);
        if (help.Count > 1 && !_st.GuardMany) { _st.GuardMany = true; AIBrain.CombatScriptWakeObserve(); }
        if (rangedNoProg != null && target != null && help.Contains(target))
        {
            endOut = HandleGuardApproachFail(server, player, sense, target, rangedNoProg, now, allowAltDetour: false);
            return true;
        }
        target = GuardSettle(server, player, sense, now, out bool switched);
        // 5) Nobody to help against now
        if (target == null)
        {
            if (_st.BaseFight)
            {
                AICombatSense.Foe baseFoe = null;
                foreach (var f in sense.Foes)
                {
                    if (f == null || f.Hp <= 0 || AIApproachRules.IsStuckPassed(f.E, now)) continue;
                    if (f.Kind != null && f.Kind.Boss) continue;
                    if (!AIWayLayer.Memory.InBase(f.Pos.x, f.Pos.z)) continue;
                    if (baseFoe == null || f.Dist < baseFoe.Dist) baseFoe = f;
                }
                if (baseFoe != null)
                {
                    target = baseFoe;
                    AIBrain.CombatScriptGuardPromote(baseFoe.E, 1);
                    GuardFollowPromotion(server, player, now);
                    AIBrain.CombatScriptWakeObserve();
                    return false;
                }
            }
            endOut = GuardQuietInput(server, player, sense, null, now);
            return true;
        }
        // 6) Ranged-only help stays only while it is safe
        if (_st.RangedKiteOnly)
        {
            int threatsNow = 1;
            foreach (var f in sense.Foes)
            {
                if (f == null || f.Hp <= 0 || f.Blocked || f.E == target.E) continue;
                if (f.Dist <= P.ShootMaxTiles + 2f) threatsNow++;
            }
            bool foeRanged = target.Kind != null && target.Kind.IsRanged;
            bool kiteSafe = _st.Ranged && !target.Blocked
                && AICombatDecide.RangedOneHitCanKeep(
                    threats: threatsNow, foeRanged: foeRanged,
                    isCharger: CommitKind(target),
                    chargeSafePhase: false, dist: target.Dist, zone: target.Zone > 0f ? target.Zone : P.FoeReachFallback,
                    lineShutFor: _st.LineShutFor, P: P);
            if (!kiteSafe)
            {
                if (_st.BaseFight)
                {
                    _st.RangedKiteOnly = false;
                    if (ToMelee(server, player, target, now, "guard-base-kite-to-melee"))
                    {
                        endOut = BodyInput.Idle;
                        return true;
                    }
                }
                endOut = HandleGuardApproachFail(server, player, sense, target, "동료 돕기 원거리 안전 거리 이탈", now, allowAltDetour: false);
                return true;
            }
        }
        // 7) Pure helper low-hits stop after minimum engage duration (no flee, enter recovery wait)
        if (now - _interimAt >= P.RuleSeconds)
        {
            _interimAt = now;
            int worstHits = int.MaxValue;
            int worstId = target.E.Index;
            for (int hi = 0; hi < help.Count; hi++)
            {
                var hf = help[hi];
                if (hf == null || hf.Hp <= 0) continue;
                int oh = OneHitOf(server, player, hf, now, burn: true);
                if (oh <= 0) continue;
                int hict = AICombatFacts.HitsICanTake(sense.Hp, oh);
                if (hict < worstHits) { worstHits = hict; worstId = hf.E.Index; }
            }
            float elapsed = _st.EngageStartedAt >= 0f ? Math.Max(0f, now - _st.EngageStartedAt) : 0f;
            var stopFacts = new GuardHelpStopFacts
            {
                WorstHitsICanTake = worstHits,
                EngageElapsed = elapsed,
                RangedKiteOnly = _st.RangedKiteOnly,
                BaseFight = _st.BaseFight,
                HasHpFrac = _st.FightHasHpFrac,
                HpFrac = _st.FightHpFrac,
                HasPotionCount = _st.FightHasPotionCount,
                InstantPotionsLeft = _st.FightInstantPotionsLeft,
                HasReadyInstantPotion = _st.FightHasReadyInstantPotion,
                InPotionSettle = _st.IsInPotionSettle(now),
                DownedAllies = _st.FightDownedAllies,
            };
            if (AICombatDecide.GuardHelpStop(in stopFacts, P, out string stopWhy))
            {
                AbortGuardApproach(server, player, now, "체력 중단", restoreWeapon: false);
                AIBrain.SetCombatRecoveryWait(true, "guard-help-stop");
                string whyStop = string.IsNullOrEmpty(stopWhy) ? "동료 돕기 체력 중단(≤2대)" : "동료 돕기 중단: " + stopWhy;
                AIPlayerSpikeMod.Log($"COMBAT-SCRIPT guard-stop fight=#{_st.FightN} e={target.E.Index} worst=e{worstId} elapsed={AIFmt.F(elapsed, 1)}s hitsICanTake={worstHits} help={help.Count}");
                endOut = EndGuardHelp(whyStop);
                return true;
            }
        }
        // The frame of a change strikes nobody; another enemy than the first waits for the many body.
        bool waitsBody = _st.GuardMany && _st.Category != CombatFightCategory.ManyRanged && AIBrain.EntityKey(target.E) != _st.GuardFirst;
        if (!switched && !waitsBody) return false;
        bool dodged = _st.Dodging;
        if (waitsBody && GuardApproachRestsFrame(server, player, sense, target, now, out endOut)) return true;
        endOut = GuardQuietInput(server, player, sense, target, now);
        if (waitsBody && dodged && !_st.Dodging) AIBrain.CombatScriptWakeObserve();   // the dodge that held the body's change back is over
        return true;
    }

    // ---- the common pieces
    private static BodyInput Stand(AICombatSense.Reads sense, AICombatSense.Foe target)
    {
        var bi = BodyInput.Idle;
        if (target != null) bi.face = AIBody.DirTo(sense.Me, target.Pos.xz);
        return bi;
    }

    // the walk map, with one line the first time this skill walks: how open the place is (a measuring walk needs free runs)
    private CombatGround GroundNow(World server, Entity player, AICombatSense.Reads sense, float now)
    {
        var g = AICombatSense.Ground(server, player, sense, now);
        if (!_groundSaid && g.Built)
        {
            _groundSaid = true;
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT ground fight=#{_st.FightN} at ({sense.Me.x:F1},{sense.Me.z:F1}): open cells {g.OpenCount}/{(2 * g.Half + 1) * (2 * g.Half + 1)} of the {2 * g.Half + 1}x{2 * g.Half + 1} around me; free runs (tiles, up to {g.Half}) {g.RunsText(sense.Me.x, sense.Me.z, g.Half)}");
        }
        return g;
    }

    private bool ApplyCombatFloorEscape(
        World server, Entity player, AICombatSense.Reads sense, AICombatSense.Foe refFoe,
        float now, bool dodging, ref float2 want, ref bool primary)
    {
        var g = GroundNow(server, player, sense, now);
        float2 pref = math.lengthsq(want) > 1e-6f ? want
            : (refFoe != null ? sense.Me.xz - refFoe.Pos.xz : float2.zero);
        bool hasPref = math.lengthsq(pref) > 1e-6f;
        bool tell = refFoe != null && refFoe.Phase > 0 && refFoe.Zone > 0f;
        if (!AIHazardStep.StepCombatFloorEscape(g, sense.Me.x, sense.Me.z, now, dodging,
            pref.x, pref.y, hasPref, ref _floorEsc, out float ex, out float ey, out bool inFloorNow,
            tell ? refFoe.Pos.x : 0f, tell ? refFoe.Pos.z : 0f, tell ? refFoe.Zone : 0f))
            return false;
        want = new float2(ex, ey);
        if (inFloorNow) primary = false;
        return true;
    }

    // Map-checked walk shared by CombatScriptSkill and HazardStepSkill with per-skill CombatWalkState.
    internal static float2 WalkOnGround(ref CombatWalkState wk, World server, CombatGround g, float3 me, float2 want, float now, int alts = 5, Func<int, int, bool> avoidTile = null, bool avoidDamageFloor = false, bool blockWetFallback = false, bool requireSafeStep = false)
    {
        if (math.lengthsq(want) < 1e-6f) return float2.zero;
        var P = CombatScriptParams.Default;
        want = math.normalize(want);
        if (wk.MoveAt < 0f) { wk.MoveAt = now; wk.MoveFrom = me; }
        else if (now - wk.MoveAt >= 0.3f)
        {
            if (math.distance(me.xz, wk.MoveFrom.xz) < 0.1f)
            {
                wk.Turn = (wk.Turn + 1) % AICombatScript.AltTurnsDeg.Length; wk.NoMove = true;
                if (wk.NoMoveLogs++ < 5) AIPlayerSpikeMod.Log($"COMBAT-SCRIPT nomove: walked 0.3 s without moving 0.1 tiles at ({me.x:F2},{me.z:F2}) toward ({want.x:F2},{want.y:F2}); next turn {AICombatScript.AltTurnsDeg[wk.Turn]:F0}°");
            }
            wk.MoveAt = now; wk.MoveFrom = me;
        }
        if (g == null) { wk.Blocked = true; return float2.zero; }
        int meTx = CombatGround.TileOf(me.x), meTy = CombatGround.TileOf(me.z);
        bool hasFallback = false;
        float2 fallbackDir = float2.zero;
        int fallbackAlt = 0;
        for (int i = 0; i < AICombatScript.AltTurnsDeg.Length; i++)
        {
            int alt = (wk.Turn + i) % AICombatScript.AltTurnsDeg.Length;
            if (alt >= alts) continue;
            AICombatScript.Turn(want.x, want.y, alt, out float x, out float y);
            if (g.StepOk(me.x, me.z, x, y, P.StepLook, out int bx, out int by, out byte why))
            {
                if (avoidTile != null || avoidDamageFloor)
                {
                    int nx = CombatGround.TileOf(me.x + x * P.StepLook);
                    int ny = CombatGround.TileOf(me.z + y * P.StepLook);
                    bool adjusted = nx == meTx && ny == meTy;
                    if (adjusted)
                    {
                        nx = meTx + CombatGround.TileOf(x);
                        ny = meTy + CombatGround.TileOf(y);
                    }
                    bool wet = avoidDamageFloor && g.IsDamageFloor(nx, ny);
                    if ((adjusted && g.Built && !g.IsOpen(nx, ny)) || wet || (avoidTile != null && avoidTile(nx, ny)))
                    {
                        if (wet && blockWetFallback) continue;
                        if (!hasFallback) { hasFallback = true; fallbackDir = new float2(x, y); fallbackAlt = alt; }
                        continue;
                    }
                }
                if (alt != 0) wk.Turned = true;
                return new float2(x, y);
            }
            if (alt == 0 && string.IsNullOrEmpty(wk.Refused)) wk.Refused = AICombatSense.CellText(server, bx, by, why);
        }
        if (hasFallback && requireSafeStep) return float2.zero;
        if (hasFallback) { if (fallbackAlt != 0) wk.Turned = true; return fallbackDir; }
        wk.Blocked = true;
        return float2.zero;
    }

    private Func<int, int, bool> MakeContHazardAvoidTile(World server)
    {
        var reader = FleeHazardReader(server);
        return (tx, ty) => AIContinuousHazard.IsTileInHazard(server, tx, ty, reader);
    }

    private float2 Walk(World server, Entity player, AICombatSense.Reads sense, float2 want, float now, int alts = 5, bool avoidHazard = true, bool requireSafeStep = false)
    {
        if (math.lengthsq(want) < 1e-6f) return float2.zero;
        var g = GroundNow(server, player, sense, now);
        bool activeDodge = _st.Dodging || _fDodging || _rLast.Dodging || _mLiveRangeDodge;
        bool verifiedHazardWay = _st.Fleeing && _fThroughHazard && (_fFollowWay || _fDetourWay);
        bool onDamageFloorNow = g != null && g.Built && g.IsDamageFloorAt(sense.Me.x, sense.Me.z);
        bool inFloorCooldown = now < _floorEsc.ExitCooldownUntil;
        bool checkHazards = requireSafeStep || (alts > 1 && avoidHazard && !activeDodge);
        bool avoidDmgFloor = g != null && g.Built && g.DamageFloorCount > 0 && checkHazards
            && !verifiedHazardWay && (_st.Fleeing || !onDamageFloorNow || inFloorCooldown);
        Func<int, int, bool> avoidTile = (_st.Fleeing && !_fThroughHazard && checkHazards
            && AIContinuousHazard.TryGetFrameSnapshot(server, out var snap) && snap != null && snap.Count > 0)
            ? MakeContHazardAvoidTile(server)
            : null;
        return WalkOnGround(ref _wk, server, g, sense.Me, want, now, alts, avoidTile, avoidDmgFloor,
            blockWetFallback: !_st.Fleeing && !onDamageFloorNow && inFloorCooldown, requireSafeStep: requireSafeStep);
    }

    private void ClearBossTacticWhenNotFighting()
    {
        if (_st.BossBody.ActiveTactic.Block != BossTacticBlock.None || AIBossTacticClient.HasPendingForCurrent())
        {
            AIBossTacticClient.AbortForCurrent();
            _st.BossBody.ClearTacticOverride();
        }
    }

    // Zero-allocation wall-avoidance walk for boss combat (bound and unbound); hard-rejects boss lethal hazards.
    private float2 WalkBoss(World server, Entity player, AICombatSense.Reads sense, float2 want, float now, bool arenaBound, float2 arenaCenter, float arenaMaxRadius, int alts = 5, bool allowOutwardEscape = false, bool avoidDamageFloor = false, bool strictNoDamageFloor = false, BossHazard[] hazards = null, int hazardCount = 0)
    {
        if (math.lengthsq(want) < 1e-6f) return float2.zero;
        float3 me = sense.Me;
        bool checkBossHaz = hazards != null && hazardCount > 0 && AICombatBoss.CountBossHazardsAt(me.x, me.z, hazards, hazardCount) == 0;
        bool bound = arenaBound && arenaMaxRadius > 0f && math.all(math.isfinite(arenaCenter));

        var g = GroundNow(server, player, sense, now);
        var P = CombatScriptParams.Default;
        want = math.normalize(want);
        if (_wk.MoveAt < 0f) { _wk.MoveAt = now; _wk.MoveFrom = me; }
        else if (now - _wk.MoveAt >= 0.3f)
        {
            if (math.distance(me.xz, _wk.MoveFrom.xz) < 0.1f)
            {
                _wk.Turn = (_wk.Turn + 1) % AICombatScript.AltTurnsDeg.Length; _wk.NoMove = true;
                if (_wk.NoMoveLogs++ < 5) AIPlayerSpikeMod.Log($"COMBAT-SCRIPT nomove: walked 0.3 s without moving 0.1 tiles at ({me.x:F2},{me.z:F2}) toward ({want.x:F2},{want.y:F2}); next turn {AICombatScript.AltTurnsDeg[_wk.Turn]:F0}°");
            }
            _wk.MoveAt = now; _wk.MoveFrom = me;
        }
        if (g == null) { _wk.Blocked = true; return float2.zero; }

        float curDist = bound ? math.distance(me.xz, arenaCenter) : 0f;
        bool relaxOutward = bound && allowOutwardEscape && curDist > arenaMaxRadius;
        float look = math.max(P.StepLook, 1.0f);
        bool checkDmg = (avoidDamageFloor || strictNoDamageFloor) && g.Built && g.DamageFloorCount > 0;
        int meTx = CombatGround.TileOf(me.x), meTy = CombatGround.TileOf(me.z);
        bool hasDmgFallback = false;
        float2 dmgFallbackDir = float2.zero;
        int dmgFallbackAlt = 0;
        for (int i = 0; i < AICombatScript.AltTurnsDeg.Length; i++)
        {
            int alt = (_wk.Turn + i) % AICombatScript.AltTurnsDeg.Length;
            if (alt >= alts) continue;
            AICombatScript.Turn(want.x, want.y, alt, out float x, out float y);
            if (bound)
            {
                float nextDist = math.distance(me.xz + new float2(x, y) * look, arenaCenter);
                if (!relaxOutward && nextDist > arenaMaxRadius && nextDist > curDist - 0.05f) continue;
            }
            if (g.StepOk(me.x, me.z, x, y, P.StepLook, out int bx, out int by, out byte why))
            {
                float fx = me.x + x * P.StepLook;
                float fy = me.z + y * P.StepLook;
                int nx = CombatGround.TileOf(fx);
                int ny = CombatGround.TileOf(fy);
                bool adjusted = nx == meTx && ny == meTy;
                if (adjusted)
                {
                    nx = meTx + CombatGround.TileOf(x);
                    ny = meTy + CombatGround.TileOf(y);
                }
                if (checkBossHaz
                    && (AICombatBoss.CountBossHazardsAt(nx, ny, hazards, hazardCount) > 0
                        || AICombatBoss.CountBossHazardsAt(fx, fy, hazards, hazardCount) > 0))
                    continue;
                if (checkDmg)
                {
                    int nearTx = CombatGround.TileOf(me.x + x * 0.3f);
                    int nearTy = CombatGround.TileOf(me.z + y * 0.3f);
                    bool nearDmg = (nearTx != meTx || nearTy != meTy) && g.IsDamageFloor(nearTx, nearTy);
                    if ((adjusted && !g.IsOpen(nx, ny)) || g.IsDamageFloor(nx, ny) || nearDmg)
                    {
                        if (!strictNoDamageFloor && !hasDmgFallback)
                        {
                            hasDmgFallback = true;
                            dmgFallbackDir = new float2(x, y);
                            dmgFallbackAlt = alt;
                        }
                        continue;
                    }
                }
                if (alt != 0) _wk.Turned = true;
                return new float2(x, y);
            }
            if (alt == 0 && string.IsNullOrEmpty(_wk.Refused)) _wk.Refused = AICombatSense.CellText(server, bx, by, why);
        }

        if (hasDmgFallback)
        {
            if (dmgFallbackAlt != 0) _wk.Turned = true;
            return dmgFallbackDir;
        }

        if (bound)
        {
            float2 inward = math.normalizesafe(arenaCenter - me.xz);
            if (math.lengthsq(inward) > 1e-6f && g.StepOk(me.x, me.z, inward.x, inward.y, P.StepLook, out _, out _, out _))
            {
                float ifx = me.x + inward.x * P.StepLook;
                float ify = me.z + inward.y * P.StepLook;
                int inx = CombatGround.TileOf(ifx);
                int iny = CombatGround.TileOf(ify);
                if (inx == meTx && iny == meTy)
                {
                    inx = meTx + CombatGround.TileOf(inward.x);
                    iny = meTy + CombatGround.TileOf(inward.y);
                }
                bool hazOk = !checkBossHaz
                    || (AICombatBoss.CountBossHazardsAt(inx, iny, hazards, hazardCount) == 0
                        && AICombatBoss.CountBossHazardsAt(ifx, ify, hazards, hazardCount) == 0);
                int iNearTx = CombatGround.TileOf(me.x + inward.x * 0.3f);
                int iNearTy = CombatGround.TileOf(me.z + inward.y * 0.3f);
                bool iNearDmg = (iNearTx != meTx || iNearTy != meTy) && g.IsDamageFloor(iNearTx, iNearTy);
                bool dmgOk = !strictNoDamageFloor || !(g.Built && g.DamageFloorCount > 0
                    && (g.IsDamageFloor(inx, iny) || iNearDmg));
                if (hazOk && dmgOk)
                {
                    _wk.Turned = true;
                    return inward;
                }
            }
        }

        _wk.Blocked = true;
        return float2.zero;
    }
    private void StopWalk() => _wk.Stop();
    private void ClearWalkFlags() => _wk.ClearFlags();
    private string WalkFlagsText() => _wk.FlagsText();

    // Wait until the selected hotbar weapon is actually held.
    private bool HandReady(World server, Entity player, float now, AICombatSense.Reads sense, AICombatSense.Foe target, out BodyInput wait)
    {
        wait = Stand(sense, target);
        _slot = _st.MeleeSlot;
        if (_slot >= 10) { int h = AICombatArms.ToHotbar(server, player, _slot, -1, -1, out string mv); AIPlayerSpikeMod.Log($"COMBAT-SCRIPT hand: the pick in bag slot {_slot} {(h >= 0 ? "moved: " + mv : "has no hotbar room: this program stands")}"); _st.MeleeSlot = _slot = h; }   // 2b: a bag pick
        if (_slot < 0) { if (!_handSaid) { _handSaid = true; AIPlayerSpikeMod.Log("COMBAT-SCRIPT hand: no melee weapon in the hotbar; this program stands"); } return false; }
        if (!_handSaid) { _handSaid = true; AIPlayerSpikeMod.Log($"COMBAT-SCRIPT hand: slot {_slot} {AIBody.SlotItem(server, player, _slot, out _)}"); }
        wait.slot = _slot;
        return AIBody.HeldHotbarSlot(server.EntityManager, player) == _slot;
    }

    // A swing of mine started: the enemy's cooldown then and where that number comes from (design 8.2 ⑤).
    private void SwingLine(AICombatSense.Reads sense, AICombatSense.Foe target, float now)
    {
        if (AIMotion.SwingSeq == _swingSeqSaid) return;
        _swingSeqSaid = AIMotion.SwingSeq;
        if (target == null) { AIPlayerSpikeMod.Log($"COMBAT-SCRIPT swing start=@{sense.T:F3} foe=- (no target in the sense)"); return; }
        var r = AICombatSense.ReadOf(target, sense, now);
        float next = AICombatScript.NextTellIn(r, out string src);
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT swing start=@{sense.T:F3} e={target.E.Index} dist={target.Dist:F2} foePhase={target.Phase} nextWindupIn={next:F3}s src={src} (cooldownLeft={target.CooldownLeft:F3} phaseLeft={target.PhaseLeft:F3} dataCooldownMin={target.Kind.CooldownMin:F2}; -1 = not read) swingLen={_swingLen:F3}s");
    }

    // ---- back: on a wind-up, walk straight away until the attack is over; then one line that says whether that walk was
    // clean (attack number n = the attackend line's n). Between attacks: back toward where the program started, only
    // while the enemy cannot start an attack soon (its cooldown runs, or it is well outside its zone).
    private BodyInput Back(World server, Entity player, float now, AICombatSense.Reads sense, AICombatSense.Foe target)
    {
        var bi = Stand(sense, target);
        if (!_backHomeSet) { _backHome = sense.Me; _backHomeSet = true; }
        bool attacking = target != null && target.Phase > 0;
        if (!attacking)
        {
            if (_backSince >= 0f)
            {
                bool clean = !_wkTurned && !_wkBlocked && !_wkNoMove && !_backHomingAtTell;
                AIPlayerSpikeMod.Log($"COMBAT-MEASURE backwalk e={_backE} n={_backN} clean={(clean ? 1 : 0)} {WalkFlagsText()} walkingHomeAtTell={(_backHomingAtTell ? 1 : 0)} home={math.distance(sense.Me.xz, _backHome.xz):F1} tiles away at=({sense.Me.x:F1},{sense.Me.z:F1})");
                _backSince = -1f; _turn = 0; StopWalk(); ClearWalkFlags();
            }
            bool far = math.distance(sense.Me.xz, _backHome.xz) > 0.6f;
            bool quiet = target != null && (target.CooldownLeft > 0.15f || target.Dist > target.Zone + 1f);
            // (the walk's flags are not cleared here on every frame — the refusing cell's text is made once; the next attack clears them)
            if (far && quiet) { bi.move = Walk(server, player, sense, _backHome.xz - sense.Me.xz, now); _backHoming = math.lengthsq(bi.move) > 1e-6f; }
            else { if (_backHoming) StopWalk(); _backHoming = false; }
            return bi;
        }
        if (_backSince < 0f)
        {
            // a new attack: straight away again whatever the last one's walk met
            _backSince = now; _backE = target.E.Index; _backN = sense.Measure.AttackNo(_backE);
            _backHomingAtTell = _backHoming; _backHoming = false; _turn = 0; StopWalk(); ClearWalkFlags();
        }
        if (now - _backSince >= math.max(0f, _plan.Arg)) bi.move = Walk(server, player, sense, sense.Me.xz - target.Pos.xz, now);
        return bi;
    }

    // ---- side: stand through the wind-up; from `Arg` seconds before its end (default 0: from its end) walk at a right angle to
    // the line from the enemy — the side whose free run is longer — until the attack is over. One line per attack.
    private BodyInput Side(World server, Entity player, float now, AICombatSense.Reads sense, AICombatSense.Foe target)
    {
        var bi = Stand(sense, target);
        bool attacking = target != null && target.Phase > 0;
        if (!attacking)
        {
            if (_sideOn)
            {
                bool clean = _sideWalked && !_wkTurned && !_wkBlocked && !_wkNoMove;
                AIPlayerSpikeMod.Log($"COMBAT-MEASURE sidewalk e={_backE} n={_backN} clean={(clean ? 1 : 0)} walked={(_sideWalked ? 1 : 0)} startedWithWindupLeft={_sideStartLeft:F3}s {WalkFlagsText()} at=({sense.Me.x:F1},{sense.Me.z:F1})");
                _sideOn = false; _turn = 0; StopWalk(); ClearWalkFlags();
            }
            return bi;
        }
        if (!_sideOn)
        {
            _sideOn = true; _sideWalked = false; _sideStartLeft = -1f; _backE = target.E.Index; _backN = sense.Measure.AttackNo(_backE); _turn = 0; StopWalk(); ClearWalkFlags();
            // the side: at a right angle to enemy → me, toward the longer free run
            float2 away = math.normalizesafe(sense.Me.xz - target.Pos.xz, new float2(1f, 0f));
            var a = new float2(-away.y, away.x); var b = -a;
            var g = GroundNow(server, player, sense, now);
            _sideDir = g.FreeRun(sense.Me.x, sense.Me.z, a.x, a.y, 4f) >= g.FreeRun(sense.Me.x, sense.Me.z, b.x, b.y, 4f) ? a : b;
        }
        bool go = target.Phase == 2 || (target.Phase == 1 && target.PhaseLeft >= 0f && target.PhaseLeft <= math.max(0f, _plan.Arg));
        if (go)
        {
            if (!_sideWalked) { _sideWalked = true; _sideStartLeft = target.Phase == 1 ? target.PhaseLeft : 0f; }
            bi.move = Walk(server, player, sense, _sideDir, now);
        }
        return bi;
    }

    // ---- swing: 1.0 s legs — out walking, back swinging, on (the same way) walking, back swinging. The line is the
    // direction with the longest free run on the walk map when the program starts; a leg whose way is shorter than it needs
    // takes the freest direction instead (said on its line; only a walking leg asks — a swinging leg goes back over the
    // ground the walk just covered). The body faces the way it walks. The primary is held only while the enemy is not right
    // in front (a kill would end the run). The swinging legs are the ones that turn round, so the chasing enemy is in front
    // when they start (구현 검수 1b-1 A1): the frames in which the primary was let go are LEFT OUT of the measured window
    // (their time is said as heldBack=), and what is left counts when it is 0.5 s or more — I walk past the enemy in
    // 0.2~0.35 s. What is measured is the window after SegSkip: distance, seconds, the swings started in it, the seconds a
    // swing was running.
    private const float SegSeconds = 1.0f, SegSkip = 0.3f, AimTiles = 2.2f;
    private static readonly float2[] Dirs8 = { new float2(1, 0), new float2(1, 1), new float2(0, 1), new float2(-1, 1), new float2(-1, 0), new float2(-1, -1), new float2(0, -1), new float2(1, -1) };
    private float2 FreestDir(CombatGround g, float3 me, out float run)
    {
        float2 best = new float2(1f, 0f); run = -1f;
        foreach (var d in Dirs8) { float r = g.FreeRun(me.x, me.z, d.x, d.y, g.Half); if (r > run) { run = r; best = math.normalize(d); } }
        return best;
    }
    private BodyInput Swing(World server, Entity player, float now, AICombatSense.Reads sense, AICombatSense.Foe target)
    {
        var P = CombatScriptParams.Default;
        if (!HandReady(server, player, now, sense, target, out var wait)) { _progAt = now; return wait; }
        int seg = (int)((now - _progAt) / SegSeconds) % 4;
        bool swinging = seg == 1 || seg == 3;
        if (seg != _seg)
        {
            FlushSegment(now);
            var g = GroundNow(server, player, sense, now);
            if (!_lineSet) { _lineDir = FreestDir(g, sense.Me, out _); _lineSet = true; }
            float2 want = seg == 0 || seg == 3 ? _lineDir : -_lineDir;
            float need = math.min(g.Half - 1f, P.Walk * SegSeconds + 0.5f), have = g.FreeRun(sense.Me.x, sense.Me.z, want.x, want.y, g.Half);
            _legNote = "";
            if (!swinging && have < need)
            {
                float2 freest = FreestDir(g, sense.Me, out float run);
                if (run > have + 0.5f) { _legNote = $" leg=freest(run {run:F1}; the line's way had {have:F1} of {need:F1})"; want = freest; _lineDir = seg == 0 || seg == 3 ? freest : -freest; }
                else _legNote = $" leg=short(run {have:F1} of {need:F1})";
            }
            _legDir = want;
            _seg = seg; _segStart = now; _segDist = 0f; _segTime = 0f; _segSwingT = 0f; _segHeldBackT = 0f; _segHurt = false; _segHas = false; _segWin = false; _segSeq0 = AIMotion.SwingSeq; _segFrameT = now; _turn = 0; StopWalk(); ClearWalkFlags();
        }
        if (sense.HurtNow || sense.LastHurtAt == now) _segHurt = true;
        try { if (AIMotion.Swing(server, player, out _, out float len, out _) && len > 0f) _swingLen = len; } catch { }
        var bi = BodyInput.Idle;
        bi.slot = _slot;
        bi.move = Walk(server, player, sense, _legDir, now);
        bi.face = math.lengthsq(bi.move) > 1e-6f ? bi.move : _legDir;
        // not at the enemy: it is within AimTiles and in front of the way I face
        bool aimed = target != null && target.Dist < AimTiles && math.dot(math.normalizesafe(bi.face), math.normalizesafe(target.Pos.xz - sense.Me.xz)) > 0f;
        bool heldBack = swinging && aimed;
        bi.primary = swinging && !aimed;
        float frame = now - _segFrameT; _segFrameT = now;
        if (now - _segStart >= SegSkip)   // the turn-round and the start delay are not walking speed
        {
            if (heldBack) { _segHeldBackT += frame; _segHas = false; }   // a frame with the primary let go is not in the window; the next counted frame starts a new stretch
            else
            {
                if (_segHas)
                {
                    float dt = now - _segLastT;
                    _segDist += math.distance(sense.Me.xz, _segLast.xz); _segTime += dt;
                    if (AIMotion.SwingLeft > 0f) _segSwingT += dt;
                }
                if (!_segWin) { _segWin = true; _segSeq0 = AIMotion.SwingSeq; }   // the swings are counted in the same window as the time
                _segLast = sense.Me; _segLastT = now; _segHas = true;
            }
        }
        SwingLine(sense, target, now);
        return bi;
    }
    private void FlushSegment(float now)
    {
        if (_seg < 0 || !(_segWin || _segHeldBackT > 0f)) { _seg = -1; return; }
        bool swinging = _seg == 1 || _seg == 3;
        bool bad = _wkTurned || _wkBlocked || _wkNoMove;
        AIPlayerSpikeMod.Log("COMBAT-MEASURE " + _walk.Segment(swinging, _segDist, _segTime, _segHurt, bad, _segWin ? AIMotion.SwingSeq - _segSeq0 : 0, _segSwingT, _swingLen)
            + $" | why: {WalkFlagsText()} heldBack={_segHeldBackT:F2}s(primary let go near the enemy: left out of the window) measured={_segTime:F2}s swung={_segSwingT:F2}s dir=({_legDir.x:F2},{_legDir.y:F2}){_legNote}");
        _seg = -1; _segHas = false;
    }

    // ---- once: to swing reach, one swing, then stand
    private BodyInput Once(World server, Entity player, float now, AICombatSense.Reads sense, AICombatSense.Foe target)
    {
        var P = CombatScriptParams.Default;
        var em = server.EntityManager;
        if (_onceStage == 3 || (target == null && _onceStage < 2)) return Stand(sense, target);
        if (_onceStage == 0)
        {
            if (!HandReady(server, player, now, sense, target, out var wait)) return wait;
            var bi = wait;
            if (target.Dist > P.SwingReach - 0.1f) { bi.move = Walk(server, player, sense, target.Pos.xz - sense.Me.xz, now); return bi; }
            StopWalk();
            _onceStage = 1; _onceSeq0 = AIMotion.SwingSeq; _onceAt = now; _onceTarget = target.E; _onceHp0 = target.Hp;
        }
        if (_onceStage == 1)
        {
            var bi = Stand(sense, target); bi.slot = _slot; bi.primary = true;
            if (AIMotion.SwingSeq != _onceSeq0)
            {
                float len = 0f; try { AIMotion.Swing(server, player, out _, out len, out _); } catch { }
                _onceStage = 2; _onceT = sense.T; _swingLen = len;
                AIPlayerSpikeMod.Log($"COMBAT-MEASURE myswing start=@{sense.T:F3} press→start={now - _onceAt:F3}s swingLen={len:F3}s dist={(target != null ? target.Dist : -1f):F2} targetHp={_onceHp0}");
                SwingLine(sense, target, now);
                _onceAt = now;
                bi.primary = false;
            }
            else if (now - _onceAt > 1.5f) { AIPlayerSpikeMod.Log("COMBAT-MEASURE myswing none: the primary was held 1.5 s at swing reach and no swing started"); _onceStage = 3; bi.primary = false; }
            return bi;
        }
        // stage 2: when the target's health drops
        int hp = em.Exists(_onceTarget) && em.HasComponent<HealthCD>(_onceTarget) ? em.GetComponentData<HealthCD>(_onceTarget).health : 0;
        if (hp < _onceHp0)
        {
            double after = sense.T - _onceT;
            AIPlayerSpikeMod.Log($"COMBAT-MEASURE myhit after={after:F3}s ticks={after * sense.TickRate:F1} damage={_onceHp0 - hp} targetHp={_onceHp0}->{hp} swingLen={_swingLen:F3}s");
            _onceStage = 3;
        }
        else if (now - _onceAt > 1.5f) { AIPlayerSpikeMod.Log($"COMBAT-MEASURE myhit none: the target's health did not drop within 1.5 s of the swing's start (swingLen={_swingLen:F3}s)"); _onceStage = 3; }
        return Stand(sense, target);
    }

    // ---- eat: a healing food into the hand, the secondary held while walking (along the freest direction of the walk map)
    internal static int CountOf(World server, Entity player, ObjectID id) { AIBody.InventoryCounts(server, player).TryGetValue(id, out int c); return c; }
    private BodyInput Eat(World server, Entity player, float now, AICombatSense.Reads sense, AICombatSense.Foe target)
    {
        var em = server.EntityManager;
        if (_eatStage == 9) return Stand(sense, target);
        if (_eatStage == 0)
        {
            var heals = AIItems.HealingInInventory(server, player);
            if (heals.Count == 0) { AIPlayerSpikeMod.Log("COMBAT-MEASURE eat none: no healing food in the bag (give one, e.g. /ai <member> give …)"); _eatStage = 9; return Stand(sense, target); }
            _eatId = heals[0].id; _eatVar = heals[0].variation;
            _eatBackSlot = AIBody.HeldHotbarSlot(em, player);
            _eatSlot = AIItems.ToHotbar(server, player, _eatId, _eatVar, out string swap);
            if (_eatSlot < 0) { AIPlayerSpikeMod.Log($"COMBAT-MEASURE eat none: {_eatId} could not be put into a hotbar slot"); _eatStage = 9; return Stand(sense, target); }
            _eatCount0 = CountOf(server, player, _eatId); _eatHp0 = sense.Hp; _eatAt = now; _eatHandAt = -1f; _eatDist = 0f; _eatAfterDist = 0f; _eatHas = false; _eatStood = false; _turn = 0; StopWalk(); ClearWalkFlags();
            _eatDir = FreestDir(GroundNow(server, player, sense, now), sense.Me, out _);
            _eatStage = 1;
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT eat: {_eatId} count {_eatCount0} slot {_eatSlot}{(string.IsNullOrEmpty(swap) ? "" : " (" + swap + ")")} hp {_eatHp0}");
        }
        var bi = BodyInput.Idle;
        bi.move = Walk(server, player, sense, _eatDir, now);
        if (math.lengthsq(bi.move) < 1e-6f) _eatStood = true;
        float step = _eatHas ? math.distance(sense.Me.xz, _eatLast.xz) : 0f;
        _eatLast = sense.Me; _eatHas = true;
        if (_eatStage == 1)
        {
            bi.slot = _eatSlot;
            bool inHand = AIBody.HeldHotbarSlot(em, player) == _eatSlot;
            if (inHand && _eatHandAt < 0f) _eatHandAt = now;
            bi.secondary = inHand;   // the game eats on the frame the secondary is held with the food in the hand (EatableSlot)
            if (_eatHandAt >= 0f) _eatDist += step;
            if (CountOf(server, player, _eatId) < _eatCount0)
            {
                _eatDoneAt = now; _eatStage = 2;
                float hold = now - _eatHandAt;
                AIPlayerSpikeMod.Log($"COMBAT-MEASURE eat id={_eatId} slotAskToInHand={_eatHandAt - _eatAt:F3}s inHandToEaten={hold:F3}s total={now - _eatAt:F3}s walkedWhileHolding={_eatDist:F2} tiles moveInput={(_eatStood ? "0(a frame had no open step)" : "1")} {WalkFlagsText()}");
                bool isInstantPot = StepHealRule.IsMedicine(_eatId.ToString()) && !AIItems.HealOverTime(server, _eatId, _eatVar);
                try { AIVitals.NoteAte(_eatId, now, isInstantPot); AIExperience.Ate(server, player, _eatId, _eatVar); } catch (Exception e) { AIPlayerSpikeMod.LogError("combat script: eat record failed", e); }
                bi.secondary = false;
            }
            else if (now - _eatAt > 3f)
            {
                AIPlayerSpikeMod.Log($"COMBAT-MEASURE eat none: {_eatId} was not eaten within 3 s (in hand {(_eatHandAt >= 0f ? $"after {_eatHandAt - _eatAt:F3}s" : "never")}, walked {_eatDist:F2} tiles while holding)");
                _eatStage = 9;
            }
            return bi;
        }
        // stage 2: one second after eating — the walk right after, the health then (as EatSkill records it)
        if (_eatBackSlot >= 0) bi.slot = _eatBackSlot;
        _eatAfterDist += step;
        if (now - _eatDoneAt >= 1f)
        {
            bool foodHurts = false;
            try { foreach (var cc in AIItems.ConsumedConditions(server, _eatId, _eatVar)) if (cc.value < 0 && (cc.id == ConditionID.HealthAddition || cc.id == ConditionID.HealthAdditionPercentage || cc.id == ConditionID.HealOverTime)) foodHurts = true; } catch { }
            AIPlayerSpikeMod.Log($"COMBAT-MEASURE eat after: hp {_eatHp0}->{sense.Hp} 1 s after eating, walked {_eatAfterDist:F2} tiles in that second ({_eatAfterDist / (now - _eatDoneAt):F2} tiles/s) {WalkFlagsText()}");
            try { AIVitals.NoteAteHealth(_eatId, _eatHp0, sense.Hp, true, foodHurts, now); } catch { }   // an enemy is near (a fight): recorded as EatSkill does with an enemy near
            _eatStage = 9;
        }
        return bi;
    }

    // Shared combat-local ally-down sampler used by both general combat and boss combat.
    internal static int SampleDownedAllies(
        World server, Entity player, float3 centerPos, float allyRadius, CombatAllyDownTracker tracker, int trackId, float now)
    {
        if (tracker == null) return 0;
        if (!tracker.ShouldSample(trackId, now, 0.25f))
            return tracker.DownedCount;
        try
        {
            var rawOthers = new List<(int key, float3 pos, bool alive)>(8);
            AITeammates.CollectOtherPlayers(server, player, rawOthers);
            var allInitial = new List<(int key, bool alive)>(rawOthers.Count);
            var inRange = new List<(int key, bool alive)>(rawOthers.Count);
            float r2 = allyRadius * allyRadius;
            for (int i = 0; i < rawOthers.Count; i++)
            {
                var o = rawOthers[i];
                allInitial.Add((o.key, o.alive));
                float dx = o.pos.x - centerPos.x;
                float dz = o.pos.z - centerPos.z;
                if (dx * dx + dz * dz <= r2)
                    inRange.Add((o.key, o.alive));
            }
            return tracker.Observe(trackId, now, inRange, allInitial);
        }
        catch
        {
            return tracker.DownedCount;
        }
    }

    public override void Cleanup(World server)
    {
        _mLiveRangeDodge = false;
        _floorEsc.Reset();
        float now = Time.realtimeSinceStartup;
        _st.InstantPotionEating = false;
        _ceLockActive = false; _ceLockId = ObjectID.None;
        _bossFleeManyUntil = -999f;
        _bossFoodsCache.Clear();
        try { AbortBossHoe(server, Entity.Null, "cleanup"); } catch { }
        try { RestoreTempEatSlot(server, Entity.Null, "cleanup"); } catch { }
        try { FlushSegment(now); } catch { }
        try { FleeCleanup(server); } catch { }   // 2a-2: the running-away walk's navigator
        try { CommitFlush(now, false, "the skill ends"); } catch { }   // live-2d1a-2 결함 C: before the round line
        try { RangeFlush(now); } catch { }   // R 몸: a shot still tracked writes its end line before the round line
        try { ShotFlush(server, now); } catch { }
        try { ManyEnd(now, "skill end"); } catch { }   // ⑥r: the many body's end line before the round line
        try { GuardApproachCleanup(server, now); } catch { }
        try { SuppressFailedGuardEnd(); } catch { }
        try { BossCleanup(server, now); } catch { }
        AIBrain.CombatScriptSkillEnded(this, now);
    }
}
