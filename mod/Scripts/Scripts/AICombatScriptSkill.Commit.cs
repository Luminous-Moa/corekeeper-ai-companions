// CombatScriptSkill — 전투 스크립트 2d-1a (2026-11-19): the charge body's wiring (design-2d.md 개정 2, 4절). The body itself is
// Core/AICombatCommit.cs (a pure step); here: the reads into it (AIChargeWatch's view of the held brute — its phase, aim,
// vulnerable window and maxDamagePerHit — and the walk map), the walk, the hand, the lines and the counts of the round line.
//   - Fight (S/AICombatScriptSkill.cs) branches here when the target is the charge body's kind (CommitKind: MushroomBrute,
//     no combatcommit.off). Everything before the body — the release doors, the hold's end, the weapon, the escape rows, the
//     eat — is the fighting body's own, unchanged; the melee body is not run for such a target.
//   - The health flight's rest (HoldNoStrike, 제안 6 정함) is the body's Rest mode: it strikes a window only within 3 tiles.
//   - 제안 7 (정함): no open spot for a place that cannot be dodged in — the fight is run away from (a non-health leave whose
//     answer to 'cannot flee' is fight on: Leave(…, fightOn: true)).
//   - 제안 5 (정함): the running-away body (AICombatScriptSkill.Flee.cs) asks the same step in DodgeOnly mode (CommitDodge).
// Lines (design 4.9): COMBAT-SCRIPT commit / charge go / charge end / punish / relocate.
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

public sealed partial class CombatScriptSkill
{
    private CommitBodyState _cmSaid = CommitBodyState.Idle; private bool _cmStarted; private int _cmPunishSwings; private readonly List<int> _cmDmg = new List<int>(); private int _cmHp = -1; private int _cmHand = -2; private string _cmShotSaid = ""; private float _cmShotAt = -99f;

    // Per-kind charge profile (falls back to Brute when unread).
    internal static CommitProfile CommitProfileOf(AICombatSense.Foe f) => f != null && f.Kind != null && f.Kind.CommitP != null ? f.Kind.CommitP : CommitProfile.Brute;

    // Returns true when the target is a pure-charge kind handled by the charge body.
    internal static bool CommitKind(AICombatSense.Foe f)
        => f != null && (AICombatCommit.Takes(f.Id.ToString())
            || (f.Kind != null && AICombatCommit.PureCharge(f.Kind.Charge, f.Kind.Melee, f.Kind.Jump, f.Kind.Range, f.Kind.Touch, f.Kind.Boss, f.Kind.Facts, f.Kind.OtherAttacks)));

    // Returns true when the target is any non-boss charger whose charge should be dodged sideways.
    internal static bool HasChargeDodge(AICombatSense.Foe f) => f != null && f.Kind != null && f.Kind.Charge && !f.Kind.Boss;

    // AIChargeWatch's view of it (null: not tracked by the watch)
    internal static ChargeView CommitView(AICombatSense.Foe f, Entity player, out int chargeN)
    {
        chargeN = 0;
        if (f == null) return null;
        try { return AIChargeWatch.View(f.E, player, out chargeN); } catch { return null; }
    }

    // Any non-boss charger's charge is on: its anticipation or its run.
    internal static bool ChargeOn(AICombatSense.Foe f, Entity player)
    {
        if (!CommitKind(f) && !HasChargeDodge(f)) return false;
        var v = CommitView(f, player, out _);
        return v != null && (v.phase == ChargePhase.Anticipation || v.phase == ChargePhase.Charging);
    }

    private BodyInput CommitFight(World server, Entity player, float now, AICombatSense.Reads sense, AICombatSense.Foe target, ChargeView v, int chargeN, EatOut eat, bool handReady, float swingLeft, float swingLen, bool hurt, bool safeCombat = false)
    {
        var CP = CommitProfileOf(target);
        var em = server.EntityManager;
        if (!_cmStarted)
        {
            _cmStarted = true; _st.Stance = "싸움: 돌진 몸";
            int armor = -1; try { var me = AICombatRules.MyEffects(server, player, now); if (me.Read) armor = AICombatFacts.ArmorValue(me); } catch { }   // review 좋음-4: the armour of this run (cs-brute-weak)
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT program fight=#{_st.FightN} body=commit kind=charge e={target.E.Index} {target.Id} weapon=slot{_st.MeleeSlot} myArmor={armor} hp={sense.Hp} keep={CP.KeepMin:F1}~{CP.KeepMax:F1} safeStart={CP.SafeStart:F1} restCloseMax={CP.RestCloseMax:F1} forcedLimit={CP.ForcedLimit} watched={(v != null ? 1 : 0)}");
        }
        if (v != null) { if (_st.CommitCharges0 < 0) _st.CommitCharges0 = AICombatCommit.Charges0(chargeN, v.phase); _st.CommitCharges = chargeN; }   // live 결함 4: a charge under way at the take counts
        bool fleePending = _st.FleePending(now);
        var ci = new CommitBodyIn
        {
            Now = now, Me = new V2(sense.Me.x, sense.Me.z), HasTarget = true, Foe = new V2(target.Pos.x, target.Pos.z), View = v, ChargeN = chargeN,
            CapOff = v != null && v.capOff, Ground = GroundNow(server, player, sense, now), HandReady = handReady && !fleePending, HurtNow = hurt,
            Mode = (_st.HoldNoStrike || fleePending || safeCombat) ? CommitMode.Rest : CommitMode.Fight, SafeRetreat = safeCombat, FoeId = target.E.Index,
            SwingReachOverride = _st.BareHand ? CombatScriptParams.Default.BareHandSwingReach : 0f,
        };
        if (_st.RangedKiteOnly) ci.Mode = CommitMode.Rest;
        var m = _st.CommitBody;
        var o = AICombatCommit.Step(ci, m, CP);
        _st.Dodging = o.State == CommitBodyState.Side || o.State == CommitBodyState.Back;   // P2 (I9a): a safety refusal waits for the side / back step
        string mode = ci.Mode == CommitMode.Rest ? "rest" : "fight";
        if (o.State != _cmSaid)
        {
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT commit fight=#{_st.FightN} e={target.E.Index} kind=charge #{chargeN} state={_cmSaid}->{o.State} dist={target.Dist:F2} phase={(v != null ? v.phase.ToString() : "-")} vulnLeft={(v != null ? v.vulnLeft : 0f):F2} cdLeft={(v != null ? v.cooldownLeft : -1f):F2} capOff={(ci.CapOff ? 1 : 0)} hp={sense.Hp} foeHp={target.Hp} mode={mode}");
            _cmSaid = o.State; _turn = 0; StopWalk(); ClearWalkFlags();
            _st.Stance = "싸움: 돌진 몸 " + o.State;
        }
        if (o.ChargeGo)
        {
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT charge go fight=#{_st.FightN} e={target.E.Index} #{chargeN} distAtGo={o.GoDist:F2} pick={o.GoPick} free={o.GoFree:F2} pred={o.GoPred} forced={(o.GoForced ? 1 : 0)} forcedInFight={m.ForcedTotal} phaseElapsed={(v != null ? v.phaseElapsed : 0f):F2} aimAtMe={(v != null && v.aimAtMe ? 1 : 0)}");
            try { AIChargeWatch.NotePick(player, 0, "commit:side" + o.GoPick, o.GoPred, now); } catch { }
        }
        if (o.Dodge && (o.MoveX != 0f || o.MoveY != 0f)) { try { AIChargeWatch.NoteMove(player, now); } catch { } }
        if (o.ChargeEnd)
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT charge end fight=#{_st.FightN} e={target.E.Index} #{o.EndN} hit={(o.EndHit ? 1 : 0)} passGap={o.EndPassGap:F2} connected={(o.EndConnected ? 1 : 0)} run={o.EndRun:F1} stopAt=({o.EndStopAt.x:F1},{o.EndStopAt.y:F1}) stopDist={o.EndStopDist:F2} chargeHits={m.ChargeHits}/{m.ChargeEnds}");
        if (o.RelocateAgain && o.RelWhy == "window")
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT relocate fight=#{_st.FightN} e={target.E.Index} again why='window' to=({o.RelX},{o.RelY}) steps={o.RelSteps} sideRoom={o.RelRoom:F2} foeDist={target.Dist:F2} relocations={m.Relocations} — the window is over: the way to an open spot found again from here");
        else if (o.RelocateStart || o.RelocateAgain)
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT relocate fight=#{_st.FightN} e={target.E.Index} {(o.RelocateStart ? "start" : "again")} why='{o.RelWhy}' to=({o.RelX},{o.RelY}) steps={o.RelSteps} sideRoom={o.RelRoom:F2} foeDist={target.Dist:F2} relocations={m.Relocations} (design-2d 4.8, 제안 7: the place cannot be dodged in — to an open spot, the charges still dodged)");
        if (o.RelocateRetry)   // 옮김 결함 고침 (2026-11-20): one line when the search is made again; its end is the start or none line
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT relocate fight=#{_st.FightN} e={target.E.Index} retry why='{o.RelWhy}' foeDist={target.Dist:F2} relocations={m.Relocations} forcedInFight={m.ForcedTotal} — searched again every {CP.RetrySeconds:F2}s while its charge gap lasts (at most {CP.RetryMax}; its end said once)");
        if (o.RelocateArrived)
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT relocate fight=#{_st.FightN} e={target.E.Index} arrived to=({o.RelX},{o.RelY}) sideRoom={o.RelRoom:F2} foeDist={target.Dist:F2} relocations={m.Relocations} — the forced count starts over: 좌우 회피 from here");
        // the punish stretch: my swings in it, the damage it took (design 4.9 punish line, R2')
        if (o.State == CommitBodyState.Punish || o.State == CommitBodyState.Close)
        {
            if (_cmHp >= 0 && target.Hp < _cmHp && _cmDmg.Count < 16) _cmDmg.Add(_cmHp - target.Hp);
        }
        _cmHp = target.Hp;
        // a swing of mine started: in the window or out of it (the round line's punishSwings / offWindowSwings)
        if (AIMotion.SwingSeq != _swingSeqSaid)
        {
            _swingSeqSaid = AIMotion.SwingSeq;
            int heldSlot = AIBody.HeldHotbarSlot(em, player);
            if (AICombatDecide.CountsAsSwing(heldSlot, _st.MeleeSlot, eat.Active || _ceStage == 1))
            {
                _st.Swings++;
                RecordMeleeSwingStart(server, player, target, heldSlot, now);
                if (!CP.NeedsCapOff || ci.CapOff) { _st.PunishSwings++; _cmPunishSwings++; } else _st.OffWindowSwings++;
                AIPlayerSpikeMod.Log($"COMBAT-SCRIPT swing start=@{sense.T:F3} fight=#{_st.FightN} e={target.E.Index} body=commit dist={target.Dist:F2} capOff={(ci.CapOff ? 1 : 0)} vulnLeft={(v != null ? v.vulnLeft : 0f):F2} state={o.State} swingLen={swingLen:F3}s");
            }
        }
        if (o.PunishEnd)
        {
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT punish fight=#{_st.FightN} e={target.E.Index} #{chargeN} arriveVulnLeft={m.ArriveVuln:F2} swings={_cmPunishSwings} dmg=[{string.Join(",", _cmDmg)}] endBy={o.PunishEndBy} startDist={m.StartDist:F2} closeDist={target.Dist:F2} mode={mode} relocating={(m.WindowOnRelocate ? 1 : 0)} foeHp={target.Hp}");   // review 꼭-2: startDist = where the walk to the window started
            _cmPunishSwings = 0; _cmDmg.Clear(); m.ArriveVuln = -1f; m.StartDist = -1f; m.WindowOnRelocate = false;
        }
        // 제안 7 (정함): no open spot — run away from this fight (a non-health leave; no way to run: fight on, the count starts over)
        if (o.NoPlace && !_st.BaseFight)
        {
            if (_st.GuardOnly) return HandleGuardApproachFail(server, player, sense, target, "피할 수 없는 자리: " + o.RelWhy, now, allowAltDetour: false);
            if (_st.RangedKiteOnly && TryKiteBreakLeave(server, player, sense, target, "원거리 카이팅 돌진 회피 공간 없음 — " + o.RelWhy, weaponLost: false, now, out var kiteOut))
                return kiteOut;
            if (!_st.RangedKiteOnly)
            {
                AIPlayerSpikeMod.Log($"COMBAT-SCRIPT relocate fight=#{_st.FightN} e={target.E.Index} none why='{o.RelWhy}' relocations={m.Relocations} forcedInFight={m.ForcedTotal} — 피할 수 없는 자리: the fight is run away from (design-2d 4.8; no way to run: fights on)");
                var lv = Leave(server, player, sense, target, "피할 수 없는 자리 — " + o.RelWhy, now, false, true);
                if (_st.FleeOrder || _st.Released) return lv;
            }
        }
        EatLock(server, player, new CombatBodyOut { Primary = o.Primary }, handReady, swingLeft, swingLen, now);   // 2b: the measure of the lockout after an eat (it also lets the next eat come)
        var bi = BodyInput.Idle;
        int baseSlot = _st.RangedKiteOnly ? _st.RangedSlot : _slot;
        if (eat.Active) bi.slot = eat.Slot; else if (baseSlot >= 0 && baseSlot < 10) bi.slot = baseSlot;
        bi.face = new float2(o.FaceX, o.FaceY);
        bi.primary = !_st.RangedKiteOnly && !fleePending && o.Primary && !eat.Active;
        bi.secondary = eat.Active && eat.Secondary;
        var want = (_st.RangedKiteOnly && (o.State == CommitBodyState.Close || o.State == CommitBodyState.Punish))
            ? float2.zero
            : new float2(o.MoveX, o.MoveY);
        // 원거리 R2 (4.6): the ranged weapon beside the charge body — a Keep shot when its next charge is far enough off (and its cap is
        // off), the window shot standing with no melee weapon (AICombatFire.CommitShot); the hand changes back for Close / Punish
        if (_st.RangedSlot >= 0 && _st.RangedSlot < 10 && !eat.Active && !fleePending)
        {
            var P = CombatScriptParams.Default;
            var line = FireNow(server, player, sense, target, now);
            UpdateKiteLineShut(line.Open, now);
            bool shoot = AICombatFire.CommitShot(o.State, v, target.Dist, !_st.RangedKiteOnly && _st.MeleeSlot >= 0, line.Open, _st.Fire.Max(P), P, out bool stand, out string cwhy);
            if (shoot) { bi.slot = _st.RangedSlot; bi.primary = AIBody.HeldHotbarSlot(em, player) == _st.RangedSlot; Aim(ref bi, sense, target); }
            else if (_st.RangedKiteOnly || _st.MeleeSlot < 0) { bi.slot = _st.RangedSlot; bi.primary = false; }
            if (stand) want = float2.zero;
            string said = shoot ? "go" : cwhy;
            if (said != _cmShotSaid && now - _cmShotAt >= 0.5f) { _cmShotSaid = said; _cmShotAt = now; AIPlayerSpikeMod.Log($"COMBAT-SCRIPT commit shot={said} fight=#{_st.FightN} e={target.E.Index} state={o.State} dist={target.Dist:F2} phase={(v != null ? v.phase.ToString() : "-")} cdLeft={(v != null ? v.cooldownLeft : -1f):F2} vulnLeft={(v != null ? v.vulnLeft : 0f):F2} capKnown={(v != null && v.capKnown ? 1 : 0)} capOff={(ci.CapOff ? 1 : 0)} melee={(_st.MeleeSlot >= 0 ? 1 : 0)} line={(line.Open ? "open" : "shut:" + line.Why)} (원거리 R2 4.6)"); }
            ShotWatch(server, player, now, sense, target, RangedStart(server, player), true, line, new CombatBodyOut { NextSrc = "commit:" + o.State });
        }
        if (bi.slot != _cmHand) { if (_cmHand != -2) bi.primary = false; _cmHand = bi.slot; }   // R0 M6: the frame the hand changes lets go
        // live 결함 2: a side step never turns ±90° onto the charge's line (only ±45°); a shut side is picked again by the step itself
        bool floorEsc = ApplyCombatFloorEscape(server, player, sense, target, now,
            o.Dodge || o.State == CommitBodyState.Side || o.State == CommitBodyState.Back || _rLast.Dodging, ref want, ref bi.primary);
        if (floorEsc) bi.move = Walk(server, player, sense, want, now, avoidHazard: false);
        else if (math.lengthsq(want) > 1e-6f)
        {
            bi.move = (o.State == CommitBodyState.Close && !_st.RangedKiteOnly)
                ? WalkToAttack(server, player, sense, target, want, _st.BareHand ? CombatScriptParams.Default.BareHandSwingReach : CP.SwingReach, now, 5)
                : Walk(server, player, sense, want, now, o.DodgeKind == "side" ? 3 : 5);
        }
        else StopWalk();
        ApplyLiveRangeOverFinal(server, player, sense, target, now, "commit", o.Dodge, ref bi);
        return bi;
    }

    // live-2d1a-2 결함 C: a tracked charge whose brute is gone (it died on the frame it hit me) or whose fight ends — its end line
    // now, with the hit of this frame, before the round line reads chargeHits
    internal void CommitFlush(float now, bool hurt, string why)
    {
        var m = _st.CommitBody;
        if (!AICombatCommit.FlushEnd(m, hurt, out var o)) return;
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT charge end fight=#{_st.FightN} e={_st.HeldId} #{o.EndN} hit={(o.EndHit ? 1 : 0)} passGap={o.EndPassGap:F2} connected={(o.EndConnected ? 1 : 0)} run=- stopAt=- stopDist=- chargeHits={m.ChargeHits}/{m.ChargeEnds} flushed='{why}'");
    }

    // 제안 5 (정함): while running away from any non-boss charger, its charges are dodged (Back / Side of the same step)
    private bool CommitDodge(World server, Entity player, float now, AICombatSense.Reads sense, AICombatSense.Foe target, out float2 move, out string kind)
    {
        move = float2.zero; kind = "";
        if (!HasChargeDodge(target)) return false;
        var v = CommitView(target, player, out int n);
        if (v == null) return false;
        var CP = CommitProfileOf(target);
        var ci = new CommitBodyIn
        {
            Now = now, Me = new V2(sense.Me.x, sense.Me.z), HasTarget = true, Foe = new V2(target.Pos.x, target.Pos.z), View = v, ChargeN = n,
            CapOff = v.capOff, Ground = GroundNow(server, player, sense, now), HurtNow = sense.HurtNow || sense.LastHurtAt == now, Mode = CommitMode.DodgeOnly, FoeId = target.E.Index,
        };
        var m = _st.CommitBody;
        var o = AICombatCommit.Step(ci, m, CP);
        if (o.ChargeGo) AIPlayerSpikeMod.Log($"COMBAT-SCRIPT charge go fight=#{_st.FightN} e={target.E.Index} #{n} distAtGo={o.GoDist:F2} pick={o.GoPick} free={o.GoFree:F2} pred={o.GoPred} forced={(o.GoForced ? 1 : 0)} forcedInFight={m.ForcedTotal} fleeing=1");
        // 달아남 중 맞음 고침 (live-2d1a-6 rest1 #7) / 검수 6 중-2: the side walk shut — the side picked again (said when the side
        // changes; every pick again is counted in the charge end's repicks=), or the stand (once a charge)
        if (o.SideRepick) AIPlayerSpikeMod.Log($"COMBAT-SCRIPT charge repick fight=#{_st.FightN} e={target.E.Index} #{n} walked={o.RepickWalked:F2} lineGap={o.RepickGap:F2} pick={o.RepickPick} pred={o.RepickPred} forced={(o.RepickForced ? 1 : 0)} dist={target.Dist:F2} fleeing=1 (the side walk was shut nearer its line than {AICombatCommit.StandGapNeed(CP):F2} — another side from here, not back across the line unless forced)");
        if (o.SideStandStart) AIPlayerSpikeMod.Log($"COMBAT-SCRIPT charge stand fight=#{_st.FightN} e={target.E.Index} #{n} walked={o.StandWalked:F2} lineGap={o.StandGap:F2} dist={target.Dist:F2} fleeing=1 (the side walk is shut {AICombatCommit.StandGapNeed(CP):F2}+ off its line — standing to the run's end, no new pick back across it)");
        if (o.ChargeEnd) AIPlayerSpikeMod.Log($"COMBAT-SCRIPT charge end fight=#{_st.FightN} e={target.E.Index} #{o.EndN} hit={(o.EndHit ? 1 : 0)} passGap={o.EndPassGap:F2} connected={(o.EndConnected ? 1 : 0)} run={o.EndRun:F1} stopAt=({o.EndStopAt.x:F1},{o.EndStopAt.y:F1}) stopDist={o.EndStopDist:F2} chargeHits={m.ChargeHits}/{m.ChargeEnds} repicks={o.EndRepicks} fleeing=1");
        if (o.RetryDropped) AIPlayerSpikeMod.Log($"COMBAT-SCRIPT relocate fight=#{_st.FightN} e={target.E.Index} dropped why='{o.RelWhy}' relocations={m.Relocations} — running away: the search again is left (review-2d1a-4 사-1: the retry line's end)");
        if (v != null) { if (_st.CommitCharges0 < 0) _st.CommitCharges0 = AICombatCommit.Charges0(n, v.phase); _st.CommitCharges = n; }
        if (!o.Dodge) return false;
        move = new float2(o.MoveX, o.MoveY); kind = o.DodgeKind;
        if (math.lengthsq(move) > 1e-6f) { try { AIChargeWatch.NoteMove(player, now); } catch { } }
        return true;
    }
}
