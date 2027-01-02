// A guard fight's target (whom to help against, the change of target, a help that failed, the quiet with nobody) and the guard-breach approach
// executor (doors, natural walls, verified no-detour base walls) of CombatScriptSkill.
// Lines: COMBAT-SCRIPT guard join (the hook) / guard switch / guard fail / guard quiet / guard promote / guard-stop / guard-breach …
using System;
using System.Collections.Generic;
using PugTilemap;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

public sealed partial class CombatScriptSkill
{
    private enum GuardApproachPhase : byte { None = 0, Walk = 1, DigEquip = 2, DigSwing = 3, Done = 4 }

    private GuardApproachPhase _gPhase;
    private readonly AIWalkStep _gWalk = new AIWalkStep();
    private int _gWallIdx;
    private float _gApproachStartAt = -1f;
    private float _gFrameAt = -1f, _gWaited;   // the approach's last frame, and the seconds of its time that went to dodging
    private float _gDigWallStartAt = -1f;
    private float _gDigProgressAt = -1f;
    private int2 _gDigTile; private float _gDigLastAt = -1f;   // the wall the two clocks above are of, and its last frame under the pickaxe (-1: none)
    private float _gEquipAt = -1f;   // since when the pickaxe is waited for
    private int _gDigLastHp = -1;
    private int _gPickSlot = -1;
    private int _gRestoreSlot = -1;
    private bool _gTookHand;
    private bool _gRestoringWeapon;
    private float _gRestoreStartAt = -1f;
    private SwungBaseWallRecord _gSwungBaseWall;
    private float _gWalkReplanAt = -99f;

    // a plan the melee body walks by, not walked to its end yet
    private bool GuardApproachDue => _st.GuardOnly && !_st.Ranged && _guardPlan != null && _guardPlan.Kind != GuardWayKind.None && _guardPlan.Kind != GuardWayKind.Open && _gPhase != GuardApproachPhase.Done;
    // an approach under way, from its plan on, the moment between two plans of it included (the phase starts over, its clock runs on)
    private bool GuardApproachActive => _gPhase == GuardApproachPhase.Walk || _gPhase == GuardApproachPhase.DigEquip || _gPhase == GuardApproachPhase.DigSwing
        || _gPhase == GuardApproachPhase.None && _gApproachStartAt >= 0f;

    // ---- whom a guard fight is about. The enemies to help against are the joined ones (CombatScriptState.GuardFoes) that are after a mate now and
    // in my sight; the held one stays one of them for HoldOffTargetSeconds after it last was after a mate (an enemy lets its target go for a
    // moment at the end of its attack), while it lives and is in my sight. They keep the fight on (_gMateThreat: one is after a mate this very
    // frame — the mode's clock hears of nothing else), and only one of them is struck or walked to. The held enemy is always the one the
    // weapon and the approach plan are for: the take and GuardSwitch alone set it while the guard fight lasts.
    private readonly List<AICombatSense.Foe> _gHelp = new List<AICombatSense.Foe>();
    private float _gHelpAt = -99f;
    private bool _gMateThreat;
    private float _gPromotedAt = -99f;   // when the fight turned to self-defence against the held enemy (GuardFollowPromotion)
    private float _gQuietSince = -1f; private bool _gQuietAsked;

    // How the many body of a guard fight gets on against the held enemy: its health and the nearest I have been to it since the last progress, and
    // when that was.
    private const float GuardNearerTiles = 0.5f;
    private CombatEntityKey _gGainFoe = CombatEntityKey.Null; private int _gGainHp; private float _gGainNear, _gGainAt = -1f;

    // One frame of it. Progress is my damage on that enemy or half a tile nearer to it, and its first frame; a mate's damage, another enemy's and
    // hits on me are none. The no-progress clocks start over with it.
    private void GuardProgress(World server, Entity player, AICombatSense.Foe held, float now)
    {
        var key = AIBrain.EntityKey(held.E);
        bool gain = key != _gGainFoe || held.Hp < _gGainHp && DealtByMe(server, player, held, now) || held.Dist <= _gGainNear - GuardNearerTiles;
        _gGainFoe = key; _gGainHp = held.Hp;
        if (!gain) return;
        _gGainNear = held.Dist; _gGainAt = now;
        _st.RestartProgressClock(now);
    }

    // Whether the health this enemy has just lost is my doing: the game names me as the last to hit it; where it keeps no such name, a swing of
    // mine at it has just started or a shot of mine at it is still followed.
    private bool DealtByMe(World server, Entity player, AICombatSense.Foe foe, float now)
    {
        var em = server.EntityManager;
        if (em.Exists(foe.E) && em.HasComponent<LastAttackerCD>(foe.E)) return AIJumpRead.Resolve(em, em.GetComponentData<LastAttackerCD>(foe.E).Value) == player;
        return _st.LastMeleeSwingTarget == AIBrain.EntityKey(foe.E) && now - _st.LastMeleeSwingAt <= 0.45f || _shots.Exists(s => s.Target == foe.E);
    }

    // Read once a frame.
    private List<AICombatSense.Foe> GuardHelpables(World server, Entity player, AICombatSense.Reads sense, float now)
    {
        if (_gHelpAt == now) return _gHelp;
        _gHelpAt = now;
        _gHelp.Clear(); _gMateThreat = false;
        if (!_st.GuardOnly) return _gHelp;
        foreach (var f in sense.Foes)
        {
            if (f.Hp <= 0 || !_st.GuardFoes.Contains(AIBrain.EntityKey(f.E))) continue;
            bool held = f.E == AIBrain.CombatScriptHeld;
            if (AIEdge.MateThreatInView(server, player, f.E, f.Pos, out _)) { _gMateThreat = true; if (held) _st.GuardHeldOnMateAt = now; }
            else if (!held || now - _st.GuardHeldOnMateAt >= CombatScriptParams.Default.HoldOffTargetSeconds || !AIVision.CanSee(AIBody.Pos(server, player), f.Pos.xz)) continue;
            _gHelp.Add(f);
        }
        return _gHelp;
    }

    // The enemy the body fights: the held one while it is one to help against, else the nearest that a change to passes. null: none — the held
    // enemy is let go, the approach ends and the hand takes the weapon back.
    private AICombatSense.Foe GuardSettle(World server, Entity player, AICombatSense.Reads sense, float now, out bool switched)
    {
        switched = false;
        var help = GuardHelpables(server, player, sense, now);
        AICombatSense.Foe held = help.Find(f => f.E == AIBrain.CombatScriptHeld);
        while (held == null && help.Count > 0)
        {
            var next = help[0];
            foreach (var f in help) if (f.Dist < next.Dist) next = f;
            if (GuardSwitch(server, player, sense, next, now, "held-gone")) { held = next; switched = true; }
        }
        if (held != null)
        {
            _st.GuardFailFoe = CombatEntityKey.Null;
            GuardQuietEnd(now, "help e=" + held.E.Index);
            return held;
        }
        GuardLeaveHeld(server, now, "도울 적 없음");
        AIBrain.CombatScriptSetHeld(Entity.Null);
        if (_gTookHand && !_gRestoringWeapon) StartRestoreWeapon(server, player, now);
        return null;
    }

    // The held enemy is left for another or for the quiet: its approach ends, and one that is no longer to help against starts clean the next time.
    private void GuardLeaveHeld(World server, float now, string why)
    {
        StopGuardApproach(server, now, why, finalizeWall: true);
        Entity held = AIBrain.CombatScriptHeld;
        if (held != Entity.Null && !_gHelp.Exists(f => f.E == held)) AIBrain.CombatScriptGuardBreachCooldowns.ClearFoe(AIBrain.EntityKey(held));
    }

    // The one change of target of a guard fight: the approach under way ends, the new enemy passes the check, then its weapon and its plan come with
    // it and what was the last enemy's is cleared. false: it did not pass — its help failed (dropped), the held enemy stays as it was.
    private bool GuardSwitch(World server, Entity player, AICombatSense.Reads sense, AICombatSense.Foe foe, float now, string why)
    {
        GuardLeaveHeld(server, now, "표적 교체");
        if (!GuardRecheck(server, player, sense, foe, now, out var eval))
        {
            GuardDrop(server, player, AIBrain.EntityKey(foe.E), foe.Name, breach: false, "표적 교체 심사 탈락: " + eval.Why, now);
            return false;
        }
        int slotBefore = _st.WeaponSlot, from = AIBrain.CombatScriptHeld.Index;
        AIBrain.CombatScriptGuardAssign(server, player, foe.E, eval);
        if (_st.WeaponSlot != slotBefore) { _st.Wields++; _shSwapAt = now; _st.SwapAt = now; }
        _armAt = -99f; _shKeepAt = -99f;   // the weapon is looked at again on the next frame (a bag pick into the hotbar)
        if (_gTookHand) StartRestoreWeapon(server, player, now);
        _guardPlan = eval.BreachPlan;
        _gPhase = GuardApproachPhase.None;
        _gWallIdx = 0; _gDigLastAt = -1f;
        ClearFoeBoundState(now);
        _st.GuardHeldOnMateAt = now;
        _interimAt = -99f;
        if (AIBrain.EntityKey(foe.E) != _st.GuardFirst) _st.GuardMany = true;
        if (_st.GuardMany && _st.Category != CombatFightCategory.ManyRanged) AIBrain.CombatScriptWakeObserve();
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT guard switch fight=#{_st.FightN} from=e{from} to=e{foe.E.Index} {foe.Name} why={why} arm={(_st.Ranged ? "ranged" : "melee")}:slot{_st.WeaponSlot} kite={(_st.RangedKiteOnly ? 1 : 0)} plan={(_guardPlan != null ? _guardPlan.Kind.ToString() : "-")} helpable={_gHelp.Count}");
        return true;
    }

    // A joined enemy is checked again when the body turns to it: its weapon and way only, and the full entry check when one of its hits downs me
    // now. The frame's entry check, when there is one, is the answer.
    private bool GuardRecheck(World server, Entity player, AICombatSense.Reads sense, AICombatSense.Foe foe, float now, out CombatGuardEval eval)
    {
        if (AIBrain.CombatScriptGuardEvalNow(foe.E, out bool ok, out eval)) return ok;
        var facts = AICombatRules.Of(server, player, foe, sense, _st, now, AIBrain.CombatScriptSeen(foe.E.Index));
        bool oneHitDown = facts.Ok && facts.HitsICanTake <= CombatScriptParams.Default.OneHitDown;
        var reach = AIEdge.ReachOf(server, player, AIEdge.EnemyTile(server, foe.Pos), foe.Id, foe.E);
        return AICombatRules.EvaluateGuardHelp(server, player, foe.E, foe.Id, foe.Pos, foe.Dist, reach, now, AIBrain.CombatScriptRecoveryWait, out eval, recheckWhileGuarding: !oneHitDown);
    }

    // What belongs to one enemy: the bodies' memories (the way of a dodge under way), the no-progress clocks, the swings that missed, the way round,
    // the shut line and the cell sought to shoot from. The fight's counts, its clocks and the shots in the air go on.
    private void ClearFoeBoundState(float now)
    {
        _body.Reset(); _jm.Reset(); _st.CommitBody.ClearTransient(); _bodySaid = CombatBodyState.Idle;
        _jKeepSince = -1f; _jKeepClearSince = -1f; _jApproachSince = -1f; _jDryBlockedSince = -1f; _st.JumpKeepingAway = false;
        ResetFightOnClocks(now);
        _st.MeleeMissTarget = CombatEntityKey.Null; _st.MeleeMissCount = 0; _st.MeleeMissRelocated = false; _st.MeleeMissRepositioning = false; _st.MeleeMissHoldUntil = -1f;
        ClearLocalDetour();
        _shKiteShutSince = -1f; _shShutSince = -1f; _st.LineShutFor = 0f; _shSeeking = false;
    }


    // The help against this enemy failed: it alone is held off (15 s; a failed breach counts, the second one cools it down and is told upward) and
    // leaves the joined ones — it comes back by the entry check.
    private void GuardDrop(World server, Entity player, CombatEntityKey foe, string foeName, bool breach, string why, float now)
    {
        if (foe.IsNull) return;
        var P = CombatScriptParams.Default;
        if (breach)
        {
            AIBrain.CombatScriptGuardBreachCooldowns.RecordFoeFailure(foe, now, GuardBreachParams.Default, out bool shouldReport);
            if (shouldReport)
            {
                string text = $"동료 돕기 길 뚫기 2회 실패(대상 {foeName}, 사유: {why}) — 30초 쿨다운";
                AIBrain.ReportCombatUpper(server, player, text, immediate: false);
                AIPlayerSpikeMod.Log($"COMBAT-SCRIPT guard-breach foe-cooldown fight=#{_st.FightN} e={foe.Index} reported upward: '{text}'");
            }
        }
        else AIBrain.CombatScriptGuardBreachCooldowns.NoteApproachHold(foe, now, P.GuardApproachHoldSeconds);
        _st.GuardFoes.Remove(foe);
        _gHelp.RemoveAll(f => AIBrain.EntityKey(f.E) == foe);
        _st.GuardFailFoe = foe;
        if (AIBrain.EntityKey(AIBrain.CombatScriptHeld) == foe) AIBrain.CombatScriptSetHeld(Entity.Null);
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT guard fail fight=#{_st.FightN} e={foe.Index} kind={(breach ? "breach" : $"hold:{P.GuardApproachHoldSeconds:F0}s")} why='{why}' left={_gHelp.Count}");
    }

    // The help against one enemy ends here; the guard fight goes on with the next one or in the quiet. The input strikes nobody.
    private BodyInput GuardFail(World server, Entity player, AICombatSense.Reads sense, CombatEntityKey foe, string foeName, bool breach, string why, float now)
    {
        GuardHelpables(server, player, sense, now);
        StopGuardApproach(server, now, why, finalizeWall: true);
        GuardDrop(server, player, foe, foeName, breach, why, now);
        var next = GuardSettle(server, player, sense, now, out _);
        return GuardQuietInput(server, player, sense, next, now);
    }

    // A frame of a guard fight that strikes nobody and walks up to nobody: nobody to help against now (target null), the frame of a change, or the
    // wait for the many body. A passing boss comes first (the shots and the foretold attacks are weighed with it), then a shot to be walked out
    // of, then a foretold attack; meanwhile the hand eats, or takes back or holds the weapon. _st.Dodging says whether this frame dodges.
    private BodyInput GuardQuietInput(World server, Entity player, AICombatSense.Reads sense, AICombatSense.Foe target, float now)
    {
        if (target == null)
        {
            if (_gQuietSince < 0f) { _gQuietSince = now; AIPlayerSpikeMod.Log($"COMBAT-SCRIPT guard quiet fight=#{_st.FightN} start joined={_st.GuardFoes.Count} failed={_st.GuardFailFoe}"); }
            // the mode's quiet window is over: looked at now, not at the next second
            bool over = now - AICombatChoices.LastThreatAt >= AICombatMode.QuietSeconds;
            if (over && !_gQuietAsked) AIBrain.CombatScriptWakeObserve();
            _gQuietAsked = over;
        }
        _st.Stance = target == null ? "동료 돕기: 도울 적 살핌" : "동료 돕기: 표적 바꿈";
        var bi = GuardHandInput(server, player, sense, target, now, out var eat);
        _st.Dodging = false;
        if (TryPassByBossDodge(server, player, sense, eat, now, out var pass)) bi.move = pass.move;
        else if (RangeDodgeOnce(server, player, now, sense, "guard", out float2 shotMove) && !_rLast.Waits && math.lengthsq(shotMove) > 1e-6f)
        {
            NoteLiveDodgeUsed("guard", sense.Hp);
            _st.Dodging = true;
            bi.move = Walk(server, player, sense, shotMove, now, 3);
            _st.Dodging = math.lengthsq(bi.move) > 1e-6f;
        }
        else if (AIBrain.TryReadNonCombatTellSidestep(server, player, sense, now, out float2 tellMove, out _, out _, out _))
        {
            _st.Dodging = true;
            bi.move = Walk(server, player, sense, tellMove, now, 3);
            if (!RangeKeepsClear(sense, bi.move)) { bi.move = float2.zero; StopWalk(); }   // the walk as it is turned, not as it was asked for
            _st.Dodging = math.lengthsq(bi.move) > 1e-6f;
        }
        else
        {
            float2 escape = float2.zero;
            if (ApplyCombatFloorEscape(server, player, sense, target, now, _rLast.Dodging, ref escape, ref bi.primary))
                bi.move = Walk(server, player, sense, escape, now, avoidHazard: false);
            else StopWalk();
        }
        if (math.lengthsq(bi.move) > 1e-6f) bi.face = bi.move;
        return bi;
    }

    private void GuardQuietEnd(float now, string why)
    {
        if (_gQuietSince < 0f) return;
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT guard quiet fight=#{_st.FightN} end after={AIFmt.F(now - _gQuietSince, 1)}s why={why}");
        _gQuietSince = -1f;
    }

    // The hand of such a frame: the food while an eat runs, else the weapon (on its way back from the pickaxe too). No strike.
    private BodyInput GuardHandInput(World server, Entity player, AICombatSense.Reads sense, AICombatSense.Foe target, float now, out EatOut eat)
    {
        eat = EatStep(server, player, sense, target, now);
        var bi = BodyInput.Idle;
        int slot = eat.Active ? eat.Slot : _gRestoringWeapon ? _gRestoreSlot : _st.WeaponSlot;
        if (slot >= 0 && slot < 10) bi.slot = slot;
        bi.primary = false;
        bi.secondary = eat.Active && eat.Secondary;
        if (target != null) bi.face = AIBody.DirTo(sense.Me, target.Pos.xz);
        return bi;
    }


    // Runs at the top of Fight before FleeOrder / NoThreatHurt / ManyShiftSeen / GuardOnlyStep: a promotion the observation saw is followed,
    // then confirms valid-tick Interact_HeldDown writes and settles swung base walls while preserving 1-frame lag markers.
    private void GuardApproachPreCheck(World server, Entity player, AICombatSense.Reads sense, AICombatSense.Foe target, float now)
    {
        GuardFollowPromotion(server, player, now);
        if (_gSwungBaseWall != null)
        {
            AIGuardBreachAttribution.ObserveEmit(_gSwungBaseWall, AIBody.PrimaryEmitSeq, AIBody.PrimaryEmitAt);
            SettleSwungBaseWall(server, now, "precheck", forceFinalize: false);
        }
        if (!_st.GuardOnly || _st.FleeOrder || _st.BossFlee)
        {
            if (GuardApproachActive) AbortGuardApproach(server, player, now, "전투 상태 전환", restoreWeapon: !_st.FleeOrder && !_st.BossFlee);
        }
        else GuardApproachClock(now);
    }

    // The approach's 10 s run from the frame its plan is there, whatever that frame and the next ones go to.
    private void GuardApproachClock(float now)
    {
        if (_gApproachStartAt >= 0f || !GuardApproachDue) return;
        _gApproachStartAt = now; _gFrameAt = now; _gWaited = 0f;
    }

    // a door held open on the way through is never left halfway: neither a dodge nor a shot's line stops the approach then
    private bool GuardHoldsDoor => _gPhase == GuardApproachPhase.Walk && _gWalk.HoldsDoor;

    // The approach's frame in the many body. dodgeFirst: there is an attack to dodge or a shot to be walked out of now; the frame is the dodge's.
    // While I stand clear of a shot the approach goes on, but takes no step into its line until it has passed (ShotLets).
    private bool GuardApproachStep(World server, Entity player, float now, AICombatSense.Reads sense, AICombatSense.Foe target, EatOut eat, bool dodgeFirst, out BodyInput outIn)
    {
        outIn = BodyInput.Idle;
        float dt = _gFrameAt >= 0f ? Math.Max(0f, now - _gFrameAt) : 0f;
        if (dodgeFirst && !GuardHoldsDoor) return GuardApproachRestsFrame(server, player, sense, target, now, out outIn);
        if (!GuardApproachTick(server, player, now, sense, target, eat, out outIn)) return false;
        if (!dodgeFirst && GuardApproachActive && !GuardHoldsDoor && !ShotLets(server, player, sense, now, outIn.move)) { outIn.move = float2.zero; GuardApproachWaits(dt); }
        return true;
    }

    // A frame the approach does not get (a dodge, the wait for the many body): its time is counted as waited. true: the approach's 10 s are over.
    private bool GuardApproachRestsFrame(World server, Entity player, AICombatSense.Reads sense, AICombatSense.Foe target, float now, out BodyInput outIn)
    {
        outIn = BodyInput.Idle;
        float dt = _gFrameAt >= 0f ? Math.Max(0f, now - _gFrameAt) : 0f;
        _gFrameAt = now;
        if (_gApproachStartAt < 0f) return false;
        GuardApproachWaits(dt);
        return GuardApproachOverdue(server, player, sense, target, now, out outIn);
    }

    // `dt` seconds went to a dodge: they count toward the approach's 10 s, but not as the way's own (_gWaited) nor against the walk, its door or the
    // wall under the pickaxe, whose clocks move on by them.
    private void GuardApproachWaits(float dt)
    {
        _gWaited += dt;
        if (_gPhase == GuardApproachPhase.Walk) _gWalk.Waited(dt);
        else if (_gPhase == GuardApproachPhase.DigEquip) _gEquipAt += dt;
        else if (_gPhase == GuardApproachPhase.DigSwing) { _gDigWallStartAt += dt; _gDigProgressAt += dt; _gDigLastAt += dt; }
    }

    // The approach has taken its 10 s, dodges and all: the help against this enemy fails. As a failed breach only when the way took them by
    // itself; with a part of them spent dodging the enemy is held off.
    private bool GuardApproachOverdue(World server, Entity player, AICombatSense.Reads sense, AICombatSense.Foe target, float now, out BodyInput outIn)
    {
        outIn = BodyInput.Idle;
        if (_st.BaseFight)
        {
            var P = CombatScriptParams.Default;
            if (!_st.Stuck(now, P)) return false;
            bool oneSided = _st.StuckIsOneSided(now, P);
            string sw = oneSided
                ? $"진척 없음 {AIFmt.F(_st.OneSidedStuckFor(now), 0)}초(본 기지 호위 접근 일방 피격 정체)"
                : $"진척 없음 {AIFmt.F(_st.StuckFor(now), 0)}초(본 기지 호위 접근 무진척 정체)";
            FailGuardApproach(server, player, sense, target, now, sw, out outIn, breach: false);
            return true;
        }
        float limit = GuardBreachParams.Default.MaxApproachSeconds, took = now - _gApproachStartAt;
        if (_gApproachStartAt < 0f || took <= limit) return false;
        bool breach = took - _gWaited > limit;
        FailGuardApproach(server, player, sense, target, now, breach ? "동료 돕기 접근 10초 초과" : $"동료 돕기 접근 10초 초과(비킴 {AIFmt.F(_gWaited, 1)}초)", out outIn, breach);
        return true;
    }

    // Runs inside Fight and ManyFight right after EnsureEngageClock and EatStep so boss/promotion/end/eat are never bypassed.
    private bool GuardApproachTick(World server, Entity player, float now, AICombatSense.Reads sense, AICombatSense.Foe target, EatOut eat, out BodyInput outIn)
    {
        outIn = BodyInput.Idle;
        var em = server.EntityManager;
        var GP = GuardBreachParams.Default;
        if (_gPhase == GuardApproachPhase.Walk && _gWalk.Searching && _gApproachStartAt >= 0f) _gApproachStartAt += Math.Max(0f, now - _gFrameAt);   // the way still being searched is no time of the approach
        _gFrameAt = now;

        if (_gRestoringWeapon)
        {
            if (_gRestoreSlot < 0 || _gRestoreSlot >= 10
                || AIBody.HeldHotbarSlot(em, player) == _gRestoreSlot
                || (_st.BareHand ? !AICombatArms.IsBareHandSlot(server, player, _gRestoreSlot) : !HasUsableSlotItem(em, player, _gRestoreSlot))
                || now - _gRestoreStartAt >= 0.3f)
            {
                _gRestoringWeapon = false;
                _gTookHand = false;
            }
            else
            {
                outIn.slot = eat.Active ? eat.Slot : _gRestoreSlot;
                outIn.primary = false;
                outIn.secondary = eat.Active && eat.Secondary;
                if (target != null) outIn.face = AIBody.DirTo(sense.Me, target.Pos.xz);
                return true;
            }
        }

        if (!GuardApproachDue) return false;
        GuardApproachClock(now);

        if (_gPhase == GuardApproachPhase.None)
        {
            _gWallIdx = 0; _gDigLastAt = -1f;
            _gWalkReplanAt = now;
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT guard-breach plan fight=#{_st.FightN} e={(target != null ? target.E.Index : -1)} kind={_guardPlan.Kind} est={AIFmt.F(_guardPlan.EstimatedSeconds, 1)}s walls={_guardPlan.Walls.Count} firstDoor={(_guardPlan.FirstDoor.HasValue ? $"({_guardPlan.FirstDoor.Value.x},{_guardPlan.FirstDoor.Value.y})" : "-")}");
            if (_guardPlan.Walls.Count > 0)
            {
                var w0 = _guardPlan.Walls[0];
                StartGuardWalk(server, player, new int2(w0.StandX, w0.StandY), 0.8f, now, w0.DoorBefore);
            }
            else
            {
                int2 goal = target != null ? AIEdge.EnemyTile(server, target.Pos) : new int2(_guardPlan.GoalStand.x, _guardPlan.GoalStand.y);
                StartGuardWalk(server, player, goal, 1.6f, now, _guardPlan.DoorAfterLastWall ?? _guardPlan.FirstDoor);
            }
            _gPhase = GuardApproachPhase.Walk;
            _st.Stance = "동료 돕기: 접근";
        }

        if (GuardApproachOverdue(server, player, sense, target, now, out outIn)) return true;

        if (_gPhase == GuardApproachPhase.Walk)
            return GuardApproachWalkStep(server, player, now, sense, target, eat, GP, out outIn);

        if (_gPhase == GuardApproachPhase.DigEquip)
            return GuardApproachDigEquip(server, player, now, sense, target, eat, out outIn);

        if (_gPhase == GuardApproachPhase.DigSwing)
            return GuardApproachDigSwing(server, player, now, sense, target, eat, GP, out outIn);

        return false;
    }

    private void CompleteGuardApproach(AICombatSense.Foe target)
    {
        _gPhase = GuardApproachPhase.Done;
        _gApproachStartAt = -1f;
        _guardPlan = null;
        AIBrain.CombatScriptClearGuardPlan();
        if (target != null) AIBrain.CombatScriptGuardBreachCooldowns.ClearFoe(AIBrain.EntityKey(target.E));
    }

    private void StartGuardWalk(World server, Entity player, int2 dest, float tol, float now, (int x, int y)? segmentDoor)
    {
        var blocked = AIBrain.CombatScriptGuardBreachCooldowns.ActiveDoors(now);
        var blockedInt2 = blocked.Count > 0 ? new List<int2>(blocked.Count) : null;
        if (blockedInt2 != null)
            for (int i = 0; i < blocked.Count; i++) blockedInt2.Add(new int2(blocked[i].x, blocked[i].y));

        int2? mustPass = segmentDoor.HasValue ? new int2(segmentDoor.Value.x, segmentDoor.Value.y) : (int2?)null;
        _gWalk.ConfigureDoorOptions(
            skipCloseForTile: t => AIGuardBreach.ShouldSkipDoorClose(AIEdge.IsBaseDoor(t)),
            failOnUnopenedDoor: true,
            blockedDoors: blockedInt2,
            mustPassDoor: mustPass);
        _gWalk.Start(server, player, dest, tol, now);
    }

    private bool GuardApproachWalkStep(World server, Entity player, float now, AICombatSense.Reads sense, AICombatSense.Foe target, EatOut eat, GuardBreachParams GP, out BodyInput outIn)
    {
        outIn = BodyInput.Idle;
        bool hasWallsLeft = _gWallIdx < _guardPlan.Walls.Count;
        bool waitingRequiredDoor = !hasWallsLeft && (_guardPlan.DoorAfterLastWall.HasValue || (_guardPlan.Walls.Count == 0 && _guardPlan.FirstDoor.HasValue));
        if (!hasWallsLeft && !waitingRequiredDoor && target != null && !target.Blocked && target.Dist <= 2.2f && !_gWalk.HoldsDoor)
        {
            _gWalk.Stop();
            CompleteGuardApproach(target);
            return false;
        }
        if (!hasWallsLeft && target != null && now - _gWalkReplanAt >= 0.5f && !_gWalk.HoldsDoor)
        {
            _gWalkReplanAt = now;
            int2 foeTile = AIEdge.EnemyTile(server, target.Pos);
            if (math.cmax(math.abs(foeTile - _gWalk.Target)) >= 2)
                _gWalk.Retarget(server, foeTile, now);
        }

        var ws = _gWalk.Step(server, player, now, out outIn);
        if (ws == WalkStatus.Moving)
        {
            if (eat.Active)
            {
                outIn.slot = eat.Slot;
                outIn.secondary = eat.Secondary;
                outIn.primary = false;
                outIn.usePress = 0;
            }
            else if (outIn.slot < 0 && _st.MeleeSlot >= 0 && _st.MeleeSlot < 10)
            {
                outIn.slot = _st.MeleeSlot;
            }
            return true;
        }

        if (ws == WalkStatus.Arrived)
        {
            if (hasWallsLeft)
            {
                _gPhase = GuardApproachPhase.DigEquip;
                _gEquipAt = now;
                _st.Stance = "동료 돕기: 벽 파기";
                return GuardApproachDigEquip(server, player, now, sense, target, eat, out outIn);
            }
            CompleteGuardApproach(target);
            return false;
        }

        // Walk Failed or Timeout
        if (_gWalk.FailedDoorTile.HasValue)
        {
            var dt = _gWalk.FailedDoorTile.Value;
            AIBrain.CombatScriptGuardBreachCooldowns.MarkDoor((dt.x, dt.y), now, GP);
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT guard-breach door-failed fight=#{_st.FightN} door=({dt.x},{dt.y}) reason='{_gWalk.FailReason}'");
            if (TryReplanGuardApproach(server, player, target, now, "문 미개방/실패", out bool handedToOpen))
                return ReplanOutput(sense, target, eat, handedToOpen, out outIn);
            FailGuardApproach(server, player, sense, target, now, "동료 돕기 문 미개방: " + _gWalk.FailReason, out outIn);
            return true;
        }

        FailGuardApproach(server, player, sense, target, now, "동료 돕기 경로 실패: " + _gWalk.FailReason, out outIn);
        return true;
    }

    private const float EquipTimeout = 1.5f;

    private bool GuardApproachDigEquip(World server, Entity player, float now, AICombatSense.Reads sense, AICombatSense.Foe target, EatOut eat, out BodyInput outIn)
    {
        outIn = BodyInput.Idle;
        if (_gWallIdx >= _guardPlan.Walls.Count)
        {
            CompleteGuardApproach(target);
            return false;
        }
        var wall = _guardPlan.Walls[_gWallIdx];
        float2 axisFace = math.normalizesafe(new float2(wall.X - wall.StandX, wall.Y - wall.StandY));
        if (eat.Active)
        {
            _gEquipAt = now;
            outIn.slot = eat.Slot;
            outIn.secondary = eat.Secondary;
            outIn.primary = false;
            outIn.usePress = 0;
            outIn.face = axisFace;
            return true;
        }

        var em = server.EntityManager;
        if (!AICombatArms.PeekPick(server, player, _st.MeleeSlot, _st.RangedSlot, out int pickSlot, out _))
        {
            FailGuardApproach(server, player, sense, target, now, "단일 칸 채굴 도구 없음", out outIn);
            return true;
        }
        if (pickSlot >= 10)
        {
            int moved = AICombatArms.ToHotbar(server, player, pickSlot, _st.MeleeSlot, -1, out _, _st.RangedSlot);
            if (moved < 0)
            {
                FailGuardApproach(server, player, sense, target, now, "곡괭이 핫바 빈칸 없음", out outIn);
                return true;
            }
            pickSlot = moved;
        }
        _gPickSlot = pickSlot;
        _gTookHand = true;

        if (!IsEquippedSingleTileBreachTool(em, player, _gPickSlot))
        {
            if (now - _gEquipAt > EquipTimeout)
            {
                FailGuardApproach(server, player, sense, target, now, "곡괭이 장착 시간 초과", out outIn);
                return true;
            }
            outIn.slot = _gPickSlot;
            outIn.primary = false;
            outIn.secondary = false;
            outIn.face = axisFace;
            outIn.aim = true;
            return true;
        }

        // Wait within EquipTimeout for the server Mining condition effect to reflect the newly equipped pickaxe.
        var tr = new AITileReader(server);
        tr.Read(new int2(wall.X, wall.Y), out var cell);
        if (cell.HasWall
            && cell.Wall.tileset == wall.Tileset
            && AIWallData.TryGet(server, cell.Wall.tileset, out _, out int red, out ObjectID curObj)
            && (int)curObj == wall.WallObjId
            && AIWallData.EstimateMiningDamage(server, player, out _) <= red)
        {
            if (now - _gEquipAt > EquipTimeout)
            {
                AIBrain.CombatScriptGuardBreachCooldowns.MarkWall((wall.X, wall.Y), now, GuardBreachParams.Default);
                if (TryReplanGuardApproach(server, player, target, now, "채굴력 반영 시간 초과", out bool handedToOpen))
                    return ReplanOutput(sense, target, eat, handedToOpen, out outIn);
                FailGuardApproach(server, player, sense, target, now, "채굴력 반영 시간 초과", out outIn);
                return true;
            }
            outIn.slot = _gPickSlot;
            outIn.primary = false;
            outIn.secondary = false;
            outIn.face = axisFace;
            outIn.aim = true;
            return true;
        }

        // back at the wall I was digging (a dodge, a meal or a push took the pickaxe or me away): its clocks go on from where they stood
        var tile = new int2(wall.X, wall.Y);
        if (_gDigLastAt >= 0f && _gDigTile.Equals(tile)) { _gDigWallStartAt += now - _gDigLastAt; _gDigProgressAt += now - _gDigLastAt; }
        else { _gDigTile = tile; _gDigWallStartAt = now; _gDigProgressAt = now; _gDigLastHp = -1; }
        _gDigLastAt = now;
        _gPhase = GuardApproachPhase.DigSwing;
        return GuardApproachDigSwing(server, player, now, sense, target, eat, GuardBreachParams.Default, out outIn);
    }

    private bool GuardApproachDigSwing(World server, Entity player, float now, AICombatSense.Reads sense, AICombatSense.Foe target, EatOut eat, GuardBreachParams GP, out BodyInput outIn)
    {
        outIn = BodyInput.Idle;
        if (_gWallIdx >= _guardPlan.Walls.Count)
        {
            CompleteGuardApproach(target);
            return false;
        }
        var em = server.EntityManager;
        var wall = _guardPlan.Walls[_gWallIdx];
        var wallTile = new int2(wall.X, wall.Y);
        float2 axisFace = math.normalizesafe(new float2(wall.X - wall.StandX, wall.Y - wall.StandY));

        // Preserve eating frames before checking held pickaxe or dig timeouts so eating never triggers wall failure.
        if (eat.Active)
        {
            _gDigProgressAt = now;
            _gDigWallStartAt = now;
            _gDigLastAt = now;
            outIn.slot = eat.Slot;
            outIn.secondary = eat.Secondary;
            outIn.primary = false;
            outIn.usePress = 0;
            outIn.face = axisFace;
            return true;
        }

        var tr = new AITileReader(server);
        tr.Read(wallTile, out var cell);

        // Wall already broken -> settle attribution and advance.
        if (!cell.HasWall)
        {
            if (_gSwungBaseWall != null)
            {
                AIGuardBreachAttribution.ObserveEmit(_gSwungBaseWall, AIBody.PrimaryEmitSeq, AIBody.PrimaryEmitAt);
                SettleSwungBaseWall(server, now, "wall-broken", forceFinalize: false);
            }
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT guard-breach dig done fight=#{_st.FightN} tile=({wall.X},{wall.Y}) base={(wall.IsBaseWall ? 1 : 0)} totalBase={_st.GuardBaseWallsDug}");
            _gWallIdx++;
            if (_gWallIdx < _guardPlan.Walls.Count)
            {
                var nextW = _guardPlan.Walls[_gWallIdx];
                StartGuardWalk(server, player, new int2(nextW.StandX, nextW.StandY), 0.8f, now, nextW.DoorBefore);
                _gPhase = GuardApproachPhase.Walk;
                outIn.slot = _gPickSlot;
                return true;
            }
            StartRestoreWeapon(server, player, now);
            int2 goal = target != null ? AIEdge.EnemyTile(server, target.Pos) : new int2(_guardPlan.GoalStand.x, _guardPlan.GoalStand.y);
            bool needAfterDoor = _guardPlan.DoorAfterLastWall.HasValue;
            if (!needAfterDoor && target != null && !target.Blocked && target.Dist <= 2.2f)
            {
                CompleteGuardApproach(target);
            }
            else
            {
                StartGuardWalk(server, player, goal, 1.6f, now, _guardPlan.DoorAfterLastWall);
                _gPhase = GuardApproachPhase.Walk;
            }
            outIn.slot = _gRestoreSlot >= 0 ? _gRestoreSlot : _st.MeleeSlot;
            outIn.primary = false;
            return true;
        }

        // If the server is not currently holding our verified pickaxe (e.g. right after eating), return to DigEquip.
        if (!IsEquippedSingleTileBreachTool(em, player, _gPickSlot))
        {
            _gPhase = GuardApproachPhase.DigEquip;
            _gEquipAt = now;
            return GuardApproachDigEquip(server, player, now, sense, target, eat, out outIn);
        }

        // Per-wall progress and cap timeouts.
        _gDigLastAt = now;
        int curHp = AIWallData.TileEntityHealth(server, wallTile);
        if (_gDigLastHp < 0 || (curHp >= 0 && curHp < _gDigLastHp))
        {
            _gDigLastHp = curHp;
            _gDigProgressAt = now;
        }
        if (now - _gDigWallStartAt > GP.MaxSingleWallSwingSeconds || now - _gDigProgressAt > GP.DigNoProgressSeconds)
        {
            AIBrain.CombatScriptGuardBreachCooldowns.MarkWall((wall.X, wall.Y), now, GP);
            if (TryReplanGuardApproach(server, player, target, now, "벽 채굴 진척 없음", out bool handedToOpen))
                return ReplanOutput(sense, target, eat, handedToOpen, out outIn);
            FailGuardApproach(server, player, sense, target, now, "벽 채굴 진척 없음/초과", out outIn);
            return true;
        }

        // Distance check: return to stand tile if pushed back beyond 1.9 tiles.
        if (math.distance(sense.Me.xz, new float2(wall.X, wall.Y)) > 1.9f)
        {
            StartGuardWalk(server, player, new int2(wall.StandX, wall.StandY), 0.8f, now, null);
            _gPhase = GuardApproachPhase.Walk;
            return true;
        }

        // Verify both input and server orientations land strictly on the planned wall tile before swinging.
        float2 serverFace = axisFace;
        if (em.Exists(player) && em.HasComponent<AnimationOrientationCD>(player))
        {
            Vector3 sf = em.GetComponentData<AnimationOrientationCD>(player).facingDirection.vec3;
            serverFace = new float2(sf.x, sf.z);
        }
        if (!AIGuardBreach.SwingHitsTargetTile(sense.Me.x, sense.Me.z, axisFace.x, axisFace.y, serverFace.x, serverFace.y, wall.X, wall.Y))
        {
            bool posOk = AIGuardBreach.SwingHitsTargetTile(sense.Me.x, sense.Me.z, axisFace.x, axisFace.y, axisFace.x, axisFace.y, wall.X, wall.Y);
            outIn.move = posOk ? float2.zero : AIBody.DirTo(sense.Me, new float2(wall.StandX, wall.StandY));
            outIn.face = axisFace;
            outIn.slot = _gPickSlot;
            outIn.aim = true;
            outIn.primary = false;
            return true;
        }

        // 7-point pre-swing recheck right before emitting primary=true.
        if (!AIWallData.TryGet(server, cell.Wall.tileset, out _, out int red, out ObjectID curObj)
            || (int)curObj != wall.WallObjId
            || cell.Wall.tileset != wall.Tileset)
        {
            if (TryReplanGuardApproach(server, player, target, now, "벽 구성 변경", out bool handedToOpen))
                return ReplanOutput(sense, target, eat, handedToOpen, out outIn);
            FailGuardApproach(server, player, sense, target, now, "벽 구성 변경으로 재계획 실패", out outIn);
            return true;
        }

        var ef = AIEdge.WallFact(wallTile);
        var pf = AIWayLayer.ClassifyWall(server, player)(wallTile, curObj);
        bool isBaseNow = ef.Protected || pf.IsPlaced;
        if (!wall.IsBaseWall && isBaseNow)
        {
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT guard-breach grade-upgrade fight=#{_st.FightN} tile=({wall.X},{wall.Y}) -> re-authorizing as BaseWall");
            if (TryReplanGuardApproach(server, player, target, now, "기지 벽 등급 승격 재허가", out bool handedToOpen))
                return ReplanOutput(sense, target, eat, handedToOpen, out outIn);
            FailGuardApproach(server, player, sense, target, now, "기지 벽 등급 승격 재허가 거부", out outIn);
            return true;
        }

        if (wall.IsBaseWall)
        {
            if (_st.GuardBaseWallsDug + _st.GuardBaseWallsReserved >= GP.MaxBaseWallsPerFight
                || !AIDigFillDebtBook.CanWriteFor(AIPlayerSpikeMod.WorldIdNow))
            {
                FailGuardApproach(server, player, sense, target, now, "기지 벽 예산 초과 또는 영속 저장 불가", out outIn);
                return true;
            }
        }

        int liveMiningDmg = AIWallData.EstimateMiningDamage(server, player, out _);
        if (cell.HasImmune
            || AIWallData.IsExplosive(server, curObj)
            || ef.IsDoorSide
            || IsAnyLiveDoorSideAtTile(server, wallTile, sense.Me)
            || liveMiningDmg <= red)
        {
            AIBrain.CombatScriptGuardBreachCooldowns.MarkWall((wall.X, wall.Y), now, GP);
            if (TryReplanGuardApproach(server, player, target, now, "채굴 직전 안전 재검사 차단", out bool handedToOpen))
                return ReplanOutput(sense, target, eat, handedToOpen, out outIn);
            FailGuardApproach(server, player, sense, target, now, "채굴 직전 안전 재검사 차단", out outIn);
            return true;
        }

        outIn.face = axisFace;
        outIn.aim = true;
        outIn.slot = _gPickSlot;
        outIn.primary = true;
        _gTookHand = true;
        if (wall.IsBaseWall)
        {
            string worldNow = AIPlayerSpikeMod.WorldIdNow;
            if (!string.IsNullOrEmpty(worldNow))
            {
                if (_gSwungBaseWall == null || _gSwungBaseWall.Settled || _gSwungBaseWall.X != wall.X || _gSwungBaseWall.Y != wall.Y)
                {
                    _gSwungBaseWall = new SwungBaseWallRecord
                    {
                        WorldId = worldNow,
                        Who = AIAgent.Cur?.Id ?? "",
                        FightN = _st.FightN,
                        X = wall.X,
                        Y = wall.Y,
                        WallObjId = wall.WallObjId,
                        Tileset = wall.Tileset,
                    };
                }
                AIGuardBreachAttribution.ArmSend(_gSwungBaseWall, AIBody.PrimaryEmitSeq, AIMotion.SwingSeq);
            }
        }
        return true;
    }

    private static bool HasUsableSlotItem(EntityManager em, Entity player, int slot)
    {
        if (!em.Exists(player) || !em.HasBuffer<ContainedObjectsBuffer>(player)) return false;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        if (slot < 0 || slot >= buf.Length) return false;
        var it = buf[slot];
        return it.objectID != ObjectID.None && !PlayerController.ItemIsBroken(it.objectData);
    }

    // Matches slot item AND actual EquippedObjectCD identity/variation before allowing a single-tile mining swing.
    private static bool IsEquippedSingleTileBreachTool(EntityManager em, Entity player, int slot)
    {
        if (slot < 0 || slot >= 10 || !em.Exists(player) || !em.HasBuffer<ContainedObjectsBuffer>(player)) return false;
        if (!em.HasComponent<EquippedObjectCD>(player)) return false;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        if (slot >= buf.Length) return false;
        var it = buf[slot];
        if (it.objectID == ObjectID.None || PlayerController.ItemIsBroken(it.objectData)) return false;
        var eq = em.GetComponentData<EquippedObjectCD>(player);
        if (eq.equippedSlotIndex != slot) return false;
        if (eq.containedObject.objectID != it.objectID || eq.containedObject.variation != it.variation) return false;
        var info = PugDatabase.GetObjectInfo(it.objectID, it.variation);
        if (info == null) return false;
        return AIGuardBreach.CanUseToolForBreach(info.objectType.ToString(), it.objectID.ToString());
    }

    // Directly queries all 4 orthogonal neighbors for any live door whose support axis includes wallTile (covers beyond radius 12).
    private static bool IsAnyLiveDoorSideAtTile(World server, int2 wallTile, float3 me)
    {
        int2[] n4 =
        {
            wallTile + new int2(1, 0),
            wallTile + new int2(-1, 0),
            wallTile + new int2(0, 1),
            wallTile + new int2(0, -1),
        };
        for (int i = 0; i < 4; i++)
        {
            var dv = AIEdge.DoorAt(server, n4[i], me);
            if (dv == null) continue;
            bool ew = !AIDoorPass.PassageEastWest(dv.kind, dv.variation);
            if (AIBaseEdgeCore.IsDoorSide((wallTile.x, wallTile.y), (n4[i].x, n4[i].y), ew)) return true;
        }
        return false;
    }

    private bool ReplanOutput(AICombatSense.Reads sense, AICombatSense.Foe target, EatOut eat, bool handedToOpen, out BodyInput outIn)
    {
        outIn = BodyInput.Idle;
        if (!handedToOpen) return true;
        if (_gRestoringWeapon)
        {
            outIn.slot = eat.Active ? eat.Slot : _gRestoreSlot;
            outIn.primary = false;
            outIn.secondary = eat.Active && eat.Secondary;
            if (target != null) outIn.face = AIBody.DirTo(sense.Me, target.Pos.xz);
            return true;
        }
        return false;
    }

    private bool TryReplanGuardApproach(World server, Entity player, AICombatSense.Foe target, float now, string why, out bool handedToOpen)
    {
        handedToOpen = false;
        if (target == null || (!_st.BaseFight && AIWayLayer.Memory.InRespawnGrace(now))) return false;
        var reach = AIEdge.ReachOf(server, player, AIEdge.EnemyTile(server, target.Pos), target.Id, target.E);
        if (!AICombatRules.EvaluateGuardHelp(server, player, target.E, target.Id, target.Pos, target.Dist, reach, now, AIBrain.CombatScriptRecoveryWait, out var ev, recheckWhileGuarding: true))
            return false;
        if (ev.UseRanged) return false;
        if (ev.BreachPlan == null || ev.BreachPlan.Kind == GuardWayKind.Open)
        {
            _gWalk.Stop();
            AIBody.ReleaseSuppressOwnDoorTrack();
            if (_gTookHand) StartRestoreWeapon(server, player, now);
            CompleteGuardApproach(target);
            handedToOpen = true;
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT guard-breach replan fight=#{_st.FightN} why='{why}' next=Open -> handoff to Fight body");
            return true;
        }
        if (ev.BreachPlan.Kind == GuardWayKind.None)
            return false;
        _gWalk.Stop();
        _guardPlan = ev.BreachPlan;
        _guardPlan.Foe = AIBrain.EntityKey(target.E);
        _gPhase = GuardApproachPhase.None;
        _gWallIdx = 0; _gDigLastAt = -1f;
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT guard-breach replan fight=#{_st.FightN} why='{why}' next={_guardPlan.Kind} walls={_guardPlan.Walls.Count}");
        return true;
    }

    private void StartRestoreWeapon(World server, Entity player, float now)
    {
        if (!_gTookHand) return;
        int targetSlot = _st.WeaponSlot;
        if (targetSlot >= 0 && targetSlot < 10 && AIBody.HeldHotbarSlot(server.EntityManager, player) != targetSlot)
        {
            _gRestoreSlot = targetSlot;
            _gRestoringWeapon = true;
            _gRestoreStartAt = now;
        }
        else
        {
            _gTookHand = false;
            _gRestoringWeapon = false;
        }
    }

    // Ends the approach under way (or the search for its next plan): a swung base wall is settled — with finalizeWall settled or handed to the
    // pending book now —, the door track let go, the plan dropped. That the pickaxe is in the hand stays known (_gTookHand) for the weapon's return.
    private void StopGuardApproach(World server, float now, string why, bool finalizeWall)
    {
        if (_gSwungBaseWall != null)
        {
            AIGuardBreachAttribution.ObserveEmit(_gSwungBaseWall, AIBody.PrimaryEmitSeq, AIBody.PrimaryEmitAt);
            SettleSwungBaseWall(server, now, "abort:" + why, forceFinalize: finalizeWall);
        }
        if (GuardApproachActive)
        {
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT guard-breach abort fight=#{_st.FightN} phase={_gPhase} why='{why}'");
            _gWalk.Stop();
            AIBody.ReleaseSuppressOwnDoorTrack();
            _gPhase = GuardApproachPhase.Done;
        }
        _gApproachStartAt = -1f;
        _guardPlan = null;
        AIBrain.CombatScriptClearGuardPlan();
    }

    private void AbortGuardApproach(World server, Entity player, float now, string why, bool restoreWeapon)
    {
        StopGuardApproach(server, now, why, finalizeWall: !restoreWeapon);
        if (restoreWeapon && _gTookHand) StartRestoreWeapon(server, player, now);
        else _gTookHand = false;
    }

    // The breach approach itself failed: the enemy its plan goes to is the one that failed. breach false: it is no fault of the way.
    private void FailGuardApproach(World server, Entity player, AICombatSense.Reads sense, AICombatSense.Foe target, float now, string why, out BodyInput failOut, bool breach = true)
    {
        var foe = _guardPlan != null && !_guardPlan.Foe.IsNull ? _guardPlan.Foe : AIBrain.EntityKey(target != null ? target.E : AIBrain.CombatScriptHeld);
        string foeName = target != null && AIBrain.EntityKey(target.E) == foe ? target.Name : "적";
        failOut = GuardFail(server, player, sense, foe, foeName, breach, why, now);
    }

    private void SettleSwungBaseWall(World server, float now, string exitWhy, bool forceFinalize)
    {
        var w = _gSwungBaseWall;
        if (w == null || w.Settled) { _gSwungBaseWall = null; return; }
        string worldNow = AIPlayerSpikeMod.WorldIdNow;
        bool loaded = false, hasWall = true;
        if (!string.IsNullOrEmpty(worldNow) && string.Equals(worldNow, w.WorldId, StringComparison.Ordinal) && server != null && server.IsCreated)
            AIWallData.TryReadLoadedWall(server, new int2(w.X, w.Y), out loaded, out hasWall, out _);

        int swingSeq = AIMotion.SwingSeq;
        var outcome = AIGuardBreachAttribution.Evaluate(w, worldNow, swingSeq, now, forceFinalize, loaded, hasWall);
        if (outcome == BaseWallSettleOutcome.KeepWaiting) return;

        if (outcome == BaseWallSettleOutcome.RecordDebt)
        {
            AIDigFillDebtBook.EnsureWorld(w.WorldId, now);
            DigFillDebt.Of(w.Who).Add(w.X, w.Y, w.WallObjId, 0, "guard-breach", DigFillWhyKind.Other, "동료 돕기 기지 벽 돌파", placed: true);
            AIEdge.NoteSharedEscape(new int2(w.X, w.Y), w.Who, refilled: false, detail: "guard-breach");
            AIBrain.InvalidateDebtReady();
            _st.GuardBaseWallsDug++;
            w.Settled = true;
            _gSwungBaseWall = null;
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT guard-breach base-debt settled ({exitWhy}) fight=#{_st.FightN} tile=({w.X},{w.Y}) wall={(ObjectID)w.WallObjId} totalBase={_st.GuardBaseWallsDug}");
            return;
        }

        if (outcome == BaseWallSettleOutcome.EnqueuePending || outcome == BaseWallSettleOutcome.EnqueuePendingAwaitSwing)
        {
            bool awaitSwing = outcome == BaseWallSettleOutcome.EnqueuePendingAwaitSwing;
            if (PendingBaseWallBook.Enqueue(w.WorldId, w.Who, w.FightN, w.X, w.Y, w.WallObjId, now, awaitSwing, w.SwingSeqBefore, w.ClaimWindowUntil))
                _st.GuardBaseWallsReserved++;
            _gSwungBaseWall = null;
            return;
        }

        // ClearNoDebt
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT guard-breach base-debt skipped ({exitWhy}) fight=#{_st.FightN} tile=({w.X},{w.Y}) sent={w.PrimaryTicksSent} swingSeq={swingSeq}>{w.SwingSeqBefore} win={now <= w.ClaimWindowUntil}");
        _gSwungBaseWall = null;
    }

    private void GuardApproachCleanup(World server, float now)
    {
        GuardQuietEnd(now, "skill-end");
        if (_gSwungBaseWall != null)
        {
            AIGuardBreachAttribution.ObserveEmit(_gSwungBaseWall, AIBody.PrimaryEmitSeq, AIBody.PrimaryEmitAt);
            SettleSwungBaseWall(server, now, "cleanup", forceFinalize: true);
        }
        _gWalk.Stop();
        AIBody.ReleaseSuppressOwnDoorTrack();
    }
}
