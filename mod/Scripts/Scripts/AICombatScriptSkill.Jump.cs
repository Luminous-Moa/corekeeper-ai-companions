// CombatScriptSkill — 전투 전종 P2 (2026-11-22): the jump body's wiring (전투 전종 설계 개정 2, 3.3 J · 3.8; design-2d.md 5).
// The body is Core/AICombatJump.cs (a pure step); here the reads into it — the jumper's phase, wind-up rest and landing centre
// (S/AIJumpRead.cs through the sense), the walk map with its slow cells, my walk × my slow conditions (AICombatSense MySlow) —
// the walk, the hand and the lines.
//   - Fight (S/AICombatScriptSkill.cs) branches here when the target is the jump body's kind (JumpKind: the only attack a jump,
//     no boss). The doors, the weapon, the escape rows (1대 이탈) and the eat before the body are the fighting body's own.
//   - The flight (AICombatScriptSkill.Flee.cs) asks the same step in DodgeOnly mode (JumpDodge): the landing is dodged on the way.
//   - The hold (the health flight's rest, no melee weapon, the flight tried again) is NoStrike.
// Lines: COMBAT-SCRIPT jump state / jump go (the air's first frame: the pick) / jump end (the landing: centre distance, hit) /
// slow cell (my measured walk on a slow cell).
using System;
using Unity.Entities;
using Unity.Mathematics;

public sealed partial class CombatScriptSkill
{
    private readonly CombatJumpMemory _jm = new CombatJumpMemory();
    private readonly CombatJumpMemory _jmFlee = new CombatJumpMemory();
    private CombatJumpState _jSaid = CombatJumpState.Idle; private bool _jStarted; private float _jHitWatchUntil = -1f; private bool _jHitCounted;
    private float _jSlowAt = -1f; private float3 _jSlowFrom; private int _jSlowLines;
    private float _jKeepSince = -1f, _jLineAt = -99f; private int _jLinesHeld;   // 검수 1 B2: the keep-away's start; S5: the state line's last time, lines held back
    private float _jApproachSince = -1f; private int _jSoftRefusedFails = -1;
    private float _jDryBlockedSince = -1f; private float _jKeepClearSince = -1f;
    private bool _jDryNoRanged;

    // the target is a kind the jump body takes (P2: its only attack is a jump — 3000, 3008, 3021, 3022, 3026, 3027, 6839)
    internal static bool JumpKind(AICombatSense.Foe f)
        => f != null && f.Kind != null && f.Kind.Known && AICombatKind.JumpKind(f.Kind.Jump, f.Kind.Melee, f.Kind.Range, f.Kind.Charge, f.Kind.Touch, f.Kind.Boss, f.Kind.OtherAttacks)
           && AICombatKind.JumpTellOk(f.Kind.JumpP != null ? f.Kind.JumpP.Tell : 0f);   // 검수 1 I1: not Electro-Pest before it is measured
    private static JumpProfile JumpOf(AICombatSense.Foe f) => f != null && f.Kind != null && f.Kind.JumpP != null ? f.Kind.JumpP : JumpProfile.Red;

    private CombatJumpIn JumpIn(World server, Entity player, float now, AICombatSense.Reads sense, AICombatSense.Foe target, bool handReady, float swingLeft, bool noStrike, bool dodgeOnly, bool allowSoftTrade = false, bool safeRetreat = false, float swingReachOverride = 0f)
        => new CombatJumpIn
        {
            Now = now, Me = new V2(sense.Me.x, sense.Me.z), Foe = new V2(target.Pos.x, target.Pos.z), HasTarget = true,
            Phase = target.JumpPhase, WindupLeft = target.JumpLeft, HasLand = target.JumpHasLand && now - target.JumpAirAt < 2f, Land = new V2(target.JumpLand.x, target.JumpLand.y),
            Walk = CombatScriptParams.Default.Walk * sense.MySlow, Ground = GroundNow(server, player, sense, now),
            HandReady = handReady, SwingLeft = swingLeft, NoStrike = noStrike, DodgeOnly = dodgeOnly, AllowSoftTrade = allowSoftTrade, SafeRetreat = safeRetreat,
            SwingReachOverride = swingReachOverride,
        };

    private BodyInput JumpFight(World server, Entity player, float now, AICombatSense.Reads sense, AICombatSense.Foe target, EatOut eat, bool handReady, float swingLeft, bool hurt, bool safeCombat = false)
    {
        var P = CombatScriptParams.Default;
        var J = JumpOf(target);
        if (!_jStarted)
        {
            _jStarted = true; _jDryNoRanged = false; _jDryBlockedSince = -1f; _st.Stance = "싸움: 점프 몸";
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT program fight=#{_st.FightN} body=jump kind={target.Id} e={target.E.Index} weapon=slot{_st.MeleeSlot} hp={sense.Hp} walk={P.Walk * sense.MySlow:F2} (slow me {sense.MySlow:F2}) {J.Text()} canClear={(J.CanClear(P.Walk * sense.MySlow) ? 1 : 0)} keepOut={J.KeepOut:F2}");
        }
        bool singleThreat = Math.Max(_st.Mine, _st.Threats) <= 1;
        if (_st.JumpSoftTradeActive)
        {
            string endWhy = hurt ? "hurt" : _st.GuardOnly ? "guard" : _st.JumpDealtFirstStrike ? "hit" : !singleThreat ? "multiThreat" : sense.MySlow <= 0.05f ? "zeroSpeed" : sense.DotUncertain ? "dotUncertain" : null;
            if (endWhy == null)
            {
                var curFacts = AICombatRules.Of(server, player, target, sense, _st, now);
                if (!curFacts.Ok || !AICombatJump.CanAllowSoftTrade(false, false, singleThreat, sense.DotUncertain, sense.Hp, curFacts.MyMaxHp, sense.DotNow, curFacts.Taken.OneHit, curFacts.HitsToKill, P.JumpSoftTradeFails, P, immediateOnSlow: true, baseFight: _st.BaseFight))
                    endWhy = "conditionLost";
            }
            if (endWhy != null)
            {
                _st.JumpSoftTradeActive = false;
                AIPlayerSpikeMod.Log($"COMBAT-SCRIPT jump soft-trade end fight=#{_st.FightN} e={target.E.Index} why={endWhy}");
            }
        }
        else if (!_st.JumpSoftTradeUsed && !safeCombat && !_st.GuardOnly && !_st.JumpDealtFirstStrike && singleThreat && sense.MySlow > 0.05f && !sense.DotUncertain)
        {
            var gChk = GroundNow(server, player, sense, now);
            float2 toFoe = target.Pos.xz - sense.Me.xz;
            float2 faceDir = math.lengthsq(toFoe) > 1e-6f ? math.normalize(toFoe) : new float2(1f, 0f);
            bool onSlowCell = gChk != null && gChk.Built && gChk.IsSlowAt(sense.Me.x, sense.Me.z);
            bool aheadSlowCell = gChk != null && gChk.Built && gChk.IsSlowAt(sense.Me.x + faceDir.x * 0.75f, sense.Me.z + faceDir.y * 0.75f);
            bool slowAffected = sense.MySlow < 0.99f || onSlowCell || aheadSlowCell;
            int refuseKey = slowAffected ? -2 : _st.JumpApproachSlowFails;
            if ((slowAffected || _st.JumpApproachSlowFails >= P.JumpSoftTradeFails) && _jSoftRefusedFails != refuseKey)
            {
                var sfFacts = AICombatRules.Of(server, player, target, sense, _st, now);
                if (sfFacts.Ok && AICombatJump.CanAllowSoftTrade(_st.GuardOnly, _st.JumpSoftTradeUsed, singleThreat, sense.DotUncertain, sense.Hp, sfFacts.MyMaxHp, sense.DotNow, sfFacts.Taken.OneHit, sfFacts.HitsToKill, _st.JumpApproachSlowFails, P, immediateOnSlow: slowAffected, baseFight: _st.BaseFight))
                {
                    _st.JumpSoftTradeUsed = true;
                    _st.JumpSoftTradeActive = true;
                    AIPlayerSpikeMod.Log($"COMBAT-SCRIPT jump soft-trade start fight=#{_st.FightN} e={target.E.Index} fails={_st.JumpApproachSlowFails} onSlow={(onSlowCell ? 1 : 0)} aheadSlow={(aheadSlowCell ? 1 : 0)} oneHit={sfFacts.Taken.OneHit} hp={sense.Hp}/{sfFacts.MyMaxHp} hits={sfFacts.HitsToKill}");
                }
                else
                {
                    _jSoftRefusedFails = refuseKey;
                }
            }
        }
        var prevState = _jSaid;
        bool fleePending = _st.FleePending(now);
        var o = AICombatJump.Step(JumpIn(server, player, now, sense, target, handReady, swingLeft, _st.HoldNoStrike || _st.FleeRetry || fleePending, false, _st.JumpSoftTradeActive && !fleePending && !safeCombat, safeRetreat: safeCombat, swingReachOverride: _st.BareHand ? P.BareHandSwingReach : 0f), _jm, J);
        if (o.DryBlocked && !_jDryNoRanged && !_st.JumpSoftTradeActive && !_st.HoldNoStrike && !_st.FleeRetry && !fleePending && !_st.Ranged && !eat.Active)
        {
            if (_jDryBlockedSince < 0f) _jDryBlockedSince = now;
            else if (now - _jDryBlockedSince >= 0.8f
                && AICombatFire.BackOk(true, true, _st.MeleeWhy, _st.SwitchBacks, now - _st.SwapAt, P)
                && FireLineOf(server, player, sense, target, _st.Fire, now).Open)
            {
                if (TrySwitchToRangedFor(server, player, now, "jump-dry", out int rSlot))
                {
                    _st.JumpKeepingAway = false;
                    _jDryBlockedSince = -1f;
                    _jKeepSince = -1f;
                    _jKeepClearSince = -1f;
                    AIPlayerSpikeMod.Log($"COMBAT-SCRIPT wield fight=#{_st.FightN} to=ranged why=jump-dry slot{_st.MeleeSlot}->slot{rSlot} d={target.Dist:F1} backs={_st.SwitchBacks}");
                    return BodyInput.Idle;
                }
                _jDryNoRanged = true;
                _jDryBlockedSince = -1f;
            }
        }
        else _jDryBlockedSince = -1f;
        if (o.State == CombatJumpState.Approach)
        {
            if (_jApproachSince < 0f) _jApproachSince = now;
        }
        else
        {
            if (prevState == CombatJumpState.Approach
                && _jApproachSince >= 0f && now - _jApproachSince >= 0.15f
                && (o.State == CombatJumpState.KeepAway || o.State == CombatJumpState.Relocate)
                && !_st.GuardOnly && !_st.JumpDealtFirstStrike && !_st.JumpSoftTradeActive && sense.MySlow > 0.05f
                && (!o.CanClear || o.DryBlocked || (sense.Ground.Built && sense.Ground.IsSlowAt(sense.Me.x, sense.Me.z))))
            {
                _st.JumpApproachSlowFails++;
            }
            _jApproachSince = -1f;
        }
        JumpLines(o, now, sense, target, J, hurt);
        TrackMeleeSwing(server, player, eat.Active, target, now);
        // Keep-away clock persists across brief (<0.5s) boundary flickers and resets only on real strike/dodge or sustained clear approach.
        _st.JumpKeepingAway = o.State == CombatJumpState.KeepAway || o.State == CombatJumpState.Relocate;
        if (_st.JumpKeepingAway)
        {
            _jKeepClearSince = -1f;
            if (_jKeepSince < 0f || DetourMadeProgressRecently(now)) _jKeepSince = now;
        }
        else if (o.State == CombatJumpState.Strike || o.State == CombatJumpState.Dodge)
        {
            _jKeepSince = -1f;
            _jKeepClearSince = -1f;
        }
        else
        {
            if (_jKeepClearSince < 0f) _jKeepClearSince = now;
            if (now - _jKeepClearSince >= 0.5f) _jKeepSince = -1f;
        }
        if (!safeCombat && _jKeepSince >= 0f && now - _jKeepSince >= P.JumpKeepAwayFleeSeconds)
        {
            if (_st.BaseFight)
            {
                _st.JumpKeepingAway = false;
            }
            else
            {
                float kept = now - _jKeepSince; _jKeepSince = now;   // asked again only after the same stretch
                if (_st.GuardOnly)
                {
                    AIPlayerSpikeMod.Log($"COMBAT-SCRIPT jump keepaway-end fight=#{_st.FightN} e={target.E.Index} after {AIFmt.F(kept, 1)}s (guardOnly) — handle guard approach fail");
                    return HandleGuardApproachFail(server, player, sense, target, $"점프 몸 {AIFmt.F(kept, 0)}초 물러나기", now);
                }
                AIPlayerSpikeMod.Log($"COMBAT-SCRIPT jump keepaway-flee fight=#{_st.FightN} e={target.E.Index} after {kept:F1}s of keeping away (walk {o.WalkHere:F2}, slow me {sense.MySlow:F2}) — run away (검수 1 B2)");
                return Leave(server, player, sense, target, $"점프 몸 — 걷기로 착지를 비킬 수 없어 {kept:F0}초 물러나기만 함", now, false, true);
            }
        }
        var bi = BodyInput.Idle;
        if (eat.Active) bi.slot = eat.Slot; else if (_st.MeleeSlot >= 0 && _st.MeleeSlot < 10) bi.slot = _st.MeleeSlot;
        bi.face = new float2(o.FaceX, o.FaceY);
        bi.primary = o.Primary && !eat.Active && !fleePending;
        bi.secondary = eat.Active && eat.Secondary;
        var want = new float2(o.MoveX, o.MoveY);
        bool floorEsc = ApplyCombatFloorEscape(server, player, sense, target, now,
            o.Dodging || o.State == CombatJumpState.Dodge || _rLast.Dodging, ref want, ref bi.primary);
        if (floorEsc) bi.move = Walk(server, player, sense, want, now, avoidHazard: false);
        else if (math.lengthsq(want) > 1e-6f)
        {
            bi.move = (o.State == CombatJumpState.Approach || o.State == CombatJumpState.Strike)
                ? WalkToAttack(server, player, sense, target, want, _st.BareHand ? P.BareHandSwingReach : J.SwingReach, now, 5)
                : Walk(server, player, sense, want, now, o.State == CombatJumpState.Dodge ? 3 : 5);
            if (o.State == CombatJumpState.Dodge && math.lengthsq(bi.move) > 1e-6f) bi.face = bi.move;
        }
        else StopWalk();
        ApplyLiveRangeOverFinal(server, player, sense, target, now, "jump", o.State == CombatJumpState.Dodge, ref bi);
        SlowCellLine(sense, now, math.lengthsq(bi.move) > 1e-6f);
        return bi;
    }

    // the flight's dodge (DodgeOnly): true with the move when the landing is to be stepped away from now
    private bool JumpDodge(World server, Entity player, float now, AICombatSense.Reads sense, AICombatSense.Foe target, out float2 move, out bool hurtWatch)
    {
        move = float2.zero; hurtWatch = false;
        var J = JumpOf(target);
        var o = AICombatJump.Step(JumpIn(server, player, now, sense, target, false, 0f, true, true), _jmFlee, J);
        if (o.AirStart) AIPlayerSpikeMod.Log($"COMBAT-SCRIPT jump go fight=#{_st.FightN} e={target.E.Index} #{target.JumpN} flee=1 pick={o.Pick} forced={(o.Forced ? 1 : 0)} dist={target.Dist:F2} land=({target.JumpLand.x:F1},{target.JumpLand.y:F1}) aimMe={(target.JumpAimMe ? 1 : 0)} walk={o.WalkHere:F2}");
        if (o.Landed) AIPlayerSpikeMod.Log($"COMBAT-SCRIPT jump end fight=#{_st.FightN} e={target.E.Index} #{target.JumpN} flee=1 landDist={o.LandDist:F2} clear={(o.LandDist >= J.ClearTiles ? 1 : 0)}");
        _st.Dodging = o.Dodging;
        if (!o.Dodging) return false;
        move = new float2(o.MoveX, o.MoveY);
        return math.lengthsq(move) > 1e-6f;
    }

    private void JumpLines(in CombatJumpOut o, float now, AICombatSense.Reads sense, AICombatSense.Foe target, JumpProfile J, bool hurt)
    {
        _st.Dodging = o.Dodging;
        if (o.State != _jSaid)
        {
            // 검수 1 S5: a KeepAway ↔ Relocate flicker at a slow floor's edge writes at most one line a second (the held ones counted on the next)
            bool flicker = AICombatJump.EdgeState(o.State) && AICombatJump.EdgeState(_jSaid) && now - _jLineAt < 1f;   // TPC 실기 결함 3: Approach too
            if (flicker) _jLinesHeld++;
            else
            {
                AIPlayerSpikeMod.Log($"COMBAT-SCRIPT jump state fight=#{_st.FightN} e={target.E.Index} {_jSaid}->{o.State} dist={target.Dist:F2} phase={target.JumpPhase} windupLeft={target.JumpLeft:F2} gate={(o.GateOpen ? 1 : 0)} walk={o.WalkHere:F2} canClear={(o.CanClear ? 1 : 0)} hp={sense.Hp} foeHp={target.Hp}{(_jLinesHeld > 0 ? $" (+{_jLinesHeld} changes not written)" : "")}");
                _jLineAt = now; _jLinesHeld = 0;
            }
            if (o.State == CombatJumpState.KeepAway && _jSaid != CombatJumpState.KeepAway) _st.JumpKeepAways++;
            if (o.State == CombatJumpState.Relocate && _jSaid != CombatJumpState.Relocate) _st.JumpRelocations++;
            _jSaid = o.State; _turn = 0; StopWalk(); ClearWalkFlags();
            _st.Stance = "싸움: 점프 몸 " + o.State;
        }
        if (o.AirStart)
        {
            _st.Jumps++; if (o.Forced) _st.JumpForced++;
            _jHitWatchUntil = -1f; _jHitCounted = false;
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT jump go fight=#{_st.FightN} e={target.E.Index} #{target.JumpN} pick={o.Pick} forced={(o.Forced ? 1 : 0)} dist={target.Dist:F2} land=({target.JumpLand.x:F1},{target.JumpLand.y:F1}) aimMe={(target.JumpAimMe ? 1 : 0)} walk={o.WalkHere:F2} air={J.Air:F2}");
        }
        if (o.Landed)
        {
            _jHitWatchUntil = now + 0.4f;   // the landing's hit shows on my health within ~0.2 s (the hit delay)
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT jump end fight=#{_st.FightN} e={target.E.Index} #{target.JumpN} landDist={o.LandDist:F2} clear={(o.LandDist >= J.ClearTiles ? 1 : 0)} hp={sense.Hp}");
        }
        if (hurt && !_jHitCounted && now <= _jHitWatchUntil && (sense.Measure.LastHitFoe < 0 || sense.Measure.LastHitFoe == target.E.Index))
        {
            _jHitCounted = true; _st.JumpHits++;
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT jump hit fight=#{_st.FightN} e={target.E.Index} #{target.JumpN} drop={sense.Drop} hp={sense.Hp} (jumps {_st.Jumps}, hits {_st.JumpHits})");
        }
    }

    // 3.8: my walk on a slow cell measured (the multiplier's guess 0.6 is checked live): one line per 0.5 s of walking on one, 5 a fight
    // TPC 실기 결함 3: the walk on slow cells is summed over short stretches (the edge flicker never gave 0.5 s in a row): a line per
    // 0.5 s of walking on them in all, 5 a fight
    private float _jSlowT, _jSlowD;
    private void SlowCellLine(AICombatSense.Reads sense, float now, bool walking)
    {
        bool onSlow = sense.Ground.Built && sense.Ground.IsSlowAt(sense.Me.x, sense.Me.z);
        if (!onSlow || !walking) { _jSlowAt = -1f; return; }
        if (_jSlowAt < 0f) { _jSlowAt = now; _jSlowFrom = sense.Me; return; }
        _jSlowT += now - _jSlowAt; _jSlowD += math.distance(sense.Me.xz, _jSlowFrom.xz); _jSlowAt = now; _jSlowFrom = sense.Me;
        if (_jSlowT < 0.5f) return;
        float speed = _jSlowD / _jSlowT;
        if (_jSlowLines++ < 5) AIPlayerSpikeMod.Log($"COMBAT-SCRIPT slow cell fight=#{_st.FightN} at=({sense.Me.x:F1},{sense.Me.z:F1}) speed={speed:F2} tiles/s over {_jSlowT:F2}s (walk {CombatScriptParams.Default.Walk:F1} × me {sense.MySlow:F2}; the guess × {JumpProfile.Red.SlowCellMult:F1}) slowCells={sense.Ground.SlowCount}");
        _jSlowT = 0f; _jSlowD = 0f;
    }
}
