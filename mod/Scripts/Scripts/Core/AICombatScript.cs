// AICombatScript — combat script state, brain hook decision, attack timing and safety valve.
// Unity-free (Tools/core-tests CSM · CSW).
//
// A fight's body motion is held by CombatScriptSkill (as AIBody.Current: one Tick per frame).
//
// What is here:
//   - per-member state of one fight (CombatScriptState)
//   - brain hook decision (Hook)
//   - reading of a melee attack as cases (TimeToHit)
//   - progress/no-threat checks and skill end cause (EndCause)
// The fighting body is Core/AICombatBody.cs; measure programs take the body only while combatmeasure.on is active.
using System;
using System.Collections.Generic;

public readonly struct CombatEntityKey : IEquatable<CombatEntityKey>
{
    public readonly int Index, Version;
    public CombatEntityKey(int index, int version) { Index = index; Version = version; }
    public bool IsNull => Index < 0;
    public static readonly CombatEntityKey Null = new CombatEntityKey(-1, 0);
    public bool Equals(CombatEntityKey other) => Index == other.Index && Version == other.Version;
    public override bool Equals(object obj) => obj is CombatEntityKey o && Equals(o);
    public override int GetHashCode() => unchecked((Index * 397) ^ Version);
    public static bool operator ==(CombatEntityKey a, CombatEntityKey b) => a.Equals(b);
    public static bool operator !=(CombatEntityKey a, CombatEntityKey b) => !a.Equals(b);
    public override string ToString() => IsNull ? "null" : $"{Index}:{Version}";
}

public class CombatScriptParams : StepScriptParams
{
    public static readonly CombatScriptParams Default = new CombatScriptParams();
    // 결함 1 실기 비교 (사용자 "일단 실기로 비교하자", 2026-11-26): AIPlayers/combatorbit.on — the ⑥r kite walk is the B1 orbit (orbit-measure.md: ManyWay 2,
    // wSide 0.35, speed pad 0.5); no file — Default (ManyWay 0, the old AwayDir). A (1) and B2 have no switch.
    public static readonly CombatScriptParams Orbit = new CombatScriptParams { ManyWay = 2, OrbitWSide = 0.35f, OrbitSpeedPad = 0.5f };
    public static CombatScriptParams ManyOf(bool orbit) => orbit ? Orbit : Default;
    public CombatRetreatPolicy Retreat = CombatRetreatPolicy.Default;
    public CombatScriptParams CloneWithRetreat(in CombatRetreatPolicy policy)
    {
        var copy = (CombatScriptParams)MemberwiseClone();
        policy.ApplyToCombatParams(copy);
        return copy;
    }
    public float Walk = AIChargeMath.Walk;              // my walk, tiles/s (measured: 5.55~5.88)
    public float StartDelay = 0.05f;                    // move input → first move (measured 1b-1: 0.05 s in 17 of 19, 0.10 in 2)
    public float Margin = 0.1f;                         // design 2.3: the spare time of the danger test
    // design 2.3: the share of a swing's running time that is LOST for walking (not the speed ratio). Measured 1b-1
    // (R2c · R2d, six swinging legs): walking 5.86~5.88, swinging 2.62~2.63 tiles/s → ratio 0.45, the swing running 92 %
    // of the window → kDuty 0.59~0.60. A small sample (windows of 0.5 s); the duel model also runs with 1.
    public float K = 0.60f;
    public float SwingSeconds = 0.4f;                   // a swing's length when the game's timer has not been read yet (measured: IronSword 0.400 s)
    public float HitAgainSeconds = 1f;                  // the same attacker cannot hit the same player again within 1 s (decompiled: AttackPlayerSystem.cs:844; measured: 0 double hits)
    public float SwingReach = 1.3f;
    public float BareHandSwingReach = 1.05f;
    public float BareHandStrikeMinTiles = 0.75f;
    // design 2.3, measured (1a: 74 health drops, 1b-1: 33 damage records — all exactly 4 ticks): the hit is JUDGED 0.200 s
    // after the wind-up's end. The game's own damage record has that tick, so it is the judging that is late, not the
    // health value. It is the delay of the one who is hit (the server judges a hit that many ticks late for the hit
    // player: decompiled AttackPlayerSystem — the player's interpolation delay), not a value of the enemy's kind.
    public float VictimHitDelay = 0.2f;
    public float HitWindowPad = 0.05f;                  // one tick after it: until then the attack counts as "can still hit"
    public float ObserveSeconds = 0.2f;                 // the light keep of the fight while the script is in charge (design 2.2)
    public float HeavyObserveSeconds = 1f;              // the heavy observation without an event: at most this often (design 2.2)
    public float LightTiles = 8f, LightHitSeconds = 1.5f;   // the light keep: the enemy targets me (or hit me this recently), this near, nothing between
    public float SenseTiles = 12f;                      // enemies read every frame (design 2.2)
    public float TailCutTiles = 6f;                     // a threat that targets me this near cuts a door-closing tail (design 2.1)
    public float StuckReleaseSeconds = 15f;             // target health unchanged and no hit this long → release
    public float NoDamageStuckSeconds = 12f;            // one-sided stuck: hurt without dealing damage this long → escape
    public float NoThreatHurtSeconds = 2f;              // design 2.3 '위협 없음' (가): no threat but hurt this long → release
    public int MaxEmergencyStops = 3;                   // 3rd real exception stops combat script into emergency back-off
    public float EmergencyCooldownSeconds = 1.0f;       // back-off cooldown after 1st/2nd real exception
    public float EmergencyResetSeconds = 3.0f;          // clean attack-skill run seconds to reset Exceptions to 0
    public float RestartBurstWindowSeconds = 1.0f;      // outside-stop burst window
    public int RestartBurstLimit = 5;                   // outside stops in window that count as one burst strike
    public int MaxRestartBursts = 3;                    // consecutive burst strikes before separate safe stop
    public float NoThreatCooldownSeconds = 5.0f;        // cooldown after NoThreatHurt finishes
    public float StuckPassSeconds = 15.0f;              // per-foe stuck-pass duration
    public const string HostStopReason = "/ai stop";    // the skill's Reason when the host stops the member (AIGoals): released at once
    // 1b-2 (measured: the Caveling drops and takes up "targets me" 5~9 times a fight): the held enemy is fought on while it is
    // alive within its zone + TargetHoldPad and targeted me within TargetHoldSeconds
    public float TargetHoldSeconds = 3f, TargetHoldPad = 1.5f;
    // ---- the fighting body (Core/AICombatBody.cs)
    public float GatePad = 0.05f;                       // one tick more on the strike gate
    public float DodgeReachPad = 0.5f;                  // a wind-up is dodged when I am within its zone + this (I may be walking in)
    public float DodgeEdgeHold = 0.3f;                  // a dodge under way walks on to this far beyond that edge (the outer threshold; 구현 검수 1b-2 B1)
    public float DodgeMaxTiles = 2.8f;                 // the free run a dodge direction is asked for, at most (what 0.5 s of walking covers)
    public float ApproachInside = 0.1f;                 // an approach goes on to this far inside swing reach
    public float StrikeMinTiles = 1.0f;                 // nearer than this while striking: give ground (design 2.3: keep 1.0~1.3)
    public float BaitMaxTiles = 1.45f, BaitMinTiles = 0.8f;   // bait: stand inside its start range (1.5); step back only when this near
    public float NotTargetingOpenSeconds = 0.5f;        // it has not targeted me this long: it does not wind up at me — the gate is open
    // ---- the interim rule (design 3.2, review 3 F3). TO BE DECIDED AGAIN after the 1b-2 live run: the user's view is
    // that being hit is not planned for (dodge and kill); these numbers only keep the script out of a fight it would lose
    // by standing in it. One place for them.
    // 1b-2 (the user's view, 2026-11-13: "being hit is not planned for — it does happen"): the health-based release was OFF
    // (until 2026-11-15, see InterimReleaseOn below).
    // A hit did not end the script's fight then; a down is recorded (round line: downed, hitValues).
    // Eating and backing off at low health are stage 2b. The rule and its numbers stay here to be decided again.
    // 2a-1: the rules (Core/AICombatDecide.cs) reckon "one hit" and "swings left" with the damage reckoning
    // (Core/AICombatFacts.cs); this switch held back every leave for a health reason (AICombatDecide.Acts) until 2026-11-15.
    // 2026-11-15 (사용자 결정 "켬", after the 2b live runs): ON — a leave for a health reason (one-hit-down at the engage and
    // the escape points, unavoidable at the engage point) acts: the script runs away (CombatScriptSkill.Leave → the flight;
    // at the engage point the hook takes the fight to run away), and with no way to run it fights on (design 3.1 '달아날 수
    // 없음': the rules' cannot-flee row; a non-health leave lets the fight go). false gives the held-back behaviour again
    // (the lines then say "waits for InterimReleaseOn", the round line heldBack=1).
    public bool InterimReleaseOn = true;
    // 2026-11-15 검수 중1 (the user decides; NOT decided yet): the interim rule's 'unavoidable' leave (a health reason) only
    // while hitsICanTake ≤ this. int.MaxValue = today's behaviour (every unavoidable enemy is left, also at full health; an
    // unknown hitsICanTake = int.MaxValue is left too); e.g. 1 = only when one hit can down me, else the interim fight
    // 사용자 결정 2026-11-15 "나": 피할 수 없는 적과도 싸우다가 버틸 수 있는 대수가 3대 이하가 되면 떠남 (unknown = int.MaxValue → 싸움)
    public int UnavoidableLeaveMaxHitsICanTake = 3;
    public int InterimFinishHits = 2;                   // "one hit can down me AND more than this many swings are left" → the fight is let go
    // ---- the rules the code decides first (design 3.1; design 9.2: not fixed by the user — the design's values)
    public int OneHitDown = 1;                          // hitsICanTake at most this: one hit can down me
    public int GuardMinHitsICanTake = 3;                // minimum hits-to-down required to enter mate-guard help
    public int EscapeMaxHitsToLeave = 2;                // hits-to-down threshold to leave after minimum engage time
    public int RecoveryMinHitsICanTake = 4;             // hits-to-down threshold to leave recovery wait
    public float RecoveryFullHpRatio = 0.95f;           // full-HP recovery ratio for strong foes whose full-HP hits-to-down is under 4
    public float MinEngageSeconds = 10.0f;              // minimum engage duration before health-based escape
    public float ManyRepositionMaxSeconds = 1.5f;       // max duration to reposition away when surrounded with >= 3 hits to survive
    public float RangedOneHitMinPad = 1.0f;             // extra tile clearance beyond enemy zone to start ranged one-hit kiting
    public float RangedOneHitChargeMinDist = 2.5f;      // minimum start distance against a charger for ranged one-hit kiting
    public float RangedOneHitLineShutSeconds = 2.5f;    // max line-blocked duration tolerated during ranged one-hit kiting
    public float RespawnGraceSeconds = 10.0f;           // post-respawn grace window for suppressing optional engage and evacuating
    public float RuleSeconds = 0.25f;                   // the escape rows are looked at this often during a fight
    // ---- the damage reckoning (design 4)
    public float SeenRatioMin = 0.7f, SeenRatioMax = 1.4f;   // a hit seen this fight / the reckoned centre outside this: the seen hit counts
    // (P1a 3.5.1-2: 'half my max health' for a hit that cannot be reckoned is gone — the level estimate replaces it, AICombatFacts.Taken)
    public float MinHitDrop = 5f;                      // a health drop under this with no damage record is not counted as the enemy's hit (measured: stray -1 ~ -2)
    public float UnknownReachPad = 0.5f;                // design 2.4: the zone when the hit shape cannot be read = range + my radius + this
    public float ZonePad = 0.2f;                        // design 2.3: the zone = hit centre + hit radius + lunge + my radius + this
    public float BodyRadiusFallback = 0.3f;             // design 2.3: my combat radius when the game gives 0 (assumed — the lines say so)
    public float LungeSpeedSeconds = 0.1f;              // design 2.3: a lunge never measured for the kind = its lunge speed × this (one kind's fit — the lines say so)
    public int GroundHalf = 7;                          // the walk map: 15 × 15 around me (design 2.2)
    public float GroundSeconds = 0.25f, StepLook = 0.7f;   // read again this often or when my tile changes; a step looks this far ahead (as AIEdge.DirectStepOk)
    // ---- running away (2a-2, design 5.6 / 3.1 '달아날 수 없음' / 6; Core/AICombatFlee.cs)
    public float FleeSlowerShare = 0.8f;                // design 5.6 [확인 대기]: slower = chase ≤ this × my walk (and not ranged)
    public float FleeOffPathTiles = 1.5f;               // design 5.6: after a dodge, this far off the way → a new navigator
    public float CannotFleeHoldSeconds = 15f;           // duration a general cannot-flee latch suppresses the same flight failure
    public float CannotFleeReopenMoveTiles = 2.0f;      // minimum position shift before re-probing a general cannot-flee within the same fight
    public float CannotFleeReopenSeconds = 1.5f;        // minimum interval between same-fight cannot-flee reopen probes
    public float FleePendingSeconds = 0.25f;            // short wait while a combat-lane path plan is still running
    public float GuardApproachHoldSeconds = 15f;        // voluntary mate-guard hold duration after detour alternatives are exhausted
    public float JumpSoftTradeMaxHpFrac = 0.05f;        // max expected one-hit / effective-HP share for one-shot jump soft-trade
    public float JumpSoftTradeMinAfterMaxFrac = 0.50f;  // minimum remaining HP / max-HP share after one hit for jump soft-trade
    public int JumpSoftTradeMaxHits = 2;                // max conservative hits-to-kill for jump soft-trade
    public int JumpSoftTradeFails = 3;                  // slow-floor Approach->KeepAway/Relocate failures before allowing one jump soft-trade
    public int MeleeMissRelocateCount = 3;              // consecutive confirmed zero-damage solo melee swings before relocating or stopping
    public float MeleeMissSettleSeconds = 0.35f;        // time after melee swing start to confirm whether the hit dealt damage
    public float FleeFastNearTiles = 3f;                // design 3.1 ②: a threat that targets me this near, as fast as my walk
    public float FleeNoGainSeconds = 5f, FleeNoGainTiles = 1f;   // design 3.1 ③: this long running away and the nearest threat not this much farther
    // "cannot flee" ④ (AICombatFlee.RangedPursuitCost) [실기 근접여러마리 2·3차, 첫 값 — 실기로 맞춤]: a flight's pace is this share of my walk
    // (5 flights from CavelingSkirmisher: 2.9~3.6 tiles/s, mean 3.2 of 5.7), and this share of a ranged chaser's shots hits a running body (12 of 19)
    public float FleeRunShare = 0.55f, FleeShotHitShare = 0.6f;
    public float PursuitFreeDist = 8.0f;                // ranged pursuer at or beyond this distance does not block flee
    public int PursuitMaxThreats = 1;                   // ranged pursuer only blocks flee in 1v1 (threats <= this)
    public float RangedQuietWindowSeconds = 30f;        // window to count zero-contact sense-ranged mode ends
    public int RangedQuietMaxCount = 2;                 // zero-contact sense-ranged ends in window before short pass
    public float RangedQuietPassSeconds = 15f;          // short suppression duration for repeated zero-contact ranged corner entries
    public float FleeReentrySeconds = 30f;              // design 6 / 8.2 cs-flee: the same enemy taken again this soon after an escape is counted
    public float FleeAwayTiles = 8f;                    // the open tile away: the lower bound of its score cap (AICombatFlee.AwayCap = max(this, FleeClearTiles) + 1 — FleeClearTiles decides it now); also the old keep-away pick's minDist in the tests
    public float FleeClearTiles = 10f, FleeClearSeconds = 2f, FleeMinTiles = 4f;   // escaped: no enemy this near targets me for this long, after this many tiles
    // 2d-1a flee 고침 (2026-11-20, live-2d1a-5 low2): against a charging beast (CombatScriptSkill.CommitKind) no leg of a flight
    // may come nearer to it than this much under where my body stands now (the way's nearest point: AICombatFlee.NearerCharger)
    public float FleeChargerNearTol = 0.5f;
    public float FleeMaxSeconds = 30f;                  // [설계 읽기] a flight that has not ended by then lets the fight go (design 6's ladder is stage 4)
    public int FleeLegTiles = 30;                       // a long way to the retreat point is walked in legs of this many tiles
    public float FleeZonePad = 0.5f;                    // the way to the retreat point must not enter the enemy's zone + this in its first FleeZoneLookTiles tiles
    public int FleeZoneLookTiles = 12;
    public int FleeMaxReplans = 4;                      // the navigator failed this often in one flight: no place to run ('cannot flee' ①; 검수 S2: a new navigator after a dodge is not counted)
    // 실기 뒤 고침 (measure-2a-result 9-1..3; Core/AICombatFlee.PlanFlight)
    public float FleeContactTiles = 1.5f;               // B: the chaser this near (or inside its zone) is "in contact": the first steps may be in its zone while they go away from it
    public int FleeContactSteps = 3, FleeContactStepsMax = 8;   // B (검수 F1): … for at least / at most this many steps — the count itself is AICombatFlee.ContactSteps (enough to leave the zone + pad along a diagonal); past them the zone shuts as before
    public float FleeBackStepSeconds = 1.2f;            // B: the back-step out of contact walks straight to its tile at most this long, then the navigator
    public int FleeTowardSteps = 12;                    // B/C: the retreat point's way not known (unseen tiles): a leg over known tiles toward it, this far at most
    public float FleeTowardMinGain = 2f;                // … that gets at least this much nearer to the retreat point
    // 2a 실기 2 (user decision: the goal is the aggro drop, not the base)
    public float FleeAggroOffSeconds = 3f;              // no enemy targeted / hit me this long → the flight ends (Escaped)
    public float FleeRetreatNearTiles = 3f;             // a leg toward the retreat point ending this near it = the retreat point reached (last leg)
    // ---- 2b: eating in a fight (design 2.5; the user's no-waste rule; Core/AICombatDecide.EatRule / FoodHeal / PickFood / EatGap; S/AICombatScriptSkill.Kit.cs)
    public int EatWasteAllowed = 0;                     // the user (2026-11-14): eat when the food's full heal ≤ missing health + this (0 = nothing wasted). Replaces design 3.1's 30 % / 80 %
    // 전투 물약 (2026-11-25, the user): a potion of heal h is kept over health this × max − h and drunk at once at or under it, food
    // or not (after drinking it at most this share of max: a 30 % potion at 50 %, a 40 % potion at 40 % — the bigger the heal, the
    // lower it is kept to); over it the food rule as before. AICombatDecide.PickFoodOrPotion
    public float PotionAfterHpShare = 0.80f;
    public bool EatHealEffectiveness = true;            // count the heal-over-time multiplier the game applies (ConditionID 105 IncreasedHealthRegenEffectiveness, HealFromConditionsSystem.cs:173 — 재확인 M3) in the full heal
    public int EatHotExtraTicks = 1;                    // 재확인 S8: a heal over time of d s heals floor(d) + this times (the game heals once at the start, then every second); 1 until the live 'eat after' shows 20
    public float EatBuffSeconds = 2f;                   // design 2.5 [짐작 — 확인 대기]: the food's heal condition running longer than this → no eat
    public float BuffReadSeconds = 0.5f;                // design 2.5: the running conditions are read at most this often (each read makes two queries)
    public float EatNearTiles = 3f;                     // design 3.1: a threat this near with no wall between is "attached" (then only in a safe gap)
    public float EatGapSeconds = 0.35f;                 // [설계 읽기] a gap: its next wind-up cannot start within this (food to hand ≤ 1~2 frames + eaten 0.067 s measured + margin)
    public float EatGiveUpSeconds = 3f;                 // the food not eaten this long after it was asked into the hand: give up (the 1a program's 3 s)
    public float EatRetrySeconds = 5f;                  // … and do not try again for this long
    public float EatLockWatchSeconds = 3f;              // after an eat: the first swing is looked for this long (the attack lockout's measure; design guess 0.4 s)
    // ---- 2c-p: the script's answers where it handed the fight back (design-2c.md 개정 3 8.3; Core/AICombatHandoff.cs)
    // design 8.3 / 재검수 중-B: a fight the safety valve refused (two enemies target me, an unsupported kind) is HELD, not released:
    // the hook looks again at the sense's events (an enemy gone, one turning to me)
    // and takes it again when the valve passes (a third enemy that joined a 1:1 is gone). false = the 2b behaviour (released
    // for the rest of the fight).
    public bool SafetyRetakeOn = true;
    public float HeldObserveSeconds = 0.5f;            // while held: two heavy observations at events at least this far apart (a threat gone is looked at at once)
    public float HeldHeavySeconds = 3f;                // … and without an event at most this often (the valve says no to the same enemies; the events bring the change)
    // review-2cp 상-1 (the other enemy's target blinks: hold ↔ retake every 1~1.5 s): a held fight is taken again only when the
    // valve has passed for RetakeStableSeconds in a row — or at once when a threat of the hold is gone from the sense (it died /
    // was removed).
    public float RetakeStableSeconds = 2f;
    public int MaxRetakes = 2;
    // Hold body duration cap and off-target release threshold (dodge and bait, no strike).
    public float HoldMaxSeconds = 8f, HoldOffTargetSeconds = 1f;
    // review-2cp 중-1: the no-progress door answers 'run away / fight on' this often in one fight; the next one releases (2b)
    public int MaxStuckAnswers = 1;
    // ---- P1a (전투 전종 설계 개정 2, 3.5.1): the health leave in EVERY fight (사용자 결정 2026-11-22: 1대 — one hit, the worst of
    // the threats; the target 3 or more swings from dead). A fight the script does not hold (SafetyHeld, Released with a threat;
    // not NotYet) gets a light leave check every LeaveCheckSeconds; a leave asks for the heavy observation at most every
    // LeaveObserveMinSeconds per fight, which takes the fight to run away (FleeOrder) before the safety valve says no.
    public float LeaveCheckSeconds = 0.25f;            // = RuleSeconds
    public float LeaveObserveMinSeconds = 1f;
    public float LeaveEatWaitSeconds = 0.2f;           // 3.5.1-5: a running eat with the food held this long at most is let finish first
    public float FleeRetrySeconds = 1f;                // 3.5.1-4: a category with no body and no way to run tries the flight again this often
    public float HealthEscWindowSeconds = 60f;         // 3.5.1-6: the escapes from one enemy counted in this window …
    public int HealthEscRetreatFlight = 3;             // … and the flight that is this one (the third) walks to the retreat point (RetreatToEnd)
    public float RetreatMaxSeconds = 120f;             // RetreatToEnd: the flight's time limit while it walks to the retreat point (FleeMaxSeconds otherwise)
    // 3.5.1-2: the one hit of an enemy whose damage is not known — the game's level damage × this ([자료] 99 attacks: median 1.0, 90 % 1.3)
    public float EstimateLevelMult = 1.5f;
    public float NearDataSeconds = 60f;                // ⑤: the known kinds seen in the sense this recently
    // 검수 1 (code-review-1.md): B1 the flight tried again keeps this far outside the enemy's zone (never baits); S5 its tries
    // 1 → 2 → 4 s apart; B2 the jump body's KeepAway that lasts this long runs away (not 'stuck'); S4 one boss report per boss this often
    public float RetryKeepPad = 1.0f;
    public float FleeRetryMaxSeconds = 4f;
    public float BossFleeRetryGap1 = 0.5f, BossFleeRetryGap2 = 1.0f, BossFleeRetryGapCap = 2.0f;
    public float BossFleeContactAddTiles = 2.5f;
    public float BossFleeClearAddTiles = 4.5f;
    public float BossFleeManyHoldSeconds = 2.0f;
    public float BossFleeManyExitPadTiles = 2.0f;
    public float BossStagedMinMoveTiles = 1.5f;
    public float BossStagedPingPongSeconds = 6.0f;
    public float BossBlockedMinElapsedSeconds = 3.0f;
    public float JumpKeepAwayFleeSeconds = 8f;
    public float BossReportSeconds = 180f;
    // TPC 실기 (2026-11-23, live-result.md): 결함 1 a flight from a ranged enemy ends only outside its range (record) + this, or with its
    // line shut — an enemy counts while it targets me or did / hit me this recently; 결함 2 after an escape the script keeps the member
    // while the fight lingers with nobody targeting me, at most this long
    public float RangedClearPad = 1.5f, RangedMemorySeconds = 10f;
    public float RangedFlightSenseMaxTiles = 36f;
    public float RangedWalkAvoidRangedTiles = 8f;
    public float EscapeQuietSeconds = 5f;
    public float RangedWalkLook = 1.5f;                 // 검수 4 S14: the walk away from a ranged enemy looks this far ahead for another enemy's zone
    // ace247e3 실기 결함 1 (6 downs: the Shaman's shot 74~82 + Burning 2~3 ticks = 26~39; the × 1.25 of e96808fd added 21): a ranged
    // kind's one hit + its damage over time = tick × ticks. The record has no projectile conditions (FireballProjectile 9201: none), so
    // the defaults are the measured 'Burning 39 (3번)' (VITALS, held #2): 13 a tick, 3 ticks (R20: 1 s, then every 2 s — a 5 s burn);
    // a burn seen on me (its value × the ticks its time left gives, AICombatSense.DotSeen) counts when larger
    // 1378e7fe 실기 결함 3: 4 ticks (held #2 "Burning 52(4번)" — 2~4 ticks measured): 13 × 4 = 52
    public int RangedDotTick = 13, RangedDotTicks = 4;
    public float RangedSenseTiles = 18f;                // ace247e3 실기 결함 2: a ranged kind is read this far (its range 15 + pad; the sense's 12 lost it)
    // e96808fd 실기 결함 2: an enemy that hit me this recently counts as targeting me (a boss whose target is not in the four fields)
    public float HitTargetsMeSeconds = 2f;
    // ---- 원거리 R1 (전투 전종 설계 4절·6절 단계 8 = design-2c.md 2c-1; R0 측정 2026-11-23 result.md): our character's straight-shot
    // ranged weapon (Core/AICombatFire.cs, the body's ranged form in Core/AICombatBody.cs)
    public bool RangedOn = true;                        // AIPlayers/combatranged.off turns it off (S/AICombatSwitch.cs: P2's flight for a member with no melee weapon)
    public float ShotLen = 0.3f;                        // R0 M3: a shot slows the walk for 0.3 s from the press …
    public float KBow = 0.5f;                           // … at half the walk on average in it (one shot loses 0.150 s = 3 ticks of walking: 1 − 0.15 / 0.3)
    public float FirePressSeconds = 0.13f;              // R0 M3: the press → the projectile (median of 75, 0.10~0.15)
    public float ShootMaxTiles = 10f;                   // R0 M4: hit 15/16 at 8~10 tiles, 9/10 at 10~12 (no lead aim — the target's place now)
    public float MinShootTiles = 0f;                    // R0 M4: 0~2 tiles 141/141 — a shot point blank hits
    public float FoeChaseFallback = 4.8f;               // R0 M4: the Caveling's run, distance sum / time sum 4.76 (the record's chase 5 when there is one)
    public float FoeReachFallback = 1.5f;               // the start range of a melee kind whose range is not read (the Caveling's 1.5)
    public float FireSidePad = 0.15f, TargetPad = 0.3f; // design-2c 4.1: the two side lines; the line ends this short of the target's centre
    public float FireLineSeconds = 0.1f;                // design-2c 4.3: the line to the target is looked at again this often (or when my tile / its tile changes)
    public float FireBodyPad = 0.5f;                    // design-2c 4.2: a creature that is not an enemy (cattle, a critter) this near the line shuts it (it would be hit)
    public float FireEnemyPad = 0.4f;                   // … another enemy this near: the line stays open (that enemy is hit — Blocker=enemy)
    public bool FirePvp = false;                        // PvP on: a player on the line shuts it (off: the arrow passes a player — 2c-0 measured)
    public int RangedWearShots = 5;                     // 4.5: a ranged weapon with this many shots (durability) left or fewer is not used (1 shot = 1 [측정])
    public float RecoilTiles = 1.0f, RecoilPad = 0.3f;  // R0 5절: the musket pushes me 0.7~1.0 tiles back at each shot — no shot unless that much + pad is open behind me
    public int MissStopShots = 3;                       // design-2c 8.2: 3 shots in a row from one place (1 tile) that did not hit the target …
    public float LearnedBlockSeconds = 60f;             // … a stopped one: the cell it stopped in shuts the line for this long
    public float ShootMaxShrink = 2f, ShootMaxFloor = 4f;   // … lost ones only: ShootMaxTiles − 2 for this fight (not under 4)
    public float RangedStuckSeconds = 8f;               // design-2c 8.2-4: shooting this long with no damage on the target → melee if any, else run away
    public float ShotFateSeconds = 0.3f;                // design-2c 8.1: a projectile of mine that appears within this after a shot is that shot's; the hit counts this long after its end
    public float ReachRecheckSeconds = 1f;
    // R1 실기 결함 1: one shot's own window — the press → the arrow, its flight at FireArrowSpeed (the record's arrows 15; the musket 25 is
    // inside it) and the hit delay + a tick; a drop of the target's health is that shot's only inside it (the shots 0.7 s apart overlap
    // otherwise: the old window ran to the projectile's end, 2.2 s — 3~4 shots)
    public float FireArrowSpeed = 15f, ShotHitPad = 0.3f;
    // R1 실기 결함 4 (R0 5절 + 디컴파일 PlayerAttackRoutineSystem: push = aim × windupForce × (lungeForce − recoilForce)): the push is
    // ∝ recoilForce — the musket's 1.0 measured 0.7~1.0 tiles: RecoilTilesPerForce × recoilForce + RecoilPad must be open behind me
    public float RecoilTilesPerForce = 1.0f;
    // 검수 r1-1 S4: … and the melee weapon is taken only when the way is short: steps ≤ this × the straight distance + pad (the melee body walks
    // straight with ±45° / ±90° turns — a way round a fence corner is about 1.4 × + a few tiles; a longer one would end in 'no progress')
    public float ReachSwitchFactor = 1.5f, ReachSwitchPad = 3f;              // 3.2 ①: an enemy I cannot walk to is looked at again this often (a way may open)
    // R2 (not used in R1; R0 M6): the bow → sword swap is held by the common attack cooldown min(cooldown, 0.5) — SwapSeconds =
    // max(SwapMinSeconds, SwapCommonCooldown − seconds since the shot); the primary is let go on the swap's frame
    public float SwapCommonCooldown = 0.5f, SwapMinSeconds = 0.05f;
    // ---- 원거리 R2 (전투 전종 설계 4.3 · 4.4 · 4.6, 6절 단계 10 = design-2c 2c-2a 5.3 · 5.5 · 6 + 돌진 합침)
    public float SwitchPad = 0.3f;                      // design-2c 5.5: SwitchTiles(r) = reach + chase × (SwapSeconds + r) + this
    public float SwitchBackTiles = 5f, SwitchBackSeconds = 1f; public int MaxSwitchBacks = 3;   // E1: back to the bow only when it is 5 tiles off for 1 s and coming, 3 times a fight
    public float MeleeToRangedSeconds = 0.3f;           // R0 M6: the sword → bow first arrow 0.28~0.30 s (the common cooldown of the swing)
    public float LineShutSwitchTiles = 3f;              // design-2c 5.5: the line shut with it within this — to the melee weapon
    public int CarefulHits = 2;                         // 4.3 row 5: hits I can take at most this (one more than the leave's 1) and the fight goes on → ranged + keeping off
    public float KeepMinPad = 0.5f, KeepJumpPad = 1f, KeepChargeMin = 3f, KeepMaxTiles = 6f;   // 4.4: KeepMin = Z + 0.5 / its range + 1 / 3.0; KeepMax = min(6, the weapon's reach)
    public float CornerRun = 1.5f;                      // design-2c 5.3: the five ways' free run under this — a corner
    public float LineWaitSeconds = 3f, LineSeekSeconds = 4f; public int LineSeekSteps = 4, LineSeekMax = 3;   // design-2c 6: the line shut 3 s, the way not 1 tile shorter → a cell within 4 steps; given up after 4 s, 3 times a fight
    public float LineSeekGain = 1f, LineSeekZonePad = 1f;
    public float StallSeconds = 1.5f, StallGain = 0.5f;   // R2 검수 S2: first mode, under FirstShotMin, the enemy not this much nearer this long → melee
    public float LastResortRecheckSeconds = 2f;          // R2 검수 S4: the last resort asks the flight again this often once 'cannot flee' is over
    public float StopLineTiles = 1.5f;                   // R2 실기 결함 4: a stop cell is learned only within this of the shot's own line (me → the target at the shot), short of the target
    public float KeepShotSide = 0.23f, KeepShotPad = 0.1f, KeepShotMinTiles = 2.5f, ChargeCooldown = 1.0f;   // 4.6: a Keep shot only with ShotLen + the side step 0.23 + 0.1 before the next charge's earliest; not within 2.5; its cooldown after the window / recover 1.0 [측정 1.0~1.05]
    // ---- 여러 마리 원거리 ⑥r (2026-11-26, design 3.1판; Core/AICombatMany.cs). First values with no measure behind them (design 9절)
    public bool ManyRangedOn = true;                    // AIPlayers/combatmanyranged.off turns it off (S/AICombatSwitch.cs)
    public float KiteSafe = 0.5f;                       // 3.1: the band = KeepMin + this
    public float KiteShotPad = 0.3f;                    // 3.3: a walking shot keeps every threat this far beyond its danger
    public float BandExit = 0.4f;                       // 3.3 (I4): near when inside the band, not near again only beyond band + this
    public float ModeHold = 0.3f;                       // 3.3 (I4): a kite / stand mode is held at least this long
    public float ManyFastExit = 0.9f, ManyFastExitSeconds = 1f;   // 3.3: fast while chase ≥ my walk; not fast once under this × my walk for this long
    public float ReopenRun = 2.5f, ReopenLook = 3.0f, ManyReopenSeconds = 0.5f;   // 3.6 (I2): back to the ranged weapon — the way away open this far (looked at this far) this long
    public float ManyHoldSeconds = 0.5f;                // 3.7: the target held this long
    public float ManyCornerSeconds = 0.3f;              // 3.5: no way away while a threat is near this long — cornered
    public float ManyStuckSeconds = 1.0f, ManyStuckTiles = 0.3f;   // 재검수 2 중요 1 [근거 없는 첫 값]: a walk asked for that moves under ManyStuckTiles in ManyStuckSeconds is no way
    public float ManyShortWay = 2.0f;                   // HEAD 결정 D3 [근거 없는 첫 값]: the longest way away (not deeper into a zone) under this while a threat is near — cornered (ManyCornerSeconds)
    public float GuessReachPad = 0.5f;                  // a guessed melee kind (no body reads it): its zone is at least FoeReachFallback + my radius + this (the lunge not read)
    public float GuessBackSeconds = 1.0f;               // [근거 없는 첫 값] a guessed kind with no wind-up to read: after a swing, wait this long out of its zone before closing again
    public float ManyMeleeRelaxSeconds = 1.0f;          // HEAD 결정 D3 [근거 없는 첫 값]: cornered melee with no 'every other quiet' window this long — swing on the target's gate alone
    public float KiteGain = 0.5f, KiteNoGainSeconds = 1.5f;   // impl (CSM corner pocket): kiting whose nearest near threat has not grown this far off this long — cornered too
    public float ManySettleSeconds = 0.75f;             // 2.3 (B1): ⑥r → 1:1 only after one enemy has targeted me this long
    public float ManyShiftHoldSeconds = 2f;             // 검수 1 중요 3 [근거 없는 첫 값]: ⑥r → 1:1 not within this of the last shift
    public int ManyMaxDownShifts = 1;                   // 검수 1 중요 3 [근거 없는 첫 값]: ⑥r → 1:1 at most this often a fight (then ⑥r stays — its body fights one too); 1:1 → ⑥r is never held back
    public float UnknownAvoid = 3f;                     // 3.1 (I6): a charge kind with combatcommit.off in a many fight — its circle is kept out of
    public float ManyThreatTiles = 3f, ManyDropTiles = 20f;   // 3.1: a threat = one targeting me + one fighting within this; farther than ManyDropTiles left out
    // ---- ⑥r 걷는 방향 후보 (결함 1, design-orbit-2.md, 2026-11-26) [모두 근거 없는 첫 값 — CSM 비교용, 사용자 선택 전]. ManyWay: 0 = 지금 (AwayDir 그대로),
    // 1 = A 넓은 쪽 먼저 (±90° 안 WideRun 이상 길을 CornerRun 길보다 먼저), 2 = B 속도에 묶은 원 돌기 (OrbitDir). 0이면 지금과 글자 하나 다르지 않게 돈다.
    public int ManyWay = 0;
    public float WideRun = 2.5f;
    public float OrbitLook = 5f, OrbitMinRun = 1.0f, OrbitRunShare = 0.5f, OrbitMinGain = -0.2f, OrbitNarrow = 2.5f;
    public float OrbitTurnHold = 1.0f, OrbitTurnSide = 0.3f, OrbitSignForget = 2f, OrbitKeepGap = 0.15f;
    public float OrbitWGain = 0.6f, OrbitWOpen = 0.8f, OrbitWRoom = 0.8f, OrbitWKeep = 0.3f, OrbitWSide = 0.35f, OrbitWSlow = 0.3f, OrbitWArea = 0.6f;
    public float OrbitSpeedPad = 0.5f;                  // B: the side bonus only on ways that run from every near threat: walk × gain_i ≥ Chase_i + this
    public float OrbitRoomStep = 2.5f, OrbitRoomLook = 4f, OrbitRoomOk = 0.5f; public int OrbitRoomTop = 4;   // room: 4 ways' mean free run at the way's end; measured for the best partial scores only
}

// One enemy's melee attack as read this frame (AICombatSense). Unknown numbers are -1.
public struct CombatFoeRead
{
    public int Phase;            // 0 = not attacking, 1 = wind-up, 2 = attacking
    public float PhaseLeft;      // seconds left of the phase
    public bool HitDone;         // phase 2: the game's flag (it comes BEFORE my health drops — used only when the wind-up's end was not seen)
    public float SinceTellEnd;   // seconds since this enemy's last wind-up ended (< 0: not seen)
    public float CooldownLeft;   // 0 = ready
    public float Anticipation;   // the wind-up's length
    public float CooldownMin;    // the data's lower cooldown (unknown counts as 0 in 'strike done')
    public float Range;          // the start range (<= 0 unknown)
    public float BodyRadius;     // my combat radius the game subtracts
    public float Dist;           // centre distance now
    public bool Blocked;         // a wall on the straight line
    public float HitMeAgo;       // seconds since this enemy last hit me (< 0: it has not)
}

// design 2.3: 전조 / 타격 중 / 판정 끝 / (사거리 안: 준비됨 또는 쿨다운) / 사거리 밖·막힘 / 모름. '방금 맞음' is the JustHit flag.
public enum CombatHitCase { Tell, Striking, StrikeDone, InRange, CannotNow, Unknown }

public struct CombatHitTime
{
    public CombatHitCase Case;
    public float T;            // seconds to the earliest hit that can reach me; +Infinity = cannot now; -1 = unknown
    public float IfEntering;   // the same for a place inside its range (CannotNow: max(cooldown, 0) + wind-up); -1 unknown
    public bool Ready;         // InRange with the cooldown over: T is the wind-up length + the hit delay
    public bool JustHit;       // it hit me within HitAgainSeconds: T is at least the rest of that second
    public float Floor;        // JustHit: 1 - s (also given when the case is Unknown); else 0
    public bool Known => Case != CombatHitCase.Unknown;
}

// NotYet: no enemy that targets me (only one after the host or a mate, one that has not turned to me yet, or a fight that
// began with a hit and no enemy read) — nothing is taken now and nothing is released; the hook looks again at an event.
public enum CombatSafety { Ok, NotYet, ManyThreats, Unsupported, UnknownKind }
public enum CannotFleeKind { None, NoPath, FastChaser, NoGain }

// What one threat enemy attacks with: its kind's components (read once per kind), the game facts' record of the kind, and
// this entity's own melee switch.
public struct CombatThreatInfo
{
    public string Name;
    public bool Known;           // the kind's components could be read
    public bool Melee, Jump, Range, Charge, Touch, Boss;
    public bool MeleeDisabled;   // this entity's melee attack is switched off
    public GameFactsHit Facts;   // the game facts' record of the kind
    public string OtherAttacks;  // the record's attack kinds other than melee / damageObject, comma separated ("" none)
    // 2d-1a (design-2d.md 4.7): a kind the charge body takes (AICombatCommit.Takes: MushroomBrute) and AIPlayers/combatcommit.off
    // is not there (제안 12, 정함 2026-11-19: on by default) — the safety valve lets a charge-only one of it pass
    public bool CommitKnown;
    public float JumpTell;       // 검수 1 I1: the jump attack's wind-up (the kind profile; 0 not read) — a wind-up within the jump body's stop is not taken
    // Straight-line ranged shooter flag: true when the game-facts shot is straight and this entity's range state matches.
    public bool RangeKnown;
    public int ObjectId;
    public bool BossAllowed;
    public bool BossAllowNoGrace;
    public bool BossAllowHostGrace;
    public float BossAllowHostGraceUntil;
    public bool HasBossEntityId;
    public int BossEntityId;
}

// What the brain reads for one hook frame.
public struct CombatHookIn
{
    public bool Supported;       // whether this stage has a body for the fight (true in production)
    public bool FightOn; public int FightN;   // a fight is on and its number (until stage 3: the brain's combat mode and its number)
    public bool Held, Locked, Down;   // test hold, the detonation lock, health 0
    public bool SkillMine;       // AIBody.Current is the combat skill and it runs (a closing tail counts as running)
    public bool TailRunning;     // AIBody.TailRunning
    // the sense's reads of this frame (cheap, every frame):
    public bool Urgent;          // a threat enemy of the last heavy observation is gone from the sense (it died): looked at now, whatever the gap
    public bool NoFoe;           // the sense reads no live enemy at all (an observation is cheap then)
    public bool Event;           // something changed: an enemy came into the sense or left it (died), one began or stopped targeting me, the line to one opened or closed, I was hit
    public bool Candidate;       // an enemy within the combat range targets me, or I was hit lately (a fight worth a look)
    public bool TargetFlip;      // review-2cp 상-1: an enemy came, or one began / stopped targeting me (a held fight's stable stretch starts over)
    public bool LightThreat;     // a threat enemy of the last heavy observation is alive, targets me (or hit me lately), is near and nothing is between
    public float Now;
    // P1a (3.5.1-3): the light leave check of a fight the script does not hold (AICombatScript.LeaveCheckDue) said leave this frame
    public bool LeaveNow;
    // P2 (3.5.3 I9a): the body is dodging now (a jump in the air, a charge under way, a wind-up stepped back from): a safety
    // refusal while in charge waits for the dodge's end
    public bool Dodging;
    public bool HurtNow;             // hurt this frame (or recent hit in sense) for NotYet no-threat-hurt entry
    public bool NoThreatCooling;     // now < NoThreatCooldownUntil (suppresses repeat hazard-step)
    public bool BurstStopped;        // external restart burst cooldown or safe-stop active (separate from Exceptions)
}
public struct CombatObserved
{
    public bool FightOn; public int FightN;
    public int Threats, Mine;    // threat enemies, and those of them that target me (read afresh at the observation)
    public CombatSafety Safety; public string SafetyWhy;
    public bool NoMelee;         // taking: no usable melee weapon / damaging tool in the hotbar or the bag (2b)
    public bool Pass; public string PassWhy;   // taking: the engage decision (AICombatDecide.Engage) leaves this fight
    public bool Flee; public bool FleeHealth; public bool FleeEarlyHealth;  // 2a-2: … and the script takes it to run away (design 5.6) instead of letting it go; the leave is for a health reason
    public bool FleeUnwinnable; public string FleeFoeName;
    // 2c-p (design 8.3): a leave that cannot run (Pass without Flee) — the script's answer: FightOn (a non-health leave with
    // no way to run), Hold (the health flight's rest: dodge and bait, no strike), else LetGo as before
    public CombatHandAnswer PassAnswer;
    public CombatFightCategory Category;       // design 16.2, for the lines (the take, the hold, the retake)
    // P1a (3.5.1-4 · 7): the leave of a fight the script does not hold — taken BEFORE the safety valve's no. LeaveAnswer: Flee (a
    // way to run was planned), else the 'cannot flee' answer (FightOn / Hold / FleeRetry — never a release)
    public bool LeaveNow; public string LeaveWhy; public bool LeaveBoss; public CombatHandAnswer LeaveAnswer;
    public bool RetreatToEnd;                  // 3.5.1-6: this flight is the third from the same enemy within 60 s — to the retreat point
    public bool BossAllowed;
    public bool BossAllowNoGrace;
    public bool BossAllowHostGrace;
    public float BossAllowHostGraceUntil;
    public bool HasBossEntityId;
    public int BossEntityId;
}
public struct CombatHookOut
{
    public bool Handled;         // the brain tick returns here (the script is in charge)
    public bool Start; public string StartWhy;   // start the combat skill now: "takeover" | "restart" | "tail cut"
    public bool Observed;        // the heavy observation ran this frame
    public bool Kept;            // the light keep ran this frame
    public bool Waiting;         // "not yet": no enemy targets me — not taken, not released
    public bool ReleasedNow; public string Note;
    public bool HeldNow;         // 2c-p: the safety valve said no — held (not released): taken again when it passes
    public bool Retake;          // 2c-p: this takeover takes a held fight again (StartWhy stays "takeover")
    public bool Answered;        // 2c-p: this takeover is the script's answer to a leave that cannot run (CombatScriptState.PassAnswer)
    public bool LeaveTake;       // P1a: this takeover is the leave of a held / released fight (3.5.1-4)
    public bool BossAssistEnded; // ally/self boss combat allowance ended without grace (suppresses solo boss-flee report)
    public bool CancelBossFleeToAssist; // plain boss flee cancelled to join an allowed boss fight
    public bool Unreleased;      // P1a (R2-I1): a released fight's leave check said leave — the release is lifted and the fight observed
    public bool Shifted; public CombatFightCategory ShiftFrom, ShiftTo; public float ShiftSettle;   // ⑥r (design 3.1판 2.3): the fight in charge shifted between 1:1 and ⑥r this frame
    public bool CloseModeNoThreat;   // NotYet without active hurt or during no-threat cooldown: close combat mode immediately
    public bool EmergencyBack;       // emergency cooldown, emergency stop, or burst stop: run CombatEmergencyBackSkill
}

public enum CombatSelfEnd { None, ModeEnded, Released, SwitchOff }
public enum CombatEndCause { ModeEnded, Released, SwitchOff, HookRestart, OutsideStop, Down, Exception }
public struct CombatEndEffects
{
    public bool HandBack;        // the fight goes back to the brain's own flow: the urgent flags set meanwhile are cleared
    public bool CountedException;
    public bool EmergencyReport; // 3rd real exception reached: send immediate upper report
}

// The measure mode's body (TEST ONLY: AIPlayers/combatmeasure.on with testcmds.on; the file's first line picks it).
public sealed class CombatMeasurePlan
{
    public const string Stand = "stand", Back = "back", Side = "side", Swing = "swing", Once = "once", Eat = "eat";
    public const string Ground = "ground";   // no fight: the hook logs the walk map of where the character stands (picking a place for the scenes)
    public string Mode = Stand;
    public float Arg = -1f;      // back: seconds to wait after the wind-up is first seen (default 0); side: seconds before the wind-up's end to start (default 0)
    public float Door = -1f;     // door=<s>: the stuck door's seconds for this measuring run (default CombatScriptParams.StuckReleaseSeconds)
    public string Note = "";     // what was not understood
    public string Text => Mode + (Arg >= 0f ? " " + Arg.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) : "") + (Door >= 0f ? " door=" + Door.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) : "") + (Note != "" ? " (" + Note + ")" : "");

    // "" → stand. "back 0.1 door=60", "side", "swing", "once", "eat". An unknown word → stand, with the note.
    public static CombatMeasurePlan Parse(string text)
    {
        var p = new CombatMeasurePlan();
        string line = (text ?? "").Replace("\r", "\n").Trim();
        int nl = line.IndexOf('\n'); if (nl >= 0) line = line.Substring(0, nl);
        foreach (var raw in line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string w = raw.ToLowerInvariant();
            if (w == Stand || w == Back || w == Side || w == Swing || w == Once || w == Eat || w == Ground) { p.Mode = w; continue; }
            if (w.StartsWith("door=", StringComparison.Ordinal))
            {
                if (float.TryParse(w.Substring(5), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float d) && d > 0f) p.Door = d;
                else p.Note = "door 값 못 읽음: " + raw;
                continue;
            }
            if (float.TryParse(w, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float a) && a >= 0f) { p.Arg = a; continue; }
            p.Note = "모르는 말: " + raw;
        }
        return p;
    }
}

// The state of one member's fight. It lives in the brain's member id table (AIBrain.CombatScript.cs), so a restart of the
// combat skill (a cut tail, an outside stop, an exception) keeps it. One fight = one decision whether the script takes it
// (it may wait: "not yet"), and at most one release. Until stage 3 a fight is one combat mode of the brain.
public sealed class CombatScriptState : StepScriptState
{
    public CombatScriptState(uint seed) : base(seed) { }

    public CombatScriptParams ActiveParams = CombatScriptParams.Default;
    public bool InstantPotionEating;
    public float LastInstantPotionAteAt = -99f;
    public bool IsInPotionSettle(float now, float settleSeconds = 1.5f)
        => InstantPotionEating || (LastInstantPotionAteAt > -50f && now - LastInstantPotionAteAt < settleSeconds);
    public bool IsInBossPotionSettle(float now, float buffReadSeconds)
        => InstantPotionEating || (LastInstantPotionAteAt > -50f && now - LastInstantPotionAteAt < buffReadSeconds);
    public readonly CombatAllyDownTracker AllyDownTracker = new CombatAllyDownTracker();
    public int FightDownedAllies;
    public bool FightHasHpFrac;
    public float FightHpFrac;
    public bool FightHasPotionCount;
    public int FightInstantPotionsLeft = int.MaxValue;
    public bool FightHasReadyInstantPotion;

    public int FightN = -1;              // the fight this state is about
    public float FightSeenAt = -1f;      // when the hook first saw this fight on
    public bool InCharge;                // the script holds this fight
    public bool Waiting; public string WaitWhy = "";       // not yet: no enemy targets me
    public bool Released; public string ReleaseWhy = "";
    // A held fight can be taken again when the safety valve passes.
    // SafetyHolds counts holds in this fight.
    public bool SafetyHeld; public string HeldWhy = ""; public float HeldAt = -1f; public int SafetyHolds, Retakes;
    public CombatFightCategory HeldCategory, Category;     // the category when it was held / when it was (last) taken
    // The answer the take was (FightOn: a leave that cannot run with a weapon; Hold: cannot run without a weapon). Answers = takes with an answer.
    public CombatHandAnswer PassAnswer; public bool HoldNoStrike; public int Answers, StuckAnswers;
    // OkSince — held and valve passing since; CauseGone — a threat of the hold left the sense; HoldStartAt — hold start;
    // FoeAvoid — engage avoidability; StuckIgnoresHurt — after a 'fight on' answer only my damage on the target is progress.
    public float OkSince = -1f, HoldStartAt = -1f; public bool CauseGone, StuckIgnoresHurt; public CombatAvoid FoeAvoid = CombatAvoid.Unknown;
    public float TookAt = -1f, ReleasedAt = -1f, LastHeavyAt = -999f, LastLightAt = -999f;
    public bool ObserveOwed = true;      // the next hook frame observes whatever the events say (a new fight, stood up after a down)
    public bool EventPending;            // an event of the sense has not been looked at yet (two heavy observations are at least ObserveSeconds apart)
    public int Threats, Mine;            // threat enemies at the last heavy observation, and those of them that targeted me
    public int Heavies, Lights;          // heavy observations and light keeps in this fight
    public int Starts, Restarts, TailCuts, Exceptions;
    public string Stance = "";           // what the body is doing (the body's state, or the measure program's name)
    // the fight's own numbers (the round line; 1b-2)
    public int MeleeSlot = -1;           // the slot of the melee weapon / tool the body holds (2b: picked at the take by AICombatDecide.PickWeapon — 10.. = still in the bag: the body moves it into the hotbar first; picked again when it breaks or the target changes)
    public int WeaponSwaps, Eats;        // 2b: weapon picks that changed the held one after the take; eats in this fight (round line)
    public int HeldId = -1;              // the enemy the fight was taken against (its entity index)
    public float KilledAt = -1f;         // when it was seen killed
    public int Swings, SwingsUnderGate;  // my swings started while in charge; those started with the strike gate shut
    public int SwingsUnderGateOverTick;  // … of those, shut by more than the gate's tick of spare (AICombatBody.UnderGateOverTick: the pass criterion counts these)
    public int Tells0, Hits0;   // Measured wind-ups and hits when the fight was taken.
    public int OneHitSeen, PerSwingSeen; // the largest hit of the enemy on me / of mine on it seen in this fight
    public float TakeX, TakeY, MaxFromTake;
    public bool Downed;                  // the character went down while the script held the fight
    // 2a-1: my hits on the target (the reckoning's seen swing), the decisions of this fight (round line, yes/no record)
    public int MyHitSum, MyHitN;
    public string EngageRule = "", RetreatRule = ""; public int RetreatSaid = -1;   // the engage row; the last escape row decided (RetreatSaid: -1 none, 0 stay, 1 leave)
    public string LeaveRule = "";        // 2b 실기 낮-2: the last leave of this fight that acted, "<rule>:leave" (AICombatDecide.LeaveRuleAfter; round line leaveRule)
    public bool FirstTakeHandled;   // Includes emergency back-off before the regular combat skill starts.
    public bool HeldBackSaid;            // a leave for a health reason was held back by InterimReleaseOn in this fight (round line heldBack=1: what the rule would have done)
    public bool EngageNoted; public int HpAtFight = -1;   // a NoteCode was written for this fight's engage (its outcome is owed); my health when it was decided
    public string EngageNoteKey = "";
    public int EngageSeq;
    public float EngageAt = -1f;
    public int EngageHits0;
    public float EngageKilledAt = -1f;
    public int EscapeHp = -1;
    public int EscapeHits = -1;
    public string EngageRetreatRule = "";
    public string EngageLeaveRule = "";
    // 2a-2: running away (design 5.6). FleeOrder: a rule's leave asks the body to run away (the engage at the takeover, or the
    // escape rows during the fight); Fleeing: the body runs away now. FleeHealth: the leave was for a health reason (when no
    // place to run to is found such a leave fights on — 'cannot flee'; another leave lets the fight go as before).
    public bool FleeOrder, Fleeing, FleeHealth; public string FleeWhy = "";
    public bool FleeUnwinnable; public string FleeFoeName = "";
    public bool FleeByNoDamage;
    public bool FleeByStuck;
    public bool FleeByBoss;
    public bool FleeByBossDisengage;
    public readonly HashSet<CombatEntityKey> BaseFoes = new HashSet<CombatEntityKey>();
    public bool BaseFight;
    public bool BareHand;
    public bool FleeEarlyHealth;         // health flee triggered before MinEngageSeconds or against a full-HP <=2-hit foe
    public bool RespawnEvacuate;         // evacuation flight using respawn immunity right after revival
    public bool FleeFightOn;             // 2c-p (design 8.3): a non-health leave whose answer to 'cannot flee' is to fight on (no damage, no progress) — not the weapon leaves
    // 실기 뒤 고침 A: the flight planned where the leave was decided (the engage, the skill's Leave); the body's first plan IS this
    // one (same function, same inputs, same frame) — so a take is never followed by a same-frame 'cannot flee' ①
    public CombatFlightPlan FleePlanned;
    // General cannot-flee latch for the current fight (cleared on a new fight number, and early-reopened when a valid route opens).
    public float CannotFleeUntil = -1f; public string CannotFleeWhy = "";
    public CannotFleeKind CannotFleeKind;
    public int CannotFleeFightN = -1;
    public int CannotFleeCount;
    public int CannotFleeRetryTries;
    public float CannotFleeFromX, CannotFleeFromY, CannotFleeProbeAt = -99f;
    public float CannotFleeLastProbeX, CannotFleeLastProbeY;
    public bool WasSafeCombat;
    public bool CannotFlee(float now) => now < CannotFleeUntil;
    public bool IsSafeCombat(float now, CombatScriptParams P)
        => CannotFlee(now) && !BaseFight && !BossAllowed && !GuardOnly && HitsICanTakeNow != int.MaxValue && HitsICanTakeNow <= P.EscapeMaxHitsToLeave;
    public void LatchCannotFlee(string why, float now, CombatScriptParams P, float meX = 0f, float meY = 0f, CannotFleeKind kind = CannotFleeKind.None)
    {
        CannotFleeUntil = now + P.CannotFleeHoldSeconds;
        CannotFleeWhy = why ?? "";
        if (kind == CannotFleeKind.None && CannotFleeWhy.Length > 0)
        {
            switch (CannotFleeWhy[0])
            {
                case '①': kind = CannotFleeKind.NoPath; break;
                case '②': kind = CannotFleeKind.FastChaser; break;
                case '③': kind = CannotFleeKind.NoGain; break;
            }
        }
        CannotFleeKind = kind;
        CannotFleeFightN = FightN;
        CannotFleeFromX = meX;
        CannotFleeFromY = meY;
        CannotFleeLastProbeX = meX;
        CannotFleeLastProbeY = meY;
        CannotFleeRetryTries = 0;
        CannotFleeProbeAt = now;
        FleePendingUntil = -1f;
    }
    public void ClearCannotFlee()
    {
        CannotFleeUntil = -1f;
        CannotFleeWhy = "";
        CannotFleeKind = CannotFleeKind.None;
        CannotFleeFightN = -1;
        CannotFleeRetryTries = 0;
        CannotFleeLastProbeX = 0f;
        CannotFleeLastProbeY = 0f;
        CannotFleeProbeAt = -99f;
    }
    public bool CanProbeCannotFleeReopen(float meX, float meY, float now, CombatScriptParams P)
    {
        if (CannotFleeKind == CannotFleeKind.NoGain) return false;
        if (!CannotFlee(now) || CannotFleeFightN != FightN) return false;
        if (now - CannotFleeProbeAt < P.CannotFleeReopenSeconds) return false;
        float dx = meX - CannotFleeFromX, dy = meY - CannotFleeFromY;
        return dx * dx + dy * dy >= P.CannotFleeReopenMoveTiles * P.CannotFleeReopenMoveTiles;
    }
    public void NoteCannotFleeProbe(float now) => CannotFleeProbeAt = now;
    public bool CanProbeDangerFleeReopen(float meX, float meY, float now, CombatScriptParams P)
    {
        if (CannotFleeKind == CannotFleeKind.NoGain) return false;
        if (!CannotFlee(now) || CannotFleeFightN != FightN) return false;
        float dx = meX - CannotFleeLastProbeX, dy = meY - CannotFleeLastProbeY;
        if (dx * dx + dy * dy >= P.CannotFleeReopenMoveTiles * P.CannotFleeReopenMoveTiles
            && now - CannotFleeProbeAt >= P.FleeRetrySeconds)
            return true;
        return now - CannotFleeProbeAt >= AICombatScript.FleeRetryGap(CannotFleeRetryTries, P);
    }
    public void NoteDangerFleeProbe(float meX, float meY, float now, CombatScriptParams P)
    {
        float dx = meX - CannotFleeLastProbeX, dy = meY - CannotFleeLastProbeY;
        if (dx * dx + dy * dy >= P.CannotFleeReopenMoveTiles * P.CannotFleeReopenMoveTiles)
            CannotFleeRetryTries = 0;
        CannotFleeLastProbeX = meX;
        CannotFleeLastProbeY = meY;
        CannotFleeProbeAt = now;
    }
    // 'cannot flee' ④ (a ranged chaser whose shots would down me in the flight): held CannotFleeHoldSeconds once true, for that chaser
    // (PursuedFoe: its entity index and version) — it holds while the chaser is there, targets me and is still faster than my walk allows
    // (AICombatFlee.PursuitHolds); a new fight clears it. Only the health leave reads it (EngageRule / EscapeRule: stay; the hook's leave of
    // a fight it does not hold: no leave) — the other flights (a boss, no weapon, no progress) run as ever. PursuedLeaveSaid: the hook's line
    public float PursuedUntil = -1f; public string PursuedWhy = ""; public int PursuedFoe = -1, PursuedFoeVer = -1; public bool PursuedLeaveSaid;
    public bool Pursued(float now) => now < PursuedUntil;
    public void LatchPursued(string why, int foe, int foeVer, float now, CombatScriptParams P) { PursuedUntil = now + P.CannotFleeHoldSeconds; PursuedWhy = why ?? ""; PursuedFoe = foe; PursuedFoeVer = foeVer; PursuedLeaveSaid = false; }
    public void ClearPursued() { PursuedUntil = -1f; PursuedWhy = ""; PursuedFoe = -1; PursuedFoeVer = -1; PursuedLeaveSaid = false; }
    // Short wait while the combat-lane path plan is still computing (separate from general CannotFlee).
    public float FleePendingUntil = -1f; public string FleePendingWhy = "";
    public bool FleePending(float now) => now < FleePendingUntil;
    public void LatchFleePending(string why, float now, CombatScriptParams P) { FleePendingUntil = now + P.FleePendingSeconds; FleePendingWhy = why ?? ""; }
    public void ClearFleePending() { FleePendingUntil = -1f; FleePendingWhy = ""; }
    // Progress clock: target and its health, last change, last observed dealt damage, last hurt.
    public int TargetId = -1, TargetHp = -1;
    public float TargetHpAt = -1f, LastDealtAt = -1f, LastHurtAt = -999f;
    float _noThreatHurtSince = -1f;
    // 2d-1a (design-2d.md 개정 2): the charge body's memory of this fight (Core/AICombatCommit.cs — the forced count and the
    // relocations outlive a restarted skill) and the round line's counts: the charges of the held one when it was taken (-1 not
    // read yet) and last read, my swings started in its window / out of it
    public readonly CommitBodyMemory CommitBody = new CommitBodyMemory();
    public int CommitCharges0 = -1, CommitCharges = -1, PunishSwings, OffWindowSwings;
    // P1a (3.5.1): the leave of a fight the script does not hold. LeaveCheckAt / LeaveObserveAt: the light check's and its heavy
    // observation's clocks; LeaveAsk: the next heavy observation judges the leave before the safety valve (a leave check said so,
    // or the first look after an escape); LeaveTaken: the fight was taken by such a leave (a safety refusal no longer holds it);
    // ReleaseEmergency: released by the emergency branch (exceptions, the restart limit, the host's stop) — no leave lifts it.
    public float LeaveCheckAt = -999f, LeaveObserveAt = -999f; public bool LeaveAsk, LeaveTaken, ReleaseEmergency;
    // 3.5.1-4: no way to run and no body for the category — the flight is tried again every FleeRetrySeconds (FleeRetryAt: the last try)
    public bool FleeRetry; public float FleeRetryAt = -999f; public int FleeRetryTries;
    public bool FleeRetryHasProbe; public float FleeRetryProbeX, FleeRetryProbeY;
    public bool HasLastStagedEscape; public int LastStagedFromX, LastStagedFromY; public float LastStagedAt = -999f;
    public bool JumpKeepingAway;         // 검수 1 B2: the jump body keeps away this frame (my walk cannot make the dodge) — not 'stuck'
    public float HoldRetryAt = -999f; public int HoldRetryTries;   // 재검수 I5: a hold with no melee weapon tries the flight again
    public bool RetreatToEnd;            // 3.5.1-6: this flight walks to the retreat point (the 3 s aggro end does not end it)
    public bool BossFlee;                // 3.5.1-7: the fight was taken to run away from a boss
    public bool EndedByEscape;           // 3.5.1-6: the last stretch ended by an escape (the fight goes on for the round line)
    public bool EscapeQuietDone;
    public string EscapeWhy = "";        // reason recorded when the stretch ended via EscapeEnd
    public float EscapedAt = -999f;      // TPC 실기 결함 2: when it ended (the quiet after it)
    public int LeaveHelds, FleeRetries, BossFlees;   // the round line: leaveHeld= fleeRetry= bossFlee=
    // P2 (3.3 J, 3.5.3 I9a): the body dodges now (the hook holds a safety refusal until the dodge's end); the jump body's counts
    // of this fight (the round line: jumps= jumpHits= jumpForced= jumpKeepAway= jumpRelocations=)
    public bool Dodging;
    public int Jumps, JumpHits, JumpForced, JumpKeepAways, JumpRelocations;
    public int RangeShots, RangeHits, RangeDodges, RangeForced;
    public readonly HashSet<(int foeId, long tick)> RangeRecTicks = new HashSet<(int, long)>();
    public readonly List<(int foeId, long tick, float at, float meX, float meY)> PendingRangeRecHits = new List<(int, long, float, float, float)>();
    // 원거리 R1 (전투 전종 설계 4절; design-2c 3.2 · 5.2 · 8): the fight's ranged weapon — RangedSlot (picked at the take, 10.. bag), Ranged: the
    // body shoots with it now (RangedWhy: rangedOnly | unreachable), RangedRecoil: its recoil (the musket); the shots' counts (round line)
    // and their memory (Core/AICombatFire FireMemory: learned blocks, the shrunk reach); Wields: weapon-mode changes after the take
    public int RangedSlot = -1; public bool Ranged, RangedLast, RangedFirst, RangedKiteOnly; public int SwitchBacks, HitsICanTakeNow = int.MaxValue, LastOneHit; public float LineShutFor; public string MeleeWhy = ""; public float SwapAt = -99f; public string RangedWhy = ""; public float RangedRecoil;
    public int Shots, ShotHits, ShotStopped, ShotLost, ShotOther, ShotUnread, ShotsLineShut, Wields;
    public readonly FireMemory Fire = new FireMemory();
    // ⑥r (design 3.1판 2.3): the shift between 1:1 and ⑥r inside the fight — since when the observation has seen a category the shift is
    // owed to (-1 not), the shifts of this fight, the last one's time
    public float ShiftSeenSince = -1f, ShiftAt = -1f; public int CategoryShifts, DownShifts;
    public bool ShiftDeferredByDodge;
    public bool EscapedByHealth;
    public bool EscapedByBossRetreat;
    public bool IsFleeingNow => Fleeing || FleeOrder || FleeRetry;
    public void ClearFleeReasons()
    {
        FleeHealth = false;
        FleeEarlyHealth = false;
        FleeUnwinnable = false;
        FleeFoeName = "";
        FleePriorSurvival = false;
        FleeFightOn = false;
        FleeByNoDamage = false;
        FleeByStuck = false;
        FleeByBoss = false;
        FleeByBossDisengage = false;
    }

    // Latches a non-boss foe seen inside the main base for this fight.
    public bool NoteBaseFoe(CombatEntityKey key, bool inBase, bool boss)
    {
        if (boss || !inBase || key.IsNull) return false;
        return BaseFoes.Add(key);
    }

    public bool IsBaseFoe(CombatEntityKey key) => !key.IsNull && BaseFoes.Contains(key);

    // Derives BaseFight from whether any currently active non-boss threat belongs to BaseFoes.
    public bool SyncActiveBaseFight(IEnumerable<CombatEntityKey> activeNonBossKeys)
    {
        bool active = false;
        if (BaseFoes.Count > 0 && activeNonBossKeys != null)
        {
            foreach (var k in activeNonBossKeys)
            {
                if (!k.IsNull && BaseFoes.Contains(k)) { active = true; break; }
            }
        }
        BaseFight = active;
        if (active) RangedKiteOnly = false;
        return active;
    }

    // Cancels general flight, retry, hold, or respawn evacuation when BaseFight activates (preserving boss, no-damage, and stuck retreats).
    public bool CancelBaseGeneralFlight(float now)
    {
        if (!BaseFight || BossAllowed || BossFlee || FleeByBoss || FleeByNoDamage || FleeByStuck) return false;
        bool hadFlight = FleeOrder || Fleeing || FleeRetry || HoldNoStrike || RespawnEvacuate || FleePending(now);
        if (!hadFlight) return false;
        FleeOrder = false;
        Fleeing = false;
        RespawnEvacuate = false;
        FleeRetry = false;
        FleeRetryTries = 0;
        HoldNoStrike = false;
        HoldStartAt = -1f;
        HoldRetryTries = 0;
        LeaveTaken = false;
        RetreatToEnd = false;
        FleeWhy = "";
        FleePlanned = null;
        ClearFleeReasons();
        ClearCannotFlee();
        ClearFleePending();
        RestartProgressClock(now);
        return true;
    }
    // Engage clock, initial threat snapshot, and mate-guard state.
    public float EngageStartedAt = -1f;
    public bool EngageClockPending;
    public readonly HashSet<CombatEntityKey> TakeFoes = new HashSet<CombatEntityKey>();
    public bool NewFoeOneHitDown;
    // A mate-guard fight: GuardFoes are the enemies that passed the entry check (the mate-guard entry check) in it. GuardFirst is the one it
    // was taken against; GuardMany: two or more to help against, or another than GuardFirst — the many body until the guard fight ends.
    // GuardFailFoe: the enemy whose help failed last, with none left to help against since. GuardPromoted: the fight turned to self-defence and
    // the body has not followed yet. GuardHeldOnMateAt: when the held enemy was last seen after a mate.
    public bool GuardOnly;
    public readonly HashSet<CombatEntityKey> GuardFoes = new HashSet<CombatEntityKey>();
    public CombatEntityKey GuardFirst = CombatEntityKey.Null;
    public bool GuardMany;
    public CombatEntityKey GuardFailFoe = CombatEntityKey.Null;
    public bool GuardPromoted;
    public float GuardHeldOnMateAt = -99f;
    public void BeginGuard(CombatEntityKey first)
    {
        EndGuard();
        GuardOnly = true; GuardFirst = first;
        if (!first.IsNull) GuardFoes.Add(first);
    }
    public void EndGuard()
    {
        GuardOnly = false; GuardFoes.Clear(); GuardFirst = CombatEntityKey.Null; GuardMany = false; GuardFailFoe = CombatEntityKey.Null; GuardPromoted = false; GuardHeldOnMateAt = -99f;
    }
    public int GuardBaseWallsDug;
    public int GuardBaseWallsReserved;
    public float MinHoldLogAt = -99f;
    // No-threat-hurt, emergency back-off/stop, and boss blocked-flee tracking.
    public bool NoThreatOnly;
    public bool NoThreatPromoting;
    public float EmergencyCooldownUntil = -1f;
    public bool EmergencyStopped;
    public bool HadEmergencyStop;
    public string EmergencyStopWhy = "";
    public bool EmergencyReported;
    public float AttackSkillCleanSince = -1f;
    public bool BossBlockedReported;
    public float BossFleeStartAt = -1f;
    public int BossFleeRetryFails;
    public int BossFleePathFails;
    public bool BossAllowed;
    public bool BossAllowNoGrace;
    public bool FleePriorSurvival;
    public float BossAllowGraceUntil = -1f;
    public int BossAllowedId = -1;
    public int SuppressAssistEndBossId = -1;
    public readonly BossMemory BossBody = new BossMemory();
    public void SuppressAssistEndFleeForBoss(int bossEntityIndex) => SuppressAssistEndBossId = bossEntityIndex;
    public bool ConsumeAssistEndFleeSuppression(int bossEntityIndex)
    {
        if (bossEntityIndex < 0 || SuppressAssistEndBossId != bossEntityIndex) return false;
        SuppressAssistEndBossId = -1;
        return true;
    }
    public int WeaponSlot => Ranged ? RangedSlot : MeleeSlot;          // the slot the body holds
    // Confirmed melee damage attribution (weapon identity, target, and swing sequence).
    public string MyHitWeaponId = "";
    public int MyHitWeaponVar;
    public CombatEntityKey MyHitTarget = CombatEntityKey.Null;
    public uint LastMeleeSwingSeq, LastAttributedSwingSeq;
    public float LastMeleeSwingAt = -99f;
    public int LastMeleeSwingSlot = -1, LastMeleeSwingVar;
    public string LastMeleeSwingWeaponId = "";
    public CombatEntityKey LastMeleeSwingTarget = CombatEntityKey.Null;
    // Per-fight JumpKind soft-trade state (one-shot right survives skill restart; fail counter resets on guard->normal promotion).
    public int JumpApproachSlowFails;
    public bool JumpSoftTradeUsed, JumpSoftTradeActive, JumpDealtFirstStrike;
    // Consecutive confirmed zero-damage solo melee swing counter for auxiliary reposition/abort.
    public CombatEntityKey MeleeMissTarget = CombatEntityKey.Null;
    public int MeleeMissSlot = -1, MeleeMissCount;
    public bool MeleeMissRelocated, MeleeMissRepositioning;
    public int MeleeMissOriginX, MeleeMissOriginY;
    public float MeleeMissRepositionStartAt = -1f, MeleeMissHoldUntil = -1f;
    public uint MeleeMissCheckedSeq;
    public bool HasArm => RangedKiteOnly ? (Ranged && RangedSlot >= 0) : (Ranged ? RangedSlot >= 0 : MeleeSlot >= 0);   // a weapon to fight on with (the 'cannot flee' answer)

    // A new fight: everything of the last one goes. Returns true when it was a new fight.
    public bool BeginFight(int fightN, float now)
    {
        if (fightN == FightN) return false;
        FightN = fightN; FightSeenAt = now;
        InCharge = false; Waiting = false; WaitWhy = ""; Released = false; ReleaseWhy = ""; TookAt = -1f; ReleasedAt = -1f;
        LastHeavyAt = -999f; LastLightAt = -999f; ObserveOwed = true; EventPending = false; Threats = 0; Mine = 0; Heavies = 0; Lights = 0;
        FirstTakeHandled = false;
        Starts = 0; Restarts = 0; TailCuts = 0; Exceptions = 0; Stance = "";
        MeleeSlot = -1; HeldId = -1; KilledAt = -1f; Swings = 0; SwingsUnderGate = 0; SwingsUnderGateOverTick = 0; Tells0 = 0; Hits0 = 0; OneHitSeen = 0; PerSwingSeen = 0; TakeX = 0f; TakeY = 0f; MaxFromTake = 0f; Downed = false;
        TargetId = -1; TargetHp = -1; TargetHpAt = -1f; LastDealtAt = -1f; LastHurtAt = -999f; _noThreatHurtSince = -1f;
        MyHitSum = 0; MyHitN = 0; EngageRule = ""; RetreatRule = ""; LeaveRule = ""; RetreatSaid = -1; HeldBackSaid = false; EngageNoted = false; HpAtFight = -1;
        EngageNoteKey = ""; EngageSeq = 0; EngageAt = -1f; EngageHits0 = 0; EngageKilledAt = -1f; EscapeHp = -1; EscapeHits = -1; EngageRetreatRule = ""; EngageLeaveRule = "";
        FleeOrder = false; Fleeing = false; RespawnEvacuate = false; FleeWhy = ""; FleePlanned = null; EscapedByHealth = false; ShiftDeferredByDodge = false; ClearFleeReasons();
        EscapedByBossRetreat = false;
        BaseFoes.Clear(); BaseFight = false; BareHand = false;
        InstantPotionEating = false; LastInstantPotionAteAt = -99f;
        FightHasHpFrac = false; FightHpFrac = 1f; FightHasPotionCount = false; FightInstantPotionsLeft = 0; FightHasReadyInstantPotion = false; FightDownedAllies = 0;
        WeaponSwaps = 0; Eats = 0; CannotFleeCount = 0; WasSafeCombat = false; ClearCannotFlee(); ClearFleePending(); ClearPursued();
        MyHitWeaponId = ""; MyHitWeaponVar = 0; MyHitTarget = CombatEntityKey.Null;
        LastMeleeSwingSeq = 0; LastAttributedSwingSeq = 0; LastMeleeSwingAt = -99f; LastMeleeSwingSlot = -1; LastMeleeSwingVar = 0; LastMeleeSwingWeaponId = ""; LastMeleeSwingTarget = CombatEntityKey.Null;
        JumpApproachSlowFails = 0; JumpSoftTradeUsed = false; JumpSoftTradeActive = false; JumpDealtFirstStrike = false;
        MeleeMissTarget = CombatEntityKey.Null; MeleeMissSlot = -1; MeleeMissCount = 0; MeleeMissRelocated = false; MeleeMissRepositioning = false; MeleeMissOriginX = 0; MeleeMissOriginY = 0; MeleeMissRepositionStartAt = -1f; MeleeMissHoldUntil = -1f; MeleeMissCheckedSeq = 0;
        SafetyHeld = false; HeldWhy = ""; HeldAt = -1f; SafetyHolds = 0; Retakes = 0; HeldCategory = CombatFightCategory.None; Category = CombatFightCategory.None;
        PassAnswer = CombatHandAnswer.None; HoldNoStrike = false; Answers = 0; StuckAnswers = 0;
        OkSince = -1f; HoldStartAt = -1f; CauseGone = false; StuckIgnoresHurt = false; FoeAvoid = CombatAvoid.Unknown;
        StallSteps = 0;
        CommitBody.Reset(); CommitCharges0 = -1; CommitCharges = -1; PunishSwings = 0; OffWindowSwings = 0;
        LeaveCheckAt = -999f; LeaveObserveAt = -999f; LeaveAsk = false; LeaveTaken = false; ReleaseEmergency = false; FleeRetry = false; FleeRetryAt = -999f; FleeRetryTries = 0; FleeRetryHasProbe = false; FleeRetryProbeX = 0f; FleeRetryProbeY = 0f; HasLastStagedEscape = false; LastStagedFromX = 0; LastStagedFromY = 0; LastStagedAt = -999f; JumpKeepingAway = false; HoldRetryAt = -999f; HoldRetryTries = 0; RetreatToEnd = false; BossFlee = false; EndedByEscape = false; EscapeWhy = "";
        EscapeQuietDone = false;
        LeaveHelds = 0; FleeRetries = 0; BossFlees = 0;
        Dodging = false; Jumps = 0; JumpHits = 0; JumpForced = 0; JumpKeepAways = 0; JumpRelocations = 0; RangeShots = 0; RangeHits = 0; RangeDodges = 0; RangeForced = 0; RangeRecTicks.Clear(); PendingRangeRecHits.Clear();
        RangedSlot = -1; Ranged = false; RangedLast = false; RangedFirst = false; RangedKiteOnly = false; SwitchBacks = 0; HitsICanTakeNow = int.MaxValue; LastOneHit = 0; LineShutFor = 0f; MeleeWhy = ""; SwapAt = -99f; RangedWhy = ""; RangedRecoil = 0f; Shots = 0; ShotHits = 0; ShotStopped = 0; ShotLost = 0; ShotOther = 0; ShotUnread = 0; ShotsLineShut = 0; Wields = 0; Fire.Reset();
        ShiftSeenSince = -1f; ShiftAt = -1f; CategoryShifts = 0; DownShifts = 0;
        EngageStartedAt = -1f; EngageClockPending = false; TakeFoes.Clear(); NewFoeOneHitDown = false; EndGuard(); GuardBaseWallsDug = 0; GuardBaseWallsReserved = 0; MinHoldLogAt = -99f;
        NoThreatOnly = false; NoThreatPromoting = false; EmergencyCooldownUntil = -1f; EmergencyStopped = false; HadEmergencyStop = false; EmergencyStopWhy = ""; EmergencyReported = false; AttackSkillCleanSince = -1f;
        BossBlockedReported = false; BossFleeStartAt = -1f; BossFleeRetryFails = 0; BossFleePathFails = 0;
        BossAllowed = false; BossAllowNoGrace = false; FleePriorSurvival = false; BossAllowGraceUntil = -1f; BossAllowedId = -1; SuppressAssistEndBossId = -1; BossBody.Reset();
        return true;
    }

    public void TakeOver(float now)
    {
        EscapeQuietDone = false;
        InCharge = true; Waiting = false; Starts++;
        if (!NoThreatOnly)
        {
            EndedByEscape = false; EscapeWhy = ""; EscapeHp = -1; EscapeHits = -1;
            EscapedByBossRetreat = false;
        }
        if (SafetyHeld) { SafetyHeld = false; Retakes++; Count("retake"); }
        CommitBody.ClearTransient();   // review-2d1a 좋음-3: the charge body starts its moves over at a (re)take; its counts stay (H15)
        if (TookAt < 0f) TookAt = now;
        RestartProgressClock(now);   // the progress clock starts when the script takes the fight
    }

    public void UpdateMaxFromTake(float x, float y)
    {
        if (TookAt < 0f) return;
        float dx = x - TakeX, dy = y - TakeY;
        float d = (float)Math.Sqrt(dx * dx + dy * dy);
        if (d > MaxFromTake) MaxFromTake = d;
    }

    public void QueueRangeRecHit(int foeId, long tick, float now, float meX, float meY)
    {
        var key = (foeId, tick);
        if (RangeRecTicks.Contains(key)) return;
        for (int k = 0; k < PendingRangeRecHits.Count; k++)
            if (PendingRangeRecHits[k].foeId == foeId && PendingRangeRecHits[k].tick == tick) return;
        PendingRangeRecHits.Add((foeId, tick, now, meX, meY));
    }

    public bool ClaimRangeRecHit(int foeId, float minAt, out long tick, out float hitAt, out float hitMeX, out float hitMeY)
    {
        for (int k = 0; k < PendingRangeRecHits.Count; k++)
        {
            if (PendingRangeRecHits[k].foeId != foeId || PendingRangeRecHits[k].at < minAt) continue;
            var item = PendingRangeRecHits[k];
            tick = item.tick;
            hitAt = item.at;
            hitMeX = item.meX;
            hitMeY = item.meY;
            PendingRangeRecHits.RemoveAt(k);
            RangeRecTicks.Add((foeId, tick));
            return true;
        }
        tick = -1;
        hitAt = -1f;
        hitMeX = float.NaN;
        hitMeY = float.NaN;
        return false;
    }

    public int FlushPendingRangeRecHits(Action<int, long> onAdded = null)
    {
        int added = 0;
        for (int k = 0; k < PendingRangeRecHits.Count; k++)
        {
            var item = PendingRangeRecHits[k];
            if (!RangeRecTicks.Add((item.foeId, item.tick))) continue;
            RangeHits++;
            RangeShots++;
            onAdded?.Invoke(item.foeId, item.tick);
            added++;
        }
        PendingRangeRecHits.Clear();
        return added;
    }

    // Resets both target-change and dealt-damage progress timestamps when resuming or taking combat control.
    public void RestartProgressClock(float now) { TargetHpAt = now; LastDealtAt = now; }

    // The hook can retake the fight once the safety valve passes.
    public void Hold(string why, CombatFightCategory cat, float now)
    {
        if (Released) return;
        SafetyHeld = true; HeldWhy = why ?? ""; HeldAt = now; HeldCategory = cat; InCharge = false; Waiting = false; HoldNoStrike = false; OkSince = -1f; CauseGone = false; SafetyHolds++;
        EndGuard();
        Count("safetyheld");
    }

    // the health flight's rest is over (my health rose, the rest's seconds passed): the hold body strikes again, its progress clock from now
    public void EndHold(float now) { if (!HoldNoStrike) return; HoldNoStrike = false; ClearFleeReasons(); RestartProgressClock(now); }

    // emergency (P1a 3.5.1-3): the emergency branch's release (exceptions, the restart limit, the host's stop, the hook's own
    // failure) — the leave check does not lift it (G9 stays until P7)
    public void Release(string why, float now, bool emergency = false)
    {
        if (Released) return;
        Released = true; ReleaseWhy = why ?? ""; ReleasedAt = now; InCharge = false; Waiting = false; SafetyHeld = false; HoldNoStrike = false;
        ReleaseEmergency = emergency; FleeRetry = false; LeaveTaken = false;
        EndGuard();
        Count("release");
    }

    // P1a (3.5.1-6, G8): an escape is the END of this stretch of the fight, not a release — not in charge, not released, the next
    // hook frame observes again (a new take, which judges the leave first); the Released(Escaped) event is sent as before.
    public void EscapeEnd(float now, string why = "", int hp = -1, int hits = -1)
    {
        EscapeQuietDone = false;
        EscapedByBossRetreat = BossFlee || FleeByBoss;
        EscapedByHealth = FleeHealth;
        InCharge = false; Released = false; Waiting = false; SafetyHeld = false; HoldNoStrike = false;
        FleeOrder = false; Fleeing = false; RespawnEvacuate = false; FleeRetry = false; LeaveTaken = false; RetreatToEnd = false; BossFlee = false; RangedKiteOnly = false;
        ClearFleeReasons();
        CannotFleeRetryTries = 0; WasSafeCombat = false;
        EndGuard();
        EngageStartedAt = -1f; EngageClockPending = false; TakeFoes.Clear(); NewFoeOneHitDown = false;
        NoThreatOnly = false; NoThreatPromoting = false; BossFleeStartAt = -1f; BossFleeRetryFails = 0; BossFleePathFails = 0;
        FleeRetryHasProbe = false; FleeRetryProbeX = 0f; FleeRetryProbeY = 0f;
        HasLastStagedEscape = false; LastStagedFromX = 0; LastStagedFromY = 0; LastStagedAt = -999f;
        BossAllowed = false; BossAllowNoGrace = false; BossAllowGraceUntil = -1f; BossAllowedId = -1; SuppressAssistEndBossId = -1;
        ObserveOwed = true; LeaveAsk = true; EndedByEscape = true; EscapeWhy = why ?? ""; EscapedAt = now; EscapeHp = hp; EscapeHits = hits;
        Count("escapeEnd");
    }

    public void FinishEscapeQuiet()
    {
        EscapeQuietDone = true;
        if (Waiting) ObserveOwed = true;
    }

    // Starts or resets the engage clock and initial threat snapshot for an attack takeover or fight-on resume.
    public void BeginEngageClock(float now, IEnumerable<CombatEntityKey> foes)
    {
        EngageStartedAt = now;
        EngageClockPending = false;
        TakeFoes.Clear();
        if (foes != null) foreach (var f in foes) if (!f.IsNull) TakeFoes.Add(f);
        NewFoeOneHitDown = false;
    }

    // Returns true when the fighting body is resuming real attacks and needs the engage clock started or reset.
    public bool NeedsEngageClock(float now)
        => !FleeOrder && !FleeRetry && !HoldNoStrike && !FleePending(now) && !NoThreatOnly
           && (EngageStartedAt < 0f || EngageClockPending);

    // Records a foe entering the targeting set; latches one-hit-down danger only at that join transition.
    public bool NoteNewThreat(CombatEntityKey foe, int hitsICanTakeAtJoin, CombatScriptParams P)
    {
        if (foe.IsNull || !TakeFoes.Add(foe)) return false;
        if (hitsICanTakeAtJoin != int.MaxValue && hitsICanTakeAtJoin <= P.OneHitDown)
        {
            NewFoeOneHitDown = true;
            return true;
        }
        return false;
    }

    // P1a (R2-I1): a released fight's leave check said leave — the release is lifted and the fight is observed now
    public void Unrelease(float now)
    {
        Released = false; ReleaseWhy = ""; ReleaseEmergency = false; ObserveOwed = true; LeaveAsk = true; LeaveObserveAt = now;
        Count("unrelease");
    }

    // Every frame of the combat skill: the target (-1 none, -2 many cumulative damage) and its health/sum, whether I lost health this frame.
    public void Progress(int targetId, int targetHp, bool hurtNow, float now)
    {
        if (targetId != TargetId) { TargetId = targetId; TargetHp = targetHp; TargetHpAt = now; }
        else if (targetHp != TargetHp)
        {
            if (targetId == -2 ? targetHp > TargetHp : targetId >= 0 && targetHp < TargetHp) LastDealtAt = now;
            TargetHp = targetHp; TargetHpAt = now;
        }
        if (hurtNow) LastHurtAt = now;
    }

    // True when taking hits without reducing enemy health for NoDamageStuckSeconds (disabled in measure mode or while cannot-flee is latched).
    public bool StuckIsOneSided(float now, CombatScriptParams P, bool measure = false)
    {
        if (measure || !InCharge || TookAt < 0f || HoldNoStrike || FleeRetry || JumpKeepingAway || CannotFlee(now) || FleePending(now)) return false;
        float dealtAnchor = Math.Max(TookAt, LastDealtAt);
        return LastHurtAt >= dealtAnchor && now - dealtAnchor >= P.NoDamageStuckSeconds;
    }

    // True when no progress occurred for the threshold (either quiet stalemate or one-sided hits without dealing damage).
    public bool Stuck(float now, CombatScriptParams P, float doorSeconds = -1f, bool measure = false)
    {
        if (!InCharge || TookAt < 0f || HoldNoStrike || FleeRetry || JumpKeepingAway || IsSafeCombat(now, P)) return false;
        float door = doorSeconds > 0f ? doorSeconds : P.StuckReleaseSeconds;
        float last = Math.Max(TookAt, Math.Max(TargetHpAt, StuckIgnoresHurt ? -1f : LastHurtAt));
        if (now - last >= door) return true;
        return StuckIsOneSided(now, P, measure);
    }
    public float StuckFor(float now) => InCharge && TookAt >= 0f ? now - Math.Max(TookAt, Math.Max(TargetHpAt, StuckIgnoresHurt ? -1f : LastHurtAt)) : 0f;
    public float OneSidedStuckFor(float now) => InCharge && TookAt >= 0f ? now - Math.Max(TookAt, LastDealtAt) : 0f;

    // Time spent taking damage with no threat enemy (poison, fire, a floor).
    public bool NoThreatHurt(bool noThreat, bool hurtRecently, float now, CombatScriptParams P)
    {
        if (!noThreat || !hurtRecently) { _noThreatHurtSince = -1f; return false; }
        if (_noThreatHurtSince < 0f) _noThreatHurtSince = now;
        return now - _noThreatHurtSince >= P.NoThreatHurtSeconds;
    }

    // The combat skill ended (its Cleanup): what that means for the state. reason: the skill's Reason (an outside stop by
    // the host releases the fight at once — design 2.1).
    public CombatEndEffects ApplyEnd(CombatEndCause cause, CombatScriptParams P, float now, string reason = "")
    {
        var fx = new CombatEndEffects();
        switch (cause)
        {
            case CombatEndCause.HookRestart: break;                 // the hook's own new skill follows: nothing is cleaned
            case CombatEndCause.OutsideStop:                        // outside stop or non-throwing failure: never touches Exceptions
                AttackSkillCleanSince = -1f;
                if (!string.IsNullOrEmpty(reason) && reason.Contains(CombatScriptParams.HostStopReason))
                {
                    InCharge = false; EmergencyStopped = false; EmergencyCooldownUntil = -1f; NoThreatOnly = false; NoThreatPromoting = false;
                    fx.HandBack = true;
                }
                break;
            case CombatEndCause.Exception:
                Exceptions++; fx.CountedException = true; AttackSkillCleanSince = -1f;
                if (Exceptions < P.MaxEmergencyStops)
                    EmergencyCooldownUntil = now + P.EmergencyCooldownSeconds;
                else
                {
                    EmergencyStopped = true; HadEmergencyStop = true;
                    if (!string.IsNullOrEmpty(reason)) EmergencyStopWhy = reason;
                    EmergencyCooldownUntil = -1f; InCharge = false;
                    fx.HandBack = true; fx.EmergencyReport = true;
                }
                break;
            case CombatEndCause.Down:
                InCharge = false; ObserveOwed = true; Downed = true; EmergencyStopped = false; EmergencyCooldownUntil = -1f; NoThreatOnly = false; NoThreatPromoting = false;
                break;   // stood up again: the hook observes before it takes anything
            case CombatEndCause.Released: fx.HandBack = true; break;
            case CombatEndCause.ModeEnded:
            case CombatEndCause.SwitchOff:
                InCharge = false; NoThreatOnly = false; NoThreatPromoting = false; EmergencyStopped = false; EmergencyCooldownUntil = -1f;
                fx.HandBack = true;
                break;
        }
        return fx;
    }
}

public static class AICombatScript
{
    // ---- design 2.3: the seconds to the earliest hit of one enemy's melee attack that can reach me
    public static bool InRange(in CombatFoeRead r) => r.Range > 0f && r.Dist - Math.Max(0f, r.BodyRadius) - r.Range < 0f;

    // The hit of an attack lands VictimHitDelay after the wind-up's end (measured), so:
    //   wind-up            T = the wind-up's rest + VictimHitDelay
    //   hit still to come  from the wind-up's end until VictimHitDelay + HitWindowPad after it — also when the game's state has
    //                      already left the attack (a kind whose attack is shorter than that window). T = 0: danger now
    //   hit over           after that window, while the attack state lasts: the attack's rest + the lower cooldown + wind-up + VictimHitDelay
    //   not attacking      cooldown left + wind-up + VictimHitDelay (in range, nothing between), else "cannot now"
    // The wind-up's end is the time the sense saw (SinceTellEnd). When it was not seen (first read inside the attack) the
    // game's hitDone flag decides between "to come" and "over" — it is set before my health drops (measured), so it is the
    // weaker reading.
    public static CombatHitTime TimeToHit(in CombatFoeRead r, CombatScriptParams P)
    {
        var h = new CombatHitTime { T = -1f, IfEntering = -1f, Case = CombatHitCase.Unknown };
        float s = r.HitMeAgo;
        h.JustHit = s >= 0f && s < P.HitAgainSeconds;
        h.Floor = h.JustHit ? P.HitAgainSeconds - s : 0f;
        float window = P.VictimHitDelay + P.HitWindowPad;
        bool windowOpen = r.Phase != 1 && r.SinceTellEnd >= 0f && r.SinceTellEnd < window;
        if (r.Phase == 1)
        {
            if (r.PhaseLeft < 0f) return h;
            h.Case = CombatHitCase.Tell; h.T = r.PhaseLeft + P.VictimHitDelay;
        }
        else if (windowOpen || (r.Phase == 2 && r.SinceTellEnd < 0f && !r.HitDone))
        {
            h.Case = CombatHitCase.Striking; h.T = 0f;
        }
        else if (r.Phase == 2)
        {
            if (r.Anticipation < 0f) return h;
            h.Case = CombatHitCase.StrikeDone;
            h.T = Math.Max(0f, r.PhaseLeft) + Math.Max(0f, r.CooldownMin) + r.Anticipation + P.VictimHitDelay;
        }
        else
        {
            if (r.CooldownLeft < 0f || r.Anticipation < 0f || r.Range <= 0f) return h;
            float start = Math.Max(0f, r.CooldownLeft) + r.Anticipation + P.VictimHitDelay;
            if (r.Blocked || !InRange(r))
            {
                h.Case = CombatHitCase.CannotNow; h.T = float.PositiveInfinity;
                h.IfEntering = h.JustHit ? Math.Max(start, h.Floor) : start;
                return h;
            }
            h.Case = CombatHitCase.InRange; h.T = start; h.Ready = r.CooldownLeft <= 0f;
        }
        if (h.JustHit) h.T = Math.Max(h.T, h.Floor);
        h.IfEntering = h.T;
        return h;
    }

    // Seconds until this enemy's next wind-up can start, and where the number comes from (design 8.2 ⑤: a swing's line names
    // the source). "timer": its cooldown timer runs; "ready": the timer is over; "attack+data": it is attacking, so the
    // cooldown has not started — the attack's rest + the data's lower cooldown (an estimate); "windup": one runs now.
    public static float NextTellIn(in CombatFoeRead r, out string src)
    {
        if (r.Phase == 1) { src = "windup"; return 0f; }
        if (r.Phase == 2)
        {
            if (r.PhaseLeft < 0f) { src = "unknown"; return -1f; }
            src = r.CooldownMin >= 0f ? "attack+data" : "attack(no cooldown in the data)";
            return r.PhaseLeft + Math.Max(0f, r.CooldownMin);
        }
        if (r.CooldownLeft < 0f) { src = "unknown"; return -1f; }
        src = r.CooldownLeft > 0f ? "timer" : "ready";
        return r.CooldownLeft;
    }

    // design 2.3: the time to get out of a hit's zone from `tiles` inside it, with `swingLeft` s of my swing still running
    public static float ExitSeconds(float tiles, float swingLeft, CombatScriptParams P)
        => P.StartDelay + Math.Max(0f, tiles) / P.Walk + P.K * Math.Max(0f, swingLeft);

    // design 2.3: danger = a hit whose time is not after my exit (plus the margin) and I am inside its shape
    public static bool Danger(in CombatHitTime h, bool insideZone, float exitSeconds, CombatScriptParams P)
        => insideZone && h.Known && !float.IsInfinity(h.T) && h.T - (exitSeconds + P.Margin) <= 0f;

    // design 2.3 (근접): the circle around the enemy a melee hit can reach — the hit's centre distance + its radius + the
    // lunge + my radius + ZonePad. A shape that could not be read: the start range + my radius + UnknownReachPad.
    public static float ZoneRadius(float hitCentre, float hitRadius, float lunge, float range, float bodyRadius, CombatScriptParams P)
    {
        float body = Math.Max(0f, bodyRadius);
        if (hitCentre >= 0f && hitRadius > 0f) return hitCentre + hitRadius + Math.Max(0f, lunge) + body + P.ZonePad;
        return Math.Max(0f, range) + body + P.UnknownReachPad;
    }
    // my combat radius: the game's value, or the assumed one when it gives none (assumed says which)
    public static float BodyRadius(float read, CombatScriptParams P, out bool assumed)
    {
        assumed = !(read > 0f);
        return assumed ? P.BodyRadiusFallback : read;
    }
    // the lunge of a kind: the LARGER of the longest one seen and its lunge speed × LungeSpeedSeconds (a guess; the Caveling:
    // 15 × 0.1 = 1.5 against a measured 1.48). The seen value alone must not be used: it is read frame by frame while the
    // lunge runs (0.25 tiles on the attack's first frame) and a lunge at an enemy standing near is short (0.00~0.48 seen)
    // — the zone shrank to 1.4~1.9 that way and the strike gate opened on a ready enemy (구현 검수 1b-2 A1).
    public static float LungeTiles(float seenMax, float lungeSpeed, CombatScriptParams P)
        => Math.Max(Math.Max(0f, seenMax), lungeSpeed > 0f ? lungeSpeed * P.LungeSpeedSeconds : 0f);
    // … with where the number comes from, for a line (makes a text: not for every frame)
    public static float Lunge(float seenMax, float lungeSpeed, CombatScriptParams P, out string src)
    {
        float guess = lungeSpeed > 0f ? lungeSpeed * P.LungeSpeedSeconds : 0f;
        string inv(float v) => v.ToString("0.0#", System.Globalization.CultureInfo.InvariantCulture);
        src = seenMax > guess && seenMax > 0f ? "seen" : guess > 0f ? "speed×" + inv(P.LungeSpeedSeconds) + "(guess" + (seenMax > 0f ? ";seen" + inv(seenMax) : "") + ")" : "none";
        return LungeTiles(seenMax, lungeSpeed, P);
    }

    // ---- the safety valve (design 2.7): this stage takes a fight only against exactly one enemy that targets me, whose
    // kind the game facts know (Found) with no attack but melee (and damageObject, which does not hit players), whose
    // components show no other attack either, whose own melee is not switched off, and which is no boss.
    //   mine    the threat enemies that target me — read afresh at the observation (the sense's 0.2 s value is stale at the
    //           moment of taking: review 3 F1)
    //   others  threat enemies that do not target me (after the host or a mate, or not turned to me yet): not counted
    // taking: the script is about to take the fight. With no enemy that targets me the answer is NotYet (wait), not a
    // release; while it holds a fight, none left is fine (the fight's tail).
    public static CombatSafety Safety(IReadOnlyList<CombatThreatInfo> mine, int others, bool taking, CombatScriptParams P, out string why)
    {
        why = "";
        int n = mine == null ? 0 : mine.Count;
        if (n == 0)
        {
            if (!taking) return CombatSafety.Ok;
            why = others > 0 ? $"나를 노리는 위협 0(다른 위협 {others}: 호스트·동료를 노리거나 아직 나를 안 노림)" : "위협 적 0(맞아서 켜진 싸움)";
            return CombatSafety.NotYet;
        }
        if (n >= 2)
        {
            if (AICombatBoss.AllBossesAllowed(mine)) return CombatSafety.Ok;
            why = $"나를 노리는 위협 {n}";
            return CombatSafety.ManyThreats;
        }
        foreach (var t in mine) if (!KindOk(t, out var bad, out why)) return bad;
        return CombatSafety.Ok;
    }
    // ⑥r (design 3.1판 2.2): the kind check of the safety valve for one threat, as it was inside Safety (the same answers and why texts)
    public static bool KindOk(in CombatThreatInfo t, out CombatSafety bad, out string why)
    {
        why = ""; bad = CombatSafety.Ok;
        if (t.Boss && t.BossAllowed) return true;
        if (!t.Known) { why = $"{t.Name}: 공격 종류를 읽지 못함"; bad = CombatSafety.UnknownKind; return false; }
        if (t.Facts != GameFactsHit.Found) { why = $"{t.Name}: 자료에 {(t.Facts == GameFactsHit.Ambiguous ? "원본이 여러 개" : "없음")}(모름 = 안 맡음)"; bad = CombatSafety.Unsupported; return false; }
        if (CommitOk(t)) return true;   // 2d-1a (design-2d.md 4.7): the charge body's kind, charge only
        if (AICombatKind.JumpOk(t)) return true;   // P2 (전투 전종 설계 3.3 J): the jump body's kind, jump only
        if (AICombatRange.Ok(t)) return true;   // R 몸 (설계 3.3 R): a melee + single straight-shot kind (CavelingShaman 3051, CavelingHunter 3053, CavelingScholar 3056, GhostScholar 3401, VoidCavelingShaman 3551; 검수 8 I2)
        if (!string.IsNullOrEmpty(t.OtherAttacks)) { why = $"{t.Name}: 자료의 공격 {t.OtherAttacks}(이 단계는 근접 공격 하나뿐인 종만)"; bad = CombatSafety.Unsupported; return false; }
        string other = t.Boss ? "보스" : t.Jump ? "점프" : t.Range ? "원거리" : t.Charge ? "돌진" : t.Touch ? "접촉 피해" : !t.Melee ? "공격 없음" : t.MeleeDisabled ? "근접 공격이 꺼져 있음" : "";
        if (other != "") { why = $"{t.Name}: {other}(이 단계는 근접 공격 하나뿐인 종만)"; bad = CombatSafety.Unsupported; return false; }
        return true;
    }
    // the many body's door: two or more target me (no upper limit), no boss among them (a boss is the boss's flight) — every
    // other kind is taken, a kind no body reads as a guessed melee one. ranged: the fight starts with the straight-shot ranged
    // weapon (⑥r) when there is a usable one and on (AIPlayers/combatmanyranged.off is not there, CombatScriptParams.ManyRangedOn);
    // else it starts in melee (⑥m).
    public static bool ManyBodyOk(IReadOnlyList<CombatThreatInfo> mine, bool hasRanged, bool on, CombatScriptParams P, out bool ranged, out string why)
    {
        why = ""; ranged = false;
        int n = mine == null ? 0 : mine.Count;
        if (n < 2) { why = $"나를 노리는 위협 {n}"; return false; }
        foreach (var t in mine) if (t.Boss) { why = $"{t.Name}: 보스"; return false; }
        ranged = hasRanged && on && P.ManyRangedOn;
        why = $"나를 노리는 위협 {n} — 여럿 {(ranged ? "원거리(⑥r)" : "근접(⑥m)")}으로 맡음";
        return true;
    }
    // Single non-boss enemy refused by dedicated 1:1 bodies is handled by the common Many/Guess body.
    public static bool SingleGuessMany(int mine, bool anyBoss, CombatSafety safety)
        => mine == 1 && !anyBoss && (safety == CombatSafety.Unsupported || safety == CombatSafety.UnknownKind);
    // 2d-1a (design-2d.md 4.7): a charge-only kind the charge body takes (CommitKnown: the kind and no combatcommit.off) — no
    // melee, jump, ranged or touch attack of its own and no boss (a charging kind that also swings, 3140 / Void Caveling Brute, is refused)
    public static bool CommitOk(in CombatThreatInfo t)
        => t.CommitKnown && (t.OtherAttacks ?? "") == "charge" && !t.Melee && !t.Jump && !t.Range && !t.Touch && !t.Boss;
    // the attack kinds of a game facts record that this stage does not fight ("" when melee / damageObject only)
    public static string OtherAttacks(IEnumerable<string> kinds)
    {
        var l = new List<string>();
        if (kinds != null) foreach (var k in kinds) if (k != "melee" && k != "damageObject" && !l.Contains(k)) l.Add(k);
        return string.Join(",", l);
    }

    // ---- the combat hook, called from AIBrain.Tick before non-combat work.
    //   observe(taking)  the heavy observation: the brain reads the threat (the way to me of every enemy in view — 4~5 ms
    //                    measured), steps the fight and judges the safety valve
    //   keep()           the light keep: the fight is told "a threat is there" without that reading; returns whether the
    //                    fight is still on
    //   tailDanger()     a hit is coming or a threat that targets me is within TailCutTiles (asked only while a closing tail runs)
    // When the heavy observation runs:
    //   - not in charge: at the first frame of a fight (and after a down), at an event, and — while an enemy targets me or I
    //     was hit lately (Candidate) — at most every HeavyObserveSeconds. Never otherwise: while the fight is off the hook
    //     must not be the one that turns it on, after a release it does not read, and "not yet" must not cost an observation
    //     every frame (review 3, 2-5).
    //   - in charge: at an event, and at most every HeavyObserveSeconds. In between the light keep runs every
    //     ObserveSeconds while LightThreat holds.
    //   While the last heavy observation saw no threat at all (the enemy is dead but a hit of the last 1.5 s keeps the
    //   fight on), the observation is cheap — no enemy, no way reading — and runs every ObserveSeconds, so "every foe
    //   killed" ends the fight as fast as the 1a hook did (구현 검수 1b-1 B1). A threat that vanished from the sense
    //   (Urgent) is looked at in the same frame.
    //   An event is kept until it is looked at; two heavy observations are never less than ObserveSeconds apart (events that
    //   come in a row — a line of sight flickering at a wall's corner — cannot bring back an observation per frame).
    // A held fight is rechecked when a threat disappears or the sense reports a change.
    // Supported is always true in production; retained for pure unit tests that verify inactive-hook behavior.
    // The fighting body runs unconditionally in combat, while combatmeasure.on runs measure programs when testcmds.on is active.
    public static CombatHookOut Hook(in CombatHookIn i, CombatScriptState st, CombatScriptParams P, Func<bool, CombatObserved> observe, Func<bool> keep, Func<bool> tailDanger)
    {
        var o = new CombatHookOut { StartWhy = "", Note = "" };
        if (st == null) return o;
        if (!i.FightOn) return o;
        st.BeginFight(i.FightN, i.Now);
        if (!i.Supported || i.Held || i.Locked || i.Down) return o;
        if (st.EmergencyStopped || i.BurstStopped || (st.EmergencyCooldownUntil >= 0f && i.Now < st.EmergencyCooldownUntil))
        {
            o.Handled = true;
            o.EmergencyBack = true;
            o.Note = st.EmergencyStopped ? "emergency-stopped" : i.BurstStopped ? "burst-stopped" : "emergency-cooldown";
            return o;
        }
        if (st.EmergencyCooldownUntil >= 0f && i.Now >= st.EmergencyCooldownUntil)
            st.EmergencyCooldownUntil = -1f;
        if (st.Released)
        {
            if (!(i.LeaveNow && !st.ReleaseEmergency && i.Now - st.LeaveObserveAt >= P.LeaveObserveMinSeconds)) return o;
            st.Unrelease(i.Now); o.Unreleased = true;
        }
        bool taking = !st.InCharge;
        if (taking && st.SafetyHeld && i.LeaveNow && !st.Waiting && i.Now - st.LeaveObserveAt >= P.LeaveObserveMinSeconds) { st.ObserveOwed = true; st.LeaveAsk = true; st.LeaveObserveAt = i.Now; }
        bool held = taking && st.SafetyHeld;
        if (held && i.Urgent) st.CauseGone = true;
        if (held && i.TargetFlip) st.OkSince = -1f;
        bool noThreatLeft = !taking && st.Threats == 0 && i.NoFoe;
        bool due = i.Now - st.LastHeavyAt >= (noThreatLeft ? P.ObserveSeconds : held ? (st.OkSince >= 0f ? P.HeldObserveSeconds : P.HeldHeavySeconds) : P.HeavyObserveSeconds);
        if (i.Event) st.EventPending = true;
        if (!taking && st.ShiftDeferredByDodge && !i.Dodging) { st.ShiftDeferredByDodge = false; st.ObserveOwed = true; }
        bool heavy = st.ObserveOwed || (i.Urgent && (!taking || held)) || (st.EventPending && i.Now - st.LastHeavyAt >= (held ? P.HeldObserveSeconds : P.ObserveSeconds)) || (taking ? i.Candidate && due : due);
        bool answered = false, leaveTake = false; var cat = CombatFightCategory.None; var obAnswer = CombatHandAnswer.None; CombatObserved ob = default;
        if (heavy)
        {
            st.ObserveOwed = false; st.EventPending = false; st.LastHeavyAt = i.Now; st.LastLightAt = i.Now; st.Heavies++; o.Observed = true;
            bool fromNoThreat = !taking && (st.NoThreatOnly || st.NoThreatPromoting);
            ob = observe(taking);
            cat = ob.Category; obAnswer = ob.PassAnswer;
            st.Threats = ob.Threats; st.Mine = ob.Mine;
            if (!ob.FightOn) { o.Note = "fight ended at the observation"; return o; }
            if (ob.FightN != st.FightN) { st.BeginFight(ob.FightN, i.Now); st.ObserveOwed = false; st.LastHeavyAt = i.Now; st.Heavies = 1; st.Threats = ob.Threats; st.Mine = ob.Mine; taking = true; }
            else if (fromNoThreat && !st.NoThreatOnly && !st.NoThreatPromoting && (ob.Mine > 0 || ob.LeaveNow)) taking = true;
            if (ob.Safety == CombatSafety.NotYet)
            {
                st.OkSince = -1f;
                if (EscapeQuiet(st, i.Now, P) && !st.EscapedByBossRetreat)
                {
                    st.Waiting = true; st.WaitWhy = ob.SafetyWhy ?? ""; o.Waiting = true; o.Note = st.WaitWhy;
                    o.Handled = true;
                    return o;
                }
                if (i.HurtNow && !i.NoThreatCooling && !st.EscapedByBossRetreat)
                {
                    st.NoThreatOnly = true; st.NoThreatPromoting = false; st.Waiting = false; st.WaitWhy = "";
                    st.TakeOver(i.Now);
                    o.Start = true; o.StartWhy = "takeover"; o.Handled = true; o.Note = "no-threat-hurt";
                    return o;
                }
                st.Waiting = true; st.WaitWhy = ob.SafetyWhy ?? ""; o.Waiting = true; o.CloseModeNoThreat = true; o.Handled = false; o.Note = st.WaitWhy;
                return o;
            }
            leaveTake = taking && ob.LeaveNow;
            if (leaveTake) { st.OkSince = -1f; st.CauseGone = false; }
            // Boss joins a fight in charge (including while already fleeing/retrying): promote once to boss flight without clobbering an existing boss retry clock.
            else if (!taking && ob.LeaveNow && ob.LeaveBoss && !st.SafetyHeld)
            {
                bool sameAllowedBoss = !ob.HasBossEntityId || st.BossAllowedId < 0 || ob.BossEntityId == st.BossAllowedId;
                if (sameAllowedBoss && !st.BossAllowNoGrace && st.BossAllowed && !st.BossFlee && i.Now < st.BossAllowGraceUntil)
                {
                    o.Handled = true;
                    o.Note = "boss allow grace active";
                    return o;
                }
                if (!st.BossFlee)
                {
                    bool wasNoGraceAssist = sameAllowedBoss && st.BossAllowed && (st.BossAllowNoGrace || ob.BossAllowNoGrace);
                    bool keepSurvivalFlee = st.IsFleeingNow
                        && (st.FleePriorSurvival || st.FleeHealth || st.FleeEarlyHealth || st.FleeUnwinnable);
                    if (keepSurvivalFlee) st.FleePriorSurvival = true;
                    st.FleeHealth = false; st.FleeEarlyHealth = false; st.FleeUnwinnable = false; st.FleeFoeName = "";
                    st.FleeWhy = ob.LeaveWhy ?? ""; st.FleeFightOn = false; st.LeaveRule = "boss:leave"; st.EngageLeaveRule = "boss:leave";
                    st.LeaveTaken = true; st.BossFlee = true; st.BossAllowed = false; st.BossAllowNoGrace = false; st.BossAllowGraceUntil = -1f; st.BossAllowedId = -1; st.BossFlees++; o.LeaveTake = true; o.BossAssistEnded = wasNoGraceAssist;
                    st.Category = ob.Category == CombatFightCategory.SlimeBoss ? CombatFightCategory.SlimeBoss : CombatFightCategory.Boss;
                    if (!st.Fleeing && !st.FleeOrder)
                    {
                        if (ob.LeaveAnswer == CombatHandAnswer.Flee) { st.FleeRetry = false; st.FleeOrder = true; }
                        else if (ob.LeaveAnswer == CombatHandAnswer.FleeRetry && !st.FleeRetry) { st.FleeRetry = true; st.FleeRetryAt = i.Now; st.FleeRetryTries = 0; st.FleeRetries++; }
                    }
                }
                o.Handled = true;
                o.Note = (ob.LeaveAnswer == CombatHandAnswer.Flee ? "맡는 중 보스 — 물러남: " : $"맡는 중 보스 — 물러날 길 없음({ob.LeaveAnswer}): ") + (ob.LeaveWhy ?? "");
                return o;
            }
            else if (ob.Safety != CombatSafety.Ok)
            {
                // Keep control while falling back to defence.
                if (taking)
                {
                    if (ob.Flee)
                    {
                        st.FleeOrder = true; st.FleeHealth = ob.FleeHealth; st.FleeEarlyHealth = !ob.LeaveBoss && ob.FleeEarlyHealth; st.FleeUnwinnable = !ob.LeaveBoss && ob.FleeUnwinnable; st.FleeFoeName = st.FleeUnwinnable ? (ob.FleeFoeName ?? "") : ""; st.FleeWhy = ob.SafetyWhy ?? ""; st.FleeFightOn = false;
                    }
                    else
                    {
                        answered = true;
                        obAnswer = AICombatHandoff.CannotFleeAnswer(cat, !ob.NoMelee, ob.LeaveBoss);
                    }
                }
            }
            if (!taking && !leaveTake && ob.Safety == CombatSafety.Ok && !st.SafetyHeld
                && st.BossFlee && !st.FleePriorSurvival && !st.FleeHealth && !st.FleeEarlyHealth && !st.FleeUnwinnable && ob.BossAllowed)
            {
                st.BossFlee = false;
                st.FleeOrder = false;
                st.Fleeing = false;
                st.FleeRetry = false;
                st.LeaveTaken = false;
                st.RetreatToEnd = false;
                st.ClearFleeReasons();
                st.BossFleeStartAt = -1f;
                st.BossFleeRetryFails = 0;
                o.CancelBossFleeToAssist = true;
            }
            if (!taking && !leaveTake && ob.Safety == CombatSafety.Ok && !st.SafetyHeld && !st.IsFleeingNow)
            {
                if (ob.BossAllowed && !st.BossFlee)
                {
                    bool bossChanged = ob.HasBossEntityId && st.BossAllowedId >= 0 && ob.BossEntityId != st.BossAllowedId;
                    if (bossChanged) st.BossAllowGraceUntil = -1f;
                    st.BossAllowed = true;
                    if (ob.HasBossEntityId) st.BossAllowedId = ob.BossEntityId;
                    if (ob.BossAllowHostGraceUntil > 0f)
                    {
                        if (ob.BossAllowHostGraceUntil > i.Now)
                        {
                            st.BossAllowNoGrace = false;
                            st.BossAllowGraceUntil = ob.BossAllowHostGraceUntil;
                        }
                        else
                        {
                            st.BossAllowNoGrace = true;
                            st.BossAllowGraceUntil = -1f;
                        }
                    }
                    else if (!ob.BossAllowNoGrace)
                    {
                        if (ob.BossAllowHostGrace || st.BossAllowGraceUntil <= i.Now)
                        {
                            st.BossAllowNoGrace = false;
                            st.BossAllowGraceUntil = i.Now + 5f;
                        }
                        else
                        {
                            st.BossAllowNoGrace = false;
                        }
                    }
                    else if (st.BossAllowGraceUntil > i.Now)
                    {
                        st.BossAllowNoGrace = false;
                    }
                    else
                    {
                        st.BossAllowNoGrace = true;
                        st.BossAllowGraceUntil = -1f;
                    }
                }
                else if (!st.BossAllowNoGrace && st.BossAllowed && !st.BossFlee && i.Now < st.BossAllowGraceUntil)
                {
                    st.BossAllowed = true;
                }
                else
                {
                    st.BossAllowed = false;
                    st.BossAllowNoGrace = false;
                    st.BossAllowGraceUntil = -1f;
                    st.BossAllowedId = -1;
                }
                CategoryShift(st, cat, i.Now, i.Dodging, P, ref o);
            }
            if (leaveTake)
            {
                st.FleeHealth = !ob.LeaveBoss; st.FleeEarlyHealth = !ob.LeaveBoss && ob.FleeEarlyHealth; st.FleeUnwinnable = !ob.LeaveBoss && ob.FleeUnwinnable; st.FleeFoeName = st.FleeUnwinnable ? (ob.FleeFoeName ?? "") : ""; st.FleeWhy = ob.LeaveWhy ?? ""; st.FleeFightOn = false;
                if (ob.LeaveAnswer == CombatHandAnswer.Flee) st.FleeOrder = true;
                else { answered = true; obAnswer = ob.LeaveAnswer; }
            }
            else if (taking && ob.Safety == CombatSafety.Ok && ob.Pass && ob.Flee)
            {
                st.FleeOrder = true; st.FleeHealth = ob.FleeHealth; st.FleeEarlyHealth = !ob.LeaveBoss && ob.FleeEarlyHealth; st.FleeUnwinnable = !ob.LeaveBoss && ob.FleeUnwinnable; st.FleeFoeName = st.FleeUnwinnable ? (ob.FleeFoeName ?? "") : ""; st.FleeWhy = ob.PassWhy ?? ""; st.FleeFightOn = !ob.FleeHealth && ob.PassAnswer == CombatHandAnswer.FightOn;
            }
            else if (taking && ob.Safety == CombatSafety.Ok && ob.NoMelee)
            {
                answered = true;
                obAnswer = AICombatHandoff.CannotFleeAnswer(cat, false, ob.LeaveBoss);
            }
            else if (taking && ob.Safety == CombatSafety.Ok && ob.Pass && (ob.PassAnswer == CombatHandAnswer.FightOn || ob.PassAnswer == CombatHandAnswer.Hold || ob.PassAnswer == CombatHandAnswer.FleeRetry))
            {
                answered = true;
            }
            else if (taking && ob.Safety == CombatSafety.Ok && ob.Pass)
            {
                answered = true;
                obAnswer = AICombatHandoff.CannotFleeAnswer(cat, !ob.NoMelee, ob.LeaveBoss);
            }
        }
        else if (taking) { o.Waiting = st.Waiting; o.Handled = st.Waiting && EscapeQuiet(st, i.Now, P); return o; }
        else if (i.LightThreat && i.Now - st.LastLightAt >= P.ObserveSeconds)
        {
            st.LastLightAt = i.Now; st.Lights++; o.Kept = true;
            if (keep != null && !keep()) { o.Note = "fight ended at the light keep"; return o; }
        }
        if (taking)
        {
            if (leaveTake) st.SafetyHeld = false;
            o.Retake = st.SafetyHeld; st.TakeOver(i.Now); o.Start = true; o.StartWhy = "takeover"; st.Category = cat;
            o.Answered = answered; st.PassAnswer = answered ? obAnswer : CombatHandAnswer.None; st.HoldNoStrike = answered && obAnswer == CombatHandAnswer.Hold;
            st.HoldStartAt = st.HoldNoStrike ? i.Now : -1f; st.HoldRetryTries = 0; st.OkSince = -1f; st.CauseGone = false;
            if (answered) { st.Answers++; if (obAnswer == CombatHandAnswer.FightOn && !leaveTake) st.StuckIgnoresHurt = true; }
            st.FleeRetry = answered && obAnswer == CombatHandAnswer.FleeRetry; if (st.FleeRetry) { st.FleeRetryAt = i.Now; st.FleeRetryTries = 0; st.FleeRetries++; }
            if (!st.FleeOrder && !st.FleeRetry && !st.HoldNoStrike && !st.FleePending(i.Now)) st.ClearFleeReasons();
            st.RetreatToEnd = ob.RetreatToEnd && (st.FleeOrder || st.FleeRetry);
            if (leaveTake) { st.LeaveTaken = true; st.BossFlee = ob.LeaveBoss; if (ob.LeaveBoss) st.BossFlees++; else st.LeaveHelds++; o.LeaveTake = true; }
            st.BossAllowed = ob.BossAllowed && !leaveTake && !st.BossFlee;
            if (st.BossAllowed)
            {
                if (ob.BossAllowHostGraceUntil > 0f)
                {
                    bool activeGrace = ob.BossAllowHostGraceUntil > i.Now;
                    st.BossAllowNoGrace = !activeGrace;
                    st.BossAllowGraceUntil = activeGrace ? ob.BossAllowHostGraceUntil : -1f;
                }
                else
                {
                    st.BossAllowNoGrace = ob.BossAllowNoGrace;
                    st.BossAllowGraceUntil = !ob.BossAllowNoGrace ? i.Now + 5f : -1f;
                }
            }
            else
            {
                st.BossAllowNoGrace = false;
                st.BossAllowGraceUntil = -1f;
            }
            st.BossAllowedId = (st.BossAllowed && ob.HasBossEntityId) ? ob.BossEntityId : -1;
            st.LeaveAsk = false;
        }
        else if (!i.SkillMine)
        {
            st.Restarts++; o.Start = true; o.StartWhy = "restart";
        }
        else if (i.TailRunning && tailDanger != null && tailDanger()) { st.TailCuts++; o.Start = true; o.StartWhy = "tail cut"; }
        o.Handled = true;
        return o;
    }

    // ⑥r (design 3.1판 2.3): the shift step of the hook's heavy observation (AICombatHandoff.ShiftDue). seen: the observation's category.
    // ⑥r → 1:1 waits until a real 1:1 category has been seen ManySettleSeconds in a row (ShiftSeenSince); a dodge under way waits for its end.
    public static bool CategoryShift(CombatScriptState st, CombatFightCategory seen, float now, bool dodging, CombatScriptParams P, ref CombatHookOut o)
    {
        var cur = st.Category;
        bool toOne = cur == CombatFightCategory.ManyRanged && AICombatHandoff.OneOnOne(seen);
        if (toOne) { if (st.ShiftSeenSince < 0f) st.ShiftSeenSince = now; } else st.ShiftSeenSince = -1f;
        float seenFor = toOne ? now - st.ShiftSeenSince : 0f;
        if (dodging && AICombatHandoff.ShiftDue(cur, seen, seenFor, false, P))
        {
            st.ShiftDeferredByDodge = true;
            return false;
        }
        st.ShiftDeferredByDodge = false;
        if (!AICombatHandoff.ShiftDue(cur, seen, seenFor, dodging, P)) return false;
        // 검수 1 중요 3: no weapon / way flutter — ⑥r → 1:1 waits ManyShiftHoldSeconds after the last shift and goes at most ManyMaxDownShifts times
        if (toOne && (st.DownShifts >= P.ManyMaxDownShifts || st.ShiftAt >= 0f && now - st.ShiftAt < P.ManyShiftHoldSeconds - 1e-4f)) return false;
        if (toOne) st.DownShifts++;
        o.Shifted = true; o.ShiftFrom = cur; o.ShiftTo = seen; o.ShiftSettle = seenFor;
        st.Category = seen; st.CategoryShifts++; st.ShiftAt = now; st.ShiftSeenSince = -1f;
        return true;
    }

    // A vanished threat allows an immediate retake. Otherwise wait for a stable interval.
    public static bool RetakeDue(CombatScriptState st, float now, CombatScriptParams P)
    {
        float okSince = st.OkSince < 0f ? now : st.OkSince;
        return st.CauseGone || now - okSince >= P.RetakeStableSeconds - 1e-4f;
    }

    // P1a (3.5.1-3): whether the brain runs the light leave check this frame — a fight the script does not hold: held by the
    // safety valve, or released with no emergency (the hook lifts the release when the check says leave); NOT a "not yet" fight
    // (nobody targets me: there is nothing to leave — R2-S2), every LeaveCheckSeconds. The caller stamps LeaveCheckAt.
    public static bool LeaveCheckDue(CombatScriptState st, bool fightOn, int fightN, float now, CombatScriptParams P)
        => st != null && fightOn && st.FightN == fightN && !st.InCharge && !st.Waiting && (st.SafetyHeld || st.Released && !st.ReleaseEmergency)
           && now - st.LeaveCheckAt >= P.LeaveCheckSeconds - 1e-4f;

    public enum DisallowedBossGuardAction { None, EndMode, Flee }

    // Blocks normal 1:1/many combat against a boss when boss engagement is not currently allowed.
    public static DisallowedBossGuardAction DisallowedBossAction(bool isBoss, bool bossAllowed, bool bossFlee, bool targetsMe, bool hurtNow)
    {
        if (!isBoss || (bossAllowed && !bossFlee)) return DisallowedBossGuardAction.None;
        return (targetsMe || hurtNow) ? DisallowedBossGuardAction.Flee : DisallowedBossGuardAction.EndMode;
    }

    // 검수 1 I4: the first boss among the threats that target me (-1 none) — a boss there is the boss's flight whatever their count
    public static int BossIndex(IReadOnlyList<CombatThreatInfo> mine)
    {
        if (mine != null) for (int k = 0; k < mine.Count; k++) if (mine[k].Boss) return k;
        return -1;
    }
    // 검수 1 S4: a boss is reported upward at most every BossReportSeconds (lastAt < 0 or far back: due)
    public static bool BossReportDue(float lastAt, float now, CombatScriptParams P) => lastAt < -900f || now - lastAt >= P.BossReportSeconds;
    public const float AssistEndSuppressSeconds = 10f;
    // One-shot solo boss-flee report suppression that survives ModeEnded -> immediate follow-up flee against the same boss.
    public static bool TryConsumeAssistEndRunSuppression(ref int bossId, ref float until, int bossKey, float now)
    {
        if (bossId < 0) return false;
        if (now > until) { bossId = -1; until = -1f; return false; }
        if (bossKey < 0 || bossKey != bossId) return false;
        bossId = -1;
        until = -1f;
        return true;
    }
    // 검수 1 I2: the third flight's retreat holds for the flight tried again too (its flight, when it starts, walks to the retreat point)
    public static bool LeaveRetreat(bool third, CombatHandAnswer ans) => third && (ans == CombatHandAnswer.Flee || ans == CombatHandAnswer.FleeRetry);

    // Allow time for a post-escape meal, up to EscapeQuietSeconds.
    public static bool EscapeQuiet(CombatScriptState st, float now, CombatScriptParams P) => st != null && st.EndedByEscape && !st.EscapeQuietDone && now - st.EscapedAt < P.EscapeQuietSeconds;
    public static bool ShouldFinishEscapeQuiet(CombatScriptState st, float now, bool quietEatChecked, bool eatRunning, CombatScriptParams P)
    {
        if (!EscapeQuiet(st, now, P) || eatRunning) return false;
        if (st.EscapedByHealth) return quietEatChecked;
        return true;
    }
    // e96808fd 실기 결함 2: an enemy that hit me within HitTargetsMeSeconds targets me (whatever its target fields say)
    public static bool HitTargetsMe(bool read, float hitMeAgo, CombatScriptParams P) => read || hitMeAgo >= 0f && hitMeAgo <= P.HitTargetsMeSeconds;
    // Keep the same quiet interval after an escape even if combat mode has ended.
    public static bool QuietAfterFight(CombatScriptState st, bool fightOn, float now, CombatScriptParams P) => !fightOn && st != null && !st.EscapedByBossRetreat && EscapeQuiet(st, now, P);

    // 검수 4 S15: in that quiet after a HEALTH flight's escape the script may eat once (the no-waste food rule; eatenFor: the escape time
    // an eat was already tried for)
    public static bool QuietEatDue(CombatScriptState st, float now, float eatenFor, CombatScriptParams P) => EscapeQuiet(st, now, P) && st.EscapedByHealth && Math.Abs(eatenFor - st.EscapedAt) > 1e-4f;

    // the no-progress door answers (runs away) at most MaxStuckAnswers times — a jump fight and a many-body fight every time (never released)
    // 실기 8e42de5a 결함 4 (held-ranged #19: 7 takes in 0.1 s): the enemy has not targeted me for HoldOffTargetSeconds — counted from the later
    // of its last targeting and `since` (this stretch's take): at a take the sense's 0.2 s targeting may still be the stale 'no' of the last
    // stretch, while the take's own observation saw it targeting me
    // 재실기 85b6ae6d 결함 1 (trap #1 down): a straight shooter (⑦r's kind) that targets me or hit me within RangedOpenHitSeconds, its straight
    // line to me open on the live tiles (the sense's Blocked) and within its range + RangedClearPad, is a combat threat even with no known
    // way to walk to me — the way-to-me reading (AIEdge, the remembered tiles) said 'behind a wall' while its shots came through. The melee
    // kinds' 'no way' filter is not touched.
    public const float RangedOpenHitSeconds = 2f;
    // Open-line ranged threat check covering straight shooters, beams, and mortars; allowMemory keeps cooldown continuity only during active combat.
    public static bool RangedOpenEntry(bool rangedCapable, bool straightShooter, bool rangedAttackingMe, float rangedAttackAgo,
        bool targetsMe, float hitAgo, bool lineBlocked, float dist, float rangeMax, CombatScriptParams P, bool allowMemory = false)
    {
        if (!rangedCapable || lineBlocked) return false;
        float effRange = rangeMax > 0f ? rangeMax : Math.Max(0f, P.RangedSenseTiles - P.RangedClearPad);
        if (dist > effRange + P.RangedClearPad) return false;
        if (rangedAttackingMe) return true;
        if (allowMemory && rangedAttackAgo >= 0f && rangedAttackAgo <= P.RangedMemorySeconds) return true;
        return straightShooter && (targetsMe || hitAgo >= 0f && hitAgo <= RangedOpenHitSeconds);
    }
    public static bool OffTarget(bool targetsMe, float targetsMeAt, float since, float now, CombatScriptParams P)
        => !targetsMe && now - Math.Max(targetsMeAt, since) >= P.HoldOffTargetSeconds;
    // 재검수 I5: a hold with no melee weapon (or a jump kind's) tries the flight again — the first try once the 'cannot flee' hold is
    // over, the next ones FleeRetryGap apart (1 → 2 → 4 s)
    public static bool HoldRetryDue(CombatScriptState st, float now, CombatScriptParams P)
    {
        if (st == null || !st.HoldNoStrike || !(!st.HasArm || st.Category == CombatFightCategory.Jump)) return false;
        if (st.CannotFleeKind == CannotFleeKind.NoGain && st.CannotFlee(now)) return false;
        if (st.HoldRetryTries == 0) return !st.CannotFlee(now);
        return now - st.HoldRetryAt >= FleeRetryGap(st.HoldRetryTries - 1, P) - 1e-4f;
    }

    // 검수 1 S5: the gap before the next try of the flight (FleeRetrySeconds, doubled per failed try, FleeRetryMaxSeconds at most)
    public static float FleeRetryGap(int tries, CombatScriptParams P) => Math.Min(P.FleeRetryMaxSeconds, P.FleeRetrySeconds * (float)Math.Pow(2, Math.Max(0, Math.Min(tries, 8))));

    public static float BossFleeRetryGap(int tries, CombatScriptParams P)
        => tries <= 0 ? P.BossFleeRetryGap1 : tries == 1 ? P.BossFleeRetryGap2 : P.BossFleeRetryGapCap;

    public static bool ShouldResetFleeRetryOnMove(CombatScriptState st, float meX, float meY, CombatScriptParams P)
    {
        if (st == null || !st.BossFlee || !st.FleeRetryHasProbe) return false;
        float dx = meX - st.FleeRetryProbeX, dy = meY - st.FleeRetryProbeY;
        return dx * dx + dy * dy >= P.CannotFleeReopenMoveTiles * P.CannotFleeReopenMoveTiles;
    }

    // TPC 실기 결함 1: the zone the flight tried again keeps out of — a ranged enemy with its line open: its range + RangedClearPad
    // (RetryKeepOut adds RetryKeepPad to what this gives)
    public static float RetryKeepZone(float zone, float rangeMax, bool blocked, CombatScriptParams P)
        => rangeMax > 0f && !blocked ? Math.Max(zone, rangeMax + P.RangedClearPad - P.RetryKeepPad) : zone;

    // 검수 1 B1: the melee body while the flight is tried again — its dodge stands; otherwise no strike and no approach: back off
    // while within the enemy's zone + RetryKeepPad, else stand facing it
    public static void RetryKeepOut(ref CombatBodyOut o, float meX, float meY, float foeX, float foeY, float zone, CombatScriptParams P)
    {
        o.Primary = false;
        if (o.State == CombatBodyState.Dodge) return;
        float dx = meX - foeX, dy = meY - foeY, d = (float)Math.Sqrt(dx * dx + dy * dy);
        if (d < Math.Max(0f, zone) + P.RetryKeepPad && d > 1e-4f) { o.MoveX = dx / d; o.MoveY = dy / d; }
        else { o.MoveX = 0f; o.MoveY = 0f; }
        if (d > 1e-4f) { o.FaceX = -dx / d; o.FaceY = -dy / d; }
    }

    // P1a (3.5.1-5): the leave's take waits for a running eat whose food is held and eaten within LeaveEatWaitSeconds
    // (heldFor: seconds the eat has held the secondary with the food in the hand; < 0 not yet / not eating)
    public static bool LeaveWaitsForEat(bool eatRunning, float heldFor, CombatScriptParams P) => eatRunning && heldFor >= 0f && heldFor < P.LeaveEatWaitSeconds;

    // ---- why a combat skill ended (review 2, 2.1-9). AIBody.EndSkill calls Cleanup for every end: the fight's end, a
    // release, the switch going off (the skill ends itself as done), the hook's own restart (cancelled, or whatever status
    // a cut tail put back), an outside stop (cancelled), a down, an exception (failed).
    public static CombatEndCause EndCause(bool done, bool failed, bool down, bool hookRestart, CombatSelfEnd self)
        => EndCause(done, failed, true, down, hookRestart, self);

    public static CombatEndCause EndCause(bool done, bool failed, bool threw, bool down, bool hookRestart, CombatSelfEnd self)
    {
        if (hookRestart) return CombatEndCause.HookRestart;
        if (down) return CombatEndCause.Down;
        if (done) return self == CombatSelfEnd.Released ? CombatEndCause.Released : self == CombatSelfEnd.SwitchOff ? CombatEndCause.SwitchOff : CombatEndCause.ModeEnded;
        if (failed && threw) return CombatEndCause.Exception;
        return CombatEndCause.OutsideStop;
    }

    // Outside-stop burst window separate from real exception count: returns 0 normal, 1 cooldown, 2 safe-stop.
    public static int NoteRestartBurst(Queue<float> times, ref int strikes, float now, CombatScriptParams P)
    {
        if (times == null) return 0;
        while (times.Count > 0 && now - times.Peek() > P.RestartBurstWindowSeconds) times.Dequeue();
        times.Enqueue(now);
        if (times.Count < P.RestartBurstLimit) return 0;
        times.Clear();
        strikes++;
        return strikes >= P.MaxRestartBursts ? 2 : 1;
    }

    // Unit vector pointing away from the nearest enemy (foe -> player) for emergency back-off.
    public static bool EmergencyBackDir(float meX, float meY, float foeX, float foeY, out float dx, out float dy)
    {
        float vx = meX - foeX, vy = meY - foeY;
        float len = (float)Math.Sqrt(vx * vx + vy * vy);
        if (len <= 1e-4f) { dx = 0f; dy = 0f; return false; }
        dx = vx / len; dy = vy / len;
        return true;
    }

    public static bool StuckPassActive(float until, float now) => now < until;
    public static bool StuckPassHitReleases(float markedAt, float hitMeAt) => hitMeAt > markedAt;

    // Tracks repeated zero-contact sense-ranged mode ends for one enemy to suppress corner entry ping-pong.
    public struct RangedQuietState
    {
        public int Count;
        public float FirstAt;
        public float PassSetAt;
        public float PassUntil;
    }

    public static bool NoteRangedQuietEnd(ref RangedQuietState s, float now, CombatScriptParams P)
    {
        if (s.Count <= 0 || now - s.FirstAt > P.RangedQuietWindowSeconds)
        {
            s.FirstAt = now;
            s.Count = 1;
        }
        else
        {
            s.Count++;
        }
        if (s.Count >= P.RangedQuietMaxCount)
        {
            s.PassSetAt = now;
            s.PassUntil = now + P.RangedQuietPassSeconds;
            return true;
        }
        return false;
    }

    public static bool RangedQuietActive(in RangedQuietState s, float now) => now < s.PassUntil;

    public static bool RangedQuietShouldRelease(in RangedQuietState s, float hitMeAt, bool rangedAttackingMe, bool blocked)
        => hitMeAt > s.PassSetAt || (rangedAttackingMe && !blocked);

    // review 2, 2.1-4: a walk whose straight step is not open, or that does not move (0.3 s, under 0.1 tiles — the same test as
    // DetonateSkill's), tries the next of these turns from the wanted direction, in order.
    public static readonly float[] AltTurnsDeg = { 0f, 45f, -45f, 90f, -90f };
    // (cos, sin) of AltTurnsDeg as constants
    static readonly float[] _turnCos = { 1f, 0.70710678f, 0.70710678f, 0f, 0f }, _turnSin = { 0f, 0.70710678f, -0.70710678f, 1f, -1f };
    // (x, y) turned by the alt-th of AltTurnsDeg
    public static void Turn(float x, float y, int alt, out float ox, out float oy)
    {
        int i = ((alt % AltTurnsDeg.Length) + AltTurnsDeg.Length) % AltTurnsDeg.Length;
        float c = _turnCos[i], s = _turnSin[i];
        ox = x * c - y * s; oy = x * s + y * c;
    }
}
