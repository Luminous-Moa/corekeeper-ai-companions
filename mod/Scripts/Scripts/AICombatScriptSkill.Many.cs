// CombatScriptSkill — the many body: ⑥r with a straight-shot ranged weapon, ⑥m in melee (designs: session 코어키퍼-AI-캐릭터
// work/2026-11/2026-11-26-여러마리-원거리/design.md, work/2026-11/2026-11-28-근접여러마리-설계.md).
// The fight's category is ManyRanged (two or more target me and no boss, or one enemy left of a many fight): Fight comes here right
// after HoldRetryGo (재검수 R2: before the 1:1 flight-retry block). The decisions are Core/AICombatMany.Frame's; here the reads into it — each
// threat's own body in DodgeOnly (the jump body, the charge body, the straight shot's dodge; a melee wind-up by T(e)) for its hazard, its
// dodge way and its area — the doors (progress over every threat, 8 s no damage, hold / rest), the weapon (KeepRanged; no ranged weapon
// left → the melee one, ⑥m; none at all → the weapon leave), the escape rows with the other threats (AICombatRules.Escape others: the worst
// one hit, the swings left summed — 재검수 R1), the eat, the hand, the walk and the lines.
// The shift between 1:1 and ⑥r (the hook's CategoryShift, B1) is seen here by the category changing: into ⑥r the ranged weapon is taken in
// the hand; out of it the remaining enemy is the held one and the 1:1 weapon mode is picked once (N1).
// Lines: COMBAT-SCRIPT many shift / many fight … mode= (a change, else every 0.5 s at most) / many dodge / many switch / many end.
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

public sealed partial class CombatScriptSkill
{
    private readonly ManyMemory _mm = new ManyMemory();
    private readonly Dictionary<Entity, CombatJumpMemory> _mJump = new Dictionary<Entity, CombatJumpMemory>();
    private readonly Dictionary<Entity, CommitBodyMemory> _mCommit = new Dictionary<Entity, CommitBodyMemory>();
    // 검수 1 사소 7: the melee (cornered) body's own memories — not the DodgeOnly ones (one Step per memory a frame)
    private readonly Dictionary<Entity, CombatJumpMemory> _mJumpF = new Dictionary<Entity, CombatJumpMemory>();
    private readonly Dictionary<Entity, CommitBodyMemory> _mCommitF = new Dictionary<Entity, CommitBodyMemory>();
    private readonly Dictionary<Entity, ManyKind> _mKind = new Dictionary<Entity, ManyKind>();
    private readonly Dictionary<Entity, float> _mNotOnMe = new Dictionary<Entity, float>();
    private readonly Dictionary<Entity, (float at, bool open)> _mLine = new Dictionary<Entity, (float, bool)>();
    private readonly List<ManyThreat> _mT = new List<ManyThreat>();
    private readonly List<AICombatSense.Foe> _mF = new List<AICombatSense.Foe>();
    private CombatFightCategory _lastCat = CombatFightCategory.None; private bool _mStarted, _mEndSaid; private float _mSaidAt = -99f, _mStartAt = -1f; private string _mSaid = ""; private int _mWalk;
    private readonly HashSet<Entity> _mGuessBlind = new HashSet<Entity>(); private float _mGuessBackUntil = -1f; private int _mGuessSwingSeq; private float _mGuessPressAt = -99f;
    private readonly HashSet<Entity> _mGuessJump = new HashSet<Entity>();   // guessed kinds whose jump the jump body reads (AICombatMany.GuessJump)
    private readonly HashSet<Entity> _mGuessShot = new HashSet<Entity>();   // guessed kinds whose straight shot the shot's dodge reads (AICombatMany.GuessShot)
    private readonly HashSet<Entity> _mGuessCharge = new HashSet<Entity>(); // guessed non-boss kinds that also have a charge attack (AICombatMany.GuessCharge)
    private bool _mMeleeWalked;   // 검수 3: the melee body asked for a walk last frame (Frame's MeleeWalking)
    private bool _mGuessGateOpen;   // the strike gate at a guessed straight shooter / GuessJump kind was open last frame (its line on a change)
    private int _mShots0, _mHits0, _mSwitches; private int _mDodgeSaidBy = -1; private float _mFrameAt = -1f;
    private float2 _mDodgeSaidDir; private bool _mDodgeSaidForced; private float _mDodgeSaidAt = -99f;
    private float _mEmptySince = -1f;
    private bool _mReposActive;
    private bool _mLiveRangeDodge; private float2 _mLiveRangeMove;
    private float _bossFleeManyUntil = -999f;

    // the category moved (the hook's shift): the hand and the held enemy follow; true when this fight is ⑥r now
    private bool ManyShiftSeen(World server, Entity player, AICombatSense.Reads sense, AICombatSense.Foe target, float now)
    {
        var cat = _st.Category;
        if (_lastCat == CombatFightCategory.None) _lastCat = cat;
        if (cat != _lastCat)
        {
            var from = _lastCat; _lastCat = cat;
            if (cat == CombatFightCategory.ManyRanged)
            {
                // 1:1 → ⑥r: the ranged weapon in the hand (ManySlot of the observation, else a pick now)
                // a guard fight keeps the weapon its target was assigned with
                if (!_st.GuardOnly)
                {
                    if (!_st.Ranged) { int k = AICombatArms.PickRanged(server, player, _st, "many", out var arm); if (k >= 0) { _st.RangedSlot = k; _st.RangedRecoil = arm.Recoil; _st.Ranged = true; _st.Wields++; _shSwapAt = now; _st.SwapAt = now; } }
                    if (_st.Ranged) _st.RangedWhy = "many";
                }
                if (target != null) AIBrain.CombatScriptSetHeld(target.E);   // 재검수 2 차단 1: the held one's own record from the shift on
                _shSeeking = false; _st.RangedFirst = false;
                _mStarted = false;
            }
            else if (from == CombatFightCategory.ManyRanged)
            {
                ManyEnd(now, "shift:" + AICombatHandoff.Word(cat));
                _body.Reset(); _jm.Reset(); _st.CommitBody.ClearTransient(); _bodySaid = CombatBodyState.Idle;   // 검수 1 사소 6: the 1:1 bodies start over (no stale dodge from before ⑥r)
                // ⑥r → 1:1 (N1): the remaining enemy is the held one; the 1:1 weapon mode once — a melee weapon at a near melee kind: melee
                var one = sense.Nearest(f => f.TargetsMe);
                if (one != null) AIBrain.CombatScriptSetHeld(one.E);   // 재검수 2 차단 1: st.OneHitSeen = its own record (the 1:1 escape reads it)
                if (_st.Ranged && _st.MeleeSlot >= 0 && one != null && OneMelee(cat, one)) ToMelee(server, player, one, now, "many-one");
                else if (_st.Ranged) _st.RangedWhy = "many-one";
            }
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT many shift fight=#{_st.FightN} from={AICombatHandoff.Word(from)} to={AICombatHandoff.Word(cat)} mine={sense.Foes.FindAll(f => f.TargetsMe).Count} shifts={_st.CategoryShifts} weapon={(_st.Ranged ? "ranged:" + _st.RangedWhy : "melee")} (⑥r design 2.3)");
        }
        if (cat == CombatFightCategory.ManyRanged) return true;
        if (BossFleeManyActive(sense, now, CombatScriptParams.Default)) return true;
        if (_mStarted) { ManyEnd(now, "bossFleeRetry-exit"); _body.Reset(); _jm.Reset(); _bodySaid = CombatBodyState.Idle; }
        return false;
    }
    // 1:1 policy after ⑥r (N1, AICombatFire.TakeMode's melee rows in short): a melee kind I can strike and no careful state → melee
    private bool OneMelee(CombatFightCategory cat, AICombatSense.Foe one)
        => (cat == CombatFightCategory.Melee1 || cat == CombatFightCategory.Jump) && !AICombatFire.Careful(_st.HitsICanTakeNow, CombatScriptParams.Default);

    // The many body begins: what it remembers and the 1:1 jump body's keeping away start over, but for the enemy a promotion turned it to on the way
    // in (GuardFollowPromotion): that one is held for the rest of its ManyHoldSeconds.
    private void ManyStart(AICombatSense.Reads sense, float now, bool orbitOn, CombatScriptParams P)
    {
        int turnedTo = _mm.TargetId;
        _mStarted = true; _mEndSaid = false; _mReposActive = false; _mm.Reset(); _mJump.Clear(); _mCommit.Clear(); _mJumpF.Clear(); _mCommitF.Clear(); _mNotOnMe.Clear(); _mLine.Clear(); _mStartAt = now; _mShots0 = _st.Shots; _mHits0 = sense.Measure.HitsCounted; _mGuessGateOpen = false; _mGuessBackUntil = -1f; _mGuessSwingSeq = AIMotion.SwingSeq; _mGuessPressAt = -99f; _mSwitches = 0; _mWalk = orbitOn ? 1 : 0; _mEmptySince = -1f; _st.JumpKeepingAway = false;
        _st.Stance = "싸움: 여럿 원거리";
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT program fight=#{_st.FightN} body=many weapon=slot{_st.RangedSlot} melee={(_st.MeleeSlot >= 0 ? "slot" + _st.MeleeSlot : "-")} kiteSafe={P.KiteSafe:F1} kiteShotPad={P.KiteShotPad:F1} bandExit={P.BandExit:F1} modeHold={P.ModeHold:F1} reopen={P.ReopenRun:F1}/{P.ManyReopenSeconds:F1}s corner={P.ManyCornerSeconds:F1}s walk={P.Walk:F1} (⑥r)");
        if (now - _gPromotedAt < P.ManyHoldSeconds) { _mm.TargetId = turnedTo; _mm.TargetAt = _gPromotedAt; }
        _gGainFoe = CombatEntityKey.Null;
    }

    // ---- the many body (design 3)
    private BodyInput ManyFight(World server, Entity player, float now, AICombatSense.Reads sense, AICombatSense.Foe target)
    {
        bool orbitOn = AICombatSwitch.Orbit; var P = CombatScriptParams.ManyOf(orbitOn);   // 결함 1 실기 비교: combatorbit.on — the B1 orbit walk (only Frame reads ManyWay)
        P = AIPlanner.ApplyRetreatToParams(AIAgent.Cur?.Id, P);
        _st.ActiveParams = P;
        var em = server.EntityManager;
        if (!_mStarted) ManyStart(sense, now, orbitOn, P);
        else if (_mWalk != 2 && _mWalk != (orbitOn ? 1 : 0)) _mWalk = 2;   // 검수 4 사소 2: the switch file changed in the fight — its end line says walk=mixed
        bool hurt = sense.HurtNow || sense.LastHurtAt == now;
        bool bossFleeRetry = _st.BossFlee && _st.FleeRetry;
        // the flight tried again (재검수 R2): first; meanwhile no shot, walk away and dodge (the frame's NoStrike)
        if (_st.FleeRetry && !_st.FleePending(now) && FleeRetryGo(server, player, sense, target, now)) { ManyEnd(now, "flee"); return Flee(server, player, now); }
        if (_st.BossFlee) CheckBossBlockedReport(server, player, sense, target, now);
        ManyThreats(server, player, now, sense, hurt);
        foreach (var ge in sense.Gone)
            if (_mm.Foes.ContainsKey(ge.Index)) { try { if (AITargetEnd.How(em, ge, 0, out _) == SkillEnd.Killed) _mm.Killed(ge.Index, now); } catch { } }
        if (_st.GuardOnly && GuardOnlyStep(server, player, sense, ref target, now, out var guardOut)) { if (!_st.GuardOnly) ManyEnd(now, "guard"); return guardOut; }
        // OffTarget of a hold / a flight tried again: nobody of the threats has targeted me for HoldOffTargetSeconds
        if (!_st.BossFlee && (_st.FleeRetry || _st.HoldNoStrike) && ManyAllOff(now, P))
        {
            _st.EscapeEnd(now, "여럿: 아무도 나를 노리지 않음", sense.Hp, sense.Measure.HitsCounted); ManyEnd(now, "offTarget");
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT many end-stretch fight=#{_st.FightN} why=offTarget — none of the threats targeted me for {P.HoldOffTargetSeconds:F0}s (not a release)");
            return EndSelf(CombatSelfEnd.Released, "여럿: 아무도 나를 노리지 않음");
        }
        // Normal many-fight exit when zero active threats remain for the combat quiet window (avoids 15s stuck stall on foes=0).
        if (!_st.GuardOnly && _mT.Count == 0 && !hurt && LiveProjectileReadOk && !HasLiveEnemyProjectile && !GuardApproachActive)
        {
            if (_mEmptySince < 0f) _mEmptySince = now;
            else if (now - _mEmptySince >= AICombatMode.QuietSeconds)
            {
                ManyEnd(now, "noThreat");
                AIPlayerSpikeMod.Log($"COMBAT-SCRIPT many end-empty fight=#{_st.FightN} after {now - _mEmptySince:F1}s with foes=0");
                AICombatChoices.End("여럿: 위협 적 없음(3초 조용함)");
                AIBrain.SyncCombatModeOff();
                return EndSelf(CombatSelfEnd.ModeEnded, "여럿: 위협 적 없음(3초 조용함)");
            }
        }
        else _mEmptySince = -1f;
        // the progress (3.8, N3): any threat's health drop and any threat killed (above) — the target may change, the clock does not start over.
        // A guard fight's is mine against the held enemy alone
        if (_st.GuardOnly) GuardProgress(server, player, target, now);
        else _st.Progress(-2, (int)Math.Min(int.MaxValue, _mm.DamageSum), hurt, now);
        bool safeBeforeStuck = _st.IsSafeCombat(now, P);
        if (_st.WasSafeCombat && !safeBeforeStuck) _st.RestartProgressClock(now);
        _st.WasSafeCombat = safeBeforeStuck;
        if (!GuardApproachActive && _mEmptySince < 0f && _st.Stuck(now, P))
        {
            bool oneSided = _st.StuckIsOneSided(now, P);
            string sw = _st.GuardOnly
                ? $"진척 없음 {AIFmt.F(_st.StuckFor(now), 0)}초(여럿: 돕는 대상에게 준 피해도 가까워진 거리도 없음)"
                : oneSided
                ? $"진척 없음 {AIFmt.F(_st.OneSidedStuckFor(now), 0)}초(여럿: 적에게 피해를 못 주고 일방 피격 정체)"
                : $"진척 없음 {AIFmt.F(_st.StuckFor(now), 0)}초(여럿: 어느 위협 체력도 그대로이고 처치도 없고 나도 안 맞음)";
            return HandleStuck(server, player, sense, target, sw, now, oneSided);
        }
        // 3.8 / 검수 1 중요 4: RangedStuckSeconds from the first shot after the last damage on any threat, with a shot in it and none still flying
        _mm.NoteShots(_st.Shots, now, _st.GuardOnly ? _gGainAt : (float?)null);
        if (_st.Ranged && _mEmptySince < 0f && _mm.RangedStuck(now, _shots.Count > 0, P))
        {
            if (AllowBareHand(target) && ToMelee(server, player, target, now, _st.GuardOnly ? "many-ranged-stuck" : "noProgress:many-ranged-stuck"))
            {
                if (_st.GuardOnly) _mm.ResetRangedStuck(_st.Shots);
                else ResetFightOnClocks(now);
                return BodyInput.Idle;
            }
            if (_st.GuardOnly)
            {
                return HandleGuardApproachFail(server, player, sense, target, $"원거리 진척 없음(여럿) {AIFmt.F(P.RangedStuckSeconds, 0)}초", now, allowAltDetour: false);
            }
            if (_st.BaseFight && !IsStuckBoss(target))
            {
                _mm.ResetRangedStuck(_st.Shots);
                return BodyInput.Idle;
            }
            if (_st.CannotFlee(now) && _st.HasArm)
            {
                ResetFightOnClocks(now);
                RecordCannotFleeAnswer("fightOn", $"leave='원거리 진척 없음(여럿) {P.RangedStuckSeconds:F0}초' cannotFlee='{_st.CannotFleeWhy}' — continuing many fight");
            }
            else
            {
                ManyEnd(now, "noProgress");
                return Leave(server, player, sense, target, $"원거리 진척 없음(여럿) {P.RangedStuckSeconds:F0}초", now, false, true);
            }
        }
        if (_st.HoldNoStrike && _st.HasArm && (hurt || now - _st.HoldStartAt >= P.HoldMaxSeconds)) { _st.EndHold(now); AIPlayerSpikeMod.Log($"COMBAT-SCRIPT hold end fight=#{_st.FightN} why={(hurt ? "hit" : "cap")} (⑥r)"); }
        if (!_st.GuardOnly && !AIPrecisionTacticRuntime.HoeInProgress)
        {
            string noArm = _st.Ranged ? KeepRanged(server, player, sense, target, now) : KeepWeapon(server, player, target, now);
            if (noArm != null) { ManyEnd(now, "weapon"); return Leave(server, player, sense, target, "무기 — " + noArm, now); }
        }
        // the target (3.7) — PickTarget is the frame's; the held enemy follows it
        // the escape rows with the other threats (3.10)
        EnsureEngageClock(now);
        int activeHazards = 0;
        for (int hi = 0; hi < _mT.Count; hi++) if (_mT[hi].TargetsMe && _mT[hi].Hazard && _mT[hi].HitInConfirmed && _mT[hi].HitIn < 89f) activeHazards++;
        bool quickHazardCheck = activeHazards >= 2 && now - _interimAt >= 0.08f;
        if (!_st.GuardOnly && !_st.FleePending(now) && target != null && (_st.RangedKiteOnly || quickHazardCheck || now - _interimAt >= P.RuleSeconds))
        {
            _interimAt = now;
            var others = new List<AICombatSense.Foe>();
            foreach (var f in _mF) if (f.E != target.E && f.TargetsMe && ManyKindOf(server, f) != ManyKind.Unknown) others.Add(f);
            bool overlapFatal = false, exitClosing = false;
            string overlapWhy = null, exitClosingWhy = null;
            int openExits = -1;
            if (_mT.Count >= 2)
            {
                float actLock;
                if (_st.Ranged)
                {
                    // Ranged movement lockout is the shot slow duration (ShotLen), not reload cooldown during which the character can walk.
                    actLock = P.ShotLen;
                }
                else
                {
                    float sLeft = 0f, sLen = 0f;
                    try { AIMotion.Swing(server, player, out sLeft, out sLen, out _); } catch { }
                    if (sLen > 0f) _swingLen = sLen;
                    float swingDur = _swingLen > 0f ? _swingLen : P.SwingSeconds;
                    actLock = sLeft > 0f ? (sLeft + swingDur) : swingDur;
                }
                var oneHits = new List<int>(_mT.Count);
                for (int ti = 0; ti < _mT.Count; ti++)
                {
                    oneHits.Add(OneHitOf(server, player, ti < _mF.Count ? _mF[ti] : null, now));
                }
                var gNow = GroundNow(server, player, sense, now);
                int dotWin = sense.DotNow > 0 ? Math.Min(sense.DotNow, sense.DotPerTick > 0 ? sense.DotPerTick : sense.DotNow) : 0;
                AICombatMany.EvaluateShortWindow(sense.Me.x, sense.Me.z, P.Walk * sense.MySlow, gNow, _mT, oneHits, sense.Hp, dotWin, actLock, _mm, P, out overlapFatal, out exitClosing, out int ovDmg, out openExits);
                if (openExits >= 2 && _mm.IsRepositioning(now))
                {
                    _mm.ClearReposition();
                    if (_mReposActive) { _mReposActive = false; AIPlayerSpikeMod.Log($"COMBAT-SCRIPT many reposition end fight=#{_st.FightN} why=recovered"); }
                }
                if (overlapFatal) overlapWhy = $"겹침 합 피해 {ovDmg} ≥ 체력 {sense.Hp}(행동잠금 {AIFmt.F(actLock, 2)}초, 공용 회피 없음)";
                if (exitClosing) exitClosingWhy = $"마지막 탈출구 닫힘 직전(열린 방향 {openExits}, 다음 창 0)";
            }
            bool immHit = activeHazards > 0;
            var call = AICombatRules.Escape(server, player, target, sense, _st, now, others, AIBrain.CombatScriptSeen, overlapFatal, overlapWhy, exitClosing, exitClosingWhy, immHit);
            if (call.Health && (_st.FleeRetry || _st.HoldNoStrike && !_st.HasArm && _st.CannotFlee(now))) call = CombatCall.None;
            if (AICombatDecide.Acts(call, P)) { ManyEnd(now, "leave"); return Leave(server, player, sense, target, "이탈 규칙(여럿) — " + call.Why + " (규칙 " + call.Rule + ")", now, call.Health, false, call.Unwinnable, call.UnwinnableFoe, noDamage: call.Rule == "no-damage"); }
            if (exitClosing && _st.HitsICanTakeNow > P.EscapeMaxHitsToLeave)
            {
                bool wasRepos = _mm.IsRepositioning(now);
                _mm.StartReposition(now, P);
                _mReposActive = true;
                if (!wasRepos)
                    AIPlayerSpikeMod.Log($"COMBAT-SCRIPT many reposition start fight=#{_st.FightN} hitsICanTake={_st.HitsICanTakeNow} openExits={openExits} max={P.ManyRepositionMaxSeconds:F1}s");
            }
        }
        var eat = EatStep(server, player, sense, target, now);
        // a shot to be walked out of and an attack to be dodged come before the approach (the pass-by and the frame below answer them)
        bool dodgeFirst = _mLiveRangeDodge || _mT.Exists(t => t.Hazard);
        if (GuardApproachStep(server, player, now, sense, target, eat, dodgeFirst, out var gaIn)) return gaIn;
        if (TryPassByBossDodge(server, player, sense, eat, now, out var passOut)) return passOut;
        if (!_st.GuardOnly && TrySideTellDodge(server, player, sense, null, eat, now, out var sideOut, onlyNonMine: true)) return sideOut;
        if (AIPrecisionTacticRuntime.PrepareMany != null)
        {
            var previousHeld = AIBrain.CombatScriptHeld;
            int chosen = AIPrecisionTacticRuntime.PrepareMany(eat.Active);
            if (chosen >= 0)
            {
                if (_st.GuardOnly && previousHeld != AIBrain.CombatScriptHeld)
                    ManyThreats(server, player, now, sense, hurt);
                foreach (var foe in _mF) if (foe.E.Index == chosen) { target = foe; break; }
            }
        }

        // ---- the frame
        uint st0 = 0; float cdLeft = _st.Ranged ? RangedLeft(server, player, out st0) : 0f;
        float swingLeft = 0f, swingLen = 0f; try { AIMotion.Swing(server, player, out swingLeft, out swingLen, out _); } catch { }
        if (swingLen > 0f) _swingLen = swingLen;
        _slot = _st.Ranged ? _st.RangedSlot : _st.MeleeSlot;
        bool handReady = !eat.Active && _slot >= 0 && _slot < 10 && AIBody.HeldHotbarSlot(em, player) == _slot;
        var g = GroundNow(server, player, sense, now);
        bool recoilOk = true;
        if (target != null && _st.Ranged) { var aim0 = target.Pos.xz - sense.Me.xz; recoilOk = AICombatFire.RecoilClear(g, sense.Me.x, sense.Me.z, aim0.x, aim0.y, _st.RangedRecoil, P); }
        bool noArmHold = _st.HoldNoStrike && !_st.Ranged && _st.MeleeSlot < 0;   // no weapon and no way to run: dodge and walk away only
        bool strikeKnown = AICombatMany.StrikeOf(_mT, AICombatMany.Urgent(_mT), _rLast.Dodging) >= 0;
        // a shot to be walked out of is weighed against every wind-up near me, also of an enemy that is after a mate and none of the threats
        if (strikeKnown || _mLiveRangeDodge) TellsNow(server, player, sense, now);
        bool weighed = strikeKnown || _mLiveRangeDodge && _tells.Count > 0;
        bool safeCombat = _st.IsSafeCombat(now, P);
        if (_st.WasSafeCombat && !safeCombat) _st.RestartProgressClock(now);
        _st.WasSafeCombat = safeCombat;
        if (_mReposActive && !_mm.IsRepositioning(now))
        {
            _mReposActive = false;
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT many reposition end fight=#{_st.FightN} why=cap");
        }
        bool bossFleeCanCounter = bossFleeRetry && HasValidBossFleeCounterArm(server, player) && !_st.HoldNoStrike && !_st.FleePending(now);
        var fin = new ManyFrameIn
        {
            Now = now, MeX = sense.Me.x, MeY = sense.Me.z, WalkEff = P.Walk * sense.MySlow, T = _mT, G = g,
            DodgeWalk = weighed ? RealWalkNow(server, player, sense, now) : -1f, SwingLeft = swingLeft, Tells = weighed ? _tells : null,
            ShotCost = _rLast.Dodging || strikeKnown && _rLiveProjs.Count > 0 ? (x, y) => ShotCost(server, player, sense, now, new float2(x, y), backToo: false) : (Func<float, float, int>)null,
            LineFrom = _st.Ranged ? (Func<int, float, float, bool>)((tid, fx, fy) => ManyLineFrom(server, player, sense, now, tid, fx, fy)) : null,
            CanShoot = _st.Ranged && handReady && cdLeft <= 0.02f && recoilOk && !eat.Active, ShootMax = _st.Fire.Max(P),
            InMelee = !_st.Ranged && !noArmHold, MeleeWalking = !_st.Ranged && _mMeleeWalked, HasMelee = _st.MeleeSlot >= 0 || AllowBareHand(target), ArmOk = ManyArmOk(server, player), SwitchBacks = _st.SwitchBacks, SinceSwap = now - _st.SwapAt,
            NoStrike = (_st.FleeRetry && !bossFleeCanCounter) || noArmHold || _st.FleePending(now), NoCornerMelee = _st.HoldNoStrike || _st.RangedKiteOnly,
            Reposition = _mm.IsRepositioning(now),
            SafeRetreat = safeCombat || bossFleeCanCounter,
            HitsICanTake = (_st.GuardOnly || _st.HitsICanTakeNow == int.MaxValue || _st.HitsICanTakeNow <= 0) ? 0 : _st.HitsICanTakeNow,
        };
        int prevTargetId = _mm.TargetId;
        var o = AICombatMany.Frame(fin, _mm, P);
        LogSafeCombatChange(safeCombat, _mm.SafeCornered);
        if (_mReposActive && !_mm.IsRepositioning(now))
        {
            _mReposActive = false;
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT many reposition end fight=#{_st.FightN} why=noWay");
        }
        _st.Dodging = o.Dodging;
        AICombatSense.Foe tf = null;
        if (o.TargetId >= 0) foreach (var f in _mF) if (f.E.Index == o.TargetId) { tf = f; break; }
        bool targetSwitched = tf != null && tf.E.Index != prevTargetId;
        if (targetSwitched) _mLine.Remove(tf.E);
        if (tf != null && (target == null || tf.E != target.E)) AIBrain.CombatScriptSetHeld(tf.E);
        if (ManyTrackMeleeAndMisses(server, player, sense, tf, now, out var manyMissOut)) return manyMissOut;
        // ranged-only help with no way left to keep off the enemy is no longer safe
        if (_st.GuardOnly && _st.RangedKiteOnly && o.Mode == ManyMode.Cornered)
        {
            if (_st.BaseFight)
            {
                _st.RangedKiteOnly = false;
                if (ToMelee(server, player, tf ?? target, now, "guard-many-corner"))
                    return BodyInput.Idle;
            }
            return HandleGuardApproachFail(server, player, sense, target, "동료 돕기 원거리 궁지", now, allowAltDetour: false);
        }
        // the switches (3.6)
        if (o.ToMelee && ToMelee(server, player, tf, now, "many-corner"))
        {
            _mSwitches++;
            if (_st.WeaponSlot >= 0 && _st.WeaponSlot < 10) _slot = _st.WeaponSlot;
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT many switch fight=#{_st.FightN} to=melee why=many-corner corner={o.CornerWhy} run={o.Run:F1} backs={_st.SwitchBacks} near={o.NearN} {AICombatMany.WhereText(sense.Me.x, sense.Me.z, _mT, o)} (⑥r 3.6)");
            if (!o.Dodging) return BodyInput.Idle;
        }
        if (o.ToRanged && ManyReopen(server, player, now)) { _mSwitches++; AIPlayerSpikeMod.Log($"COMBAT-SCRIPT many switch fight=#{_st.FightN} to=ranged why={(o.NoReach ? "noReach" : "reopen")} run={o.Run:F1} backs={_st.SwitchBacks} {AICombatMany.WhereText(sense.Me.x, sense.Me.z, _mT, o)} (⑥r 3.6)"); return BodyInput.Idle; }

        var bi = BodyInput.Idle;
        if (eat.Active) bi.slot = eat.Slot; else if (_slot >= 0 && _slot < 10) bi.slot = _slot;
        if (tf != null) bi.face = AIBody.DirTo(sense.Me, tf.Pos.xz);
        // A shot to be walked out of goes before the stand and the kite, whoever shot it, and before a dodge that has no way out of its line.
        if (_mLiveRangeDodge && math.lengthsq(_mLiveRangeMove) > 1e-6f && (o.Mode != ManyMode.Dodge || o.MoveX * o.MoveX + o.MoveY * o.MoveY <= 1e-6f))
        {
            NoteLiveDodgeUsed("many", sense.Hp);
            bi.move = Walk(server, player, sense, _mLiveRangeMove, now, 3);
            if (math.lengthsq(bi.move) > 1e-6f) bi.face = bi.move;
            bi.primary = false;
            bi.secondary = eat.Active && eat.Secondary;
            return bi;
        }
        var want = new float2(o.MoveX, o.MoveY);
        float walkInReach = 0f;   // > 0: the walk goes up to the enemy to help against, to strike it from this far — round what is between
        FireLineOut freshLine = default;
        bool hasFreshLine = _st.Ranged && tf != null;
        if (hasFreshLine) freshLine = FireNow(server, player, sense, tf, now);
        bool switchLineBlocked = targetSwitched && hasFreshLine && !freshLine.Open;
        float2 escDirF = float2.zero;
        bool hasEscDirF = bossFleeRetry && BossFleeEscapeDir(sense, out escDirF);
        bool allowBossFleeCounterNow = bossFleeCanCounter && IsBossFleeBlockingMeleeAdd(tf, sense, hasEscDirF ? escDirF : float2.zero, hasEscDirF, P);
        if (o.Mode == ManyMode.Melee && tf != null)
        {
            if (o.Repositioning)
            {
                bi.primary = false;
                want = new float2(o.MoveX, o.MoveY);
                _mMeleeWalked = false;
            }
            else if (o.SafeRetreatStep)
            {
                bool canSwing = handReady && o.MeleeStrikeOk && !eat.Active && !_st.HoldNoStrike && (!_st.FleeRetry || allowBossFleeCounterNow) && !_st.FleePending(now);
                var mo = ManyMeleeStep(server, player, now, sense, tf, canSwing, swingLeft, hurt, safeRetreat: true, fallbackAway: new float2(o.MoveX, o.MoveY), allowBossFleeCounter: allowBossFleeCounterNow);
                bi.primary = mo.primary && canSwing;
                want = mo.move; if (math.lengthsq(mo.face) > 1e-6f) bi.face = mo.face;
                _mMeleeWalked = false;
            }
            else
            {
                // the melee weapon (cornered): the 1:1 body of the target's kind; another threat's hazard is the frame's dodge (o.Dodging) above it
                bool canSwing = handReady && o.MeleeStrikeOk && !(bossFleeRetry && o.MeleeRelaxed) && !eat.Active && !_st.HoldNoStrike && (!_st.FleeRetry || allowBossFleeCounterNow) && !_st.FleePending(now);
                var mo = ManyMeleeStep(server, player, now, sense, tf, canSwing, swingLeft, hurt, allowBossFleeCounter: allowBossFleeCounterNow);
                bi.primary = mo.primary && canSwing;
                want = mo.move; if (_st.GuardOnly) walkInReach = mo.walkInReach; if (math.lengthsq(mo.face) > 1e-6f) bi.face = mo.face;
                _mMeleeWalked = math.lengthsq(mo.move) > 1e-6f;
            }
        }
        else
        {
            _mMeleeWalked = false;
            _mGuessSwingSeq = AIMotion.SwingSeq; _mGuessPressAt = -99f;
            bi.primary = o.Shoot && !eat.Active && (!_st.FleeRetry || allowBossFleeCounterNow);
            if (switchLineBlocked) bi.primary = false;
            if (bossFleeRetry && bi.primary && tf != null && ((hasFreshLine && freshLine.EnemyBetween) || BossBlocksLineToTarget(sense, tf))) bi.primary = false;
            if (now == _shSwapAt) bi.primary = false;
            if (o.Dodging && tf != null && _mT[o.DodgeBy].Kind == ManyKind.Shooter && math.lengthsq(want) < 1e-6f) bi.primary = false;
            Aim(ref bi, sense, tf);
        }
        if (o.Dodging && o.Mode != ManyMode.Melee) bi.primary = false;
        if (_st.BaseFight && !_st.Ranged && _st.MeleeMissRepositioning && tf != null && AIBrain.EntityKey(tf.E) == _st.MeleeMissTarget && o.Mode != ManyMode.Dodge)
        {
            bi.primary = false;
            want = math.lengthsq(want) > 1e-6f ? want : (tf.Pos.xz - sense.Me.xz);
            walkInReach = _st.BareHand ? P.BareHandSwingReach : P.SwingReach;
        }
        if (_st.BossFlee && tf != null && tf.Kind != null && tf.Kind.Boss) bi.primary = false;
        bi.secondary = eat.Active && eat.Secondary;
        EatLock(server, player, new CombatBodyOut { Primary = bi.primary }, handReady, swingLeft, swingLen, now);
        TrackMeleeSwing(server, player, eat.Active, tf, now);
        if (hasFreshLine)
        {
            if (_st.GuardOnly) UpdateKiteLineShut(freshLine.Open, now);
            bool shotGo = o.Shoot && !switchLineBlocked;
            ShotWatch(server, player, now, sense, tf, st0, handReady, freshLine, new CombatBodyOut { State = shotGo ? CombatBodyState.Strike : CombatBodyState.Bait, ShotWhy = switchLineBlocked ? "line" : o.ShotWhy, Primary = shotGo });
        }
        float wx = want.x, wy = want.y;
        if (walkInReach <= 0f && AICombatMany.FilterClearMove(o.Dodging, RangeKeepsClear(sense, want), ref wx, ref wy)) want = new float2(wx, wy);
        _st.Dodging = o.Dodging || _mLiveRangeDodge;
        bool floorEsc = ApplyCombatFloorEscape(server, player, sense, tf ?? target, now,
            o.Mode == ManyMode.Dodge || o.Dodging || _mLiveRangeDodge || _rLast.Dodging, ref want, ref bi.primary);
        if (floorEsc) walkInReach = 0f;
        if (math.lengthsq(want) > 1e-6f)
        {
            bi.move = floorEsc ? Walk(server, player, sense, want, now, avoidHazard: false)
                : walkInReach > 0f ? WalkToAttack(server, player, sense, tf, want, walkInReach, now)
                : o.MoveAsIs ? Walk(server, player, sense, want, now, 1)
                : Walk(server, player, sense, want, now, o.DodgeAsIs ? 1 : o.Dodging ? 3 : 5);
            // the step as the walk turned it: the shot has the last word, but over a dodge that weighed it, or one of a larger hit
            int shotLeft = o.Dodging && o.DodgeAsIs || !_rLast.Dodging && _rLiveProjs.Count == 0 ? 0 : ShotCost(server, player, sense, now, bi.move, backToo: !o.Dodging);
            if (shotLeft > 0 && !(o.Dodging && (o.DodgeBy >= 0 && o.DodgeBy < _mF.Count && OneHitOf(server, player, _mF[o.DodgeBy], now) > shotLeft)))
            {
                if (_mLiveRangeDodge) { NoteLiveDodgeUsed("many", sense.Hp); bi.move = Walk(server, player, sense, _mLiveRangeMove, now, 3); }
                else { bi.move = float2.zero; StopWalk(); }
            }
            if (o.Dodging && math.lengthsq(bi.move) > 1e-6f && !bi.primary) bi.face = bi.move;
        }
        else StopWalk();
        if (o.Mode == ManyMode.Melee && tf != null) _mMeleeWalked = !o.Repositioning && !o.SafeRetreatStep && math.lengthsq(bi.move) > 1e-6f;
        ManyLines(o, now, sense, tf, bi.move);
        return bi;
    }

    // the threats of this frame (design 3.1): those that target me, and those of the last heavy observation fighting within ManyThreatTiles;
    // farther than ManyDropTiles left out. Each one's own body read for its hazard (DodgeOnly), its dodge way and its area.
    private void ManyThreats(World server, Entity player, float now, AICombatSense.Reads sense, bool hurt)
    {
        var P = CombatScriptParams.Default;
        _mT.Clear(); _mF.Clear();
        var g = GroundNow(server, player, sense, now);
        // the straight shot's dodge (the most urgent shooter, AICombatScriptSkill.Range.cs) — once a frame
        bool rd = false; float2 rdm = float2.zero;
        try { rd = RangeDodge(server, player, now, sense, "many", out rdm); } catch { rd = false; }
        _mLiveRangeDodge = rd && !_rLast.Waits && math.lengthsq(rdm) > 1e-6f;
        _mLiveRangeMove = _mLiveRangeDodge ? rdm : float2.zero;
        int shotPer = _st.Ranged
            ? EstimateSlotPerHit(server, player, _st.RangedSlot, now)
            : (_st.MyHitN > 0 ? Math.Max(1, _st.MyHitSum / _st.MyHitN) : EstimateSlotPerHit(server, player, _st.MeleeSlot, now, _st.BareHand));
        float swingRest = 0f; try { AIMotion.Swing(server, player, out swingRest, out _, out _); } catch { swingRest = 0f; }
        bool bossFleeRetry = _st.BossFlee && _st.FleeRetry;
        float2 escDir = float2.zero;
        bool hasEscDir = bossFleeRetry && BossFleeEscapeDir(sense, out escDir);
        foreach (var f in sense.Foes)
        {
            if (f.Hp <= 0) continue;
            bool on = f.TargetsMe || AICombatScript.HitTargetsMe(false, f.HitMeAt > -900f ? now - f.HitMeAt : -1f, P);
            bool lately = now - f.TargetsMeAt < P.HoldOffTargetSeconds;
            // a guard fight strikes the held enemy only (the body never turns from it by itself: GuardSettle); the others to help against, and
            // any other near one while it attacks, are still dodged
            bool guardT = _st.GuardOnly && GuardHelpables(server, player, sense, now).Contains(f);
            bool inBasePos = AIWayLayer.Memory.InBase(f.Pos.x, f.Pos.z);
            bool stuckPassed = AIApproachRules.IsStuckPassed(f.E, now);
            bool baseFoe = _st.IsBaseFoe(AIBrain.EntityKey(f.E)) && (f.Kind == null || !f.Kind.Boss)
                && !stuckPassed
                && (inBasePos || on || lately || guardT || AIBrain.CombatScriptBaseFoeEngaged(f.E, now));
            bool heldCommitPursuit = f.E == AIBrain.CombatScriptHeld && CommitKind(f) && AICombatCommit.KeepsHeldPursuit(true, true, f.Dist, P.RangedSenseTiles, now - Math.Max(f.TargetsMeAt, f.HitMeAt), CommitView(f, player, out _), CommitProfileOf(f));
            if (!baseFoe && f.Dist > P.ManyDropTiles) continue;
            bool attacksNear = _st.GuardOnly && f.Dist <= P.ManyThreatTiles && (f.Phase != 0 || f.JumpPhase == CombatJumpPhase.Windup || f.JumpPhase == CombatJumpPhase.Air || ChargeOn(f, player));
            bool bossFleeInclude = bossFleeRetry && !f.Blocked && (f.Dist <= P.ManyThreatTiles + P.BossFleeManyExitPadTiles || (f.Kind != null && f.Kind.Boss && f.Dist <= P.ManyDropTiles));
            if (!on && !lately && !guardT && !attacksNear && !baseFoe && !heldCommitPursuit && !bossFleeInclude && !(f.Dist <= P.ManyThreatTiles && AIBrain.CombatScriptIsThreat(f.E))) continue;
            bool guardBase = baseFoe && !_st.GuardOnly && AIBrain.CombatScriptIsGuarding(f.E);
            bool baseIdleTargetOk = false;
            if (baseFoe && !on && !lately && !guardT && !_st.GuardOnly)
            {
                baseIdleTargetOk = true;
                for (int hi = 0; hi < sense.Foes.Count; hi++)
                {
                    var hf = sense.Foes[hi];
                    if (hf == null || hf.Hp <= 0) continue;
                    bool hfMine = hf.TargetsMe || AICombatScript.HitTargetsMe(false, hf.HitMeAt > -900f ? now - hf.HitMeAt : -1f, P) || now - hf.TargetsMeAt < P.HoldOffTargetSeconds;
                    if (hfMine || (!guardBase && AIBrain.CombatScriptIsGuarding(hf.E)))
                    { baseIdleTargetOk = false; break; }
                }
            }
            bool dodgeOnlySide = !on && !lately && !guardT && !baseIdleTargetOk && !heldCommitPursuit;
            bool bossExcluded = bossFleeRetry && f.Kind != null && f.Kind.Boss;
            bool nonBlockingAdd = bossFleeRetry && !IsBossFleeBlockingMeleeAdd(f, sense, escDir, hasEscDir, P);
            var k = bossExcluded ? (f.Kind.Melee ? ManyKind.Melee : ManyKind.Unknown) : ManyKindOf(server, f);
            var t = new ManyThreat { Id = f.E.Index, Name = f.Name, Kind = k, X = f.Pos.x, Y = f.Pos.z, Dist = f.Dist, Hp = f.Hp, TargetsMe = on, NoTarget = (_st.GuardOnly && f.E != AIBrain.CombatScriptHeld) || dodgeOnlySide || bossExcluded || nonBlockingAdd || stuckPassed, HitIn = 99f };
            bool nonMeleeBody = k != ManyKind.Jump && k != ManyKind.Charge
                && !(k == ManyKind.Guess && (_mGuessJump.Contains(f.E) || _mGuessCharge.Contains(f.E)));
            t.NoMelee = nonMeleeBody && f.Kind != null && AICombatMany.IsNoMelee(f.Kind.Known, f.Kind.Melee,
                ManyMeleeDisabled(server, f), f.Kind.Jump, f.Kind.Charge, f.Kind.Touch);
            t.Chase = f.Kind != null && f.Kind.Chase > 0f ? f.Kind.Chase : P.FoeChaseFallback;
            t.HitsLeft = shotPer > 0 ? (f.Hp + shotPer - 1) / shotPer : f.Hp;
            if (on) _mNotOnMe.Remove(f.E); else if (!_mNotOnMe.ContainsKey(f.E)) _mNotOnMe[f.E] = now;
            bool notOnMe = _mNotOnMe.TryGetValue(f.E, out float since) && now - since >= P.NotTargetingOpenSeconds;
            t.LineOpen = ManyLineOpen(server, player, sense, f, now);
            float reach = f.Kind != null && f.Kind.Reach > 0f ? f.Kind.Reach : P.FoeReachFallback;
            // a guessed kind whose jump the jump body reads: its hazard, dodge and area are the jump kind's (t.Kind stays Guess: struck between its jumps, ManyMeleeStep)
            switch (k == ManyKind.Guess && _mGuessJump.Contains(f.E) ? ManyKind.Jump : k)
            {
                case ManyKind.Jump:
                {
                    t.NoOneShot = true;
                    var J = JumpOf(f);
                    if (!_mJump.TryGetValue(f.E, out var jm)) { jm = new CombatJumpMemory(); _mJump[f.E] = jm; }
                    var jo = AICombatJump.Step(JumpIn(server, player, now, sense, f, false, 0f, true, true), jm, J);
                    t.Zone = J.Range; t.Danger = J.Range; t.Band = AICombatMany.ManyBand(ManyKind.Jump, f.Zone, J.Range, P);
                    bool moves = jo.Dodging && (jo.MoveX * jo.MoveX + jo.MoveY * jo.MoveY) > 1e-6f;
                    t.Hazard = moves; t.PreferX = jo.MoveX; t.PreferY = jo.MoveY; t.Need = J.ClearTiles + J.ClearPad; t.HitIn = f.JumpLeft >= 0f ? f.JumpLeft : 0.2f; t.HitInConfirmed = f.JumpLeft >= 0f;
                    bool air = f.JumpHasLand && now - f.JumpAirAt < 2f;
                    t.AreaX = air ? f.JumpLand.x : f.Pos.x; t.AreaY = air ? f.JumpLand.y : f.Pos.z; t.AreaR = air ? J.ClearTiles : J.Range;
                    t.ShotGateOk = AICombatFire.JumpShotOk(f.JumpPhase, f.JumpLeft, J); t.MeleeQuiet = t.ShotGateOk;
                    if (jo.Dodging) _st.Jumps += jo.AirStart ? 1 : 0;
                    break;
                }
                case ManyKind.Charge:
                {
                    var cp = CommitProfileOf(f);
                    var v = CommitView(f, player, out int n);
                    bool live = ApplyChargeDodge(now, sense, f, g, hurt, cp, v, n, ref t, out var co);
                    t.Zone = P.KeepChargeMin; t.Danger = P.KeepShotMinTiles; t.Band = AICombatMany.ManyBand(k, f.Zone, 0f, P);
                    t.AreaX = f.Pos.x; t.AreaY = f.Pos.z; t.AreaR = 1.2f;
                    t.Window = AICombatMany.ChargeWindow(v, cp);
                    t.ShotGateOk = AICombatMany.ChargeShotGateOk(co.State, v, cp, f.Dist, t.LineOpen, _st.Fire.Max(P), P);
                    t.HasGlobalGate = true;
                    t.GlobalShotGateOk = AICombatMany.ChargeGlobalShotGateOk(v, cp, f.Dist, notOnMe, t.LineOpen, P, AICombatCommit.ChargePassed(v, new V2(sense.Me.x, sense.Me.z), cp));
                    t.MeleeQuiet = !live;
                    break;
                }
                case ManyKind.Unknown:   // unsupported threat kind (such as a boss): kept out of only
                    t.Zone = P.UnknownAvoid; t.Danger = P.UnknownAvoid; t.Band = P.UnknownAvoid; t.ShotGateOk = true; t.MeleeQuiet = true;
                    break;
                case ManyKind.Guess:   // a kind no body reads (a GuessJump kind is read above): a melee one with guessed values (GuessZone, FoeChaseFallback); a GuessShot kind's shot below
                default:   // melee (and a straight shooter's melee)
                {
                    var r = AICombatSense.ReadOf(f, sense, now);
                    float zone = k == ManyKind.Guess ? GuessZone(f, sense, P) : f.Zone;
                    if (k == ManyKind.Guess) t.Chase = P.FoeChaseFallback;
                    var h = AICombatScript.TimeToHit(r, P);
                    bool attacking = h.Case == CombatHitCase.Tell || h.Case == CombatHitCase.Striking;
                    bool wasMine = _mm.LastDodgeBy == t.Id;
                    t.Zone = zone; t.Danger = zone; t.Band = AICombatMany.ManyBand(k, zone, 0f, P);
                    t.Hazard = attacking && f.Dist <= zone + P.DodgeReachPad + (wasMine ? P.DodgeEdgeHold : 0f);
                    t.HitIn = h.T >= 0f && !float.IsInfinity(h.T) ? h.T : 99f;
                    t.HitInConfirmed = attacking && h.T >= 0f && !float.IsInfinity(h.T);
                    t.StrikeIn = f.Phase == 1 && f.PhaseLeft > 0f ? f.PhaseLeft : 0f;
                    float ax = sense.Me.x - f.Pos.x, ay = sense.Me.z - f.Pos.z; t.PreferX = ax; t.PreferY = ay;
                    t.Need = Math.Min(P.DodgeMaxTiles, Math.Max(1f, zone - f.Dist + 0.3f));
                    t.AreaX = f.Pos.x; t.AreaY = f.Pos.z; t.AreaR = zone + (attacking ? 0.3f : 0f);
                    bool isGuessShot = k == ManyKind.Guess && _mGuessShot.Contains(f.E);
                    if (isGuessShot || (k == ManyKind.Guess && f.Kind != null && !f.Kind.Melee)) t.NoOneShot = true;
                    t.ShotGateOk = isGuessShot || t.NoMelee
                        ? AICombatMany.GuessShotGateOk(f.RangePhase, notOnMe)
                        : AICombatMany.MeleeGateOk(r, f.Dist, zone, reach, t.Chase, 0f, notOnMe, P);
                    t.MeleeQuiet = k == ManyKind.Guess && _mGuessBlind.Contains(f.E) || AICombatMany.MeleeGateOk(r, f.Dist, zone, reach, t.Chase, swingRest, notOnMe, P, (_swingLen > 0f ? _swingLen : P.SwingSeconds) + P.Margin);
                    // a straight shooter, and a guessed kind whose only attack is a straight shot: the shot's lane and its dodge
                    if (k == ManyKind.Shooter || k == ManyKind.Guess && _mGuessShot.Contains(f.E))
                    {
                        if (f.ShotHasLine && now - f.ShotAt < 1.5f) { t.HasLane = true; t.LaneX = f.ShotFrom.x; t.LaneY = f.ShotFrom.y; t.LaneDX = f.ShotDir.x; t.LaneDY = f.ShotDir.y; t.LaneW = 0.6f; }
                        else if (f.RangeAimMe && f.RangeHasLine && f.RangePhase != RangePhase.Ready) { t.HasLane = true; t.LaneX = f.RangeFrom.x; t.LaneY = f.RangeFrom.y; t.LaneDX = f.RangeDir.x; t.LaneDY = f.RangeDir.y; t.LaneW = 0.6f; }
                        AICombatMany.ApplyRangeDodgeThreat(ref t, rd, f.E == _rShooter, _rLast.Waits, rdm.x, rdm.y);
                    }
                    // Mixed non-boss charger: apply the shared sideways charge dodge when a charge is watched.
                    if (k == ManyKind.Guess && _mGuessCharge.Contains(f.E))
                    {
                        t.NoOneShot = true;
                        var cp = CommitProfileOf(f);
                        var v = CommitView(f, player, out int n);
                        if (v != null && ApplyChargeDodge(now, sense, f, g, hurt, cp, v, n, ref t, out _))
                        {
                            t.ShotGateOk = false; t.MeleeQuiet = false;
                        }
                    }
                    break;
                }
            }
            _mT.Add(t); _mF.Add(f);
        }
    }

    // Runs Commit(DodgeOnly) for a pure or mixed charger threat and fills its lane, hazard, and stand-clear fields.
    private bool ApplyChargeDodge(float now, AICombatSense.Reads sense, AICombatSense.Foe f, CombatGround g, bool hurt, CommitProfile cp, ChargeView v, int n, ref ManyThreat t, out CommitBodyOut co)
    {
        if (!_mCommit.TryGetValue(f.E, out var cm)) { cm = new CommitBodyMemory(); _mCommit[f.E] = cm; }
        co = AICombatCommit.Step(new CommitBodyIn { Now = now, Me = new V2(sense.Me.x, sense.Me.z), HasTarget = true, Foe = new V2(f.Pos.x, f.Pos.z), View = v, ChargeN = n, CapOff = v != null && v.capOff, Ground = g, HandReady = false, HurtNow = hurt, Mode = CommitMode.DodgeOnly, FoeId = f.E.Index }, cm, cp);
        bool live = v != null && (v.phase == ChargePhase.Anticipation || v.phase == ChargePhase.Charging);
        if (live && v.dir.x * v.dir.x + v.dir.y * v.dir.y > 1e-6f) { t.HasLane = true; t.LaneX = v.pos.x; t.LaneY = v.pos.y; t.LaneDX = v.dir.x; t.LaneDY = v.dir.y; t.LaneW = cp.HitReach + 0.3f; }
        if (co.Dodge)
        {
            t.Hazard = true;
            t.StandClear = co.State == CommitBodyState.Side && co.MoveX == 0f && co.MoveY == 0f;
            t.PreferX = co.MoveX; t.PreferY = co.MoveY; t.Need = cp.SideFreeNeed; t.StrikeIn = 0f;
            if (v != null && v.phase == ChargePhase.Charging) { t.HitIn = 0f; t.HitInConfirmed = true; }
            else if (v != null && v.phase == ChargePhase.Anticipation && v.phaseElapsed >= 0f)
            {
                t.HitIn = Math.Min(t.HitIn, Math.Max(0f, cp.Anticipation - v.phaseElapsed));
                t.HitInConfirmed = true;
            }
            else t.HitIn = Math.Min(t.HitIn, 0.3f);
        }
        return live;
    }

    // One hit of this enemy on me as the fight reckons it, without the burn a shot leaves; 0: not reckoned. Reckoned once a frame.
    private readonly Dictionary<Entity, (int hit, int burn)> _oneHit = new Dictionary<Entity, (int hit, int burn)>(); private float _oneHitAt = -99f;
    private int OneHitOf(World server, Entity player, AICombatSense.Foe foe, float now, bool burn = false)
    {
        if (foe == null || foe.Kind == null) return 0;
        if (_oneHitAt != now) { _oneHitAt = now; _oneHit.Clear(); }
        if (_oneHit.TryGetValue(foe.E, out var h)) return burn ? h.hit + h.burn : h.hit;
        var fo = AICombatRules.TakenOf(server, player, foe, _st, now, AIBrain.CombatScriptSeen(foe.E.Index));
        if (fo.Ok && fo.Taken.OneHit > 0) { h.burn = Math.Max(0, Math.Min(fo.Taken.OneHit, fo.Taken.Dot)); h.hit = fo.Taken.OneHit - h.burn; }
        _oneHit[foe.E] = h;
        return burn ? h.hit + h.burn : h.hit;
    }

    // The attacks foretold near me (AIBrain.ReadTells), each with its enemy's one hit; `except`: that enemy's are left out.
    private readonly List<AIHazardStep.NonCombatTellThreat> _tells = new List<AIHazardStep.NonCombatTellThreat>(8);
    private void TellsNow(World server, Entity player, AICombatSense.Reads sense, float now, int except = -1)
    {
        AIBrain.ReadTells(player, sense, false, _tells);
        for (int i = _tells.Count - 1; i >= 0; i--)
        {
            var t = _tells[i];
            if (t.EntityId == except) { _tells.RemoveAt(i); continue; }
            foreach (var f in sense.Foes) if (f.E.Index == t.EntityId) { t.Hit = OneHitOf(server, player, f, now); break; }
            _tells[i] = t;
        }
    }

    private bool ManyMeleeDisabled(World server, AICombatSense.Foe f)
    {
        try
        {
            return f.Kind != null && f.Kind.Melee && server.EntityManager.HasComponent<MeleeAttackStateCD>(f.E)
                && server.EntityManager.GetComponentData<MeleeAttackStateCD>(f.E).isDisabled;
        }
        catch { return false; }
    }

    // the body kind of one enemy (AICombatMany.KindOf over the safety valve's reading), once per entity
    private ManyKind ManyKindOf(World server, AICombatSense.Foe f)
    {
        if (_mKind.TryGetValue(f.E, out var k)) return k;
        try
        {
            var th = AICombatSense.ThreatOf(server.EntityManager, f.E, f.Id);
            k = AICombatMany.KindOf(th);
            if (k == ManyKind.Guess && (!th.Known || !th.Melee)) _mGuessBlind.Add(f.E);
            if (AICombatMany.GuessJump(th)) GuessJumpSeen(f);
            if (AICombatMany.GuessShot(th)) GuessShotSeen(f);
            if (AICombatMany.GuessCharge(th)) GuessChargeSeen(f);
        }
        catch { k = ManyKind.Guess; _mGuessBlind.Add(f.E); }
        _mKind[f.E] = k; return k;
    }
    // the line to one threat: active target uses FireNow immediately; other threats use the 0.3 s cache
    private bool ManyLineOpen(World server, Entity player, AICombatSense.Reads sense, AICombatSense.Foe f, float now)
    {
        if (_st.Ranged && (f.E.Index == _mm.TargetId || _mm.TargetId < 0))
        {
            try { return FireNow(server, player, sense, f, now).Open; } catch { return false; }
        }
        bool known = _mLine.TryGetValue(f.E, out var l);
        if (known && now - l.at < 0.3f) return l.open;
        bool open = true;
        try { GroundNow(server, player, sense, now); open = FireLineOf(server, player, sense, f, _st.Fire, now).Open; } catch { open = false; }
        // 검수 1 사소 3: the first read of each threat is stamped a little apart (its next read falls on another frame than the others')
        _mLine[f.E] = (known ? now : now - 0.05f * (_mLine.Count % 6), open); return open;
    }
    // Evaluates straight-shot line-of-sight from a candidate cell to a tracked threat by entity index.
    private bool ManyLineFrom(World server, Entity player, AICombatSense.Reads sense, float now, int targetId, float fromX, float fromY)
    {
        for (int k = 0; k < _mF.Count; k++)
            if (_mF[k].E.Index == targetId)
                return FireLineFrom(server, player, sense, _mF[k], _st.Fire, now, fromX, fromY).Open;
        return false;
    }
    private bool ManyAllOff(float now, CombatScriptParams P)
    {
        foreach (var f in _mF) if (!AICombatScript.OffTarget(f.TargetsMe, f.TargetsMeAt, StartTime, now, P)) return false;
        return true;
    }
    private bool ManyArmOk(World server, Entity player)
    {
        if (_st.RangedSlot < 0) return false;
        try { var a = AICombatArms.RangedAt(server, player, _st.RangedSlot); return AICombatFire.RangedOk(a, out _) && !AICombatFire.Worn(a, CombatScriptParams.Default); } catch { return false; }
    }
    // 3.6 (I2): back to the ranged weapon (ToRangedMaybe is not used: its reason test is 1:1's)
    private bool ManyReopen(World server, Entity player, float now)
    {
        if (_st.RangedSlot < 0 || _st.RangedSlot >= 10) return false;
        _st.Ranged = true; _st.RangedWhy = "many"; _st.SwitchBacks++; _st.Wields++; _shSwapAt = now; _st.SwapAt = now; _armAt = -99f;
        return true;
    }
    // the melee weapon in ⑥r (cornered): the target's 1:1 body — the jump body / the charge body in Fight mode, else the fighting body.
    // walkInReach: > 0 when the move goes up to the enemy to strike it, the distance it is struck from
    private (float2 move, float2 face, bool primary, float walkInReach) ManyMeleeStep(World server, Entity player, float now, AICombatSense.Reads sense, AICombatSense.Foe tf, bool handReady, float swingLeft, bool hurt, bool safeRetreat = false, float2 fallbackAway = default, bool allowBossFleeCounter = false)
    {
        var P = CombatScriptParams.Default;
        float bareReach = _st.BareHand ? P.BareHandSwingReach : 0f;
        var k = ManyKindOf(server, tf);
        if (k == ManyKind.Jump)
        {
            _mGuessSwingSeq = AIMotion.SwingSeq; _mGuessPressAt = -99f;
            if (!_mJumpF.TryGetValue(tf.E, out var jm)) { jm = new CombatJumpMemory(); _mJumpF[tf.E] = jm; }
            var J = JumpOf(tf);
            var jo = AICombatJump.Step(JumpIn(server, player, now, sense, tf, handReady, swingLeft, false, false, safeRetreat: safeRetreat, swingReachOverride: bareReach), jm, J);
            if (safeRetreat && !jo.Primary)
                return (math.lengthsq(fallbackAway) > 1e-6f ? fallbackAway : new float2(jo.MoveX, jo.MoveY), new float2(jo.FaceX, jo.FaceY), false, 0f);
            return (new float2(jo.MoveX, jo.MoveY), new float2(jo.FaceX, jo.FaceY), jo.Primary, jo.State == CombatJumpState.Approach || jo.State == CombatJumpState.Strike ? (bareReach > 0f ? bareReach : J.SwingReach) : 0f);
        }
        if (k == ManyKind.Charge)
        {
            _mGuessSwingSeq = AIMotion.SwingSeq; _mGuessPressAt = -99f;
            if (!_mCommitF.TryGetValue(tf.E, out var cm)) { cm = new CommitBodyMemory(); _mCommitF[tf.E] = cm; }
            var v = CommitView(tf, player, out int n);
            var CP = CommitProfileOf(tf);
            var co = AICombatCommit.Step(new CommitBodyIn { Now = now, Me = new V2(sense.Me.x, sense.Me.z), HasTarget = true, Foe = new V2(tf.Pos.x, tf.Pos.z), View = v, ChargeN = n, CapOff = v != null && v.capOff, Ground = GroundNow(server, player, sense, now), HandReady = handReady, HurtNow = hurt, Mode = safeRetreat ? CommitMode.Rest : CommitMode.Fight, SafeRetreat = safeRetreat, FoeId = tf.E.Index, SwingReachOverride = bareReach }, cm, CP);
            if (safeRetreat && !co.Primary)
                return (math.lengthsq(fallbackAway) > 1e-6f ? fallbackAway : new float2(co.MoveX, co.MoveY), new float2(co.FaceX, co.FaceY), false, 0f);
            return (new float2(co.MoveX, co.MoveY), new float2(co.FaceX, co.FaceY), co.Primary, co.State == CommitBodyState.Close ? (bareReach > 0f ? bareReach : CP.SwingReach) : 0f);
        }
        if (k == ManyKind.Guess && _mGuessCharge.Contains(tf.E))
        {
            var cv = CommitView(tf, player, out _);
            if (cv != null && (cv.phase == ChargePhase.Anticipation || cv.phase == ChargePhase.Charging))
            {
                _mGuessSwingSeq = AIMotion.SwingSeq; _mGuessPressAt = -99f;
                return (float2.zero, AIBody.DirTo(sense.Me, tf.Pos.xz), false, 0f);
            }
        }
        float zone = k == ManyKind.Guess ? GuessZone(tf, sense, P) : tf.Zone;
        bool shot = k == ManyKind.Guess && _mGuessShot.Contains(tf.E), jump = k == ManyKind.Guess && !shot && _mGuessJump.Contains(tf.E);
        // a guessed kind with no attack to read: one swing, then out of its zone for GuessBackSeconds (PickDodge avoids wall traps)
        if (k == ManyKind.Guess && _mGuessBlind.Contains(tf.E) && !shot && !jump && now < _mGuessBackUntil)
        {
            _mGuessSwingSeq = AIMotion.SwingSeq; _mGuessPressAt = -99f;
            var away = new float2(sense.Me.x - tf.Pos.x, sense.Me.z - tf.Pos.z); float dl = math.length(away);
            float back = AICombatMany.GuessBackTiles(zone, P);
            float2 mv = float2.zero;
            if (dl < back && dl > 1e-4f)
            {
                AICombatBody.PickDodge(GroundNow(server, player, sense, now), sense.Me.x, sense.Me.z, away.x, away.y, Math.Max(1f, back - dl + 0.3f), out float dx, out float dy, out _);
                mv = new float2(dx, dy);
            }
            return (mv, dl > 1e-4f ? -away / dl : float2.zero, false, 0f);
        }
        var foe = AICombatSense.ReadOf(tf, sense, now);
        string nextSrc = "";
        // a guessed straight shooter / a GuessJump kind: its next wind-up (shot or jump) is the cooldown the strike gate reads (no melee
        // wind-up: the gate counts none before the hit, so it shuts in the wind-up and a swing's length before the cooldown's end); its
        // dodge is the frame's (the shot's lane, the jump body's DodgeOnly)
        if (shot)
        {
            var R = tf.Kind != null ? tf.Kind.RangeP : null;
            foe.CooldownLeft = AICombatMany.GuessShotNext(tf.RangePhase, tf.RangeCdRead, tf.RangeCdRunning, tf.RangeCdLeft, tf.ShotN > 0 ? now - tf.ShotAt : -1f, R != null ? R.CooldownMin : 0f, out nextSrc);
        }
        else if (jump)
        {
            var J = JumpOf(tf);
            foe.CooldownLeft = AICombatMany.GuessJumpNext(tf.JumpPhase, tf.JumpStateLeft, tf.JumpCdRead, tf.JumpCdRunning, tf.JumpCdLeft, tf.JumpN > 0 && tf.JumpLandAt >= tf.JumpAirAt ? now - tf.JumpLandAt : -1f, J.CooldownMin, out nextSrc);
        }
        bool blind = AICombatMany.BlindGuessAllowed(k, _mGuessBlind.Contains(tf.E), shot, jump, tf.Kind != null ? tf.Kind.OtherAttacks : "");
        var bin = new CombatBodyIn
        {
            Now = now, MeX = sense.Me.x, MeY = sense.Me.z, HasTarget = true, FoeX = tf.Pos.x, FoeY = tf.Pos.z, Foe = foe, Zone = zone, TargetsMe = tf.TargetsMe,
            SwingLeft = swingLeft, SwingLen = _swingLen > 0f ? _swingLen : P.SwingSeconds, HandReady = handReady, Ground = GroundNow(server, player, sense, now), NoStrike = _st.HoldNoStrike || (_st.FleeRetry && !allowBossFleeCounter) || _st.FleePending(now),
            BlindGuess = blind, SafeRetreat = safeRetreat,
            SwingReachOverride = bareReach,
            StrikeMinOverride = _st.BareHand ? P.BareHandStrikeMinTiles : 0f,
        };
        var o = AICombatBody.Step(bin, _body, P);
        bool primary = o.Primary;
        if (blind)
        {
            bool countsSwing = AICombatDecide.CountsAsSwing(AIBody.HeldHotbarSlot(server.EntityManager, player), _st.MeleeSlot, _ceStage == 1);
            primary = AICombatMany.GuessBlindStep(now, AIMotion.SwingSeq, ref _mGuessSwingSeq, ref _mGuessPressAt, ref _mGuessBackUntil, o.Primary, handReady, countsSwing, P);
        }
        else { _mGuessSwingSeq = AIMotion.SwingSeq; _mGuessPressAt = -99f; }
        if ((shot || jump) && o.GateOpen != _mGuessGateOpen)
        {
            _mGuessGateOpen = o.GateOpen;
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT many guess-{(shot ? "shot" : "jump")} gate fight=#{_st.FightN} e={tf.E.Index} {tf.Name} {(o.GateOpen ? "open" : "shut")} next={o.NextTell:F2}({nextSrc}) lead={o.Lead:F2} gate={o.Gate:F2} swingLeft={Math.Max(0f, swingLeft):F2} phase={(shot ? tf.RangePhase.ToString() : tf.JumpPhase.ToString())} dist={tf.Dist:F2} hp={sense.Hp}");
        }
        if (safeRetreat)
        {
            if (primary && o.State == CombatBodyState.Strike)
                return (float2.zero, new float2(o.FaceX, o.FaceY), true, 0f);
            return (math.lengthsq(fallbackAway) > 1e-6f ? fallbackAway : new float2(o.MoveX, o.MoveY), new float2(o.FaceX, o.FaceY), false, 0f);
        }
        return (new float2(o.MoveX, o.MoveY), new float2(o.FaceX, o.FaceY), primary, WalksIn(server, player, sense, tf, o.State, now) ? (bareReach > 0f ? bareReach : P.SwingReach) : 0f);
    }

    // Tracks melee HP drops for target attribution and consecutive-whiff safeguards in main-base many-foe combat.
    private bool ManyTrackMeleeAndMisses(World server, Entity player, AICombatSense.Reads sense, AICombatSense.Foe tf, float now, out BodyInput missOut)
    {
        missOut = BodyInput.Idle;
        if (!_st.BaseFight || _st.Ranged || tf == null) return false;
        if (_lastTarget == tf.E && _lastTargetHp > tf.Hp)
        {
            int dealt = _lastTargetHp - tf.Hp;
            if (dealt > _st.PerSwingSeen) _st.PerSwingSeen = dealt;
            bool capOk = true;
            if (CommitKind(tf))
            {
                var cv = CommitView(tf, player, out _);
                capOk = AICombatCommit.CountsSeen(AICombatCommit.HasCapWindow(tf.Id.ToString()), cv != null && cv.capOff);
            }
            TryAttributeMeleeDamage(server, player, tf, dealt, capOk, now);
        }
        _lastTarget = tf.E; _lastTargetHp = tf.Hp;
        return CheckMeleeMisses(server, player, sense, tf, now, out missOut);
    }
    // a guessed straight shooter seen for the first time in this stretch: its shot as the dodge reads it
    private void GuessShotSeen(AICombatSense.Foe f)
    {
        if (!_mGuessShot.Add(f.E)) return;
        var R = f.Kind != null ? f.Kind.RangeP : null;
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT many guess-shot fight=#{_st.FightN} e={f.E.Index} {f.Name} — no melee, a straight shot: its shot dodged as a shooter's, struck between its shots (cooldown {(R != null ? R.CooldownMin.ToString("0.#") + "~" + R.CooldownMax.ToString("0.#") : "?")} s, wind-up {(R != null ? R.Tell.ToString("0.00") : "?")} s)");
    }
    // a GuessJump kind seen for the first time in this stretch: its jump as the jump body reads it
    private void GuessJumpSeen(AICombatSense.Foe f)
    {
        if (!_mGuessJump.Add(f.E)) return;
        var J = JumpOf(f);
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT many guess-jump fight=#{_st.FightN} e={f.E.Index} {f.Name} — a jump only: its jump dodged as a jump kind's, struck between its jumps (wind-up {J.Tell:0.00} s, air {J.Air:0.00} s, landing {J.LandPause:0.0} s, cooldown from {(J.CooldownMin >= 0f ? J.CooldownMin.ToString("0.#") : "?")} s, src {J.Source})");
    }
    // a GuessCharge kind seen for the first time in this stretch: its charge dodged sideways via Commit(DodgeOnly)
    private void GuessChargeSeen(AICombatSense.Foe f)
    {
        if (!_mGuessCharge.Add(f.E)) return;
        var CP = CommitProfileOf(f);
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT many guess-charge fight=#{_st.FightN} e={f.E.Index} {f.Name} — mixed charger: its charge dodged sideways ({CP.Text()})");
    }
    // a guessed kind's zone: its read zone, at least FoeReachFallback + my radius + GuessReachPad (the lunge not read)
    private static float GuessZone(AICombatSense.Foe f, AICombatSense.Reads sense, CombatScriptParams P) => Math.Max(f.Zone, P.FoeReachFallback + sense.BodyRadius + P.GuessReachPad);

    // the lines (3.11): the state on a change (else every 0.5 s at most); each dodge's start, and (again=1, every 0.1 s at most) when the way
    // walked turns by 20° or more or stops, or forced changes
    private void ManyLines(in ManyFrameOut o, float now, AICombatSense.Reads sense, AICombatSense.Foe tf, float2 walked)
    {
        string said = $"{AICombatMany.ModeWord(o.Mode)}|{o.TargetId}|{o.ShotWhy}";
        if (said != _mSaid || now - _mSaidAt >= 5f && o.Mode != ManyMode.Dodge)
        {
            bool modeChanged = _mSaid == "" || !_mSaid.StartsWith(AICombatMany.ModeWord(o.Mode) + "|", StringComparison.Ordinal);
            if (modeChanged || now - _mSaidAt >= 0.5f)
            {
                _mSaid = said; _mSaidAt = now; _st.Stance = "싸움(여럿): " + AICombatMany.ModeWord(o.Mode);
                AIPlayerSpikeMod.Log($"COMBAT-SCRIPT many fight=#{_st.FightN} mode={AICombatMany.ModeWord(o.Mode)} target={(tf != null ? "e" + tf.E.Index + ":" + tf.Name : "-")} near={o.NearN} fast={o.FastN} shot={(o.ShotWhy == "" ? "go" : o.ShotWhy)} relaxed={(o.MeleeRelaxed ? 1 : 0)} stuck={(o.Stuck ? 1 : 0)} dist={(tf != null ? tf.Dist.ToString("F2") : "-")} band={(o.BandMin < 1e6f ? o.BandMin.ToString("F2") : "-")} run={o.Run:F1} foes={_mT.Count} hp={sense.Hp} {AICombatMany.WhereText(sense.Me.x, sense.Me.z, _mT, o)}");
            }
        }
        if (o.Dodging && o.DodgeBy >= 0 && o.DodgeBy < _mT.Count)
        {
            var t = _mT[o.DodgeBy];
            var way = math.normalizesafe(walked);
            bool again = _mDodgeSaidBy == t.Id;
            if (!again || now - _mDodgeSaidAt >= 0.1f && (o.Forced != _mDodgeSaidForced || math.lengthsq(way - _mDodgeSaidDir) > 0.12f))
            {
                _mDodgeSaidBy = t.Id; _mDodgeSaidDir = way; _mDodgeSaidForced = o.Forced; _mDodgeSaidAt = now;
                int others = 0; foreach (var x in _mT) if (x.Id != t.Id && x.Kind != ManyKind.Unknown) others++;
                AIPlayerSpikeMod.Log($"COMBAT-SCRIPT many dodge fight=#{_st.FightN} by=e{t.Id}:{AICombatMany.KindWord(t.Kind)} pick={o.Pick} forced={(o.Forced ? 1 : 0)} others={others} dir=({AIFmt.F(way.x, 2)},{AIFmt.F(way.y, 2)}) again={(again ? 1 : 0)}");
            }
        }
        else _mDodgeSaidBy = -1;
    }

    // the end line of a ⑥r stretch (a shift out, a leave, the fight's end — Cleanup)
    private void ManyEnd(float now, string why)
    {
        _mLiveRangeDodge = false;
        if (!_mStarted || _mEndSaid) return;
        _mEndSaid = true;
        _mStarted = false;
        var foes = new List<(int, int)>(_mF.Count); foreach (var x in _mF) foes.Add((x.E.Index, x.E.Version));
        AIFightFoes.For(AIAgent.Cur.Id, AIPlayerSpikeMod.WorldId).NoteFoes(foes, now);
        _mKind.Clear(); _mGuessBlind.Clear(); _mGuessJump.Clear(); _mGuessShot.Clear(); _mGuessCharge.Clear();
        var m = _mm;
        int hitsTaken = AICombatSense.Cur.Measure.HitsCounted - _mHits0;
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT many end fight=#{_st.FightN} why={why} foesMax={m.FoesMax} shots={_st.Shots - _mShots0} hitsTaken={hitsTaken} cornered={m.Cornered} switches={_mSwitches} shifts={_st.CategoryShifts} forcedDodges={m.ForcedDodges} dodges={m.Dodges} dodgeShare={m.DodgeShare:F2} modeFlips={m.ModeFlips} damage={m.DamageSum} kills={m.Kills} secs={(now - _mStartAt):F1} walk={(_mWalk == 2 ? "mixed" : _mWalk == 1 ? "orbit" : "C")}");
        _mReposActive = false;
        _bossFleeManyUntil = -999f;
        _mm.Reset();
    }

    // Computes preferred boss flee direction away from boss and toward retreat anchor when available.
    private bool BossFleeEscapeDir(AICombatSense.Reads sense, out float2 dir)
    {
        dir = float2.zero;
        if (sense == null) return false;
        float2 awayBoss = float2.zero;
        bool hasBoss = false;
        for (int i = 0; i < sense.Foes.Count; i++)
        {
            var f = sense.Foes[i];
            if (f.Hp > 0 && f.Kind != null && f.Kind.Boss)
            {
                awayBoss = math.normalizesafe(sense.Me.xz - f.Pos.xz);
                hasBoss = math.lengthsq(awayBoss) > 1e-6f;
                if (hasBoss) break;
            }
        }
        float2 toAnchor = float2.zero;
        bool hasAnchor = false;
        if (_fHasRetreat)
        {
            toAnchor = math.normalizesafe(new float2(_fRetreatTile.x, _fRetreatTile.y) - sense.Me.xz);
            hasAnchor = math.lengthsq(toAnchor) > 1e-6f;
        }
        if (hasBoss && hasAnchor)
        {
            dir = math.normalizesafe(awayBoss * 0.5f + toAnchor * 0.5f);
            if (math.lengthsq(dir) <= 1e-6f) dir = awayBoss;
            return true;
        }
        if (hasBoss) { dir = awayBoss; return true; }
        if (hasAnchor) { dir = toAnchor; return true; }
        return false;
    }

    // Returns true for a non-boss melee add directly blocking contact range or the forward escape hemisphere.
    private static bool IsBossFleeBlockingMeleeAdd(AICombatSense.Foe f, AICombatSense.Reads sense, float2 escDir, bool hasEscDir, CombatScriptParams P)
    {
        if (f == null || f.Hp <= 0 || f.Blocked || f.Kind == null || f.Kind.Boss || !f.Kind.Melee) return false;
        if (f.Dist <= P.BossFleeContactAddTiles) return true;
        if (f.Dist > P.BossFleeClearAddTiles || !hasEscDir) return false;
        float2 toFoe = math.normalizesafe(f.Pos.xz - sense.Me.xz);
        return math.dot(toFoe, escDir) >= 0f;
    }

    private bool HasValidBossFleeMeleeArm(World server, Entity player)
        => _st.MeleeSlot >= 0 && !_st.BareHand && AICombatArms.IsArm(server, player, _st.MeleeSlot, out bool broken, out _) && !broken;

    private bool HasValidBossFleeCounterArm(World server, Entity player)
        => HasValidBossFleeMeleeArm(server, player) || (_st.Ranged && ManyArmOk(server, player));

    // Returns true when any living boss body intercepts the straight shot segment from me to target.
    private static bool BossBlocksLineToTarget(AICombatSense.Reads sense, AICombatSense.Foe target)
    {
        if (sense == null || target == null) return false;
        for (int i = 0; i < sense.Foes.Count; i++)
        {
            var bf = sense.Foes[i];
            if (bf == null || bf.Hp <= 0 || bf.Kind == null || !bf.Kind.Boss || bf.E == target.E) continue;
            float bodyR = AICombatBoss.TryGetSpec((int)bf.Id, out var spec) && spec.BodyRadius > 0.1f
                ? spec.BodyRadius
                : Math.Max(1.0f, bf.Zone * 0.5f);
            if (AICombatBoss.IsBlockedByBossBody(sense.Me.x, sense.Me.z, target.Pos.x, target.Pos.z, bf.Pos.x, bf.Pos.z, bodyR))
                return true;
        }
        return false;
    }

    // Enables ManyFight during boss FleeRetry when surrounded by adds, with distance and hold-time hysteresis.
    private bool BossFleeManyActive(AICombatSense.Reads sense, float now, CombatScriptParams P)
    {
        if (!_st.BossFlee || !_st.FleeRetry || sense == null) return false;
        float nearLimit = _mStarted ? P.ManyThreatTiles + P.BossFleeManyExitPadTiles : P.ManyThreatTiles;
        int nonBossNear = 0, totalNear = 0;
        for (int i = 0; i < sense.Foes.Count; i++)
        {
            var f = sense.Foes[i];
            if (f.Hp <= 0 || f.Blocked) continue;
            bool isBoss = f.Kind != null && f.Kind.Boss;
            if (isBoss && f.Dist <= (_mStarted ? P.ManyDropTiles : P.ManyThreatTiles + 1.5f)) totalNear++;
            else if (!isBoss && f.Dist <= nearLimit) { nonBossNear++; totalNear++; }
        }
        bool active = nonBossNear >= 1 && totalNear >= 2;
        if (active && !_mStarted) _bossFleeManyUntil = now + P.BossFleeManyHoldSeconds;
        if (!active && _mStarted && now < _bossFleeManyUntil && nonBossNear >= 1) return true;
        return active;
    }
}
